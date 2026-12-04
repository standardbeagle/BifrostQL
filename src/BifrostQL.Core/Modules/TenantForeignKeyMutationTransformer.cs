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
/// (<see cref="MutationTransformContext.LoadRowForUpdateAsync"/>), takes the dialect's
/// update lock so the parent's tenancy cannot change before the write commits, and sees
/// parents inserted earlier in the same transaction (a tree-sync child of a freshly
/// inserted parent). A parent without <c>tenant-filter</c> (shared lookup data) is not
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
        foreach (var link in table.SingleLinks.Values)
        {
            if (!IsTenantScopedForeignKey(link))
                continue;
            if (!await ReferenceAllowedAsync(table, link, mutationType, data, context))
                return Refused(mutationType, data);
        }
        return new MutationTransformResult { MutationType = mutationType, Data = data };
    }

    private static bool IsTenantScopedForeignKey(TableLinkDto link)
        => link.RelationshipKind == TableLinkRelationshipKind.ForeignKey
           && !string.IsNullOrWhiteSpace(link.ParentTable.GetMetadataValue(MetadataKeys.Security.TenantFilter));

    private static async ValueTask<bool> ReferenceAllowedAsync(
        IDbTable table, TableLinkDto link, MutationType mutationType, Dictionary<string, object?> data, MutationTransformContext context)
    {
        var childColumns = link.ChildIds;
        var parentColumns = link.ParentIds;
        // A link whose column lists do not pair up cannot be checked; refusing beats
        // guessing which parent column a child column means.
        if (childColumns.Count == 0 || childColumns.Count != parentColumns.Count)
            return false;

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
            return true;
        // Insert: a reference made of database defaults names a parent the client never
        // chose and this check cannot read; refuse it rather than trust the default.
        if (anyDatabaseSupplied)
            return false;
        // The write does not touch this link.
        if (supplied == 0)
            return true;
        if (supplied < childColumns.Count)
        {
            // Update: the unsupplied columns keep their stored values. Read them and check
            // the reference the write actually produces.
            var stored = await LoadStoredLinkAsync(table, link, data, context);
            if (stored is null)
                return false;
            if (!stored.Value.Found)
                return true;
            for (var i = 0; i < childColumns.Count; i++)
            {
                if (data.ContainsKey(childColumns[i].ColumnName))
                    continue;
                var value = stored.Value.Row!.TryGetValue(childColumns[i].ColumnName, out var v) ? v : null;
                // A stored NULL member: the merged row references nothing (MATCH SIMPLE).
                if (value is null || value == DBNull.Value)
                    return true;
                parentKey[parentColumns[i].ColumnName] = value;
            }
        }

        var parent = link.ParentTable;
        var tenantColumn = parent.GetMetadataValue(MetadataKeys.Security.TenantFilter)!;
        var tenantId = TenantMutationTransformer.ResolveTenantId(parent, context);
        var row = await context.LoadRowForUpdateAsync(parent, new[] { tenantColumn }, parentKey);
        return row is not null
               && row.TryGetValue(tenantColumn, out var storedTenant)
               && TenantMutationTransformer.TenantValueMatches(storedTenant, tenantId);
    }

    /// <summary>
    /// The target row's stored link columns, read by the update's key in the write's
    /// transaction under the update lock. Null when the update carries no full key (nothing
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
