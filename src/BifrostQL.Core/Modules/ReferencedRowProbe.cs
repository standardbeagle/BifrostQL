using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules;

/// <summary>
/// The locked read of a row a write references (a foreign-key parent), in the write's
/// transaction: one column of it, and whether it meets a condition the database evaluates.
/// <c>SELECT column, CASE WHEN (condition) THEN 1 ELSE 0 END FROM parent WHERE key</c> under the
/// dialect's reference lock, so the answer still holds when the write commits: a transaction
/// that changes a column the condition reads waits for the write, or the write waits for it and
/// judges what it left. Other writes that reference the same row are not blocked, except on SQL
/// Server, whose reference lock is <c>UPDLOCK</c>: there they wait their turn.
/// </summary>
internal static class ReferencedRowProbe
{
    internal readonly record struct Row(object? Value, bool Meets);

    /// <summary>The row's <paramref name="column"/> (null reads none) and its answer, or null when no row has the key.</summary>
    public static async ValueTask<Row?> ReadAsync(
        IDbTable parent,
        string? column,
        IReadOnlyDictionary<string, object?> key,
        Func<ISqlDialect, SqlParameterCollection, string> condition,
        MutationTransformContext context)
    {
        if (context.Connection is null || context.Dialect is null)
            throw new BifrostExecutionError("This mutation path does not run its transformers inside the write transaction.");

        var dialect = context.Dialect;
        var parameters = new SqlParameterCollection();
        var meets = $"CASE WHEN ({condition(dialect, parameters)}) THEN 1 ELSE 0 END";
        var value = column is null ? "NULL" : dialect.EscapeIdentifier(column);
        var keyData = new Dictionary<string, object?>(key, StringComparer.OrdinalIgnoreCase);

        await using var cmd = context.Connection.CreateCommand();
        cmd.CommandText =
            $"SELECT {meets}, {value} FROM {dialect.TableReference(parent.TableSchema, parent.DbName)}{dialect.ReferenceLockTableHint} " +
            $"WHERE {MutationCommandExecutor.BuildKeyPredicate(dialect, parent, keyData)}{dialect.ReferenceLockClause(false)};";
        cmd.Transaction = context.Transaction;
        DbParameterBinder.AddParameters(cmd, keyData);
        DbParameterBinder.AddExtraParameters(cmd, parameters.Parameters);

        await using var reader = await cmd.ExecuteReaderAsync(context.CancellationToken);
        if (!await reader.ReadAsync(context.CancellationToken))
            return null;
        return new Row(
            await reader.IsDBNullAsync(1, context.CancellationToken) ? null : DbCell.Read(reader, 1),
            Convert.ToInt64(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture) == 1);
    }
}
