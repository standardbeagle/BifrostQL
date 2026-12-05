using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules;

/// <summary>
/// Enforces <c>policy-self-deny</c> on one update, run by
/// <see cref="MutationTransformersWrap.TransformAsync"/> after the transformer chain with the
/// rule <see cref="PolicyMutationTransformer"/> bound to the caller. The update's WHERE gets
/// "not the caller's own row", plus "not moved onto the caller" when the update writes the self
/// column (<see cref="SelfDeny.RenderUpdatePredicate"/>), and when the update
/// names its full key a locked probe reads the row under every other filter on the write: the
/// caller's own row is refused <c>ACCESS_DENIED</c> rather than left to read as a zero-row write
/// (which, on a <c>concurrency-token</c> table, answered a misleading CONFLICT). A key that
/// matches no row under those filters, another tenant's row included, stays the zero-row
/// no-op, so a refusal never confirms a row the caller could not read.
/// </summary>
internal static class SelfDenyGuard
{
    /// <summary>The outcome: the predicate to AND onto the update, or a refusal.</summary>
    internal readonly record struct Outcome(TableFilter Filter, bool Denied);

    public static async ValueTask<Outcome> EvaluateAsync(
        IDbTable table,
        SelfDenyRule rule,
        IReadOnlyDictionary<string, object?> data,
        TableFilter? priorScope,
        MutationTransformContext context)
    {
        var filter = TableFilter.MutationPredicate((dialect, parameters) =>
        {
            var before = parameters.Parameters.Count;
            var sql = SelfDeny.RenderUpdatePredicate(rule, data, dialect, parameters);
            return new ParameterizedSql(sql, parameters.Parameters.Skip(before).ToList());
        });
        var notOwnRow = await KeyedRowProbe.EvaluateAsync(table, data, priorScope, context,
            (dialect, parameters) => SelfDeny.RenderUpdatePredicate(rule, data, dialect, parameters));
        return new Outcome(filter, Denied: notOwnRow == false);
    }
}
