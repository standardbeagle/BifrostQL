using System.Collections;
using System.Data;
using System.Data.Common;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Resolvers.BulkBatch;
using Microsoft.Data.SqlClient;

namespace BifrostQL.SqlServer;

/// <summary>
/// SQL Server's set-based batch capability: clone a clustered-indexed <c>#temp</c> staging
/// table from the target, <see cref="SqlBulkCopy"/> the staged rows into it, then apply every
/// op-group statement inside ONE inline SQL transaction (BEGIN TRANSACTION … COMMIT with
/// TRY/CATCH ROLLBACK). Staging runs OUTSIDE the transaction on purpose: a <c>#temp</c> dies
/// with the connection, so a staging failure has written nothing and surfaces as
/// <see cref="BulkBatchStagingException"/> — the pipeline's signal that the per-row path may
/// safely run the batch instead. Once the DML batch starts, failures are the batch's error.
/// </summary>
public sealed class SqlServerBulkBatchExecutor : IBulkBatchExecutor
{
    public static SqlServerBulkBatchExecutor Instance { get; } = new();

    public async Task<BulkBatchResult> ExecuteAsync(BulkBatchPlan plan, DbConnection connection, CancellationToken cancellationToken)
    {
        if (connection is not SqlConnection sqlConnection)
            throw new InvalidOperationException(
                $"SqlServerBulkBatchExecutor requires a SqlConnection, but got '{connection.GetType().Name}'.");

        var dialect = SqlServerDialect.Instance;
        var suffix = Guid.NewGuid().ToString("N");
        var stagingName = $"#bifrost_batch_{suffix}";
        var outName = $"#bifrost_out_{suffix}";
        var tableRef = dialect.TableReference(plan.TableSchema, plan.TableDbName);

        try
        {
            await using (var ddl = sqlConnection.CreateCommand())
            {
                ddl.CommandText = SqlServerBulkBatchSql.BuildStagingDdl(dialect, tableRef, stagingName, outName, plan.StagingColumns);
                await ddl.ExecuteNonQueryAsync(cancellationToken);
            }

            using var bulkCopy = new SqlBulkCopy(sqlConnection) { DestinationTableName = dialect.EscapeIdentifier(stagingName) };
            using var reader = new StagedRowDataReader(plan.StagingColumns, plan.Rows);
            for (var i = 0; i < reader.FieldCount; i++)
                bulkCopy.ColumnMappings.Add(reader.GetName(i), reader.GetName(i));
            await bulkCopy.WriteToServerAsync(reader, cancellationToken);
            await StagedKeyCollision.RefuseAsync(sqlConnection, null, dialect, stagingName, plan, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not BulkBatchStagingException)
        {
            // Nothing has touched the target table yet; the #temp dies with the connection.
            throw new BulkBatchStagingException($"Bulk batch staging failed for '{tableRef}'.", ex);
        }

        var totalAffected = await ExecuteDmlAsync(sqlConnection, null,
            SqlServerBulkBatchSql.BuildDmlBatch(dialect, tableRef, stagingName, outName, plan.Groups), plan, cancellationToken);
        var affectedSeqs = await ReadAffectedSeqsAsync(sqlConnection, null, dialect, outName, cancellationToken);
        return new BulkBatchResult(totalAffected, affectedSeqs, BulkStagingLoad.Stream);
    }

    /// <inheritdoc/>
    public async Task<BulkBatchResult?> TryExecuteInTransactionAsync(
        BulkBatchPlan plan, DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
    {
        if (connection is not SqlConnection sqlConnection || transaction is not SqlTransaction sqlTransaction)
            return null;

        var dialect = SqlServerDialect.Instance;
        var suffix = Guid.NewGuid().ToString("N");
        var stagingName = $"#bifrost_batch_{suffix}";
        var outName = $"#bifrost_out_{suffix}";
        var tableRef = dialect.TableReference(plan.TableSchema, plan.TableDbName);
        var drop = $"DROP TABLE IF EXISTS {dialect.EscapeIdentifier(stagingName)}; DROP TABLE IF EXISTS {dialect.EscapeIdentifier(outName)};";

        // SqlTransaction exposes savepoints only through its own Save/Rollback(name); SQL Server
        // has no RELEASE SAVEPOINT, so release is a no-op.
        await BulkBatchSavepoint.StageAsync(
            () => { sqlTransaction.Save(BulkBatchSavepoint.Name); return Task.CompletedTask; },
            () => { sqlTransaction.Rollback(BulkBatchSavepoint.Name); return Task.CompletedTask; },
            () => Task.CompletedTask,
            tableRef, async () =>
        {
            await using (var ddl = sqlConnection.CreateCommand())
            {
                ddl.Transaction = sqlTransaction;
                ddl.CommandText = SqlServerBulkBatchSql.BuildStagingDdl(dialect, tableRef, stagingName, outName, plan.StagingColumns);
                await ddl.ExecuteNonQueryAsync(cancellationToken);
            }
            using var bulkCopy = new SqlBulkCopy(sqlConnection, SqlBulkCopyOptions.Default, sqlTransaction)
            {
                DestinationTableName = dialect.EscapeIdentifier(stagingName),
            };
            using var reader = new StagedRowDataReader(plan.StagingColumns, plan.Rows);
            for (var i = 0; i < reader.FieldCount; i++)
                bulkCopy.ColumnMappings.Add(reader.GetName(i), reader.GetName(i));
            await bulkCopy.WriteToServerAsync(reader, cancellationToken);
            await StagedKeyCollision.RefuseAsync(sqlConnection, sqlTransaction, dialect, stagingName, plan, cancellationToken);
            return true;
        }, () => ExecuteAsync(sqlConnection, sqlTransaction, drop, CancellationToken.None));

        // No BEGIN/COMMIT: the caller owns the transaction and rolls it back on any throw.
        var totalAffected = await ExecuteDmlAsync(sqlConnection, sqlTransaction,
            SqlServerBulkBatchSql.BuildDmlBatch(dialect, tableRef, stagingName, outName, plan.Groups, ownTransaction: false),
            plan, cancellationToken);
        var affectedSeqs = await ReadAffectedSeqsAsync(sqlConnection, sqlTransaction, dialect, outName, cancellationToken);
        // The caller's connection outlives this batch, so its #temp tables must not, nor the DML
        // batch's SET NOCOUNT ON: a batch without parameters runs at session level, so the setting
        // stays, and the caller's next write would then report no affected rows.
        await ExecuteAsync(sqlConnection, sqlTransaction, $"SET NOCOUNT OFF; {drop}", cancellationToken);
        return new BulkBatchResult(totalAffected, affectedSeqs, BulkStagingLoad.Stream);
    }

    private static async Task<int> ExecuteDmlAsync(
        SqlConnection connection, SqlTransaction? transaction, string sql, BulkBatchPlan plan, CancellationToken ct)
    {
        await using var dml = connection.CreateCommand();
        dml.Transaction = transaction;
        dml.CommandText = sql;
        foreach (var parameter in DistinctFilterParameters(plan.Groups))
        {
            var p = dml.CreateParameter();
            p.ParameterName = parameter.Name;
            BifrostQL.Core.Resolvers.DbParameterBinder.SetValue(p, parameter.Value);
            dml.Parameters.Add(p);
        }
        try
        {
            return Convert.ToInt32(await dml.ExecuteScalarAsync(ct));
        }
        catch (SqlException ex) when (ex.Number == int.Parse(SqlServerBulkBatchSql.ConflictErrorNumber)
                                     && ex.Errors[0].Message == SqlServerBulkBatchSql.ConflictErrorMessage)
        {
            // Same condition, same signal as the per-row path: a concurrency-guarded row
            // matched nothing, so the whole batch rolled back.
            throw BifrostErrorSink.Sanitized(
                "The concurrency token no longer matches — the row was modified or removed since it was read. Reload and retry.",
                $"Lost update on '{plan.TableSchema}.{plan.TableDbName}'; concurrency token no longer matches.",
                nameof(SqlServerBulkBatchExecutor), BifrostExecutionError.ConflictCode);
        }
    }

    private static async Task<List<int>> ReadAffectedSeqsAsync(
        SqlConnection connection, SqlTransaction? transaction, ISqlDialect dialect, string outName, CancellationToken ct)
    {
        var affectedSeqs = new List<int>();
        await using var readBack = connection.CreateCommand();
        readBack.Transaction = transaction;
        readBack.CommandText = SqlServerBulkBatchSql.BuildAffectedSeqSelect(dialect, outName);
        await using var seqReader = await readBack.ExecuteReaderAsync(ct);
        while (await seqReader.ReadAsync(ct))
            affectedSeqs.Add(seqReader.GetInt32(0));
        return affectedSeqs;
    }

    private static async Task ExecuteAsync(SqlConnection connection, SqlTransaction transaction, string sql, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static IEnumerable<SqlParameterInfo> DistinctFilterParameters(IReadOnlyList<BulkOpGroup> groups)
    {
        // The plan builder guarantees one canonical filter per batch, so parameters sharing
        // a name across groups are identical; bind each name once.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
            foreach (var parameter in group.FilterParameters)
                if (seen.Add(parameter.Name))
                    yield return parameter;
    }

}
