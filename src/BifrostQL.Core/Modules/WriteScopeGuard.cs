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
/// <para>Insert: the new row, evaluated as SQL with the written values bound (an omitted column
/// is NULL), must be in scope. Update: the stored row and the row as the update leaves it (stored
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
    /// <summary>The outcome: a predicate to AND onto the write, or a refusal.</summary>
    internal readonly record struct Outcome(TableFilter? Filter, bool Denied);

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

        if (mutationType == MutationType.Insert)
        {
            var parameters = new SqlParameterCollection();
            var predicate = WriteScope.Render(terms, values, WriteScope.NewRow(data, insert: true), context.Dialect, parameters);
            var inScope = await ScalarAsync(context, $"SELECT CASE WHEN ({predicate}) THEN 1 ELSE 0 END;", parameters, null);
            return new Outcome(null, Denied: !IsOne(inScope));
        }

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
        var updated = WriteScope.Render(terms, values, WriteScope.NewRow(data, insert: false), dialect, parameters);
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
