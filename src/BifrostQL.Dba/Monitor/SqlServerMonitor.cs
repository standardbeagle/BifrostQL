using System.Data.Common;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Monitor;

/// <summary>
/// SQL Server monitor (spec 1.1, 2g): performance counters, <c>sys.dm_os_wait_stats</c> without the
/// benign waits, sessions and requests, the blocking chain from <c>blocking_session_id</c>,
/// <c>sys.dm_io_virtual_file_stats</c> per file, buffer cache hit ratio and page life expectancy,
/// and the FK row flow. Everything but the flow needs VIEW SERVER STATE (2022: VIEW SERVER
/// PERFORMANCE STATE); without it a login sees only its own session, which the probe's partial
/// note says on the session tiles, and the server-wide tiles answer an unavailable card.
/// </summary>
public sealed class SqlServerMonitor : DbaMonitorBase
{
    internal const string CountersSql = """
        SELECT RTRIM(counter_name) AS name, RTRIM(instance_name) AS instance, cntr_value AS value
        FROM (SELECT RTRIM(object_name) AS object_name, counter_name, instance_name, cntr_value FROM sys.dm_os_performance_counters) c
        WHERE (object_name LIKE '%:SQL Statistics' AND counter_name IN ('Batch Requests/sec', 'SQL Compilations/sec', 'SQL Re-Compilations/sec'))
           OR (object_name LIKE '%:Buffer Manager' AND counter_name IN ('Buffer cache hit ratio', 'Buffer cache hit ratio base', 'Page life expectancy', 'Page reads/sec', 'Page writes/sec', 'Lazy writes/sec'))
           OR (object_name LIKE '%:Databases' AND RTRIM(instance_name) = '_Total' AND counter_name IN ('Transactions/sec', 'Log Flushes/sec'))
           OR (object_name LIKE '%:General Statistics' AND counter_name IN ('User Connections', 'Processes blocked'))
           OR (object_name LIKE '%:Access Methods' AND counter_name IN ('Workfiles Created/sec', 'Worktables Created/sec', 'Full Scans/sec', 'Page Splits/sec'))
           OR (object_name LIKE '%:Locks' AND RTRIM(instance_name) = '_Total' AND counter_name IN ('Lock Waits/sec', 'Number of Deadlocks/sec'))
        """;

    internal const string WaitsSql = """
        SELECT TOP (@cap) wait_type AS waitType, waiting_tasks_count AS waitsTotal, wait_time_ms AS waitTimeMsTotal,
               signal_wait_time_ms AS signalWaitMsTotal, max_wait_time_ms AS maxWaitMs
        FROM sys.dm_os_wait_stats
        WHERE wait_time_ms > 0
        ORDER BY wait_time_ms DESC, wait_type
        """;

    // Waits in progress: sys.dm_os_wait_stats counts a wait only when it ends.
    internal const string WaitingNowSql = """
        SELECT wait_type AS waitType, COUNT(*) AS waitingNow, MAX(wait_duration_ms) AS waitingNowMs
        FROM sys.dm_os_waiting_tasks
        WHERE session_id IS NOT NULL AND session_id <> @@SPID AND wait_type IS NOT NULL
        GROUP BY wait_type
        """;

    internal const string SessionsSql = """
        SELECT TOP (@cap)
            CAST(s.session_id AS nvarchar(12)) AS sessionId,
            s.login_name AS login, s.host_name AS host, s.program_name AS program,
            DB_NAME(s.database_id) AS [database],
            CASE WHEN r.session_id IS NOT NULL THEN 'active'
                 WHEN s.open_transaction_count > 0 THEN 'idle in transaction'
                 ELSE 'idle' END AS state,
            CAST(NULLIF(r.blocking_session_id, 0) AS nvarchar(12)) AS blockedBy,
            r.wait_type AS waitType, r.wait_time AS waitMs,
            ISNULL(r.cpu_time, s.cpu_time) AS cpuMs,
            ISNULL(r.logical_reads, s.logical_reads) AS reads,
            s.open_transaction_count AS openTransactions,
            s.last_request_start_time AS lastRequestStart,
            r.command AS command
        FROM sys.dm_exec_sessions s
        LEFT JOIN sys.dm_exec_requests r ON r.session_id = s.session_id
        WHERE s.is_user_process = 1 AND s.session_id <> @@SPID AND ISNULL(s.program_name, '') <> @app
        ORDER BY CASE WHEN r.session_id IS NOT NULL THEN 0 ELSE 1 END, s.session_id
        """;

    // Waiting requests plus the session each waits on, with the head's last statement: a sleeping
    // head blocker has no request, so its text comes from the connection's most recent handle.
    internal const string BlockingSql = """
        WITH pairs AS (
            SELECT TOP (@cap) r.session_id, r.blocking_session_id
            FROM sys.dm_exec_requests r
            WHERE r.blocking_session_id <> 0
            ORDER BY r.session_id
        ), involved AS (
            SELECT session_id AS sid FROM pairs UNION SELECT blocking_session_id FROM pairs
        )
        SELECT CAST(i.sid AS nvarchar(12)) AS sessionId,
               CAST(p.blocking_session_id AS nvarchar(12)) AS blockedBy,
               s.login_name AS login, s.program_name AS program, DB_NAME(s.database_id) AS [database],
               CASE WHEN r.session_id IS NOT NULL THEN 'active'
                    WHEN s.open_transaction_count > 0 THEN 'idle in transaction'
                    ELSE 'idle' END AS state,
               r.wait_type AS waitType, r.wait_time AS waitMs,
               LEFT(CASE WHEN r.sql_handle IS NOT NULL
                         THEN SUBSTRING(rt.text, r.statement_start_offset / 2 + 1,
                              (CASE r.statement_end_offset WHEN -1 THEN DATALENGTH(rt.text) ELSE r.statement_end_offset END - r.statement_start_offset) / 2 + 1)
                         ELSE ct.text END, @textChars) AS statement
        FROM involved i
        LEFT JOIN pairs p ON p.session_id = i.sid
        LEFT JOIN sys.dm_exec_sessions s ON s.session_id = i.sid
        LEFT JOIN sys.dm_exec_requests r ON r.session_id = i.sid
        LEFT JOIN sys.dm_exec_connections c ON c.session_id = i.sid AND c.parent_connection_id IS NULL
        OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) rt
        OUTER APPLY sys.dm_exec_sql_text(c.most_recent_sql_handle) ct
        """;

    internal const string IoSql = """
        SELECT TOP (@cap)
            CONCAT(vfs.database_id, ':', vfs.file_id) AS [key],
            DB_NAME(vfs.database_id) AS [database], mf.name AS [file], mf.type_desc AS [type],
            CAST(mf.size AS bigint) * 8192 AS sizeBytes,
            vfs.num_of_reads AS readsTotal, vfs.num_of_writes AS writesTotal,
            vfs.num_of_bytes_read AS readBytesTotal, vfs.num_of_bytes_written AS writeBytesTotal,
            vfs.io_stall_read_ms AS readStallMsTotal, vfs.io_stall_write_ms AS writeStallMsTotal
        FROM sys.dm_io_virtual_file_stats(NULL, NULL) vfs
        JOIN sys.master_files mf ON mf.database_id = vfs.database_id AND mf.file_id = vfs.file_id
        ORDER BY vfs.num_of_bytes_read + vfs.num_of_bytes_written DESC, vfs.database_id, vfs.file_id
        """;

    internal const string RunningSql = """
        SELECT TOP (@cap)
            CAST(r.session_id AS nvarchar(12)) AS sessionId, r.status AS status, r.command AS command,
            DB_NAME(r.database_id) AS [database], s.login_name AS login, s.program_name AS program,
            r.total_elapsed_time AS elapsedMs, r.cpu_time AS cpuMs, r.logical_reads AS reads, r.writes AS writes,
            r.wait_type AS waitType, CAST(NULLIF(r.blocking_session_id, 0) AS nvarchar(12)) AS blockedBy,
            r.granted_query_memory * 8192 AS grantBytes,
            LEFT(SUBSTRING(t.text, r.statement_start_offset / 2 + 1,
                 (CASE r.statement_end_offset WHEN -1 THEN DATALENGTH(t.text) ELSE r.statement_end_offset END - r.statement_start_offset) / 2 + 1), @textChars) AS statement
        FROM sys.dm_exec_requests r
        JOIN sys.dm_exec_sessions s ON s.session_id = r.session_id
        OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) t
        WHERE s.is_user_process = 1 AND r.session_id <> @@SPID AND ISNULL(s.program_name, '') <> @app
        ORDER BY r.total_elapsed_time DESC, r.session_id
        """;

    internal const string FkFlowSql = """
        WITH child_rows AS (
            SELECT object_id, SUM(rows) AS rows FROM sys.partitions WHERE index_id IN (0, 1) GROUP BY object_id
        )
        SELECT TOP (@cap) ps.name AS parentSchema, pt.name AS parentTable, cs.name AS childSchema, ct.name AS childTable,
               MAX(cr.rows) AS childRows
        FROM sys.foreign_keys fk
        JOIN sys.tables pt ON pt.object_id = fk.referenced_object_id
        JOIN sys.schemas ps ON ps.schema_id = pt.schema_id
        JOIN sys.tables ct ON ct.object_id = fk.parent_object_id
        JOIN sys.schemas cs ON cs.schema_id = ct.schema_id
        LEFT JOIN child_rows cr ON cr.object_id = ct.object_id
        GROUP BY ps.name, pt.name, cs.name, ct.name
        ORDER BY MAX(cr.rows) DESC, ps.name, pt.name, cs.name, ct.name
        """;

    public static readonly IReadOnlyList<DbaColumnSpec> WaitColumns =
    [
        new("waitType", "Wait type", DbaUnit.Text),
        new("waitsTotal", "Waits", DbaUnit.Count),
        new("waitTimeMsTotal", "Wait time", DbaUnit.Milliseconds),
        new("signalWaitMsTotal", "Signal wait", DbaUnit.Milliseconds),
        new("maxWaitMs", "Longest wait", DbaUnit.Milliseconds),
        .. WaitingNowColumns,
    ];

    public static readonly IReadOnlyList<DbaColumnSpec> SessionColumns =
    [
        new("sessionId", "Session", DbaUnit.Text),
        new("login", "Login", DbaUnit.Text),
        new("host", "Host", DbaUnit.Text),
        new("program", "Program", DbaUnit.Text),
        new("database", "Database", DbaUnit.Text),
        new("state", "State", DbaUnit.Text),
        new("blockedBy", "Blocked by", DbaUnit.Text),
        new("waitType", "Wait", DbaUnit.Text),
        new("waitMs", "Waiting", DbaUnit.Milliseconds),
        new("cpuMs", "CPU", DbaUnit.Milliseconds),
        new("reads", "Logical reads", DbaUnit.Count),
        new("openTransactions", "Open transactions", DbaUnit.Count),
        new("lastRequestStart", "Last request", DbaUnit.Time),
        new("command", "Command", DbaUnit.Text),
    ];

    public static readonly IReadOnlyList<DbaColumnSpec> IoColumns =
    [
        new("database", "Database", DbaUnit.Text),
        new("file", "File", DbaUnit.Text),
        new("type", "Type", DbaUnit.Text),
        new("sizeBytes", "Size", DbaUnit.Bytes),
        new("readsTotal", "Reads", DbaUnit.Count),
        new("writesTotal", "Writes", DbaUnit.Count),
        new("readBytesTotal", "Bytes read", DbaUnit.Bytes),
        new("writeBytesTotal", "Bytes written", DbaUnit.Bytes),
        new("readStallMsTotal", "Read stall", DbaUnit.Milliseconds),
        new("writeStallMsTotal", "Write stall", DbaUnit.Milliseconds),
    ];

    public static readonly IReadOnlyList<DbaColumnSpec> RunningColumns =
    [
        new("sessionId", "Session", DbaUnit.Text),
        new("status", "Status", DbaUnit.Text),
        new("command", "Command", DbaUnit.Text),
        new("database", "Database", DbaUnit.Text),
        new("login", "Login", DbaUnit.Text),
        new("program", "Program", DbaUnit.Text),
        new("elapsedMs", "Elapsed", DbaUnit.Milliseconds),
        new("cpuMs", "CPU", DbaUnit.Milliseconds),
        new("reads", "Logical reads", DbaUnit.Count),
        new("writes", "Writes", DbaUnit.Count),
        new("waitType", "Wait", DbaUnit.Text),
        new("blockedBy", "Blocked by", DbaUnit.Text),
        new("grantBytes", "Memory grant", DbaUnit.Bytes),
        new("statement", "Statement", DbaUnit.Text),
    ];

    protected override async Task<DbaSection<DbaMonitorData>> PartAsync(DbaSession session, DbConnection conn, string part, CancellationToken ct)
    {
        switch (part)
        {
            case "throughput":
            case "cache":
            {
                var (rows, _) = await ReadAsync(session, conn, CountersSql, ct);
                var byName = rows.GroupBy(r => Text(r["name"])!, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => Number(g.First()["value"]), StringComparer.OrdinalIgnoreCase);
                double? Get(string name) => byName.GetValueOrDefault(name);
                if (part == "throughput")
                    return Ok(Counters(
                        ("batchRequestsTotal", Get("Batch Requests/sec")),
                        ("compilationsTotal", Get("SQL Compilations/sec")),
                        ("recompilationsTotal", Get("SQL Re-Compilations/sec")),
                        ("transactionsTotal", Get("Transactions/sec")),
                        ("logFlushesTotal", Get("Log Flushes/sec")),
                        ("fullScansTotal", Get("Full Scans/sec")),
                        ("pageSplitsTotal", Get("Page Splits/sec")),
                        ("lockWaitsTotal", Get("Lock Waits/sec")),
                        ("deadlocksTotal", Get("Number of Deadlocks/sec")),
                        ("userConnections", Get("User Connections")),
                        ("processesBlocked", Get("Processes blocked"))));
                var ratio = Get("Buffer cache hit ratio");
                var ratioBase = Get("Buffer cache hit ratio base");
                return Ok(Counters(
                    ("bufferHitPct", ratio is { } n && ratioBase is > 0d ? Math.Min(100, 100.0 * n / ratioBase.Value) : null),
                    ("pageLifeExpectancySec", Get("Page life expectancy")),
                    ("pageReadsTotal", Get("Page reads/sec")),
                    ("pageWritesTotal", Get("Page writes/sec")),
                    ("lazyWritesTotal", Get("Lazy writes/sec")),
                    ("workfilesTotal", Get("Workfiles Created/sec")),
                    ("worktablesTotal", Get("Worktables Created/sec"))));
            }
            case "waits":
            {
                var (rows, _) = await ReadAsync(session, conn, WaitsSql, ct,
                    cmd => DbaSession.Param(cmd, "@cap", RowCap + WaitExclusions.SqlServer.Count + 1), cap: RowCap + WaitExclusions.SqlServer.Count + 1);
                var (now, _) = await ReadAsync(session, conn, WaitingNowSql, ct, cap: RowCap);
                rows = WithWaitingNow(rows, now);
                var kept = rows.Where(r => !WaitExclusions.IsBenign(WaitExclusions.SqlServer, Text(r["waitType"])) && !(Text(r["waitType"]) ?? "").StartsWith("SLEEP_", StringComparison.Ordinal)).ToList();
                foreach (var row in kept)
                    row[KeyColumn] = row["waitType"];
                var counters = Counters(("waitTimeMsTotal", kept.Sum(r => Number(r["waitTimeMsTotal"]) ?? 0)));
                MarkTruncated(counters, kept.Count > RowCap);
                return DbaSection<DbaMonitorData>.Ok(Data(WaitColumns, Rows(kept.Take(RowCap)), counters));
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
                var detail = rows.GroupBy(r => Text(r["sessionId"])!).ToDictionary(g => g.Key, g => g.First());
                return BlockingSection(session, pairs, detail);
            }
            case "io":
            {
                var (rows, truncated) = await ReadAsync(session, conn, IoSql, ct, cmd => DbaSession.Param(cmd, "@cap", RowCap + 1));
                var counters = Counters();
                MarkTruncated(counters, truncated);
                return DbaSection<DbaMonitorData>.Ok(Data(IoColumns, Rows(rows), counters));
            }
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

    private static DbaSection<DbaMonitorData> Ok(Dictionary<string, double> counters) => DbaSection<DbaMonitorData>.Ok(Data([], [], counters));
}
