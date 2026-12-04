using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules;

/// <summary>
/// Enforces <c>policy-write-scope</c> on one write, inside the write's transaction. Run by
/// <see cref="MutationTransformersWrap.TransformAsync"/> after the transformer chain, so every
/// write path that runs the chain (single-row insert/update/delete and upsert, <c>_batch</c>,
/// save/sync, server operations, and <see cref="IMutationIntentExecutor"/> for the protocol
/// adapters) is covered, and no host transformer list can drop it.
///
/// <para>Insert: judged after the INSERT, in its transaction, against the row as the database
/// stored it (<see cref="InsertedRowCheck"/>): re-read by its key, so a column the database
/// filled (a default, an identity, a BEFORE trigger) and a membership row an AFTER INSERT
/// trigger wrote both count. An out-of-scope row throws <c>ACCESS_DENIED</c>, which rolls the
/// whole write back before any in-transaction hook or post-commit observer runs. Update: the stored row and the row as the update leaves it (stored
/// columns, with the SET columns replaced by their bound values) must both be in scope. Delete:
/// the stored row. For an update or delete the predicate is also ANDed onto the statement's
/// WHERE, and when the write names its full key a locked probe reads the row under the scope
/// every earlier transformer put on the write (tenant, policy, soft-delete, concurrency token):
/// a row there that is out of write scope is refused, a key that matches nothing there stays the
/// zero-row no-op the zero-row policy (<see cref="MutationCommandExecutor.EnsureAffectedRows"/>)
/// gives it. So a row in another tenant reads exactly like a row that does not exist, and a stale
/// concurrency token still answers CONFLICT.</para>
///
/// <para>The SQL reads the write's own connection and transaction, so membership rows written
/// earlier in the same save count. A context with no connection (a hand-built context; the bulk
/// batch planner keeps write-scoped tables off its path) is refused, never waved through.</para>
/// </summary>
internal static class WriteScopeGuard
{
    /// <summary>
    /// The outcome: a predicate to AND onto an update or delete, the check an insert runs once
    /// its row is written, or a refusal.
    /// </summary>
    internal readonly record struct Outcome(TableFilter? Filter, bool Denied, InsertedRowCheck? InsertCheck = null);

    public static async ValueTask<Outcome> EvaluateAsync(
        IDbTable table,
        MutationType mutationType,
        IReadOnlyDictionary<string, object?> data,
        TableFilter? priorScope,
        MutationTransformContext context)
    {
        var terms = WriteScope.Resolve(context.Model, table);
        var values = WriteScope.ContextValues(context.Model, table, terms, context.UserContext);

        if (context.Connection is null || context.Dialect is null)
            return new Outcome(null, Denied: true);

        // An insert has no stored row yet: the database may still fill the scoped column (a
        // default, an identity) or the membership row (an AFTER INSERT trigger). Judged after the
        // statement, by the insert path, against the row as written.
        if (mutationType == MutationType.Insert)
            return new Outcome(null, Denied: false, new InsertedRowCheck(table, terms, values, context));

        // The predicate the UPDATE/DELETE carries. Rendered at statement build time with the
        // statement's own parameter collection.
        var filter = TableFilter.MutationPredicate((dialect, parameters) =>
        {
            var before = parameters.Parameters.Count;
            var sql = RenderRowPredicate(terms, values, mutationType, data, dialect, parameters);
            return new ParameterizedSql(sql, parameters.Parameters.Skip(before).ToList());
        });

        var keyData = FullKey(table, data);
        if (keyData is null)
            return new Outcome(filter, Denied: false);

        var probeParameters = new SqlParameterCollection();
        var dialect = context.Dialect;
        var prior = priorScope is null ? "" : $" AND ({priorScope.RenderForMutation(dialect, probeParameters).Sql})";
        var rowPredicate = RenderRowPredicate(terms, values, mutationType, data, dialect, probeParameters);
        var tableRef = dialect.TableReference(table.TableSchema, table.DbName);
        var sql = $"SELECT CASE WHEN ({rowPredicate}) THEN 1 ELSE 0 END FROM {tableRef}{dialect.UpdateLockTableHint} " +
                  $"WHERE {MutationCommandExecutor.BuildKeyPredicate(dialect, table, keyData)}{prior}{dialect.UpdateLockClause};";
        var result = await ScalarAsync(context, sql, probeParameters, keyData);
        // No row under the prior scope: not this guard's answer. The write reaches no row and the
        // zero-row policy answers it, exactly as for a key that does not exist.
        if (result is null || result is DBNull)
            return new Outcome(filter, Denied: false);
        return new Outcome(filter, Denied: !IsOne(result));
    }

    private static string RenderRowPredicate(
        IReadOnlyList<ResolvedWriteScopeTerm> terms, IReadOnlyList<IReadOnlyList<object>> values,
        MutationType mutationType, IReadOnlyDictionary<string, object?> data,
        ISqlDialect dialect, SqlParameterCollection parameters)
    {
        var stored = WriteScope.Render(terms, values, WriteScope.StoredRow, dialect, parameters);
        if (mutationType != MutationType.Update)
            return stored;
        var updated = WriteScope.Render(terms, values, WriteScope.NewRow(data), dialect, parameters);
        return $"({stored}) AND ({updated})";
    }

    /// <summary>The write's full primary key from <paramref name="data"/>, or null when any part is missing.</summary>
    private static Dictionary<string, object?>? FullKey(IDbTable table, IReadOnlyDictionary<string, object?> data)
    {
        var keyColumns = table.KeyColumns.ToList();
        if (keyColumns.Count == 0)
            return null;
        var key = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in keyColumns)
        {
            var match = data.FirstOrDefault(kv => string.Equals(kv.Key, column.ColumnName, StringComparison.OrdinalIgnoreCase));
            if (match.Key is null || match.Value is null)
                return null;
            key[column.ColumnName] = match.Value;
        }
        return key;
    }

    private static bool IsOne(object? value)
        => value is not null and not DBNull && Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture) == 1;

    /// <summary>
    /// One insert's write-scope check, run by the insert path right after its statement and
    /// before any in-transaction hook: the row is re-read by its key (the one
    /// <see cref="MutationCommandExecutor.InsertedKey"/> resolves from the written values and the
    /// identity read-back) in the write's transaction, and the scope is evaluated over the stored
    /// columns. A row out of scope, or one whose key cannot be resolved or read back, throws
    /// <c>ACCESS_DENIED</c> (fail closed); the throw rolls the write back. A statement that wrote
    /// no row (a trigger dropped it) has nothing to judge.
    /// </summary>
    internal sealed class InsertedRowCheck
    {
        private readonly IDbTable _table;
        private readonly IReadOnlyList<ResolvedWriteScopeTerm> _terms;
        private readonly IReadOnlyList<IReadOnlyList<object>> _values;
        private readonly MutationTransformContext _context;

        internal InsertedRowCheck(
            IDbTable table, IReadOnlyList<ResolvedWriteScopeTerm> terms,
            IReadOnlyList<IReadOnlyList<object>> values, MutationTransformContext context)
        {
            _table = table;
            _terms = terms;
            _values = values;
            _context = context;
        }

        public async ValueTask EnsureInScopeAsync(IReadOnlyDictionary<string, object?> data, object? identity, int affectedRows)
        {
            if (affectedRows <= 0)
                return;
            var dialect = _context.Dialect!;
            var key = MutationCommandExecutor.InsertedKey(dialect, _table, data, identity);
            if (key is null)
                throw Denied();
            var parameters = new SqlParameterCollection();
            var predicate = WriteScope.Render(_terms, _values, WriteScope.StoredRow, dialect, parameters);
            var tableRef = dialect.TableReference(_table.TableSchema, _table.DbName);
            var sql = $"SELECT CASE WHEN ({predicate}) THEN 1 ELSE 0 END FROM {tableRef} " +
                      $"WHERE {MutationCommandExecutor.BuildKeyPredicate(dialect, _table, key)};";
            if (!IsOne(await ScalarAsync(_context, sql, parameters, key)))
                throw Denied();
        }

        private static BifrostExecutionError Denied()
            => new(WriteScope.DeniedMessage) { ErrorCode = BifrostExecutionError.AccessDeniedCode };
    }

    private static async Task<object?> ScalarAsync(
        MutationTransformContext context, string sql, SqlParameterCollection parameters, Dictionary<string, object?>? keyData)
    {
        await using var cmd = context.Connection!.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = context.Transaction;
        if (keyData is not null)
            DbParameterBinder.AddParameters(cmd, keyData);
        DbParameterBinder.AddExtraParameters(cmd, parameters.Parameters);
        return await cmd.ExecuteScalarAsync(context.CancellationToken);
    }
}
