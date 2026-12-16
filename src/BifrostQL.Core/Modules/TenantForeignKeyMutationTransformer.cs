using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules;

/// <summary>
/// Refuses an INSERT or UPDATE whose foreign key points at a row of another tenant.
///
/// <para><see cref="TenantMutationTransformer"/> pins the written row's OWN tenant column
/// and scopes its WHERE, but nothing checked the values a row REFERENCES: a tenant-1
/// caller could insert a contact whose <c>account_id</c> names tenant 2's account, and
/// every read that joins through that link then pairs tenant-1 rows with tenant-2 data
/// (and the FK constraint, which knows nothing of tenants, happily accepts it). This
/// transformer closes that half: for every database foreign key
/// (<see cref="TableLinkRelationshipKind.ForeignKey"/> — name-based and polymorphic links
/// are conventions, not constraints, and are not checked) whose PARENT table declares
/// <c>tenant-filter</c>, a write that supplies every child column of the link with a
/// non-null value must reference a parent row that exists and whose tenant column equals
/// the caller's tenant.</para>
///
/// <para>The probe runs on the write's own connection and transaction
/// (<see cref="MutationTransformContext.LoadReferencedRowAsync"/>) and sees parents inserted
/// earlier in the same transaction (a tree-sync child of a freshly inserted parent). It takes
/// the dialect's reference lock, the weakest that keeps the check sound: the parent can be
/// neither deleted nor moved to another tenant before the write commits, but other writes
/// that reference the same parent are not blocked. On PostgreSQL that is <c>FOR KEY SHARE</c>
/// when the parent's tenant column is part of its primary key (a tenant table keyed by its
/// own id: changing it is a key change) and <c>FOR SHARE</c> otherwise; MySQL takes
/// <c>FOR SHARE</c>; SQL Server keeps <c>UPDLOCK</c>; SQLite serializes writers. An exclusive
/// lock here made every write of a tenant queue on the tenant's one row, and made two writes
/// that reference the same two parents in opposite orders deadlock. A write's parents are
/// therefore also locked in one order, by table and then by key, whatever order the table
/// declares its foreign keys in, so no two writes can wait on each other in a cycle.</para>
///
/// <para>A parent without <c>tenant-filter</c> (shared lookup data) is not
/// checked. There is no admin bypass — <see cref="TenantMutationTransformer"/> has none
/// either, and a missing or null tenant claim fails closed through the same resolution
/// it uses.</para>
///
/// <para>A missing parent and another tenant's parent answer with ONE constant message
/// carrying <see cref="BifrostExecutionError.AccessDeniedCode"/> and no table, column or
/// value (protocol-adapter-security.md invariants 3 and 9): a different answer would let
/// a caller probe which keys exist in other tenants. A NULL in any child column means
/// the row references nothing and is not checked; an INSERT that omits a child column is
/// treated as NULL only when the column has no database default — a defaulted or computed
/// column writes a reference the client never chose, so such an insert is refused unless
/// another member of the link is NULL. An UPDATE that supplies only some columns of a
/// composite link (only <c>task_id</c> of <c>(project_id, task_id)</c>) produces a reference
/// that mixes supplied and stored values: the check reads the target row's stored link
/// columns in the write's transaction, under the update lock, fills the unsupplied ones from
/// it, and checks the merged reference. The stored row is read by the update's key and,
/// when the target table declares <c>tenant-filter</c>, counts only if it is the caller's
/// own; a missing or another tenant's target row is not checked here, because the scoped
/// update itself then changes nothing and answers as it does for any missing row. An update
/// without the full key (a filtered update) cannot name one stored row and is still
/// refused.</para>
///
/// <para>Priority 155: after <see cref="EnumValueMutationTransformer"/> (150), so a
/// lookup-enum foreign key is checked by the stored key it maps to, not the enum name the
/// client sent. Below the profile floor, so no profile can switch it off.</para>
/// </summary>
public sealed class TenantForeignKeyMutationTransformer : IMutationTransformer, IModuleNamed
{
    /// <summary>The one wire text for a refused reference — missing and foreign alike.</summary>
    public const string RefusalMessage = "A referenced row is not available.";

    public string ModuleName => "tenant-foreign-key";

    public int Priority => 155;

    public bool AppliesTo(IDbTable table, MutationType mutationType, MutationTransformContext context)
        => mutationType is MutationType.Insert or MutationType.Update && RequiresWriteTransaction(table);

    /// <summary>The same predicate the body checks: the table has a tenant-scoped FK.</summary>
    public bool RequiresWriteTransaction(IDbTable table)
        => table.SingleLinks.Values.Any(IsTenantScopedForeignKey);

    public async ValueTask<MutationTransformResult> TransformAsync(
        IDbTable table,
        MutationType mutationType,
        Dictionary<string, object?> data,
        MutationTransformContext context)
    {
        // First every reference the write makes, without locking a parent; then the parents,
        // locked in one order (ParentProbe.Order), so two writes never take them in opposite
        // orders.
        var probes = new List<ParentProbe>();
        foreach (var link in table.SingleLinks.Values)
        {
            if (!IsTenantScopedForeignKey(link))
                continue;
            var (allowed, parentKey) = await ResolveReferenceAsync(table, link, mutationType, data, context);
            if (!allowed)
                return Refused(mutationType, data);
            if (parentKey is not null)
                probes.Add(new ParentProbe(link.ParentTable, parentKey));
        }
        probes.Sort(ParentProbe.Order);
        foreach (var probe in probes)
        {
            if (!await ParentIsCallersAsync(probe, context))
                return Refused(mutationType, data);
        }
        return new MutationTransformResult { MutationType = mutationType, Data = data };
    }

    /// <summary>A parent row a write references, by its key (database column names).</summary>
    private sealed record ParentProbe(IDbTable Parent, IReadOnlyDictionary<string, object?> Key)
    {
        /// <summary>
        /// The one lock order: schema, then table, then each key column's value as invariant text,
        /// in key-column order. Any total order works, as long as every write uses the same one.
        /// </summary>
        public static int Order(ParentProbe a, ParentProbe b)
        {
            var bySchema = string.CompareOrdinal(a.Parent.TableSchema, b.Parent.TableSchema);
            if (bySchema != 0)
                return bySchema;
            var byTable = string.CompareOrdinal(a.Parent.DbName, b.Parent.DbName);
            if (byTable != 0)
                return byTable;
            foreach (var column in a.Key.Keys.Order(StringComparer.OrdinalIgnoreCase))
            {
                var byValue = string.CompareOrdinal(KeyText(a.Key, column), KeyText(b.Key, column));
                if (byValue != 0)
                    return byValue;
            }
            return 0;
        }

        private static string KeyText(IReadOnlyDictionary<string, object?> key, string column)
            => key.TryGetValue(column, out var value)
                ? Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? ""
                : "";
    }

    /// <summary>
    /// Whether the parent row exists and carries the caller's tenant, read under the dialect's
    /// reference lock (see the class remarks).
    /// </summary>
    private static async ValueTask<bool> ParentIsCallersAsync(ParentProbe probe, MutationTransformContext context)
    {
        var parent = probe.Parent;
        var tenantColumn = parent.GetMetadataValue(MetadataKeys.Security.TenantFilter)!;
        var tenantId = TenantMutationTransformer.ResolveTenantId(parent, context);
        var tenantIsKey = parent.KeyColumns.Any(column =>
            string.Equals(column.ColumnName, tenantColumn, StringComparison.OrdinalIgnoreCase));
        var row = await context.LoadReferencedRowAsync(parent, new[] { tenantColumn }, probe.Key, keyColumnsOnly: tenantIsKey);
        return row is not null
               && row.TryGetValue(tenantColumn, out var storedTenant)
               && TenantMutationTransformer.TenantValueMatches(storedTenant, tenantId);
    }

    private static bool IsTenantScopedForeignKey(TableLinkDto link)
        => link.RelationshipKind == TableLinkRelationshipKind.ForeignKey
           && !string.IsNullOrWhiteSpace(link.ParentTable.GetMetadataValue(MetadataKeys.Security.TenantFilter));

    /// <summary>
    /// The parent key <paramref name="link"/> makes the write reference. <c>Allowed = false</c>
    /// refuses the write outright; a null key with <c>Allowed = true</c> means the write
    /// references nothing through this link (a NULL member, or the link is not touched).
    /// </summary>
    private static async ValueTask<(bool Allowed, Dictionary<string, object?>? ParentKey)> ResolveReferenceAsync(
        IDbTable table, TableLinkDto link, MutationType mutationType, Dictionary<string, object?> data, MutationTransformContext context)
    {
        var childColumns = link.ChildIds;
        var parentColumns = link.ParentIds;
        // A link whose column lists do not pair up cannot be checked; refusing beats
        // guessing which parent column a child column means.
        if (childColumns.Count == 0 || childColumns.Count != parentColumns.Count)
            return (false, null);

        var parentKey = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var supplied = 0;
        var anyNull = false;
        var anyDatabaseSupplied = false;
        for (var i = 0; i < childColumns.Count; i++)
        {
            if (!data.TryGetValue(childColumns[i].ColumnName, out var value))
            {
                // Insert: an omitted column is NULL unless the database fills it, in which
                // case the row references a parent whose key this check cannot see.
                if (mutationType == MutationType.Insert)
                {
                    if (childColumns[i].HasDefault || childColumns[i].IsComputed)
                        anyDatabaseSupplied = true;
                    else
                        anyNull = true;
                }
                continue;
            }
            supplied++;
            if (value is null || value == DBNull.Value)
                anyNull = true;
            parentKey[parentColumns[i].ColumnName] = value;
        }

        // The row sets a NULL into this link, so it references nothing (MATCH SIMPLE).
        if (anyNull)
            return (true, null);
        // Insert: a reference made of database defaults names a parent the client never
        // chose and this check cannot read; refuse it rather than trust the default.
        if (anyDatabaseSupplied)
            return (false, null);
        // The write does not touch this link.
        if (supplied == 0)
            return (true, null);
        if (supplied < childColumns.Count)
        {
            // Update: the unsupplied columns keep their stored values. Read them and check
            // the reference the write actually produces.
            var stored = await LoadStoredLinkAsync(table, link, data, context);
            if (stored is null)
                return (false, null);
            if (!stored.Value.Found)
                return (true, null);
            for (var i = 0; i < childColumns.Count; i++)
            {
                if (data.ContainsKey(childColumns[i].ColumnName))
                    continue;
                var value = stored.Value.Row!.TryGetValue(childColumns[i].ColumnName, out var v) ? v : null;
                // A stored NULL member: the merged row references nothing (MATCH SIMPLE).
                if (value is null || value == DBNull.Value)
                    return (true, null);
                parentKey[parentColumns[i].ColumnName] = value;
            }
        }
        return (true, parentKey);
    }

    /// <summary>
    /// The target row's stored link columns, read by the update's key in the write's
    /// transaction under the update lock (it is the row the update itself changes, so this takes
    /// no lock the update would not). Null when the update carries no full key (nothing
    /// to read, so the caller refuses); <c>Found = false</c> when no row of the caller's
    /// scope matches, which the update itself answers.
    /// </summary>
    private static async ValueTask<(bool Found, IReadOnlyDictionary<string, object?>? Row)?> LoadStoredLinkAsync(
        IDbTable table, TableLinkDto link, Dictionary<string, object?> data, MutationTransformContext context)
    {
        var key = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in table.KeyColumns)
        {
            if (!data.TryGetValue(column.ColumnName, out var value) || value is null || value == DBNull.Value)
                return null;
            key[column.ColumnName] = value;
        }
        if (key.Count == 0)
            return null;

        var columns = link.ChildIds.Select(c => c.ColumnName).ToList();
        var ownTenantColumn = table.GetMetadataValue(MetadataKeys.Security.TenantFilter);
        var scoped = !string.IsNullOrWhiteSpace(ownTenantColumn);
        if (scoped)
            columns.Add(ownTenantColumn!);
        var row = await context.LoadRowForUpdateAsync(table, columns, key);
        if (row is null)
            return (false, null);
        // Another tenant's row answers exactly like a missing one: the tenant-scoped update
        // matches nothing either way, so the stored values must not decide the answer.
        if (scoped && !(row.TryGetValue(ownTenantColumn!, out var storedTenant)
                        && TenantMutationTransformer.TenantValueMatches(storedTenant, TenantMutationTransformer.ResolveTenantId(table, context))))
            return (false, null);
        return (true, row);
    }

    private static MutationTransformResult Refused(MutationType mutationType, Dictionary<string, object?> data) =>
        new()
        {
            MutationType = mutationType,
            Data = data,
            Errors = new[] { RefusalMessage },
            ErrorCode = BifrostExecutionError.AccessDeniedCode,
        };
}
