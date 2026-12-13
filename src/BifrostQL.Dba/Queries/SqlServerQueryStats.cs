using System.Data.Common;
using System.Globalization;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Plans;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Queries;

/// <summary>
/// SQL Server top queries (spec 1.1, 2c): the plan cache (<c>sys.dm_exec_query_stats</c>, every
/// database, statement slices by offset, since each plan was cached) and Query Store (the current
/// database, over the last hour, day or week, every plan of a query with a runtime series and the
/// forced-plan flag). Plans come from <c>sys.dm_exec_text_query_plan</c> and
/// <c>sys.query_store_plan</c>. Sorting is a constant expression picked from a fixed map; every
/// value is a parameter; the cap goes in the query (TOP cap+1) with its ORDER BY.
/// </summary>
public sealed class SqlServerQueryStats : IDbaQueryStats
{
    private const string OrderToken = "/*ORDER*/";
    private const string SpillsToken = "/*SPILLS*/";

    internal const string CacheTopSql = """
        SELECT TOP (@take)
            qs.plan_handle, qs.statement_start_offset, qs.statement_end_offset,
            SUBSTRING(st.text, (qs.statement_start_offset / 2) + 1,
                ((CASE qs.statement_end_offset WHEN -1 THEN DATALENGTH(st.text) ELSE qs.statement_end_offset END
                  - qs.statement_start_offset) / 2) + 1),
            DB_NAME(COALESCE(st.dbid, pdb.dbid)),
            qs.execution_count, qs.total_worker_time, qs.total_elapsed_time, qs.total_logical_reads,
            qs.total_physical_reads, qs.total_logical_writes, qs.total_rows, /*SPILLS*/,
            qs.last_execution_time, qs.creation_time
        FROM sys.dm_exec_query_stats AS qs
        CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS st
        OUTER APPLY (SELECT TOP (1) CAST(pa.value AS int) AS dbid
                     FROM sys.dm_exec_plan_attributes(qs.plan_handle) AS pa WHERE pa.attribute = 'dbid') AS pdb
        ORDER BY /*ORDER*/ DESC, qs.plan_handle, qs.statement_start_offset
        """;

    internal const string CacheDetailSql = """
        SELECT
            SUBSTRING(st.text, (qs.statement_start_offset / 2) + 1,
                ((CASE qs.statement_end_offset WHEN -1 THEN DATALENGTH(st.text) ELSE qs.statement_end_offset END
                  - qs.statement_start_offset) / 2) + 1),
            DB_NAME(COALESCE(st.dbid, pdb.dbid)),
            qs.execution_count, qs.total_worker_time, qs.total_elapsed_time, qs.total_logical_reads,
            qs.total_physical_reads, qs.total_logical_writes, qs.total_rows, /*SPILLS*/,
            qs.min_elapsed_time, qs.max_elapsed_time, qs.last_execution_time, qs.creation_time,
            CONVERT(varchar(34), qs.query_hash, 1), CONVERT(varchar(34), qs.query_plan_hash, 1)
        FROM sys.dm_exec_query_stats AS qs
        CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS st
        -- Ad hoc and prepared statements have no st.dbid; the plan's dbid names the database, as
        -- the list (CacheTopSql) reads it.
        OUTER APPLY (SELECT TOP (1) CAST(pa.value AS int) AS dbid
                     FROM sys.dm_exec_plan_attributes(qs.plan_handle) AS pa WHERE pa.attribute = 'dbid') AS pdb
        WHERE qs.plan_handle = @plan_handle AND qs.statement_start_offset = @start AND qs.statement_end_offset = @end
        """;

    internal const string CachePlanSql =
        "SELECT query_plan FROM sys.dm_exec_text_query_plan(@plan_handle, @start, @end)";

    internal const string StoreTopSql = """
        SELECT TOP (@take)
            q.query_id, qt.query_sql_text,
            SUM(rs.count_executions),
            SUM(rs.avg_cpu_time * rs.count_executions),
            SUM(rs.avg_duration * rs.count_executions),
            SUM(rs.avg_logical_io_reads * rs.count_executions),
            SUM(rs.avg_physical_io_reads * rs.count_executions),
            SUM(rs.avg_logical_io_writes * rs.count_executions),
            SUM(rs.avg_rowcount * rs.count_executions),
            MAX(rs.last_execution_time),
            COUNT(DISTINCT p.plan_id),
            MAX(CAST(p.is_forced_plan AS int)),
            MIN(i.start_time)
        FROM sys.query_store_query AS q
        JOIN sys.query_store_query_text AS qt ON qt.query_text_id = q.query_text_id
        JOIN sys.query_store_plan AS p ON p.query_id = q.query_id
        JOIN sys.query_store_runtime_stats AS rs ON rs.plan_id = p.plan_id
        JOIN sys.query_store_runtime_stats_interval AS i ON i.runtime_stats_interval_id = rs.runtime_stats_interval_id
        WHERE i.end_time >= DATEADD(HOUR, -@hours, SYSDATETIMEOFFSET())
        GROUP BY q.query_id, qt.query_sql_text
        ORDER BY /*ORDER*/ DESC, q.query_id
        """;

    internal const string StoreDetailSql = """
        SELECT qt.query_sql_text,
            SUM(rs.count_executions),
            SUM(rs.avg_cpu_time * rs.count_executions),
            SUM(rs.avg_duration * rs.count_executions),
            SUM(rs.avg_logical_io_reads * rs.count_executions),
            SUM(rs.avg_physical_io_reads * rs.count_executions),
            SUM(rs.avg_logical_io_writes * rs.count_executions),
            SUM(rs.avg_rowcount * rs.count_executions),
            MAX(rs.last_execution_time),
            CONVERT(varchar(34), q.query_hash, 1)
        FROM sys.query_store_query AS q
        JOIN sys.query_store_query_text AS qt ON qt.query_text_id = q.query_text_id
        LEFT JOIN sys.query_store_plan AS p ON p.query_id = q.query_id
        LEFT JOIN sys.query_store_runtime_stats AS rs ON rs.plan_id = p.plan_id
        WHERE q.query_id = @query_id
        GROUP BY qt.query_sql_text, q.query_hash
        """;

    internal const string StorePlansSql = """
        SELECT TOP (50) p.plan_id, CAST(p.is_forced_plan AS int), p.last_execution_time, p.count_compiles
        FROM sys.query_store_plan AS p WHERE p.query_id = @query_id ORDER BY p.plan_id
        """;

    internal const string StoreSeriesSql = """
        SELECT TOP (2000) rs.plan_id, i.start_time,
            SUM(rs.avg_duration * rs.count_executions) / NULLIF(SUM(rs.count_executions), 0)
        FROM sys.query_store_runtime_stats AS rs
        JOIN sys.query_store_plan AS p ON p.plan_id = rs.plan_id
        JOIN sys.query_store_runtime_stats_interval AS i ON i.runtime_stats_interval_id = rs.runtime_stats_interval_id
        WHERE p.query_id = @query_id
        GROUP BY rs.plan_id, i.start_time
        ORDER BY i.start_time, rs.plan_id
        """;

    internal const string StorePlanSql = "SELECT query_plan FROM sys.query_store_plan WHERE plan_id = @plan_id";

    private static readonly IReadOnlyDictionary<string, (string Total, string Execs)> CacheOrders = new Dictionary<string, (string, string)>(StringComparer.Ordinal)
    {
        ["cpu"] = ("qs.total_worker_time", "qs.execution_count"),
        ["duration"] = ("qs.total_elapsed_time", "qs.execution_count"),
        ["reads"] = ("qs.total_logical_reads", "qs.execution_count"),
        ["physicalReads"] = ("qs.total_physical_reads", "qs.execution_count"),
        ["writes"] = ("qs.total_logical_writes", "qs.execution_count"),
        ["executions"] = ("qs.execution_count", ""),
        ["rows"] = ("qs.total_rows", "qs.execution_count"),
        ["spills"] = ("qs.total_spills", "qs.execution_count"),
    };

    private static readonly IReadOnlyDictionary<string, (string Total, string Execs)> StoreOrders = new Dictionary<string, (string, string)>(StringComparer.Ordinal)
    {
        ["cpu"] = ("SUM(rs.avg_cpu_time * rs.count_executions)", "SUM(rs.count_executions)"),
        ["duration"] = ("SUM(rs.avg_duration * rs.count_executions)", "SUM(rs.count_executions)"),
        ["reads"] = ("SUM(rs.avg_logical_io_reads * rs.count_executions)", "SUM(rs.count_executions)"),
        ["physicalReads"] = ("SUM(rs.avg_physical_io_reads * rs.count_executions)", "SUM(rs.count_executions)"),
        ["writes"] = ("SUM(rs.avg_logical_io_writes * rs.count_executions)", "SUM(rs.count_executions)"),
        ["executions"] = ("SUM(rs.count_executions)", ""),
        ["rows"] = ("SUM(rs.avg_rowcount * rs.count_executions)", "SUM(rs.count_executions)"),
    };

    private static readonly DbaChoice CacheChoice = new("cache", "Plan cache (all databases)");
    private static readonly DbaChoice StoreChoice = new("querystore", "Query Store (this database)");

    public async Task<DbaSection<DbaTopQueries>> TopQueriesAsync(DbaSession session, DbaTopQueriesRequest request, CancellationToken ct)
    {
        var sources = Sources(session);
        var source = request.Source switch
        {
            "recording" => "recording",
            "querystore" => "querystore",
            _ => HasCache(session) ? "cache" : session.Capabilities.Has(DbaCapabilityFlags.QueryStoreOn) && session.Capabilities.Has(DbaCapabilityFlags.ViewDatabaseState) ? "querystore" : "cache",
        };
        return source switch
        {
            "recording" => await TopQueryShape.RecordedAsync(session, request, sources, ct),
            "querystore" => await StoreTopAsync(session, request, sources, ct),
            _ => await CacheTopAsync(session, request, sources, ct),
        };
    }

    public Task<DbaSection<DbaQueryDetail>> QueryDetailAsync(DbaSession session, DbaQueryDetailRequest request, CancellationToken ct) =>
        QueryRef.KindOf(request.QueryRef) switch
        {
            QueryRef.MsCache => CacheDetailAsync(session, request.QueryRef, ct),
            QueryRef.MsStore => StoreDetailAsync(session, request.QueryRef, ct),
            QueryRef.Recorded => TopQueryShape.RecordedDetailAsync(session, request.QueryRef, ct),
            _ => throw new ArgumentException(QueryRef.InvalidMessage),
        };

    public Task<DbaSection<DbaPlanResult>> StoredPlanAsync(DbaSession session, string planRef, CancellationToken ct) =>
        QueryRef.KindOf(planRef) switch
        {
            QueryRef.MsCachePlan => CachePlanAsync(session, planRef, ct),
            QueryRef.MsStorePlan => StorePlanAsync(session, planRef, ct),
            QueryRef.RecordedPlan => TopQueryShape.RecordedPlanAsync(session, planRef, ct),
            _ => throw new ArgumentException(QueryRef.InvalidMessage),
        };

    // ---- sources --------------------------------------------------------------------------------

    private static bool HasCache(DbaSession session) => session.Capabilities.Has(DbaCapabilityFlags.ViewServerState);

    private static List<DbaChoice> Sources(DbaSession session)
    {
        var list = new List<DbaChoice>();
        if (HasCache(session)) list.Add(CacheChoice);
        if (session.Capabilities.Has(DbaCapabilityFlags.QueryStoreOn)) list.Add(StoreChoice);
        list.Add(TopQueryShape.RecordingChoice);
        return list;
    }

    private bool HasSpills(DbaSession session) => session.Capabilities.MajorVersion >= 14;

    private string WithSpills(DbaSession session, string sql) =>
        sql.Replace(SpillsToken, HasSpills(session) ? "qs.total_spills" : "CAST(NULL AS bigint)", StringComparison.Ordinal);

    private static string Order(IReadOnlyDictionary<string, (string Total, string Execs)> map, string order, bool perExecution)
    {
        var (total, execs) = map[order];
        return perExecution && execs.Length > 0 ? total + " * 1.0 / NULLIF(" + execs + ", 0)" : total;
    }

    // ---- plan cache -----------------------------------------------------------------------------

    private async Task<DbaSection<DbaTopQueries>> CacheTopAsync(DbaSession session, DbaTopQueriesRequest request, List<DbaChoice> sources, CancellationToken ct)
    {
        if (!HasCache(session))
            return DbaSection<DbaTopQueries>.Missing(new DbaUnavailable(DbaReasonCode.Permission,
                "The plan cache needs VIEW SERVER STATE.", "GRANT VIEW SERVER STATE TO <your login>;", DbaFeatures.TopQueries));

        var orderKeys = HasSpills(session) ? CacheOrders.Keys : CacheOrders.Keys.Where(k => k != "spills");
        var orders = TopQueryShape.Orders(orderKeys, new Dictionary<string, string> { ["cpu"] = "CPU (worker time)", ["reads"] = "Logical reads (pages)" });
        var partial = new List<DbaUnavailable>();
        var order = TopQueryShape.Resolve(request.OrderBy, orders, partial);
        var per = request.PerExecution;
        var sql = WithSpills(session, CacheTopSql).Replace(OrderToken, Order(CacheOrders, order, per), StringComparison.Ordinal);

        var rows = new List<DbaQueryStat>();
        var truncated = false;
        DateTime? since = null;
        await using var conn = await session.OpenAsync(ct);
        // The cache is server-wide: a statement of a database being created or dropped right then
        // fails the read with "is in transition" (952). Run it again.
        await DbaErrorClassifier.ReadAgainAsync(async () =>
        {
            rows.Clear();
            truncated = false;
            since = null;
            await ReadCacheTopAsync();
            return true;
        }, ct);

        async Task ReadCacheTopAsync()
        {
            await using var cmd = session.Command(conn, sql);
            DbaSession.Param(cmd, "@take", request.Limit + 1);
            await using (var r = await cmd.ExecuteReaderAsync(ct))
            {
                while (await r.ReadAsync(ct))
                {
                    if (rows.Count == request.Limit) { truncated = true; break; }
                    var handle = (byte[])r.GetValue(0);
                    var start = r.GetInt32(1);
                    var end = r.GetInt32(2);
                    var text = r.IsDBNull(3) ? "" : r.GetString(3);
                    var execs = TopQueryShape.Dbl(r, 5);
                    var created = r.IsDBNull(14) ? (DateTime?)null : r.GetDateTime(14);
                    if (created is { } c && (since is null || c < since)) since = c;
                    rows.Add(new DbaQueryStat(
                        QueryRef.Make(QueryRef.MsCache, Convert.ToHexString(handle), Inv(start), Inv(end)),
                        TopQueryShape.Preview(text),
                        r.IsDBNull(4) ? null : r.GetString(4),
                        new Dictionary<string, object?>
                        {
                            ["executions"] = TopQueryShape.Lng(r, 5),
                            ["cpuMs"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 6) / 1000.0, execs, per),
                            ["durationMs"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 7) / 1000.0, execs, per),
                            ["logicalReads"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 8), execs, per),
                            ["physicalReads"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 9), execs, per),
                            ["writes"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 10), execs, per),
                            ["rows"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 11), execs, per),
                            ["spills"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 12), execs, per),
                            ["lastExecuted"] = TopQueryShape.Iso(r.IsDBNull(13) ? null : r.GetDateTime(13)),
                        }));
                }
            }
        }
        var columns = new List<DbaColumnSpec>
        {
            TopQueryShape.Metric("executions", "Executions", DbaUnit.Count, per),
            TopQueryShape.Metric("cpuMs", "CPU", DbaUnit.Milliseconds, per),
            TopQueryShape.Metric("durationMs", "Duration", DbaUnit.Milliseconds, per),
            TopQueryShape.Metric("logicalReads", "Logical reads", DbaUnit.Count, per),
            TopQueryShape.Metric("physicalReads", "Physical reads", DbaUnit.Count, per),
            TopQueryShape.Metric("writes", "Writes", DbaUnit.Count, per),
            TopQueryShape.Metric("rows", "Rows", DbaUnit.Count, per),
        };
        if (HasSpills(session)) columns.Add(TopQueryShape.Metric("spills", "Spills (pages)", DbaUnit.Count, per));
        columns.Add(new DbaColumnSpec("lastExecuted", "Last run", DbaUnit.Time));
        partial.Add(new DbaUnavailable(DbaReasonCode.NotApplicable,
            "The plan cache holds statements since their plan was cached; a restart, a recompile or memory pressure drops them.", null, DbaFeatures.TopQueries));
        return DbaSection<DbaTopQueries>.PartialOf(
            new DbaTopQueries(TopQueryShape.InShownOrder(rows, order), columns, TopQueryShape.Iso(since), truncated, "cache", sources, orders), partial);
    }

    private async Task<DbaSection<DbaQueryDetail>> CacheDetailAsync(DbaSession session, string queryRef, CancellationToken ct)
    {
        var (handle, start, end, parts) = CacheKey(queryRef, QueryRef.MsCache);
        await using var conn = await session.OpenAsync(ct);
        await using var cmd = session.Command(conn, WithSpills(session, CacheDetailSql));
        DbaSession.Param(cmd, "@plan_handle", handle);
        DbaSession.Param(cmd, "@start", start);
        DbaSession.Param(cmd, "@end", end);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
            throw QueryRef.Gone(queryRef, nameof(SqlServerQueryStats));
        var execs = TopQueryShape.Dbl(r, 2);
        var stats = new Dictionary<string, object?>
        {
            ["database"] = r.IsDBNull(1) ? null : r.GetString(1),
            ["executions"] = TopQueryShape.Lng(r, 2),
            ["cpuMs"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 3) / 1000.0, execs, false),
            ["avgCpuMs"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 3) / 1000.0, execs, true),
            ["durationMs"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 4) / 1000.0, execs, false),
            ["avgDurationMs"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 4) / 1000.0, execs, true),
            ["minDurationMs"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 10) / 1000.0, null, false),
            ["maxDurationMs"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 11) / 1000.0, null, false),
            ["logicalReads"] = TopQueryShape.Lng(r, 5),
            ["avgLogicalReads"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 5), execs, true),
            ["physicalReads"] = TopQueryShape.Lng(r, 6),
            ["writes"] = TopQueryShape.Lng(r, 7),
            ["rows"] = TopQueryShape.Lng(r, 8),
            ["avgRows"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 8), execs, true),
            ["spills"] = TopQueryShape.Lng(r, 9),
            ["lastExecuted"] = TopQueryShape.Iso(r.IsDBNull(12) ? null : r.GetDateTime(12)),
            ["cachedAt"] = TopQueryShape.Iso(r.IsDBNull(13) ? null : r.GetDateTime(13)),
            ["queryHash"] = r.IsDBNull(14) ? null : r.GetString(14),
            ["planHash"] = r.IsDBNull(15) ? null : r.GetString(15),
        };
        var text = r.IsDBNull(0) ? "" : r.GetString(0);
        return DbaSection<DbaQueryDetail>.Ok(new DbaQueryDetail(text, stats, DetailColumns(includeCache: true),
            [new DbaPlanListItem(QueryRef.Make(QueryRef.MsCachePlan, parts[0], parts[1], parts[2]), "Cached plan", null)], null));
    }

    private async Task<DbaSection<DbaPlanResult>> CachePlanAsync(DbaSession session, string planRef, CancellationToken ct)
    {
        var (handle, start, end, _) = CacheKey(planRef, QueryRef.MsCachePlan);
        await using var conn = await session.OpenAsync(ct);
        await using var cmd = session.Command(conn, CachePlanSql);
        DbaSession.Param(cmd, "@plan_handle", handle);
        DbaSession.Param(cmd, "@start", start);
        DbaSession.Param(cmd, "@end", end);
        var xml = await cmd.ExecuteScalarAsync(ct) as string;
        if (xml is null)
            throw QueryRef.Gone(planRef, nameof(SqlServerQueryStats));
        return SqlServerPlanner.Result(xml);
    }

    private static (byte[] Handle, int Start, int End, string[] Parts) CacheKey(string reference, string kind)
    {
        var parts = QueryRef.Parse(reference, kind);
        return (QueryRef.Hex(parts[0]), QueryRef.Int(parts[1]), QueryRef.Int(parts[2]), parts);
    }

    // ---- Query Store ----------------------------------------------------------------------------

    private static DbaSection<T>? StoreRefusal<T>(DbaSession session)
    {
        if (!session.Capabilities.Has(DbaCapabilityFlags.QueryStoreOn))
            return DbaSection<T>.Missing(new DbaUnavailable(DbaReasonCode.FeatureOff,
                "Query Store is off for this database. BifrostQL does not turn it on.", "ALTER DATABASE CURRENT SET QUERY_STORE = ON;", DbaFeatures.QueryStore));
        if (!session.Capabilities.Has(DbaCapabilityFlags.ViewDatabaseState))
            return DbaSection<T>.Missing(new DbaUnavailable(DbaReasonCode.Permission,
                "Query Store needs VIEW DATABASE STATE.", "GRANT VIEW DATABASE STATE TO <your login>;", DbaFeatures.QueryStore));
        return null;
    }

    private async Task<DbaSection<DbaTopQueries>> StoreTopAsync(DbaSession session, DbaTopQueriesRequest request, List<DbaChoice> sources, CancellationToken ct)
    {
        if (StoreRefusal<DbaTopQueries>(session) is { } refused)
            return refused;
        var orders = TopQueryShape.Orders(StoreOrders.Keys);
        var partial = new List<DbaUnavailable>();
        var order = TopQueryShape.Resolve(request.OrderBy, orders, partial);
        var per = request.PerExecution;
        var hours = request.Window switch { "1h" => 1, "7d" => 168, _ => 24 };

        var rows = new List<DbaQueryStat>();
        var truncated = false;
        DateTimeOffset? since = null;
        await using var conn = await session.OpenAsync(ct);
        await using var cmd = session.Command(conn, StoreTopSql.Replace(OrderToken, Order(StoreOrders, order, per), StringComparison.Ordinal));
        DbaSession.Param(cmd, "@take", request.Limit + 1);
        DbaSession.Param(cmd, "@hours", hours);
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                if (rows.Count == request.Limit) { truncated = true; break; }
                var execs = TopQueryShape.Dbl(r, 2);
                if (!r.IsDBNull(12) && r.GetFieldValue<DateTimeOffset>(12) is var s && (since is null || s < since)) since = s;
                rows.Add(new DbaQueryStat(
                    QueryRef.Make(QueryRef.MsStore, Inv(r.GetInt64(0))),
                    TopQueryShape.Preview(r.IsDBNull(1) ? "" : r.GetString(1)),
                    null,
                    new Dictionary<string, object?>
                    {
                        ["executions"] = TopQueryShape.Lng(r, 2),
                        ["cpuMs"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 3) / 1000.0, execs, per),
                        ["durationMs"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 4) / 1000.0, execs, per),
                        ["logicalReads"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 5), execs, per),
                        ["physicalReads"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 6), execs, per),
                        ["writes"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 7), execs, per),
                        ["rows"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 8), execs, per),
                        ["lastExecuted"] = TopQueryShape.Iso(r.IsDBNull(9) ? null : r.GetFieldValue<DateTimeOffset>(9)),
                        ["plans"] = TopQueryShape.Lng(r, 10),
                        ["forced"] = !r.IsDBNull(11) && r.GetInt32(11) != 0,
                    }));
            }
        }
        DbaColumnSpec[] columns =
        [
            TopQueryShape.Metric("executions", "Executions", DbaUnit.Count, per),
            TopQueryShape.Metric("cpuMs", "CPU", DbaUnit.Milliseconds, per),
            TopQueryShape.Metric("durationMs", "Duration", DbaUnit.Milliseconds, per),
            TopQueryShape.Metric("logicalReads", "Logical reads", DbaUnit.Count, per),
            TopQueryShape.Metric("physicalReads", "Physical reads", DbaUnit.Count, per),
            TopQueryShape.Metric("writes", "Writes", DbaUnit.Count, per),
            TopQueryShape.Metric("rows", "Rows", DbaUnit.Count, per),
            new("plans", "Plans", DbaUnit.Count),
            new("forced", "Forced plan", DbaUnit.Text),
            new("lastExecuted", "Last run", DbaUnit.Time),
        ];
        return DbaSection<DbaTopQueries>.PartialOf(
            new DbaTopQueries(TopQueryShape.InShownOrder(rows, order), columns, since?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture), truncated, "querystore", sources, orders), partial);
    }

    private async Task<DbaSection<DbaQueryDetail>> StoreDetailAsync(DbaSession session, string queryRef, CancellationToken ct)
    {
        if (StoreRefusal<DbaQueryDetail>(session) is { } refused)
            return refused;
        var queryId = QueryRef.Long(QueryRef.Parse(queryRef, QueryRef.MsStore)[0]);
        await using var conn = await session.OpenAsync(ct);
        string text;
        Dictionary<string, object?> stats;
        await using (var cmd = session.Command(conn, StoreDetailSql))
        {
            DbaSession.Param(cmd, "@query_id", queryId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct))
                throw QueryRef.Gone(queryRef, nameof(SqlServerQueryStats));
            text = r.IsDBNull(0) ? "" : r.GetString(0);
            var execs = TopQueryShape.Dbl(r, 1);
            stats = new Dictionary<string, object?>
            {
                ["executions"] = TopQueryShape.Lng(r, 1),
                ["cpuMs"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 2) / 1000.0, execs, false),
                ["avgCpuMs"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 2) / 1000.0, execs, true),
                ["durationMs"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 3) / 1000.0, execs, false),
                ["avgDurationMs"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 3) / 1000.0, execs, true),
                ["logicalReads"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 4), execs, false),
                ["avgLogicalReads"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 4), execs, true),
                ["physicalReads"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 5), execs, false),
                ["writes"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 6), execs, false),
                ["rows"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 7), execs, false),
                ["avgRows"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 7), execs, true),
                ["lastExecuted"] = TopQueryShape.Iso(r.IsDBNull(8) ? null : r.GetFieldValue<DateTimeOffset>(8)),
                ["queryHash"] = r.IsDBNull(9) ? null : r.GetString(9),
            };
        }

        var plans = new List<DbaPlanListItem>();
        await using (var cmd = session.Command(conn, StorePlansSql))
        {
            DbaSession.Param(cmd, "@query_id", queryId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var planId = r.GetInt64(0);
                var forced = r.GetInt32(1) != 0;
                var last = TopQueryShape.Iso(r.IsDBNull(2) ? null : r.GetFieldValue<DateTimeOffset>(2));
                plans.Add(new DbaPlanListItem(QueryRef.Make(QueryRef.MsStorePlan, Inv(planId)),
                    "Plan " + Inv(planId) + (last is null ? "" : " (last run " + last + ")"), forced));
            }
        }

        var series = new Dictionary<long, List<DbaSeriesPoint>>();
        await using (var cmd = session.Command(conn, StoreSeriesSql))
        {
            DbaSession.Param(cmd, "@query_id", queryId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (r.IsDBNull(2)) continue;
                var planId = r.GetInt64(0);
                if (!series.TryGetValue(planId, out var points)) series[planId] = points = [];
                points.Add(new DbaSeriesPoint(TopQueryShape.Iso(r.GetFieldValue<DateTimeOffset>(1))!, Math.Round(Convert.ToDouble(r.GetValue(2), CultureInfo.InvariantCulture) / 1000.0, 3)));
            }
        }
        var runtime = series.OrderBy(kv => kv.Key)
            .Select(kv => new DbaRuntimeSeries(QueryRef.Make(QueryRef.MsStorePlan, Inv(kv.Key)), "avgDurationMs", kv.Value)).ToList();
        return DbaSection<DbaQueryDetail>.Ok(new DbaQueryDetail(text, stats, DetailColumns(includeCache: false), plans, runtime));
    }

    private async Task<DbaSection<DbaPlanResult>> StorePlanAsync(DbaSession session, string planRef, CancellationToken ct)
    {
        if (StoreRefusal<DbaPlanResult>(session) is { } refused)
            return refused;
        var planId = QueryRef.Long(QueryRef.Parse(planRef, QueryRef.MsStorePlan)[0]);
        await using var conn = await session.OpenAsync(ct);
        await using var cmd = session.Command(conn, StorePlanSql);
        DbaSession.Param(cmd, "@plan_id", planId);
        var xml = await cmd.ExecuteScalarAsync(ct) as string;
        if (xml is null)
            throw QueryRef.Gone(planRef, nameof(SqlServerQueryStats));
        return SqlServerPlanner.Result(xml);
    }

    private static DbaColumnSpec[] DetailColumns(bool includeCache)
    {
        var list = new List<DbaColumnSpec>
        {
            new("database", "Database", DbaUnit.Text),
            new("executions", "Executions", DbaUnit.Count),
            new("cpuMs", "Total CPU", DbaUnit.Milliseconds), new("avgCpuMs", "Avg CPU", DbaUnit.Milliseconds),
            new("durationMs", "Total duration", DbaUnit.Milliseconds), new("avgDurationMs", "Avg duration", DbaUnit.Milliseconds),
        };
        if (includeCache)
        {
            list.Add(new("minDurationMs", "Fastest run", DbaUnit.Milliseconds));
            list.Add(new("maxDurationMs", "Slowest run", DbaUnit.Milliseconds));
        }
        list.AddRange(
        [
            new("logicalReads", "Logical reads", DbaUnit.Count), new("avgLogicalReads", "Avg logical reads", DbaUnit.Count),
            new("physicalReads", "Physical reads", DbaUnit.Count), new("writes", "Writes", DbaUnit.Count),
            new("rows", "Rows", DbaUnit.Count), new("avgRows", "Avg rows", DbaUnit.Count),
        ]);
        if (includeCache)
        {
            list.Add(new("spills", "Spills (pages)", DbaUnit.Count));
            list.Add(new("cachedAt", "Plan cached", DbaUnit.Time));
        }
        list.Add(new("lastExecuted", "Last run", DbaUnit.Time));
        list.Add(new("queryHash", "Query hash", DbaUnit.Text));
        if (includeCache) list.Add(new("planHash", "Plan hash", DbaUnit.Text));
        return [.. list];
    }

    private static string Inv(long v) => v.ToString(CultureInfo.InvariantCulture);
}
