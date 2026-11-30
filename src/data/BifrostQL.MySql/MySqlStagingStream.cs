using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers.BulkBatch;
using MySqlConnector;

namespace BifrostQL.MySql;

/// <summary>
/// Streams staged rows into the temp staging table with <see cref="MySqlBulkCopy"/> (built
/// on <c>LOAD DATA LOCAL INFILE</c>). The capability is opt-in on BOTH sides — the
/// connection string must set <c>AllowLoadLocalInfile=true</c> and the server must enable
/// <c>local_infile</c> — so absence of either reports why and the caller uses the chunked
/// parameterized load. LOAD DATA coerces bad values into WARNINGS rather than
/// errors, so a load that inserted a different row count or produced any warning is treated
/// as a FAILURE: the staging table is cleared and the chunked load (whose parameter
/// semantics match the per-row path exactly) takes over — streaming is a performance
/// strategy, never a semantics change.
/// </summary>
internal static class MySqlStagingStream
{
    /// <summary>Returns null when every row streamed, else why the chunked load must run.</summary>
    public static async Task<string?> TryLoadAsync(
        MySqlConnection connection, MySqlTransaction? transaction, ISqlDialect dialect, string stagingName, BulkBatchPlan plan, CancellationToken ct)
    {
        if (!new MySqlConnectionStringBuilder(connection.ConnectionString).AllowLoadLocalInfile)
            return "the connection string does not set AllowLoadLocalInfile=true";

        var stage = dialect.EscapeIdentifier(stagingName);
        string reason;
        try
        {
            var bulkCopy = new MySqlBulkCopy(connection, transaction) { DestinationTableName = stage };
            // The staged flag column is cloned as an integer (CAST(NULL AS SIGNED)), and
            // LOAD DATA's text serialization will not coerce a CLR bool — emit 1/0.
            using var reader = new StagedRowDataReader(plan.StagingColumns, plan.Rows, conflictAsInt: true);
            for (var i = 0; i < reader.FieldCount; i++)
                bulkCopy.ColumnMappings.Add(new MySqlBulkCopyColumnMapping(i, reader.GetName(i)));

            var result = await bulkCopy.WriteToServerAsync(reader, ct);
            if (result.RowsInserted == plan.Rows.Count && result.Warnings.Count == 0)
                return null;
            reason = result.Warnings.Count > 0
                ? $"LOAD DATA raised {result.Warnings.Count} warning(s); first: {result.Warnings[0].ErrorCode} {result.Warnings[0].Message}"
                : $"LOAD DATA inserted {result.RowsInserted} of {plan.Rows.Count} rows";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Includes a server with local_infile off: the client refuses the LOAD DATA.
            reason = $"LOAD DATA failed: {ex.GetType().Name}: {ex.Message}";
        }

        // Partial or warned load: clear the staging table so the chunked fallback never
        // runs on top of coerced rows.
        // DELETE, not TRUNCATE: TRUNCATE commits implicitly, even on a temporary table.
        await using var truncate = connection.CreateCommand();
        truncate.Transaction = transaction;
        truncate.CommandText = $"DELETE FROM {stage};";
        await truncate.ExecuteNonQueryAsync(CancellationToken.None);
        return reason;
    }
}
