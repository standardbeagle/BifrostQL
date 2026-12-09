using System.Data.Common;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Monitor;

/// <summary>
/// SQLite monitor (spec 1.4): SQLite runs inside bifrostui, so there are no sessions, waits,
/// blocking or server throughput, and those tiles explain why. The files tile shows each
/// attached database file's size, free pages and WAL size; the cache tile its page cache
/// setting. Schema names come from <c>PRAGMA database_list</c> and reach the pragma functions as
/// parameters on their <c>schema</c> hidden column (never the <c>arg</c> column, which would
/// set a pragma rather than read it), or, for the free-page count, quoted by the dialect; the WAL path is derived from the file path SQLite reports, never from the client.
/// </summary>
public sealed class SqliteMonitor : DbaMonitorBase
{
    internal const string DatabaseListSql = "SELECT name, file FROM pragma_database_list ORDER BY seq LIMIT @cap";

    internal const string FileSql = """
        SELECT (SELECT page_size FROM pragma_page_size WHERE schema = @schema),
               (SELECT page_count FROM pragma_page_count WHERE schema = @schema)
        """;

    /// <summary>
    /// pragma_freelist_count has no <c>schema</c> column, so the free-page count is read with the
    /// PRAGMA statement on the schema name SQLite itself reported, quoted by the dialect.
    /// </summary>
    internal static string FreelistSql(DbaSession session, string catalogSchema) =>
        $"PRAGMA {session.Dialect.EscapeIdentifier(catalogSchema)}.freelist_count";

    internal const string CacheSql = "SELECT (SELECT cache_size FROM pragma_cache_size), (SELECT page_size FROM pragma_page_size)";

    internal const string FkFlowSql = """
        SELECT 'main' AS parentSchema, f."table" AS parentTable, 'main' AS childSchema, m.name AS childTable, NULL AS childRows
        FROM sqlite_schema m JOIN pragma_foreign_key_list(m.name) f
        WHERE m.type = 'table'
        GROUP BY f."table", m.name
        ORDER BY f."table", m.name
        LIMIT @cap
        """;

    internal const string Stat1Sql = """
        SELECT tbl, MAX(CAST(stat AS INTEGER)) FROM sqlite_stat1 GROUP BY tbl
        """;

    public const string NotApplicableSentence = "Not applicable: SQLite runs inside bifrostui, so there is no server to watch.";

    internal static readonly DbaUnavailable NoStat1 = new(
        DbaReasonCode.FeatureOff,
        "Row estimates need ANALYZE; flows are drawn with equal widths until it has run.",
        "ANALYZE;",
        DbaFeatures.Monitor);

    public static readonly IReadOnlyList<DbaColumnSpec> FileColumns =
    [
        new("database", "Database", DbaUnit.Text),
        new("file", "File", DbaUnit.Text),
        new("sizeBytes", "Size", DbaUnit.Bytes),
        new("freeBytes", "Free pages", DbaUnit.Bytes),
        new("walBytes", "WAL file", DbaUnit.Bytes),
        new("pageSize", "Page size", DbaUnit.Bytes),
    ];

    protected override DbaUnavailable? NotApplicable(string part) => part switch
    {
        "io" or "cache" or FkFlowPart => null,
        "waits" => DbaUnavailable.NotApplicable(DbaFeatures.Monitor, "Not applicable: SQLite has no wait statistics; it runs inside bifrostui."),
        "sessions" or "blocking" or "running" => DbaUnavailable.NotApplicable(DbaFeatures.Monitor, "Not applicable: SQLite has no server sessions; only bifrostui uses this file."),
        _ => DbaUnavailable.NotApplicable(DbaFeatures.Monitor, NotApplicableSentence),
    };

    protected override async Task<DbaSection<DbaMonitorData>> PartAsync(DbaSession session, DbConnection conn, string part, CancellationToken ct)
    {
        switch (part)
        {
            case "io":
            {
                var (databases, truncated) = await ReadAsync(session, conn, DatabaseListSql, ct, cmd => DbaSession.Param(cmd, "@cap", RowCap + 1));
                var rows = new List<Dictionary<string, object?>>();
                long total = 0;
                foreach (var db in databases)
                {
                    var schema = Text(db["name"])!;
                    var file = Text(db["file"]);
                    long pageSize, pages, free;
                    await using (var cmd = session.Command(conn, FileSql))
                    {
                        DbaSession.Param(cmd, "@schema", schema);
                        await using var r = await cmd.ExecuteReaderAsync(ct);
                        if (!await r.ReadAsync(ct))
                            continue;
                        pageSize = r.IsDBNull(0) ? 0 : r.GetInt64(0);
                        pages = r.IsDBNull(1) ? 0 : r.GetInt64(1);
                    }
                    await using (var cmd = session.Command(conn, FreelistSql(session, schema)))
                        free = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct) ?? 0L, System.Globalization.CultureInfo.InvariantCulture);
                    var size = pageSize * pages;
                    total += size;
                    rows.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        [KeyColumn] = schema,
                        ["database"] = schema,
                        ["file"] = string.IsNullOrEmpty(file) ? "(in memory)" : Path.GetFileName(file),
                        ["sizeBytes"] = size,
                        ["freeBytes"] = pageSize * free,
                        ["walBytes"] = WalBytes(file),
                        ["pageSize"] = pageSize,
                    });
                }
                var counters = Counters(("sizeBytes", total));
                MarkTruncated(counters, truncated);
                return DbaSection<DbaMonitorData>.Ok(Data(FileColumns, Rows(rows), counters));
            }
            case "cache":
            {
                await using var cmd = session.Command(conn, CacheSql);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                await r.ReadAsync(ct);
                var cacheSize = r.IsDBNull(0) ? 0 : r.GetInt64(0);
                var pageSize = r.IsDBNull(1) ? 0 : r.GetInt64(1);
                // A negative cache_size is a KiB budget; a positive one is a page count.
                var bytes = cacheSize < 0 ? -cacheSize * 1024 : cacheSize * pageSize;
                return DbaSection<DbaMonitorData>.PartialOf(Data([], [], Counters(("cacheBytes", bytes))),
                    [DbaUnavailable.NotApplicable(DbaFeatures.Monitor, "SQLite keeps no hit ratio; this is the page cache bifrostui's connection may use.")]);
            }
            case FkFlowPart:
            {
                var (rows, truncated) = await ReadAsync(session, conn, FkFlowSql, ct, cmd => DbaSession.Param(cmd, "@cap", RowCap + 1));
                var estimates = await Stat1Async(session, conn, ct);
                foreach (var row in rows)
                    row["childRows"] = estimates?.GetValueOrDefault(Text(row["childTable"])!);
                return FkFlowSection(rows, truncated, estimates is null ? [NoStat1] : null);
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(part), part, "Unknown monitor part.");
        }
    }

    /// <summary>Row estimates per table from sqlite_stat1 (the first number of a row is the table's row count); null when ANALYZE has not run.</summary>
    private static async Task<Dictionary<string, long?>?> Stat1Async(DbaSession session, DbConnection conn, CancellationToken ct)
    {
        await using (var probe = session.Command(conn, "SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = 'sqlite_stat1'"))
            if (await probe.ExecuteScalarAsync(ct) is null)
                return null;
        var result = new Dictionary<string, long?>(StringComparer.Ordinal);
        await using var cmd = session.Command(conn, Stat1Sql);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            result[r.GetString(0)] = r.IsDBNull(1) ? null : r.GetInt64(1);
        return result;
    }

    private static long? WalBytes(string? file)
    {
        if (string.IsNullOrEmpty(file))
            return null;
        try
        {
            var wal = new FileInfo(file + "-wal");
            return wal.Exists ? wal.Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }
}
