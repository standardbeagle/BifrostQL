using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules;

/// <summary>
/// The locked read a keyed update or delete guard makes before the statement, in the write's
/// transaction: <c>SELECT CASE WHEN (predicate) THEN 1 ELSE 0 END FROM t WHERE key AND (prior)</c>
/// with the dialect's update lock, where <c>prior</c> is the scope every earlier transformer put
/// on the write (tenant, policy, soft-delete, concurrency token). Shared by
/// <see cref="WriteScopeGuard"/> and <see cref="SelfDenyGuard"/>.
/// </summary>
internal static class KeyedRowProbe
{
    /// <summary>
    /// True when the keyed row exists under <paramref name="priorScope"/> and satisfies
    /// <paramref name="predicate"/>, false when it exists and does not. Null when there is
    /// nothing to answer for: the write does not name its full key, the context has no
    /// connection, or no row matches under the prior scope. A guard leaves a null to the
    /// zero-row policy (<see cref="MutationCommandExecutor.EnsureAffectedRows"/>), so a row the
    /// caller cannot see answers exactly like a key that does not exist.
    /// </summary>
    public static async ValueTask<bool?> EvaluateAsync(
        IDbTable table,
        IReadOnlyDictionary<string, object?> data,
        TableFilter? priorScope,
        MutationTransformContext context,
        Func<ISqlDialect, SqlParameterCollection, string> predicate)
    {
        var keyData = FullKey(table, data);
        if (keyData is null || context.Connection is null || context.Dialect is null)
            return null;

        var parameters = new SqlParameterCollection();
        var dialect = context.Dialect;
        var prior = priorScope is null ? "" : $" AND ({priorScope.RenderForMutation(dialect, parameters).Sql})";
        var rowPredicate = predicate(dialect, parameters);
        var tableRef = dialect.TableReference(table.TableSchema, table.DbName);
        var sql = $"SELECT CASE WHEN ({rowPredicate}) THEN 1 ELSE 0 END FROM {tableRef}{dialect.UpdateLockTableHint} " +
                  $"WHERE {MutationCommandExecutor.BuildKeyPredicate(dialect, table, keyData)}{prior}{dialect.UpdateLockClause};";

        await using var cmd = context.Connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = context.Transaction;
        DbParameterBinder.AddParameters(cmd, keyData);
        DbParameterBinder.AddExtraParameters(cmd, parameters.Parameters);
        var result = await cmd.ExecuteScalarAsync(context.CancellationToken);
        if (result is null or DBNull)
            return null;
        return Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture) == 1;
    }

    /// <summary>The write's full primary key from <paramref name="data"/>, or null when any part is missing.</summary>
    public static Dictionary<string, object?>? FullKey(IDbTable table, IReadOnlyDictionary<string, object?> data)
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
}
