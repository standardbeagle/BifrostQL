using System.Data.Common;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Monitor;

/// <summary>
/// PostgreSQL monitor (spec 1.2, 2g): <c>pg_stat_database</c> counters, a sampled wait histogram
/// from <c>pg_stat_activity</c> (Postgres keeps no cumulative wait statistics), sessions, the
/// blocking chain from <c>pg_blocking_pids</c>, <c>pg_stat_io</c> on 16+ (else per-relation
/// <c>pg_statio_user_tables</c>), the buffer hit ratio and temp spills, and the FK row flow.
/// Other users' statements need <c>pg_read_all_stats</c>; the probe's partial note says so.
/// </summary>
public sealed class PostgresMonitor : DbaMonitorBase
{
    internal const string DatabaseSql = """
        SELECT xact_commit + xact_rollback AS transactions, xact_commit, xact_rollback, tup_returned, tup_fetched,
               tup_inserted, tup_updated, tup_deleted, deadlocks, conflicts, temp_files, temp_bytes, blks_hit, blks_read, numbackends
        FROM pg_stat_database WHERE datname = current_database()
        """;

    internal const string WaitsSql = """
        SELECT wait_event_type || ':' || wait_event AS "waitType", wait_event_type AS "waitClass", COUNT(*) AS sessions
        FROM pg_stat_activity
        WHERE pid <> pg_backend_pid() AND wait_event IS NOT NULL AND state IS DISTINCT FROM 'idle'
          AND wait_event_type <> 'Activity' AND COALESCE(application_name, '') <> @app
        GROUP BY wait_event_type, wait_event
        ORDER BY COUNT(*) DESC, 1
        LIMIT @cap
        """;

    internal const string SessionsSql = """
        SELECT a.pid::text AS "sessionId", a.usename AS login, host(a.client_addr) AS host, a.application_name AS program,
               a.datname AS database,
               CASE WHEN a.state = 'active' THEN 'active'
                    WHEN a.state IN ('idle in transaction', 'idle in transaction (aborted)') THEN 'idle in transaction'
                    ELSE 'idle' END AS state,
               NULLIF(array_to_string(pg_blocking_pids(a.pid), ', '), '') AS "blockedBy",
               CASE WHEN a.wait_event IS NULL THEN NULL ELSE a.wait_event_type || ':' || a.wait_event END AS "waitType",
               CASE WHEN a.state = 'active' THEN (EXTRACT(EPOCH FROM clock_timestamp() - a.query_start) * 1000)::bigint END AS "elapsedMs",
               (EXTRACT(EPOCH FROM clock_timestamp() - a.xact_start) * 1000)::bigint AS "transactionMs",
               a.backend_start AS "connectedAt", a.state_change AS "stateChange"
        FROM pg_stat_activity a
        WHERE a.backend_type = 'client backend' AND a.pid <> pg_backend_pid() AND COALESCE(a.application_name, '') <> @app
        ORDER BY CASE WHEN a.state = 'active' THEN 0 ELSE 1 END, a.pid
        LIMIT @cap
        """;

    internal const string BlockingSql = """
        WITH pairs AS (
            SELECT a.pid, b.blocker
            FROM pg_stat_activity a, unnest(pg_blocking_pids(a.pid)) AS b(blocker)
            WHERE cardinality(pg_blocking_pids(a.pid)) > 0
            ORDER BY a.pid, b.blocker
            LIMIT @cap
        ), involved AS (
            SELECT pid FROM pairs UNION SELECT blocker FROM pairs
        )
        SELECT i.pid::text AS "sessionId", p.blocker::text AS "blockedBy",
               a.usename AS login, a.application_name AS program, a.datname AS database,
               CASE WHEN a.state = 'active' THEN 'active'
                    WHEN a.state IN ('idle in transaction', 'idle in transaction (aborted)') THEN 'idle in transaction'
                    ELSE 'idle' END AS state,
               CASE WHEN a.wait_event IS NULL THEN NULL ELSE a.wait_event_type || ':' || a.wait_event END AS "waitType",
               (EXTRACT(EPOCH FROM clock_timestamp() - a.state_change) * 1000)::bigint AS "waitMs",
               left(a.query, @textChars) AS statement
        FROM involved i
        LEFT JOIN pairs p ON p.pid = i.pid
        LEFT JOIN pg_stat_activity a ON a.pid = i.pid
        """;

    internal const string RunningSql = """
        SELECT a.pid::text AS "sessionId", a.state AS status, a.datname AS database, a.usename AS login, a.application_name AS program,
               (EXTRACT(EPOCH FROM clock_timestamp() - a.query_start) * 1000)::bigint AS "elapsedMs",
               CASE WHEN a.wait_event IS NULL THEN NULL ELSE a.wait_event_type || ':' || a.wait_event END AS "waitType",
               NULLIF(array_to_string(pg_blocking_pids(a.pid), ', '), '') AS "blockedBy",
               left(a.query, @textChars) AS statement
        FROM pg_stat_activity a
        WHERE a.state = 'active' AND a.backend_type = 'client backend' AND a.pid <> pg_backend_pid() AND COALESCE(a.application_name, '') <> @app
        ORDER BY a.query_start, a.pid
        LIMIT @cap
        """;

    // pg_stat_io's columns changed between 16, 17 (op_bytes) and 18 (read_bytes/write_bytes), so the
    // row is read by name and bytes are derived from whichever columns this server has.
    internal const string StatIoSql = """
        SELECT * FROM pg_stat_io
        WHERE COALESCE(reads, 0) + COALESCE(writes, 0) + COALESCE(extends, 0) + COALESCE(hits, 0) > 0
        ORDER BY COALESCE(reads, 0) + COALESCE(writes, 0) DESC, backend_type, object, context
        LIMIT @cap
        """;

    internal const string StatioSql = """
        SELECT schemaname || '.' || relname AS key, schemaname AS database, relname AS file, 'relation' AS type,
               heap_blks_read * current_setting('block_size')::bigint AS "readBytesTotal",
               COALESCE(idx_blks_read, 0) * current_setting('block_size')::bigint AS "indexReadBytesTotal",
               heap_blks_hit AS "hitsTotal", COALESCE(idx_blks_hit, 0) AS "indexHitsTotal"
        FROM pg_statio_user_tables
        ORDER BY heap_blks_read + COALESCE(idx_blks_read, 0) DESC, schemaname, relname
        LIMIT @cap
        """;

    internal const string FkFlowSql = """
        SELECT pn.nspname AS "parentSchema", pc.relname AS "parentTable", cn.nspname AS "childSchema", cc.relname AS "childTable",
               MAX(CASE WHEN cc.reltuples < 0 THEN NULL ELSE cc.reltuples END)::bigint AS "childRows"
        FROM pg_constraint k
        JOIN pg_class pc ON pc.oid = k.confrelid
        JOIN pg_namespace pn ON pn.oid = pc.relnamespace
        JOIN pg_class cc ON cc.oid = k.conrelid
        JOIN pg_namespace cn ON cn.oid = cc.relnamespace
        WHERE k.contype = 'f' AND k.conparentid = 0
          AND cn.nspname NOT IN ('pg_catalog', 'information_schema') AND cn.nspname NOT LIKE 'pg_toast%'
        GROUP BY pn.nspname, pc.relname, cn.nspname, cc.relname
        ORDER BY 5 DESC NULLS LAST, 1, 2, 3, 4
        LIMIT @cap
        """;

    public static readonly IReadOnlyList<DbaColumnSpec> WaitColumns =
    [
        new("waitType", "Wait event", DbaUnit.Text),
        new("waitClass", "Wait class", DbaUnit.Text),
        new("sessions", "Sessions waiting now", DbaUnit.Count),
    ];

    public static readonly IReadOnlyList<DbaColumnSpec> SessionColumns =
    [
        new("sessionId", "PID", DbaUnit.Text),
        new("login", "User", DbaUnit.Text),
        new("host", "Client", DbaUnit.Text),
        new("program", "Application", DbaUnit.Text),
        new("database", "Database", DbaUnit.Text),
        new("state", "State", DbaUnit.Text),
        new("blockedBy", "Blocked by", DbaUnit.Text),
        new("waitType", "Wait", DbaUnit.Text),
        new("elapsedMs", "Running for", DbaUnit.Milliseconds),
        new("transactionMs", "Transaction open for", DbaUnit.Milliseconds),
        new("connectedAt", "Connected", DbaUnit.Time),
        new("stateChange", "State since", DbaUnit.Time),
    ];

    public static readonly IReadOnlyList<DbaColumnSpec> StatIoColumns =
    [
        new("backendType", "Backend", DbaUnit.Text),
        new("object", "Object", DbaUnit.Text),
        new("context", "Context", DbaUnit.Text),
        new("readsTotal", "Reads", DbaUnit.Count),
        new("writesTotal", "Writes", DbaUnit.Count),
        new("readBytesTotal", "Bytes read", DbaUnit.Bytes),
        new("writeBytesTotal", "Bytes written", DbaUnit.Bytes),
        new("readStallMsTotal", "Read time", DbaUnit.Milliseconds),
        new("writeStallMsTotal", "Write time", DbaUnit.Milliseconds),
        new("hitsTotal", "Buffer hits", DbaUnit.Count),
        new("evictionsTotal", "Evictions", DbaUnit.Count),
    ];

    public static readonly IReadOnlyList<DbaColumnSpec> StatioColumns =
    [
        new("database", "Schema", DbaUnit.Text),
        new("file", "Table", DbaUnit.Text),
        new("readBytesTotal", "Heap bytes read", DbaUnit.Bytes),
        new("indexReadBytesTotal", "Index bytes read", DbaUnit.Bytes),
        new("hitsTotal", "Heap buffer hits", DbaUnit.Count),
        new("indexHitsTotal", "Index buffer hits", DbaUnit.Count),
    ];

    public static readonly IReadOnlyList<DbaColumnSpec> RunningColumns =
    [
        new("sessionId", "PID", DbaUnit.Text),
        new("status", "State", DbaUnit.Text),
        new("database", "Database", DbaUnit.Text),
        new("login", "User", DbaUnit.Text),
        new("program", "Application", DbaUnit.Text),
        new("elapsedMs", "Elapsed", DbaUnit.Milliseconds),
        new("waitType", "Wait", DbaUnit.Text),
        new("blockedBy", "Blocked by", DbaUnit.Text),
        new("statement", "Statement", DbaUnit.Text),
    ];

    internal static readonly DbaUnavailable SampledWaits = new(
        DbaReasonCode.NotApplicable,
        "Postgres keeps no cumulative wait statistics; this tile counts the sessions waiting at each poll.",
        null, DbaFeatures.Monitor);

    internal static readonly DbaUnavailable StatioFallback = new(
        DbaReasonCode.Version,
        "pg_stat_io needs PostgreSQL 16; this tile shows block reads per table instead.",
        null, DbaFeatures.Monitor);

    protected override async Task<DbaSection<DbaMonitorData>> PartAsync(DbaSession session, DbConnection conn, string part, CancellationToken ct)
    {
        switch (part)
        {
            case "throughput":
            case "cache":
            {
                var (rows, _) = await ReadAsync(session, conn, DatabaseSql, ct);
                var row = rows.FirstOrDefault() ?? new Dictionary<string, object?>();
                double? Get(string name) => Number(row.GetValueOrDefault(name));
                if (part == "throughput")
                    return Ok(Counters(
                        ("transactionsTotal", Get("transactions")),
                        ("commitsTotal", Get("xact_commit")),
                        ("rollbacksTotal", Get("xact_rollback")),
                        ("rowsReturnedTotal", Get("tup_returned")),
                        ("rowsFetchedTotal", Get("tup_fetched")),
                        ("rowsInsertedTotal", Get("tup_inserted")),
                        ("rowsUpdatedTotal", Get("tup_updated")),
                        ("rowsDeletedTotal", Get("tup_deleted")),
                        ("deadlocksTotal", Get("deadlocks")),
                        ("conflictsTotal", Get("conflicts")),
                        ("userConnections", Get("numbackends"))));
                var hit = Get("blks_hit");
                var read = Get("blks_read");
                return Ok(Counters(
                    ("bufferHitPct", hit is { } h && read is { } r && h + r > 0 ? 100.0 * h / (h + r) : null),
                    ("blockHitsTotal", hit),
                    ("blockReadsTotal", read),
                    ("tempFilesTotal", Get("temp_files")),
                    ("tempBytesTotal", Get("temp_bytes"))));
            }
            case "waits":
            {
                var (rows, truncated) = await ReadAsync(session, conn, WaitsSql, ct, Bind);
                foreach (var row in rows)
                    row[KeyColumn] = row["waitType"];
                var counters = Counters(("sampled", 1), ("waitingSessions", rows.Sum(r => Number(r["sessions"]) ?? 0)));
                MarkTruncated(counters, truncated);
                return Section(Data(WaitColumns, Rows(rows), counters), [SampledWaits, .. ProbePartial(session)]);
            }
            case "sessions":
            {
                var (rows, truncated) = await ReadAsync(session, conn, SessionsSql, ct, Bind);
                return SessionSection(session, SessionColumns, rows, truncated);
            }
            case "blocking":
            {
                var (rows, _) = await ReadAsync(session, conn, BlockingSql, ct, cmd =>
                {
                    DbaSession.Param(cmd, "@cap", RowCap);
                    DbaSession.Param(cmd, "@textChars", TextPreviewChars);
                }, cap: RowCap * 2 + 1);
                var pairs = rows.Where(r => r["blockedBy"] is not null).Select(r => (Text(r["sessionId"])!, Text(r["blockedBy"])!)).ToList();
                var detail = rows.GroupBy(r => Text(r["sessionId"])!).ToDictionary(g => g.Key, g =>
                {
                    // Several blockers arrive as several rows; the chain joins them, so the detail drops blockedBy.
                    var first = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var (column, value) in g.First())
                        if (column != "blockedBy")
                            first[column] = value;
                    return first;
                });
                return BlockingSection(session, pairs, detail);
            }
            case "io":
                return session.Capabilities.MajorVersion >= 16
                    ? await StatIoAsync(session, conn, ct)
                    : await StatioAsync(session, conn, ct);
            case "running":
            {
                var (rows, truncated) = await ReadAsync(session, conn, RunningSql, ct, cmd =>
                {
                    Bind(cmd);
                    DbaSession.Param(cmd, "@textChars", TextPreviewChars);
                });
                var counters = Counters(("running", rows.Count));
                MarkTruncated(counters, truncated);
                return Section(Data(RunningColumns, Rows(rows), counters), ProbePartial(session));
            }
            case FkFlowPart:
            {
                var (rows, truncated) = await ReadAsync(session, conn, FkFlowSql, ct, cmd => DbaSession.Param(cmd, "@cap", RowCap + 1));
                return FkFlowSection(rows, truncated);
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(part), part, "Unknown monitor part.");
        }

        static void Bind(DbCommand cmd)
        {
            DbaSession.Param(cmd, "@cap", RowCap + 1);
            DbaSession.Param(cmd, "@app", DbaSession.ApplicationName);
        }
    }

    private static async Task<DbaSection<DbaMonitorData>> StatIoAsync(DbaSession session, DbConnection conn, CancellationToken ct)
    {
        var (raw, truncated) = await ReadAsync(session, conn, StatIoSql, ct, cmd => DbaSession.Param(cmd, "@cap", RowCap + 1));
        var rows = raw.Select(r =>
        {
            double? Get(string name) => Number(r.GetValueOrDefault(name));
            var opBytes = Get("op_bytes");
            var reads = Get("reads");
            var writes = Get("writes");
            return new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [KeyColumn] = $"{Text(r["backend_type"])}/{Text(r["object"])}/{Text(r["context"])}",
                ["backendType"] = r["backend_type"],
                ["object"] = r["object"],
                ["context"] = r["context"],
                ["readsTotal"] = reads,
                ["writesTotal"] = writes,
                ["readBytesTotal"] = Get("read_bytes") ?? (reads is { } rd && opBytes is { } ob ? rd * ob : null),
                ["writeBytesTotal"] = Get("write_bytes") ?? (writes is { } wr && opBytes is { } ob2 ? wr * ob2 : null),
                ["readStallMsTotal"] = Get("read_time"),
                ["writeStallMsTotal"] = Get("write_time"),
                ["hitsTotal"] = Get("hits"),
                ["evictionsTotal"] = Get("evictions"),
            };
        }).ToList();
        var counters = Counters();
        MarkTruncated(counters, truncated);
        return DbaSection<DbaMonitorData>.Ok(Data(StatIoColumns, Rows(rows), counters));
    }

    private static async Task<DbaSection<DbaMonitorData>> StatioAsync(DbaSession session, DbConnection conn, CancellationToken ct)
    {
        var (rows, truncated) = await ReadAsync(session, conn, StatioSql, ct, cmd => DbaSession.Param(cmd, "@cap", RowCap + 1));
        var counters = Counters();
        MarkTruncated(counters, truncated);
        return Section(Data(StatioColumns, Rows(rows), counters), [StatioFallback]);
    }

    private static DbaSection<DbaMonitorData> Ok(Dictionary<string, double> counters) => DbaSection<DbaMonitorData>.Ok(Data([], [], counters));
}
