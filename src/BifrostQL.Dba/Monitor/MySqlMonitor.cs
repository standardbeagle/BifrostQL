using System.Data.Common;
using BifrostQL.Core.Resolvers;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Monitor;

/// <summary>
/// MySQL 8 monitor (spec 1.3, 2g): <c>SHOW GLOBAL STATUS</c> counters, waits from
/// <c>performance_schema.events_waits_summary_global_by_event_name</c> (most wait instruments are
/// off by default, which the tile says), the processlist, the blocking chain from
/// <c>performance_schema.data_lock_waits</c>, <c>file_summary_by_instance</c> per file, the InnoDB
/// buffer pool hit ratio and on-disk temp tables, and the FK row flow. Other accounts' sessions
/// need PROCESS; the probe's partial note says so.
/// </summary>
public sealed class MySqlMonitor : DbaMonitorBase
{
    internal const string StatusSql = """
        SHOW GLOBAL STATUS WHERE Variable_name IN (
            'Questions', 'Queries', 'Com_select', 'Com_insert', 'Com_update', 'Com_delete', 'Com_commit', 'Com_rollback',
            'Slow_queries', 'Threads_running', 'Threads_connected', 'Bytes_received', 'Bytes_sent',
            'Innodb_buffer_pool_read_requests', 'Innodb_buffer_pool_reads', 'Innodb_buffer_pool_pages_total',
            'Innodb_buffer_pool_pages_free', 'Innodb_buffer_pool_pages_dirty', 'Created_tmp_tables', 'Created_tmp_disk_tables',
            'Sort_merge_passes', 'Innodb_row_lock_waits', 'Innodb_deadlocks', 'Select_full_join', 'Select_scan')
        """;

    // SUM_TIMER_* are picoseconds.
    internal const string WaitsSql = """
        SELECT EVENT_NAME AS waitType, COUNT_STAR AS waitsTotal, SUM_TIMER_WAIT / 1000000000 AS waitTimeMsTotal,
               MAX_TIMER_WAIT / 1000000000 AS maxWaitMs
        FROM performance_schema.events_waits_summary_global_by_event_name
        WHERE COUNT_STAR > 0 AND EVENT_NAME <> 'idle'
        ORDER BY SUM_TIMER_WAIT DESC, EVENT_NAME
        LIMIT @cap
        """;

    // Waits in progress: the summary counts an event only when it ends. InnoDB row-lock waits are
    // not wait events at all; information_schema.innodb_trx has them (needs PROCESS).
    internal const string WaitingNowSql = """
        SELECT 'innodb/row_lock_wait' AS waitType, COUNT(*) AS waitingNow,
               MAX(TIMESTAMPDIFF(MICROSECOND, trx_wait_started, NOW(6))) / 1000 AS waitingNowMs
        FROM information_schema.innodb_trx
        WHERE trx_state = 'LOCK WAIT' AND trx_mysql_thread_id <> CONNECTION_ID()
        HAVING COUNT(*) > 0
        """;

    internal const string WaitInstrumentsSql = """
        SELECT SUM(ENABLED = 'YES' AND TIMED = 'YES'), COUNT(*)
        FROM performance_schema.setup_instruments WHERE NAME LIKE 'wait/%'
        """;

    internal const string ProcesslistSql = """
        SELECT CAST(p.ID AS CHAR) AS sessionId, p.USER AS login, p.HOST AS host, p.DB AS `database`, p.COMMAND AS command,
               CASE WHEN p.COMMAND NOT IN ('Sleep', 'Daemon', 'Binlog Dump') THEN 'active'
                    WHEN t.trx_id IS NOT NULL THEN 'idle in transaction'
                    ELSE 'idle' END AS state,
               p.STATE AS waitType, p.TIME * 1000 AS elapsedMs,
               (SELECT GROUP_CONCAT(DISTINCT CAST(bt.PROCESSLIST_ID AS CHAR) ORDER BY bt.PROCESSLIST_ID SEPARATOR ', ')
                  FROM performance_schema.data_lock_waits w
                  JOIN performance_schema.threads rt ON rt.THREAD_ID = w.REQUESTING_THREAD_ID
                  JOIN performance_schema.threads bt ON bt.THREAD_ID = w.BLOCKING_THREAD_ID
                 WHERE rt.PROCESSLIST_ID = p.ID) AS blockedBy,
               t.trx_started AS transactionStart
        FROM {0} p
        LEFT JOIN information_schema.INNODB_TRX t ON t.trx_mysql_thread_id = p.ID
        WHERE p.ID <> CONNECTION_ID() AND p.COMMAND <> 'Daemon'
          AND NOT EXISTS (SELECT 1 FROM performance_schema.session_connect_attrs a
                          WHERE a.PROCESSLIST_ID = p.ID AND a.ATTR_NAME = 'program_name' AND a.ATTR_VALUE = @app)
        ORDER BY CASE WHEN p.COMMAND = 'Sleep' THEN 1 ELSE 0 END, p.ID
        LIMIT @cap
        """;

    internal const string BlockingSql = """
        SELECT DISTINCT CAST(rt.PROCESSLIST_ID AS CHAR) AS sessionId, CAST(bt.PROCESSLIST_ID AS CHAR) AS blockedBy
        FROM performance_schema.data_lock_waits w
        JOIN performance_schema.threads rt ON rt.THREAD_ID = w.REQUESTING_THREAD_ID
        JOIN performance_schema.threads bt ON bt.THREAD_ID = w.BLOCKING_THREAD_ID
        WHERE rt.PROCESSLIST_ID IS NOT NULL AND bt.PROCESSLIST_ID IS NOT NULL
        ORDER BY 1, 2
        LIMIT @cap
        """;

    // A sleeping head blocker's last statement comes from its thread's statement history.
    internal const string BlockingDetailSql = """
        SELECT CAST(t.PROCESSLIST_ID AS CHAR) AS sessionId, t.PROCESSLIST_USER AS login, t.PROCESSLIST_DB AS `database`,
               CASE WHEN t.PROCESSLIST_COMMAND NOT IN ('Sleep', 'Daemon') THEN 'active'
                    WHEN EXISTS (SELECT 1 FROM information_schema.INNODB_TRX x WHERE x.trx_mysql_thread_id = t.PROCESSLIST_ID) THEN 'idle in transaction'
                    ELSE 'idle' END AS state,
               t.PROCESSLIST_STATE AS waitType, t.PROCESSLIST_TIME * 1000 AS waitMs,
               LEFT(COALESCE(t.PROCESSLIST_INFO,
                   (SELECT h.SQL_TEXT FROM performance_schema.events_statements_history h
                     WHERE h.THREAD_ID = t.THREAD_ID ORDER BY h.EVENT_ID DESC LIMIT 1)), @textChars) AS statement
        FROM performance_schema.threads t
        WHERE t.PROCESSLIST_ID IN (
            SELECT rt.PROCESSLIST_ID FROM performance_schema.data_lock_waits w JOIN performance_schema.threads rt ON rt.THREAD_ID = w.REQUESTING_THREAD_ID
            UNION
            SELECT bt.PROCESSLIST_ID FROM performance_schema.data_lock_waits w JOIN performance_schema.threads bt ON bt.THREAD_ID = w.BLOCKING_THREAD_ID)
        ORDER BY t.PROCESSLIST_ID
        LIMIT @cap
        """;

    internal const string IoSql = """
        SELECT FILE_NAME AS `key`, FILE_NAME AS path, EVENT_NAME AS type,
               COUNT_READ AS readsTotal, COUNT_WRITE AS writesTotal,
               SUM_NUMBER_OF_BYTES_READ AS readBytesTotal, SUM_NUMBER_OF_BYTES_WRITE AS writeBytesTotal,
               SUM_TIMER_READ / 1000000000 AS readStallMsTotal, SUM_TIMER_WRITE / 1000000000 AS writeStallMsTotal
        FROM performance_schema.file_summary_by_instance
        WHERE COUNT_READ + COUNT_WRITE > 0
        ORDER BY SUM_NUMBER_OF_BYTES_READ + SUM_NUMBER_OF_BYTES_WRITE DESC, FILE_NAME
        LIMIT @cap
        """;

    internal const string RunningSql = """
        SELECT CAST(p.ID AS CHAR) AS sessionId, p.COMMAND AS status, p.DB AS `database`, p.USER AS login,
               p.TIME * 1000 AS elapsedMs, p.STATE AS waitType, LEFT(p.INFO, @textChars) AS statement
        FROM {0} p
        WHERE p.COMMAND NOT IN ('Sleep', 'Daemon', 'Binlog Dump') AND p.ID <> CONNECTION_ID()
          AND NOT EXISTS (SELECT 1 FROM performance_schema.session_connect_attrs a
                          WHERE a.PROCESSLIST_ID = p.ID AND a.ATTR_NAME = 'program_name' AND a.ATTR_VALUE = @app)
        ORDER BY p.TIME DESC, p.ID
        LIMIT @cap
        """;

    internal const string FkFlowSql = """
        SELECT rc.UNIQUE_CONSTRAINT_SCHEMA AS parentSchema, rc.REFERENCED_TABLE_NAME AS parentTable,
               rc.CONSTRAINT_SCHEMA AS childSchema, rc.TABLE_NAME AS childTable, MAX(t.TABLE_ROWS) AS childRows
        FROM information_schema.REFERENTIAL_CONSTRAINTS rc
        LEFT JOIN information_schema.TABLES t ON t.TABLE_SCHEMA = rc.CONSTRAINT_SCHEMA AND t.TABLE_NAME = rc.TABLE_NAME
        WHERE rc.CONSTRAINT_SCHEMA = DATABASE()
        GROUP BY rc.UNIQUE_CONSTRAINT_SCHEMA, rc.REFERENCED_TABLE_NAME, rc.CONSTRAINT_SCHEMA, rc.TABLE_NAME
        ORDER BY MAX(t.TABLE_ROWS) DESC, 1, 2, 3, 4
        LIMIT @cap
        """;

    /// <summary>performance_schema.processlist exists from 8.0.22; older 8.0 servers read information_schema.PROCESSLIST.</summary>
    internal static string ProcesslistSource(string version) =>
        IsAtLeast(version, 8, 0, 22) ? "performance_schema.processlist" : "information_schema.PROCESSLIST";

    public static readonly IReadOnlyList<DbaColumnSpec> WaitColumns =
    [
        new("waitType", "Wait event", DbaUnit.Text),
        new("waitsTotal", "Waits", DbaUnit.Count),
        new("waitTimeMsTotal", "Wait time", DbaUnit.Milliseconds),
        new("maxWaitMs", "Longest wait", DbaUnit.Milliseconds),
        .. WaitingNowColumns,
    ];

    public static readonly IReadOnlyList<DbaColumnSpec> SessionColumns =
    [
        new("sessionId", "Id", DbaUnit.Text),
        new("login", "User", DbaUnit.Text),
        new("host", "Host", DbaUnit.Text),
        new("database", "Schema", DbaUnit.Text),
        new("command", "Command", DbaUnit.Text),
        new("state", "State", DbaUnit.Text),
        new("blockedBy", "Blocked by", DbaUnit.Text),
        new("waitType", "Thread state", DbaUnit.Text),
        new("elapsedMs", "In this state for", DbaUnit.Milliseconds),
        new("transactionStart", "Transaction since", DbaUnit.Time),
    ];

    public static readonly IReadOnlyList<DbaColumnSpec> IoColumns =
    [
        new("file", "File", DbaUnit.Text),
        new("type", "Instrument", DbaUnit.Text),
        new("readsTotal", "Reads", DbaUnit.Count),
        new("writesTotal", "Writes", DbaUnit.Count),
        new("readBytesTotal", "Bytes read", DbaUnit.Bytes),
        new("writeBytesTotal", "Bytes written", DbaUnit.Bytes),
        new("readStallMsTotal", "Read time", DbaUnit.Milliseconds),
        new("writeStallMsTotal", "Write time", DbaUnit.Milliseconds),
    ];

    public static readonly IReadOnlyList<DbaColumnSpec> RunningColumns =
    [
        new("sessionId", "Id", DbaUnit.Text),
        new("status", "Command", DbaUnit.Text),
        new("database", "Schema", DbaUnit.Text),
        new("login", "User", DbaUnit.Text),
        new("elapsedMs", "Elapsed", DbaUnit.Milliseconds),
        new("waitType", "Thread state", DbaUnit.Text),
        new("statement", "Statement", DbaUnit.Text),
    ];

    internal static DbaUnavailable WaitInstrumentsOff(long enabled, long total) => new(
        DbaReasonCode.FeatureOff,
        $"Partial: {enabled} of {total} wait instruments are enabled and timed on this server, so most waits are not counted.",
        "UPDATE performance_schema.setup_instruments SET ENABLED = 'YES', TIMED = 'YES' WHERE NAME LIKE 'wait/%';",
        DbaFeatures.Monitor);

    protected override async Task<DbaSection<DbaMonitorData>> PartAsync(DbaSession session, DbConnection conn, string part, CancellationToken ct)
    {
        var processlist = ProcesslistSource(session.Capabilities.Version);
        switch (part)
        {
            case "throughput":
            case "cache":
            {
                var status = await StatusAsync(session, conn, ct);
                double? Get(string name) => status.GetValueOrDefault(name);
                if (part == "throughput")
                    return Ok(Counters(
                        ("questionsTotal", Get("Questions")),
                        ("selectsTotal", Get("Com_select")),
                        ("insertsTotal", Get("Com_insert")),
                        ("updatesTotal", Get("Com_update")),
                        ("deletesTotal", Get("Com_delete")),
                        ("commitsTotal", Get("Com_commit")),
                        ("rollbacksTotal", Get("Com_rollback")),
                        ("slowQueriesTotal", Get("Slow_queries")),
                        ("fullScansTotal", Get("Select_scan")),
                        ("fullJoinsTotal", Get("Select_full_join")),
                        ("rowLockWaitsTotal", Get("Innodb_row_lock_waits")),
                        ("deadlocksTotal", Get("Innodb_deadlocks")),
                        ("bytesReceivedTotal", Get("Bytes_received")),
                        ("bytesSentTotal", Get("Bytes_sent")),
                        ("threadsRunning", Get("Threads_running")),
                        ("userConnections", Get("Threads_connected"))));
                var requests = Get("Innodb_buffer_pool_read_requests");
                var reads = Get("Innodb_buffer_pool_reads");
                var pages = Get("Innodb_buffer_pool_pages_total");
                return Ok(Counters(
                    ("bufferHitPct", requests is > 0d && reads is { } r ? Math.Max(0, 100.0 * (1 - r / requests.Value)) : null),
                    ("bufferRequestsTotal", requests),
                    ("bufferDiskReadsTotal", reads),
                    ("bufferPoolFreePct", pages is > 0d && Get("Innodb_buffer_pool_pages_free") is { } free ? 100.0 * free / pages.Value : null),
                    ("bufferPoolDirtyPct", pages is > 0d && Get("Innodb_buffer_pool_pages_dirty") is { } dirty ? 100.0 * dirty / pages.Value : null),
                    ("tempTablesTotal", Get("Created_tmp_tables")),
                    ("tempDiskTablesTotal", Get("Created_tmp_disk_tables")),
                    ("sortMergePassesTotal", Get("Sort_merge_passes"))));
            }
            case "waits":
            {
                var (rows, truncated) = await ReadAsync(session, conn, WaitsSql, ct, cmd => DbaSession.Param(cmd, "@cap", RowCap + 1));
                try
                {
                    var (now, _) = await ReadAsync(session, conn, WaitingNowSql, ct);
                    rows = WithWaitingNow(rows, now);
                }
                catch (DbException ex)
                {
                    // Without PROCESS the row-lock waits are hidden; the cumulative waits still show.
                    BifrostErrorSink.Handled(nameof(MySqlMonitor), "in-progress row-lock waits were not readable", ex);
                }
                foreach (var row in rows)
                    row[KeyColumn] = row["waitType"];
                var partial = new List<DbaUnavailable>();
                await using (var cmd = session.Command(conn, WaitInstrumentsSql))
                await using (var r = await cmd.ExecuteReaderAsync(ct))
                {
                    if (await r.ReadAsync(ct) && !r.IsDBNull(0))
                    {
                        var enabled = Convert.ToInt64(r.GetValue(0), System.Globalization.CultureInfo.InvariantCulture);
                        var total = Convert.ToInt64(r.GetValue(1), System.Globalization.CultureInfo.InvariantCulture);
                        if (enabled < total)
                            partial.Add(WaitInstrumentsOff(enabled, total));
                    }
                }
                var counters = Counters(("waitTimeMsTotal", rows.Sum(r => Number(r["waitTimeMsTotal"]) ?? 0)));
                MarkTruncated(counters, truncated);
                return Section(Data(WaitColumns, Rows(rows), counters), partial);
            }
            case "sessions":
            {
                var (rows, truncated) = await ReadAsync(session, conn, string.Format(System.Globalization.CultureInfo.InvariantCulture, ProcesslistSql, processlist), ct, Bind);
                return SessionSection(session, SessionColumns, rows, truncated);
            }
            case "blocking":
            {
                var (pairRows, _) = await ReadAsync(session, conn, BlockingSql, ct, cmd => DbaSession.Param(cmd, "@cap", RowCap + 1));
                var pairs = pairRows.Select(r => (Text(r["sessionId"])!, Text(r["blockedBy"])!)).ToList();
                var detail = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
                if (pairs.Count > 0)
                {
                    var (rows, _) = await ReadAsync(session, conn, BlockingDetailSql, ct, cmd =>
                    {
                        DbaSession.Param(cmd, "@cap", RowCap * 2 + 1);
                        DbaSession.Param(cmd, "@textChars", TextPreviewChars);
                    }, cap: RowCap * 2 + 1);
                    foreach (var row in rows)
                        detail.TryAdd(Text(row["sessionId"])!, row);
                }
                return BlockingSection(session, pairs, detail);
            }
            case "io":
            {
                var (rows, truncated) = await ReadAsync(session, conn, IoSql, ct, cmd => DbaSession.Param(cmd, "@cap", RowCap + 1));
                foreach (var row in rows)
                    row["file"] = ShortPath(Text(row["path"]));
                var counters = Counters();
                MarkTruncated(counters, truncated);
                return DbaSection<DbaMonitorData>.Ok(Data(IoColumns, Rows(rows), counters));
            }
            case "running":
            {
                var (rows, truncated) = await ReadAsync(session, conn, string.Format(System.Globalization.CultureInfo.InvariantCulture, RunningSql, processlist), ct, cmd =>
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

    private static async Task<Dictionary<string, double?>> StatusAsync(DbaSession session, DbConnection conn, CancellationToken ct)
    {
        var status = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = session.Command(conn, StatusSql);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            status[r.GetString(0)] = double.TryParse(Convert.ToString(r.GetValue(1), System.Globalization.CultureInfo.InvariantCulture),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
        return status;
    }

    /// <summary>The schema folder and file name of a data file path (<c>shop/orders.ibd</c>), never the server's full directory.</summary>
    internal static string? ShortPath(string? path)
    {
        if (path is null) return null;
        var parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? $"{parts[^2]}/{parts[^1]}" : parts.LastOrDefault() ?? path;
    }

    private static bool IsAtLeast(string version, int major, int minor, int patch)
    {
        var parts = version.Split('-')[0].Split('.');
        int Part(int i) => i < parts.Length && int.TryParse(parts[i], out var n) ? n : 0;
        return (Part(0), Part(1), Part(2)).CompareTo((major, minor, patch)) >= 0;
    }

    private static DbaSection<DbaMonitorData> Ok(Dictionary<string, double> counters) => DbaSection<DbaMonitorData>.Ok(Data([], [], counters));
}
