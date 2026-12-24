using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules;

/// <summary>
/// Enforces <c>policy-write-when</c> on one update or delete, inside the write's transaction. Run
/// by <see cref="MutationTransformersWrap.TransformAsync"/> after the transformer chain and the
/// write scope, so every write path that runs the chain (single-row, <c>_batch</c>, save/sync,
/// server operations and the protocol adapters) is covered and no host transformer list can drop
/// it. The stored row is judged, not the row the write would leave, so an update may set the
/// column that closes it.
/// <para>The locked probe (<see cref="KeyedRowProbe"/>) reads the row under every scope already on
/// the write: a row the caller cannot reach (another tenant's, one outside a row or write scope, a
/// soft-deleted one, a stale concurrency token) answers null here and stays the zero-row write it
/// was, so the refusal never confirms such a row.</para>
/// <para>A delete by other columns than the full key has no one row to judge. It is refused
/// whole: narrowed to the open rows instead, it would leave the closed ones behind and answer as
/// if it had done what was asked. An update without the full key is never
/// written, and is answered by its shape after the chain.</para>
/// </summary>
internal static class WriteWhenGuard
{
    /// <summary>The refusal a write answers with; <c>Declared</c> when the code is the rule's own.</summary>
    internal sealed record RefusedWrite(string Message, string Code, bool Declared);

    internal readonly record struct Outcome(TableFilter? Filter, RefusedWrite? Refusal);

    public static async ValueTask<Outcome> EvaluateAsync(
        IDbTable table,
        WriteWhenRule rule,
        IReadOnlyDictionary<string, object?> data,
        bool deleteNamesColumns,
        TableFilter? priorScope,
        MutationTransformContext context)
    {
        // No connection to read the stored row through: refused, never waved through (the bulk
        // batch planner keeps such a table off its path).
        if (context.Connection is null || context.Dialect is null)
            return new Outcome(null, Closed(rule));
        if (deleteNamesColumns && KeyedRowProbe.FullKey(table, data) is null)
            return new Outcome(null, new RefusedWrite(
                $"A delete on '{table.GraphQlName}' must name the full primary key.",
                MutationArgumentBinder.PartialPrimaryKeyCode, Declared: false));

        var filter = TableFilter.MutationPredicate((dialect, parameters) =>
        {
            var before = parameters.Parameters.Count;
            var sql = rule.Render(dialect, parameters);
            return new ParameterizedSql(sql, parameters.Parameters.Skip(before).ToList());
        });
        var met = await KeyedRowProbe.EvaluateAsync(table, data, priorScope, context,
            (dialect, parameters) => rule.Render(dialect, parameters));
        return new Outcome(filter, met == false ? Closed(rule) : null);
    }

    private static RefusedWrite Closed(WriteWhenRule rule) => new(WriteWhen.RefusalMessage, rule.Code, Declared: true);
}
