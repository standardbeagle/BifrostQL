using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules;

/// <summary>
/// Automatically populates audit columns based on column metadata configuration.
///
/// Column metadata is configured via the metadata rules system using the "populate" property:
///
///   Timestamp columns (auto-populated with UTC server time):
///     "dbo.*.created_at { populate: created-on }"   - Set on INSERT only
///     "dbo.*.updated_at { populate: updated-on }"   - Set on INSERT and UPDATE
///     "dbo.*.deleted_at { populate: deleted-on }"   - Set on DELETE only
///
///   User columns (auto-populated from BifrostContext user claims):
///     "dbo.*.created_by { populate: created-by }"   - Set on INSERT only
///     "dbo.*.updated_by { populate: updated-by }"   - Set on INSERT and UPDATE
///     "dbo.*.deleted_by { populate: deleted-by }"   - Set on DELETE only
///
/// User columns require the "user-audit-key" database metadata to identify which
/// claim to read from the user context:
///     ":root { user-audit-key: id }"
///
/// The transformer overwrites any client-provided values for audit columns, preventing
/// clients from spoofing audit data. Audit columns are marked as optional in
/// GraphQL input types so clients do not need to supply them.
///
/// The deletion columns (populate: deleted-on / deleted-by, and the columns the table's
/// "soft-delete" and "soft-delete-by" keys name) are set by a delete or an engine restore only:
/// a value for one on an insert or update is dropped. An update that names nothing but such
/// columns is refused with <see cref="MutationArgumentBinder.NoUpdateColumnsCode"/>; an upsert of
/// an existing row and a save or sync node write nothing instead.
///
/// Example full configuration:
///   ":root { user-audit-key: id }"
///   "dbo.*.created_at { populate: created-on }"
///   "dbo.*.created_by_user_id { populate: created-by }"
///   "dbo.*.updated_at { populate: updated-on }"
///   "dbo.*.updated_by_user_id { populate: updated-by }"
/// </summary>
public sealed class AuditMutationTransformer : IMutationTransformer, IModuleNamed
{
    public string ModuleName => "audit";

    // Runs after security gating (Policy=0, Tenant=1, StateMachine=2) but BEFORE the
    // soft-delete transformer (100). Soft delete rewrites DELETE into UPDATE; if
    // audit ran after that rewrite it would only ever see Update and never stamp
    // the deleted-on/deleted-by columns on a soft delete. Running at 50 means audit
    // sees the original DELETE intent and stamps deleted-* before the conversion —
    // matching the legacy BasicAuditModule, whose Delete() ran on the soft-delete path.
    public int Priority => 50;

    /// <summary>The table keys that name a deletion column.</summary>
    private static readonly string[] SoftDeleteKeys = { MetadataKeys.SoftDelete.Column, MetadataKeys.SoftDelete.DeletedBy };

    public bool AppliesTo(IDbTable table, MutationType mutationType, MutationTransformContext context)
    {
        if (SoftDeleteKeys.Any(key => !string.IsNullOrWhiteSpace(table.GetMetadataValue(key))))
            return true;
        foreach (var column in table.Columns)
        {
            var populate = column.GetMetadataValue(MetadataKeys.AutoPopulate.Marker);
            if (!string.IsNullOrWhiteSpace(populate) && MetadataKeys.AutoPopulate.KnownPopulators.Contains(populate))
                return true;
        }
        return false;
    }

    public ValueTask<MutationTransformResult> TransformAsync(
        IDbTable table,
        MutationType mutationType,
        Dictionary<string, object?> data,
        MutationTransformContext context)
        => new(TransformSync(table, mutationType, data, context));

    private MutationTransformResult TransformSync(
        IDbTable table,
        MutationType mutationType,
        Dictionary<string, object?> data,
        MutationTransformContext context)
    {
        var dateTime = DateTime.UtcNow;
        void StampUser(string columnName) => StampActor(context.Model, context.UserContext, data, columnName);
        var dropsDeletionColumns = !WritesDeletionColumns(mutationType, context);
        var nothingToSet = mutationType == MutationType.Update && dropsDeletionColumns && SetsOnlyServerColumns(table, data.Keys);

        foreach (var column in table.Columns)
        {
            var marker = MetadataKeys.AutoPopulate.Marker;
            if (dropsDeletionColumns && IsDeletionColumn(table, column))
                data.Remove(column.ColumnName);
            switch (mutationType)
            {
                case MutationType.Insert:
                    if (column.CompareMetadata(marker, MetadataKeys.AutoPopulate.CreatedOn)) data[column.ColumnName] = dateTime;
                    if (column.CompareMetadata(marker, MetadataKeys.AutoPopulate.CreatedBy)) StampUser(column.ColumnName);
                    if (column.CompareMetadata(marker, MetadataKeys.AutoPopulate.UpdatedOn)) data[column.ColumnName] = dateTime;
                    if (column.CompareMetadata(marker, MetadataKeys.AutoPopulate.UpdatedBy)) StampUser(column.ColumnName);
                    break;
                case MutationType.Update:
                    // created-on/created-by are stamped once, on insert: an update carrying
                    // them is a client rewriting who created the row, so the value is dropped.
                    if (column.CompareMetadata(marker, MetadataKeys.AutoPopulate.CreatedOn)
                        || column.CompareMetadata(marker, MetadataKeys.AutoPopulate.CreatedBy))
                        data.Remove(column.ColumnName);
                    if (column.CompareMetadata(marker, MetadataKeys.AutoPopulate.UpdatedOn)) data[column.ColumnName] = dateTime;
                    if (column.CompareMetadata(marker, MetadataKeys.AutoPopulate.UpdatedBy)) StampUser(column.ColumnName);
                    break;
                case MutationType.Delete:
                    if (column.CompareMetadata(marker, MetadataKeys.AutoPopulate.UpdatedOn)) data[column.ColumnName] = dateTime;
                    if (column.CompareMetadata(marker, MetadataKeys.AutoPopulate.UpdatedBy)) StampUser(column.ColumnName);
                    if (column.CompareMetadata(marker, MetadataKeys.AutoPopulate.DeletedOn)) data[column.ColumnName] = dateTime;
                    if (column.CompareMetadata(marker, MetadataKeys.AutoPopulate.DeletedBy)) StampUser(column.ColumnName);
                    break;
            }
        }

        return new MutationTransformResult
        {
            MutationType = mutationType,
            Data = data,
            NothingToSet = nothingToSet,
        };
    }

    /// <summary>
    /// Whether an update naming <paramref name="columns"/> (GraphQL or database names) has nothing
    /// to set: at least one is dropped from an update, and the rest are the key or columns the
    /// server sets itself (updated-*, the tenant, the concurrency token). False for the key alone, which is how a
    /// row-scope probe arrives.
    /// </summary>
    internal static bool SetsOnlyServerColumns(IDbTable table, IReadOnlyCollection<string> columns)
    {
        var tenantColumn = table.GetMetadataValue(MetadataKeys.Security.TenantFilter)?.Trim();
        var tokenColumn = table.GetMetadataValue(MetadataKeys.Concurrency.Token)?.Trim();
        var anyDropped = false;
        foreach (var name in columns)
        {
            if (DbParameterBinder.IsPrimaryKeyColumn(table, name))
                continue;
            if (!table.ColumnLookup.TryGetValue(DbParameterBinder.ToDbColumnName(table, name), out var column))
                return false;
            if (IsDeletionColumn(table, column)
                || IsMarked(column, MetadataKeys.AutoPopulate.CreatedOn, MetadataKeys.AutoPopulate.CreatedBy))
                anyDropped = true;
            else if (!IsMarked(column, MetadataKeys.AutoPopulate.UpdatedOn, MetadataKeys.AutoPopulate.UpdatedBy)
                     && !string.Equals(column.ColumnName, tenantColumn, StringComparison.OrdinalIgnoreCase)
                     && !string.Equals(column.ColumnName, tokenColumn, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return anyDropped;
    }

    private static bool IsMarked(ColumnDto column, string populator, string otherPopulator)
        => column.CompareMetadata(MetadataKeys.AutoPopulate.Marker, populator)
           || column.CompareMetadata(MetadataKeys.AutoPopulate.Marker, otherPopulator);

    /// <summary>
    /// Whether this write may set the deletion columns: a delete (also one an earlier transformer
    /// rewrote into an update), or the restore that puts a captured row image back.
    /// </summary>
    private static bool WritesDeletionColumns(MutationType mutationType, MutationTransformContext context)
        => mutationType switch
        {
            MutationType.Insert => context.RestoreHardDeleted,
            MutationType.Update => context.RestoreSoftDeleted || context.RequestedAction == MutationType.Delete,
            _ => true,
        };

    private static bool IsDeletionColumn(IDbTable table, ColumnDto column)
        => IsMarked(column, MetadataKeys.AutoPopulate.DeletedOn, MetadataKeys.AutoPopulate.DeletedBy)
           || SoftDeleteKeys.Any(key => string.Equals(
               table.GetMetadataValue(key), column.ColumnName, StringComparison.OrdinalIgnoreCase));

    private static object? ResolveAuditUser(string? auditKey, IDictionary<string, object?> userContext, bool hasAuditKey)
    {
        if (!hasAuditKey || auditKey == null)
            return null;

        if (!userContext.TryGetValue(auditKey, out var value))
            return null;

        // A raw principal claim reaches the user context as string[] under its claim type; the
        // identity mapper writes the actor keys (id, user_id) as scalars. A sequence is not one
        // author: stamping it bound an array parameter and recorded "System.String[]" as the
        // state-machine actor, which compares unequal to every real author.
        if (value is System.Collections.IEnumerable and not string)
            throw new BifrostExecutionError(NonScalarActorMessage);

        // A host auth context can carry a JSON token claim as a JsonElement, a struct that is not
        // IEnumerable: an array or object passed the check above, and every JsonElement reached
        // the provider as the struct, which it cannot bind (a database error, not this refusal).
        // A JSON scalar is one author and is stamped as its CLR value. A number must be an
        // integer: 42.0 read as the decimal 42.0, whose text differs from a stored author 42
        // (the separation-of-duties compare passed for the author), and a number past
        // decimal's range threw FormatException out of GetDecimal.
        if (value is System.Text.Json.JsonElement element)
            return element.ValueKind switch
            {
                System.Text.Json.JsonValueKind.String => element.GetString(),
                System.Text.Json.JsonValueKind.Number => element.TryGetInt64(out var integer)
                    ? (object)integer
                    : throw new BifrostExecutionError(NonIntegerActorMessage),
                System.Text.Json.JsonValueKind.True => true,
                System.Text.Json.JsonValueKind.False => false,
                System.Text.Json.JsonValueKind.Null => null,
                _ => throw new BifrostExecutionError(NonScalarActorMessage),
            };

        return value;
    }

    /// <summary>
    /// The refusal for a <c>user-audit-key</c> claim that holds a sequence rather than one value.
    /// Constant text: it names the configuration fix, never the claim's contents.
    /// </summary>
    public const string NonScalarActorMessage =
        "The claim named by user-audit-key is not a single value. " +
        "Name a claim the identity mapper writes, such as user_id.";

    /// <summary>
    /// The refusal for a <c>user-audit-key</c> claim that is a JSON number but not a 64-bit
    /// integer (<c>42.0</c>, <c>4.2</c>, <c>1e400</c>). Constant text: it never echoes the claim.
    /// </summary>
    public const string NonIntegerActorMessage =
        "The claim named by user-audit-key is a number that is not an integer. " +
        "Name a claim that holds the actor as text or a whole number.";

    /// <summary>
    /// The actor behind a mutation: the user-context claim named by the model-level
    /// <c>user-audit-key</c>, or null when no key is configured or the claim is absent
    /// (a system or unauthenticated write). A claim holding a sequence is refused
    /// (<see cref="NonScalarActorMessage"/>). This is the single definition of "who did
    /// this" — the created-by/updated-by/deleted-by columns stamped here and the
    /// <c>actor</c> column of a change-history row resolve the same way, so a row and
    /// its trail can never disagree about their author.
    /// </summary>
    public static object? ResolveActor(IDbModel model, IDictionary<string, object?> userContext)
    {
        var auditKey = model.GetMetadataValue(MetadataKeys.Audit.UserKey);
        return ResolveAuditUser(auditKey, userContext, !string.IsNullOrWhiteSpace(auditKey));
    }

    /// <summary>
    /// Stamps a server-owned actor column (created-by/updated-by/deleted-by, and the
    /// soft-delete <c>soft-delete-by</c> column) so a client can never spoof it. With a
    /// <c>user-audit-key</c> the column gets <see cref="ResolveActor"/> (null when the claim is
    /// absent, still a value the client cannot influence). Without one there is no trustworthy
    /// value, so the key is STRIPPED, leaving the DB default or existing value to stand. Either
    /// way the client's value never reaches the row.
    /// </summary>
    internal static void StampActor(
        IDbModel model, IDictionary<string, object?> userContext, IDictionary<string, object?> data, string column)
    {
        if (!HasActorSource(model))
            data.Remove(column);
        else
            data[column] = ResolveActor(model, userContext);
    }
    /// <summary>
    /// Whether the model names the claim an actor column is stamped from (<c>user-audit-key</c>).
    /// Without it <see cref="StampActor"/> strips every actor column from the write, so model
    /// load refuses an actor column on a model without one (ModelConfigValidator).
    /// </summary>
    internal static bool HasActorSource(IDbModel model)
        => !string.IsNullOrWhiteSpace(model.GetMetadataValue(MetadataKeys.Audit.UserKey));

    /// <summary>
    /// Whether <paramref name="column"/> declares a populator this transformer stamps with the
    /// actor (<c>created-by</c>, <c>updated-by</c>, <c>deleted-by</c>), by the same
    /// comparisons the stamping switch makes.
    /// </summary>
    internal static bool StampsActor(ColumnDto column)
    {
        var marker = MetadataKeys.AutoPopulate.Marker;
        return column.CompareMetadata(marker, MetadataKeys.AutoPopulate.CreatedBy)
            || column.CompareMetadata(marker, MetadataKeys.AutoPopulate.UpdatedBy)
            || column.CompareMetadata(marker, MetadataKeys.AutoPopulate.DeletedBy);
    }
}
