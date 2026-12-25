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
        // A row of a run is not probed: the shared statement passes the caller's own row by, which sends
        // the batch back to single writes, and those refuse it here.
        if (context.WriteRunScope is not null)
            return new Outcome(filter, Denied: false);
        var notOwnRow = await KeyedRowProbe.EvaluateAsync(table, data, priorScope, context,
            (dialect, parameters) => SelfDeny.RenderUpdatePredicate(rule, data, dialect, parameters));
        return new Outcome(filter, Denied: notOwnRow == false);
    }

    /// <summary>
    /// Whether none of the rows a run of updates just wrote is the caller's own. Triggers run after the
    /// statement has written every row, so one that bound a later row to the caller, which that row's
    /// own update would have been refused for, shows here. True when the rule does not judge
    /// <paramref name="setColumns"/>.
    /// </summary>
    public static async Task<bool> RunIsNotOwnAsync(
        MutationSetContext set, IReadOnlyList<string> setColumns, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows)
    {
        var policy = PolicyConfigCollector.FromTable(set.Table);
        if (!setColumns.Any(c => policy.SelfDenyColumns.Contains(c) || string.Equals(c, policy.SelfColumn, StringComparison.OrdinalIgnoreCase))
            || SelfDeny.For(set.Model!, set.Table, policy, set.UserContext, out _) is not { } rule)
            return true;
        var notOwn = TableFilter.MutationPredicate((dialect, parameters) =>
        {
            var before = parameters.Parameters.Count;
            var sql = SelfDeny.RenderNotOwnRow(rule.Column, rule.UserId, dialect, parameters);
            return new ParameterizedSql(sql, parameters.Parameters.Skip(before).ToList());
        });
        var keyColumns = set.Table.KeyColumns.ToList();
        var stored = await MutationCommandExecutor.LoadRowsByKeys(
            set.Connection, set.Transaction, set.Dialect!, set.Table, keyColumns, keyColumns.Select(k => k.ColumnName).ToList(),
            rows, set.Dialect!.OrderedInsertReturningParameterLimit!.Value, set.CancellationToken, scope: notOwn);
        return stored.Count == rows.Count;
    }

    /// <summary>
    /// The insert half of <c>policy-self-deny</c>, built by the wrap for an insert into a
    /// self-deny table by a caller with a user id. Run by every single-row insert path right after
    /// its INSERT, in the write's transaction (<see cref="MutationTransformResult.EnsureInsertedRowInScopeAsync"/>):
    /// the row is re-read by its key, so a self column the engine (an audit <c>created-by</c>), a
    /// default or a trigger filled counts exactly like one the client sent. A row whose self
    /// column is the caller's id is refused <c>ACCESS_DENIED</c> with
    /// <see cref="SelfDeny.DeniedMessage"/> when the insert wrote any self-deny column, or when a
    /// self-deny column it left out holds a non-NULL value (a default). Otherwise a caller could
    /// delete their own row and insert it again with the fields the rule protects. A key that
    /// cannot be resolved or read back is refused (fail closed); the throw rolls the write back.
    /// </summary>
    internal sealed class InsertCheck
    {
        private readonly IDbTable _table;
        private readonly SelfDenyRule _rule;
        private readonly IReadOnlyList<ColumnDto> _deniedColumns;
        private readonly bool _wroteDeniedColumn;
        private readonly MutationTransformContext _context;

        internal InsertCheck(IDbTable table, SelfDenyRule rule, IReadOnlyList<ColumnDto> deniedColumns,
            bool wroteDeniedColumn, MutationTransformContext context)
        {
            _table = table;
            _rule = rule;
            _deniedColumns = deniedColumns;
            _wroteDeniedColumn = wroteDeniedColumn;
            _context = context;
        }

        /// <summary>
        /// The check for an insert into <paramref name="table"/> carrying <paramref name="data"/>
        /// (the chain's output, keyed by column), or null when the table has no self-deny rule or
        /// the caller has no user id (no row can then be the caller's own).
        /// </summary>
        internal static InsertCheck? For(IDbTable table, IReadOnlyDictionary<string, object?> data, MutationTransformContext context)
        {
            var policy = PolicyConfigCollector.FromTable(table);
            if (policy.SelfDenyColumns.Count == 0)
                return null;
            var rule = SelfDeny.For(context.Model, table, policy, context.UserContext, out _);
            if (rule is null)
                return null;
            var denied = table.Columns
                .Where(c => policy.SelfDenyColumns.Contains(c.ColumnName))
                .ToList();
            var wrote = data.Keys.Any(policy.SelfDenyColumns.Contains);
            return new InsertCheck(table, rule, denied, wrote, context);
        }

        public async ValueTask EnsureNotOwnAsync(IReadOnlyDictionary<string, object?> data, object? identity, int affectedRows)
        {
            if (affectedRows <= 0)
                return;
            if (_context.Connection is null || _context.Dialect is null)
                throw Denied();
            var dialect = _context.Dialect;
            var key = MutationCommandExecutor.InsertedKey(dialect, _table, data, identity);
            if (key is null)
                throw Denied();

            var parameters = new SqlParameterCollection();
            var column = dialect.EscapeIdentifier(_rule.Column.DbName);
            var uid = parameters.AddParameter(_rule.UserId);
            var own = $"({column} IS NOT NULL AND {column} = " +
                      $"{DbParameterBinder.ComparisonPlaceholder(dialect, uid.Name, _rule.Column.ParameterDataType, _rule.UserId)})";
            var protectedFields = _wroteDeniedColumn || _deniedColumns.Count == 0
                ? "1 = 1"
                : string.Join(" OR ", _deniedColumns.Select(c => $"{dialect.EscapeIdentifier(c.DbName)} IS NOT NULL"));
            var tableRef = dialect.TableReference(_table.TableSchema, _table.DbName);
            var sql = $"SELECT CASE WHEN ({own} AND ({protectedFields})) THEN 1 ELSE 0 END FROM {tableRef} " +
                      $"WHERE {MutationCommandExecutor.BuildKeyPredicate(dialect, _table, key)};";

            await using var cmd = _context.Connection.CreateCommand();
            cmd.CommandText = sql;
            cmd.Transaction = _context.Transaction;
            DbParameterBinder.AddParameters(cmd, key);
            DbParameterBinder.AddExtraParameters(cmd, parameters.Parameters);
            var result = await cmd.ExecuteScalarAsync(_context.CancellationToken);
            // No row under the key (a trigger rewrote it) cannot be judged: refused, fail closed.
            if (result is null or DBNull
                || Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture) != 0)
                throw Denied();
        }

        private static BifrostExecutionError Denied()
            => new(SelfDeny.DeniedMessage) { ErrorCode = BifrostExecutionError.AccessDeniedCode };
    }
}
