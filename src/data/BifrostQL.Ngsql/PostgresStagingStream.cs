using System.Data;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers.BulkBatch;
using Npgsql;
using Npgsql.Schema;
using NpgsqlTypes;

namespace BifrostQL.Ngsql;

/// <summary>
/// Streams staged rows into the temp staging table with PostgreSQL binary COPY
/// (<see cref="NpgsqlConnection.BeginBinaryImportAsync"/>). Binary COPY is strict about wire
/// types, so each column's <see cref="NpgsqlDbType"/> is read back from the staging table
/// itself (a schema-only SELECT) and every value is written AS that type — Npgsql's handlers
/// then convert compatible CLR values. Any failure aborts the COPY (nothing persists),
/// clears the staging table, and reports why so the caller falls back to the chunked
/// parameterized load — streaming is a performance strategy, never a semantics change.
/// </summary>
internal static class PostgresStagingStream
{
    /// <summary>Returns null when every row streamed, else why the chunked load must run.</summary>
    public static async Task<string?> TryLoadAsync(
        NpgsqlConnection connection, ISqlDialect dialect, string stagingName, BulkBatchPlan plan, CancellationToken ct)
    {
        var stage = dialect.EscapeIdentifier(stagingName);
        var columnNames = new List<string>
        {
            StagedBulkBatchExecutorBase.SeqColumn,
            StagedBulkBatchExecutorBase.OpColumn,
            StagedBulkBatchExecutorBase.GroupColumn,
            StagedBulkBatchExecutorBase.ConflictColumn,
        };
        columnNames.AddRange(plan.StagingColumns.Select(StagedBulkBatchExecutorBase.StagedColumn));
        var escapedColumns = columnNames.Select(dialect.EscapeIdentifier).ToList();

        try
        {
            var columnTypes = await ReadColumnTypesAsync(connection, stage, escapedColumns, ct);
            if (columnTypes is null)
                return "a staging column has no binary COPY type mapping"; // let the parameterized load coerce

            await using var importer = await connection.BeginBinaryImportAsync(
                $"COPY {stage} ({string.Join(",", escapedColumns)}) FROM STDIN (FORMAT BINARY)", ct);
            foreach (var row in plan.Rows)
            {
                await importer.StartRowAsync(ct);
                await WriteAsync(importer, row.Seq, columnTypes[0], ct);
                await WriteAsync(importer, StagedBulkBatchExecutorBase.OpLetter(row.Op).ToString(), columnTypes[1], ct);
                await WriteAsync(importer, (short)row.Group, columnTypes[2], ct);
                await WriteAsync(importer, row.ConflictOnNoRows, columnTypes[3], ct);
                for (var c = 0; c < plan.StagingColumns.Count; c++)
                {
                    var value = row.Values.TryGetValue(plan.StagingColumns[c], out var v) ? v : null;
                    await WriteAsync(importer, value, columnTypes[4 + c], ct);
                }
            }
            await importer.CompleteAsync(ct);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // An aborted COPY persists nothing, but clear defensively so the chunked
            // fallback never runs on top of partial rows.
            await using var truncate = connection.CreateCommand();
            truncate.CommandText = $"TRUNCATE {stage};";
            await truncate.ExecuteNonQueryAsync(CancellationToken.None);
            return $"binary COPY failed: {ex.GetType().Name}: {ex.Message}";
        }
    }

    private static async Task WriteAsync(NpgsqlBinaryImporter importer, object? value, NpgsqlDbType? type, CancellationToken ct)
    {
        if (value is null or DBNull)
            await importer.WriteNullAsync(ct);
        else if (type is { } known)
            await importer.WriteAsync(ToCopyValue(value, known), known, ct);
        else if (value is string label)
            await importer.WriteAsync(label, NpgsqlDbType.Text, ct);
        else
            throw new NotSupportedException("A non-text value for a staging column with no binary COPY type.");
    }

    /// <summary>
    /// A GraphQL uuid arrives as text, and binary COPY refuses text for a uuid column, which cost
    /// every batch with a uuid column its fast path. Only the canonical form is converted. Anything
    /// else stays text, so the COPY fails and the per-row path decides whether PostgreSQL accepts it.
    /// The length check is that rule's teeth: .NET parses a whitespace-wrapped "D" that PostgreSQL
    /// refuses, which would write on this path what the per-row path answers with INVALID_VALUE.
    /// <para>A <c>date</c> is published as a GraphQL String, so it arrives as text too, and
    /// cost every batch with a date column its fast path the same way (the chunked load's text
    /// parameters are refused for a date column as well). Only <c>yyyy-MM-dd</c> with a four-digit
    /// year is converted, a form PostgreSQL reads as the same day.</para>
    /// </summary>
    private static object ToCopyValue(object value, NpgsqlDbType type)
        => type switch
        {
            NpgsqlDbType.Uuid when value is string { Length: 36 } text && Guid.TryParseExact(text, "D", out var uuid) => uuid,
            NpgsqlDbType.Date when value is string { Length: 10 } text
                && DateOnly.TryParseExact(text, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var day) => day,
            _ => value,
        };

    /// <summary>
    /// Each staging column's <see cref="NpgsqlDbType"/>, or null for a column Npgsql has none for,
    /// such as a user-defined enum. A string goes to such a column as text: in binary COPY a value
    /// carries no type, and an enum's binary input is its label, so the server checks it as it
    /// would a literal (a label the type lacks is 22P02, and the load falls back). An enum column
    /// returned null here before, which sent every bulk-sized batch with one to the chunked load,
    /// whose text parameters PostgreSQL refuses for an enum column, and from there to the per-row
    /// path. It holds whether or not Npgsql has loaded the type (a type created after the pool
    /// opened has no name for it to write by).
    /// </summary>
    private static async Task<IReadOnlyList<NpgsqlDbType?>?> ReadColumnTypesAsync(
        NpgsqlConnection connection, string stage, IReadOnlyList<string> escapedColumns, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {string.Join(",", escapedColumns)} FROM {stage} LIMIT 0;";
        await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SchemaOnly, ct);
        var schema = reader.GetColumnSchema();
        var types = new NpgsqlDbType?[schema.Count];
        for (var i = 0; i < schema.Count; i++)
        {
            if (schema[i] is not NpgsqlDbColumn column)
                return null;
            types[i] = column.NpgsqlDbType;
        }
        return types;
    }
}
