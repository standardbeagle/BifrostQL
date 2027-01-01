using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Approval;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules;

/// <summary>
/// Mutation-path enforcement point for the server-side authorization policy
/// engine (sub-task 3/4). The query-path counterpart is
/// <see cref="PolicyFilterTransformer"/>; this transformer applies the same
/// <see cref="TablePolicy"/> (parsed by <see cref="PolicyConfigCollector"/>) to
/// create/update/delete:
///
///   - <b>Table action deny.</b> A create/update/delete on a table the caller
///     lacks the matching <see cref="PolicyAction"/> for is rejected via
///     <see cref="MutationTransformResult.Errors"/> — <see cref="MutationTransformersWrap"/>
///     aborts the mutation when any transformer returns errors.
///   - <b>Column write-deny.</b> A mutation whose data dictionary writes a
///     write-denied column is rejected the same way.
///   - <b>Row scope on update/delete.</b> When the policy carries a row-scope
///     expression it is compiled by <see cref="RowScopeCompiler"/> and returned
///     as <see cref="MutationTransformResult.AdditionalFilter"/>, so the wrap
///     ANDs it alongside the tenant filter rather than replacing it. Row scope
///     is not applied to create — an insert has no existing row to scope.
///
/// Priority 0 — first in the mutation chain, so the action and column refusals judge
/// the columns the CLIENT wrote, before any transformer stamps a server-owned value.
/// The tenant pin (<see cref="TenantMutationTransformer"/>, priority 1) writes the
/// tenant column into every insert and update; judged after it, a write-denied or
/// write-requires tenant column refused every non-admin write and made the table
/// unwritable. An operation-id replay asks <see cref="Refuse"/> on the client's data
/// too, so both paths judge the same columns. (On the read side the order is the
/// reverse: <see cref="PolicyFilterTransformer"/> runs after the tenant filter, which
/// stamps no columns.)
///
/// Every rejection message is generic: it never names the table, column, or
/// action, so error output cannot be used to probe the schema. Identity is
/// reconstructed from the per-request user context exactly as
/// <see cref="PolicyFilterTransformer"/> does — the user id from <c>user_id</c>
/// and roles from <c>roles</c>, plus permissions from <c>permissions</c>, the canonical claims
/// <see cref="IdentityContextMapper"/> writes. Admin-role bypass and the
/// absent-policy ALLOW default are delegated to the stateless
/// <see cref="PolicyEvaluator"/>.
/// </summary>
public sealed class PolicyMutationTransformer : IMutationTransformer, IModuleNamed
{
    private const string ActionDeniedMessage =
        "Access denied by authorization policy.";

    internal const string ColumnWriteDeniedMessage =
        "The mutation writes a field that is not permitted by authorization policy.";

    private static readonly PolicyEvaluator Evaluator = new();

    public string ModuleName => "policy";

    // Security range, matching PolicyFilterTransformer on the query path.
    public int Priority => 0;

    public bool AppliesTo(IDbTable table, MutationType mutationType, MutationTransformContext context)
    {
        if (table is null) throw new ArgumentNullException(nameof(table));
        return PolicyConfigCollector.FromTable(table).HasPolicy;
    }

    /// <summary>
    /// Enforces table-level action permission and column write-deny, and returns
    /// the compiled row-scope filter for update/delete. Returns errors (which
    /// abort the mutation) rather than throwing, matching the
    /// <see cref="IMutationTransformer"/> contract.
    /// </summary>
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
        if (table is null) throw new ArgumentNullException(nameof(table));
        if (data is null) throw new ArgumentNullException(nameof(data));
        if (context is null) throw new ArgumentNullException(nameof(context));

        if (Refuse(table, context.Model.TypeMapper, mutationType, data, context.UserContext, context.MutationState) is { } refusal)
            return refusal;

        var policy = PolicyConfigCollector.FromTable(table);
        var identity = BuildIdentity(context);

        // Self deny (D6) — an update that writes a self-deny column must not match
        // the caller's own row. The rule is handed to the wrap (SelfDenyGuard), which ANDs
        // "not the caller's own row" into the statement and refuses the caller's own row
        // ACCESS_DENIED after the whole chain, under every other filter on the write. The admin
        // bypass is deliberately not consulted here. A missing user id fails closed with the
        // same generic message the row-scope compiler uses, so the two paths are
        // indistinguishable to a probing caller.
        // An update that writes the self column itself (when it is not a key, which an update
        // cannot change) is held to the rule too: binding a row to the caller would hand them a
        // row whose denied fields they set while it was nobody's, or after giving their own away.
        SelfDenyRule? selfDeny = null;
        var writesDenied = ApprovalInterceptMutationHook.ColumnsSentByCaller(data, context.UserContext, context.MutationState).Any(policy.SelfDenyColumns.Contains);
        var writesSelfColumn = policy.SelfDenyColumns.Count > 0
            && ApprovalInterceptMutationHook.ColumnsSentByCaller(data, context.UserContext, context.MutationState).Any(k => string.Equals(k, policy.SelfColumn, StringComparison.OrdinalIgnoreCase))
            && !table.KeyColumns.Any(k => string.Equals(k.ColumnName, policy.SelfColumn, StringComparison.OrdinalIgnoreCase));
        if (mutationType == MutationType.Update && (writesDenied || writesSelfColumn))
        {
            selfDeny = SelfDeny.For(context.Model, table, policy, context.UserContext, out var missingUserId);
            if (selfDeny is not null)
                selfDeny = selfDeny with { JudgesStoredRow = writesDenied, JudgesNewOwner = writesSelfColumn };
            if (missingUserId)
            {
                return new MutationTransformResult
                {
                    MutationType = mutationType,
                    Data = data,
                    Errors = new[] { RowScopeCompiler.MissingContextMessage },
                    ErrorCode = BifrostExecutionError.AccessDeniedCode,
                };
            }
        }

        return new MutationTransformResult
        {
            MutationType = mutationType,
            Data = data,
            AdditionalFilter = BuildRowScopeFilter(policy, mutationType, table, identity, context),
            SelfDeny = selfDeny,
        };
    }

    /// <summary>
    /// The refusal this policy gives <paramref name="mutationType"/> on <paramref name="table"/>
    /// before any row is read: the table action deny and the column write deny (with
    /// <c>writable-values</c>) over the columns <paramref name="data"/> writes. Null when the
    /// write passes them. <see cref="TransformAsync"/> starts with it, and an operation-id replay
    /// asks it in place of the chain, so a caller refused here is refused on both with the same
    /// message and code. <paramref name="mutationState"/> is the write's own, or null where no
    /// chain runs.
    /// </summary>
    internal static MutationTransformResult? Refuse(
        IDbTable table,
        ITypeMapper typeMapper,
        MutationType mutationType,
        Dictionary<string, object?> data,
        IDictionary<string, object?> userContext,
        IDictionary<string, object?>? mutationState)
    {
        var policy = PolicyConfigCollector.FromTable(table);
        if (!policy.HasPolicy)
            return null;
        var identity = PolicyIdentity.FromUserContext(userContext);
        var isAdmin = Evaluator.IsAdmin(policy, identity);

        // Table action deny — fail closed before inspecting the data.
        if (!Evaluator.CanAct(policy, ToPolicyAction(mutationType), identity).Allowed)
        {
            return new MutationTransformResult
            {
                MutationType = mutationType,
                Data = data,
                Errors = new[] { ActionDeniedMessage },
                // Tag the fail-closed denial so a policy-denied WRITE surfaces the SAME
                // transport status as the read-side deny (PolicyFilterTransformer throws
                // AccessDeniedCode). Without it the codeless pipeline abort fell to the
                // gRPC funnel's default → INTERNAL, a cross-op-class status divergence
                // for one authorization condition (single-funnel-needs-condition-tagging).
                ErrorCode = BifrostExecutionError.AccessDeniedCode,
            };
        }

        // Column write-deny — any written column on the deny list aborts. The
        // write-requires grant gate is exempted for deletes (E5: a delete
        // carries no writable columns); the deny list still applies, matching
        // the pre-existing delete-data semantics. Every column is judged before the
        // answer is chosen: the refusal is the columns' own write-requires-message only
        // when every refused column is refused for its grant alone and carries that
        // same sentence (ColumnRefusalSentence); otherwise the generic one.
        var isDelete = mutationType == MutationType.Delete;
        var refused = false;
        string? sentence = null;
        var sentenceHolds = true;
        foreach (var column in ApprovalInterceptMutationHook.ColumnsSentByCaller(data, userContext, mutationState))
        {
            if (string.IsNullOrWhiteSpace(column))
                continue;

            var columnAllowed = Evaluator.IsColumnAllowed(policy, column, PolicyDirection.Write, identity, forDelete: isDelete).Allowed;
            var valueAllowed = true;
            if (!isAdmin && !isDelete && table.ColumnLookup.TryGetValue(column, out var columnDto)
                && policy.WritableValues.TryGetValue(column, out var values))
            {
                // A value the coercer cannot convert to the column type is refused with
                // the same generic column-write result as a disallowed value: the
                // coercer's own ACCESS_DENIED carries tenant-context wording that must
                // never reach a caller for this condition. Literals were proven
                // coercible at model load (ModelConfigValidator), so only the supplied
                // side can fail here.
                var supplied = data[column];
                valueAllowed = supplied is not null && TryCoerce(typeMapper, table, columnDto.DbName, supplied) is { } coerced
                    && values.Any(value => ScalarEquals(coerced, ContextValueCoercer.Coerce(typeMapper, table, columnDto.DbName, value)));
            }
            if (!columnAllowed || !valueAllowed)
            {
                var own = valueAllowed ? ColumnRefusalSentence(table, policy, column, identity) : null;
                if (own is null || (refused && !string.Equals(own, sentence, StringComparison.Ordinal)))
                    sentenceHolds = false;
                sentence ??= own;
                refused = true;
            }
        }

        if (!refused)
            return null;
        return new MutationTransformResult
        {
            MutationType = mutationType,
            Data = data,
            Errors = new[] { sentenceHolds && sentence is not null ? sentence : ColumnWriteDeniedMessage },
            // Same access-denial classification as the table-action deny above,
            // so a column-write-deny maps to the same status as the read-side
            // column-read-deny rather than a generic INTERNAL.
            ErrorCode = BifrostExecutionError.AccessDeniedCode,
        };
    }

    /// <summary>
    /// The column's <c>write-requires-message</c> when its write is refused for the missing grant
    /// alone (the deny list would let it through), else null.
    /// </summary>
    private static string? ColumnRefusalSentence(IDbTable table, TablePolicy policy, string column, AppIdentity identity)
    {
        if (!PolicyEvaluator.LacksWriteGrant(policy, column, identity) || PolicyEvaluator.WriteDenied(policy, column, identity))
            return null;
        if (!table.ColumnLookup.TryGetValue(column, out var columnDto))
            return null;
        var message = columnDto.GetMetadataValue(MetadataKeys.Policy.WriteRequiresMessage)?.Trim();
        return string.IsNullOrEmpty(message) ? null : message;
    }

    private static object? TryCoerce(ITypeMapper typeMapper, IDbTable table, string column, object value)
    {
        try
        {
            return ContextValueCoercer.Coerce(typeMapper, table, column, value);
        }
        catch (BifrostExecutionError)
        {
            return null;
        }
    }

    private static bool ScalarEquals(object? left, object? right) =>
        left is string ls && right is string rs
            ? string.Equals(ls, rs, StringComparison.OrdinalIgnoreCase)
            : Equals(left, right);

    /// <summary>
    /// Compiles the policy's row-scope expression for update/delete, or returns
    /// null when there is no expression, the mutation is a create (no existing
    /// row to scope), or the caller is an admin (consistent with the query-path
    /// admin bypass — admins are not narrowed by the row-scope filter).
    /// </summary>
    private TableFilter? BuildRowScopeFilter(
        TablePolicy policy,
        MutationType mutationType,
        IDbTable table,
        AppIdentity identity,
        MutationTransformContext context)
    {
        if (policy.RowScopeExpression is null)
            return null;

        // A create has no existing row — row scope only narrows update/delete.
        if (mutationType == MutationType.Insert)
            return null;

        if (Evaluator.IsAdmin(policy, identity))
            return null;

        if (!RowScopeApplies(policy, identity))
            return null;

        return RowScopeCompiler.Compile(policy.RowScopeExpression, table, context.Model.TypeMapper, context.UserContext);
    }

    private static PolicyAction ToPolicyAction(MutationType mutationType) => mutationType switch
    {
        MutationType.Insert => PolicyAction.Create,
        MutationType.Update => PolicyAction.Update,
        MutationType.Delete => PolicyAction.Delete,
        _ => throw new ArgumentOutOfRangeException(nameof(mutationType), mutationType, null),
    };

    private static AppIdentity BuildIdentity(MutationTransformContext context)
    {
        return PolicyIdentity.FromUserContext(context.UserContext);
    }

    // True when the policy's row-scope expression should narrow this caller: an
    // unqualified policy (no RowScopeRoles) applies to every non-admin caller;
    // a role-qualified policy applies only to a caller holding one of its roles.
    private static bool RowScopeApplies(TablePolicy policy, AppIdentity identity)
    {
        if (identity.Grants.Any(policy.RowScopeExemptGrants.Contains))
            return false;

        return policy.RowScopeRoles.Count == 0 || identity.Grants.Any(policy.RowScopeRoles.Contains);
    }
}
