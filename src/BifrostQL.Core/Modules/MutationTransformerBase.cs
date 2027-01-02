using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Approval;
using BifrostQL.Core.Modules.History;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules;

/// <summary>
/// Base class for mutation transformers that use metadata to determine applicability.
/// Reduces boilerplate for common transformer patterns.
/// </summary>
public abstract class MetadataMutationTransformerBase : IMutationTransformer, IModuleNamed
{
    private readonly string _metadataKey;
    private readonly int _priority;

    protected MetadataMutationTransformerBase(string metadataKey, int priority)
    {
        _metadataKey = metadataKey;
        _priority = priority;
    }

    public abstract string ModuleName { get; }
    public int Priority => _priority;

    public virtual bool AppliesTo(IDbTable table, MutationType mutationType, MutationTransformContext context)
    {
        return table.Metadata.TryGetValue(_metadataKey, out var val) && val != null;
    }

    public ValueTask<MutationTransformResult> TransformAsync(
        IDbTable table,
        MutationType mutationType,
        Dictionary<string, object?> data,
        MutationTransformContext context)
    {
        var columnName = table.Metadata[_metadataKey]?.ToString();
        if (string.IsNullOrWhiteSpace(columnName))
        {
            return new ValueTask<MutationTransformResult>(PassThrough(mutationType, data));
        }

        // Verify column exists
        if (!table.ColumnLookup.ContainsKey(columnName))
        {
            var fullTableName = $"{table.TableSchema}.{table.DbName}";
            return new ValueTask<MutationTransformResult>(new MutationTransformResult
            {
                MutationType = mutationType,
                Data = data,
                Errors = new[] { $"{ModuleName} column '{columnName}' not found in table '{fullTableName}'." }
            });
        }

        return new ValueTask<MutationTransformResult>(TransformCore(table, mutationType, data, context, columnName));
    }

    /// <summary>
    /// Performs the actual transformation. Override to customize behavior.
    /// </summary>
    protected abstract MutationTransformResult TransformCore(
        IDbTable table,
        MutationType mutationType,
        Dictionary<string, object?> data,
        MutationTransformContext context,
        string columnName);

    /// <summary>
    /// Returns a pass-through result (no transformation).
    /// </summary>
    protected static MutationTransformResult PassThrough(MutationType mutationType, Dictionary<string, object?> data)
    {
        return new MutationTransformResult
        {
            MutationType = mutationType,
            Data = data
        };
    }
}

/// <summary>
/// Base class for soft-delete style mutation transformers that convert DELETE to UPDATE.
/// </summary>
public abstract class SoftDeleteMutationTransformerBase : MetadataMutationTransformerBase
{
    protected SoftDeleteMutationTransformerBase(string metadataKey, int priority = 100)
        : base(metadataKey, priority)
    {
    }

    public override bool AppliesTo(IDbTable table, MutationType mutationType, MutationTransformContext context)
    {
        // Only applies to DELETE and UPDATE operations
        if (mutationType == MutationType.Insert)
            return false;

        return base.AppliesTo(table, mutationType, context);
    }

    protected override MutationTransformResult TransformCore(
        IDbTable table,
        MutationType mutationType,
        Dictionary<string, object?> data,
        MutationTransformContext context,
        string columnName)
    {
        // _hardDelete: bypass the soft-delete rewrite and run a real DELETE.
        // No IS NULL filter is added so already-soft-deleted rows can be purged.
        // Default OFF: only tables carrying the soft-delete-hard-role opt-in
        // allow it, and then only for callers holding the named role.
        if (mutationType == MutationType.Delete && IsHardDeleteRequested(context))
        {
            var denial = GetHardDeleteDenial(table, context) ?? GetApprovalGateDenial(table, context);
            if (denial != null)
            {
                return new MutationTransformResult
                {
                    MutationType = mutationType,
                    Data = data,
                    Errors = new[] { denial },
                    // Tag the role-gated hard-delete denial with AccessDeniedCode so it surfaces the SAME
                    // transport status as every other authorization denial (policy/tenant) rather than a
                    // generic INTERNAL/500 — mapping by CONDITION, not op class
                    // (single-funnel-needs-condition-tagging).
                    //
                    // The message (see GetHardDeleteDenial) names the qualified table — which the caller
                    // supplied in the mutation — and the required role, consistent with the codebase's
                    // other role-gated denials (e.g. the raw-SQL role gate). It carries NO infrastructure
                    // detail (no driver/schema internals), so it is not the raw-error leak invariant 3
                    // forbids. Non-GraphQL adapters map by the code and sanitize; the GraphQL surface
                    // returns this authored text as it does every validation/policy message — so it is
                    // NOT a generic wire message and must not be described as one.
                    ErrorCode = BifrostExecutionError.AccessDeniedCode,
                };
            }
            return PassThrough(MutationType.Delete, data);
        }

        // Deferred undo restores a previously soft-deleted row. It must bypass only
        // this visibility filter; policy, tenant, audit and concurrency transformers
        // still run through the normal update pipeline.
        if (mutationType == MutationType.Update && context.RestoreSoftDeleted)
            return PassThrough(mutationType, data);

        // A clear empties the columns of a soft-deleted row too: the row is still stored.
        if (mutationType == MutationType.Update && Retention.FieldClear.Of(context.MutationState) is not null)
            return PassThrough(mutationType, data);

        // For both UPDATE and DELETE, ensure we only affect non-deleted records
        var softDeleteFilter = TableFilterFactory.IsNull(table, columnName);

        if (mutationType == MutationType.Delete)
        {
            return TransformDelete(table, data, context, columnName, softDeleteFilter);
        }

        // For UPDATE, just add the filter to prevent updating deleted records
        return new MutationTransformResult
        {
            MutationType = mutationType,
            Data = data,
            AdditionalFilter = softDeleteFilter
        };
    }

    private static bool IsHardDeleteRequested(MutationTransformContext context) =>
        context.ModuleArguments.TryGetValue(SoftDeleteModuleApi.HardDeleteKey, out var val) && val is true;

    /// <summary>
    /// Returns an error message when hard delete is not allowed on the table;
    /// null when allowed. Hard delete defaults OFF (M4): a table that does not
    /// name a required role via <c>soft-delete-hard-role</c> never permits it,
    /// whatever the caller's roles. On an opted-in table the caller must hold
    /// the named role. This is the fail-closed backstop for the programmatic
    /// (mutation-intent) route — the schema gate keeps <c>_hardDelete</c> off
    /// the SDL of a non-opted-in table, but an intent's ModuleArguments can
    /// still carry the key.
    /// </summary>
    private static string? GetHardDeleteDenial(IDbTable table, MutationTransformContext context)
    {
        if (!table.Metadata.TryGetValue(MetadataKeys.SoftDelete.HardDeleteRole, out var roleVal) ||
            roleVal is not string requiredRole || string.IsNullOrWhiteSpace(requiredRole))
            return $"Hard delete on '{table.TableSchema}.{table.DbName}' is not enabled for this table.";

        if (ExtractRoles(context.UserContext).Any(r => string.Equals(r, requiredRole, StringComparison.OrdinalIgnoreCase)))
            return null;

        return $"Hard delete on '{table.TableSchema}.{table.DbName}' requires role '{requiredRole}'.";
    }

    /// <summary>
    /// Refuses a hard delete that would wait for approval. The queue keeps a change's verb and values,
    /// not its module arguments, so the approval would soft-delete the row and the approver would see no
    /// difference. The retention purge is not refused: it goes to the gate like any other write.
    /// </summary>
    private static string? GetApprovalGateDenial(IDbTable table, MutationTransformContext context)
        => ApprovalConfig.FromTable(table).RequiresApproval && !HistoryErasure.IsErasurePurge(context.UserContext)
            ? $"Hard delete on '{table.TableSchema}.{table.DbName}' is not available: deletes of this table wait for approval, " +
              $"and an approved delete is a soft delete. Send the delete without '{SoftDeleteModuleApi.HardDeleteArg}'."
            : null;

    private static IReadOnlyList<string> ExtractRoles(IDictionary<string, object?> userContext)
    {
        if (!userContext.TryGetValue("roles", out var rolesValue) || rolesValue is null)
            return Array.Empty<string>();

        return rolesValue switch
        {
            string single => new[] { single },
            IEnumerable<string> typed => typed.ToArray(),
            System.Collections.IEnumerable sequence => sequence.Cast<object?>()
                .Select(o => o?.ToString())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s!)
                .ToArray(),
            _ => Array.Empty<string>(),
        };
    }

    /// <summary>
    /// Transforms a DELETE operation into an UPDATE. Override to customize the soft-delete logic.
    /// </summary>
    protected abstract MutationTransformResult TransformDelete(
        IDbTable table,
        Dictionary<string, object?> data,
        MutationTransformContext context,
        string columnName,
        TableFilter softDeleteFilter);
}
