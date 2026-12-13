using System.Globalization;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Plans;
using BifrostQL.Dba.Probe;
using BifrostQL.Dba.Session;
using MySqlConnector;

namespace BifrostQL.Dba.Queries;

/// <summary>
/// MySQL top queries from <c>performance_schema.events_statements_summary_by_digest</c> (spec
/// 1.3, 2c): every schema's normalized statements since the server started or the table was
/// truncated, by latency, CPU (8.0.28+), rows examined, rows affected, rows sent, executions or
/// temporary tables on disk. Timers are picoseconds. A digest's plan is <c>EXPLAIN FORMAT=JSON</c>
/// of its <c>QUERY_SAMPLE_TEXT</c> in its own schema, through the one-statement guard.
/// </summary>
public sealed class MySqlQueryStats : IDbaQueryStats
{
    private const string OrderToken = "/*ORDER*/";
    private const string CpuToken = "/*CPU*/";
    private const double PicosPerMs = 1e9;

    internal const string TopSql = """
        SELECT SCHEMA_NAME, DIGEST, DIGEST_TEXT, COUNT_STAR, SUM_TIMER_WAIT, /*CPU*/, SUM_LOCK_TIME,
               SUM_ROWS_EXAMINED, SUM_ROWS_SENT, SUM_ROWS_AFFECTED, SUM_CREATED_TMP_DISK_TABLES,
               SUM_NO_INDEX_USED, SUM_SORT_ROWS, LAST_SEEN, FIRST_SEEN
        FROM performance_schema.events_statements_summary_by_digest
        WHERE DIGEST IS NOT NULL
        ORDER BY /*ORDER*/ DESC, DIGEST
        LIMIT @take
        """;

    /// <summary>
    /// When the table started, and the overflow row: once the table holds
    /// <c>performance_schema_digests_size</c> digests, every new statement is counted in one
    /// row whose DIGEST is NULL, so the list stops showing new statements.
    /// </summary>
    internal const string SinceSql = """
        SELECT MIN(FIRST_SEEN), MAX(CASE WHEN DIGEST IS NULL THEN COUNT_STAR END)
        FROM performance_schema.events_statements_summary_by_digest
        """;

    internal const string TableFullSentence =
        "The server's statement digest table is full, so statements first run after it filled are counted together and not listed.";

    internal const string TableFullRemedy = "TRUNCATE TABLE performance_schema.events_statements_summary_by_digest;";

    internal const string DetailSql = """
        SELECT SCHEMA_NAME, DIGEST_TEXT, QUERY_SAMPLE_TEXT, COUNT_STAR, SUM_TIMER_WAIT, MIN_TIMER_WAIT, MAX_TIMER_WAIT,
               /*CPU*/, SUM_LOCK_TIME, SUM_ROWS_EXAMINED, SUM_ROWS_SENT, SUM_ROWS_AFFECTED, SUM_CREATED_TMP_TABLES,
               SUM_CREATED_TMP_DISK_TABLES, SUM_SORT_ROWS, SUM_SORT_MERGE_PASSES, SUM_NO_INDEX_USED, SUM_NO_GOOD_INDEX_USED,
               SUM_SELECT_FULL_JOIN, FIRST_SEEN, LAST_SEEN
        FROM performance_schema.events_statements_summary_by_digest
        WHERE DIGEST = @digest AND SCHEMA_NAME <=> @schema
        LIMIT 1
        """;

    private static readonly IReadOnlyDictionary<string, (string Total, bool PerCall)> Orders = new Dictionary<string, (string, bool)>(StringComparer.Ordinal)
    {
        ["cpu"] = ("SUM_CPU_TIME", true),
        ["duration"] = ("SUM_TIMER_WAIT", true),
        ["reads"] = ("SUM_ROWS_EXAMINED", true),
        ["writes"] = ("SUM_ROWS_AFFECTED", true),
        ["executions"] = ("COUNT_STAR", false),
        ["rows"] = ("SUM_ROWS_SENT", true),
        ["spills"] = ("SUM_CREATED_TMP_DISK_TABLES", true),
    };

    // MySQL counts rows examined where the other engines count logical reads.
    private static readonly IReadOnlyDictionary<string, string> ShownKeys = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["reads"] = "rowsExamined",
    };

    private static readonly Dictionary<string, string> OrderLabels = new()
    {
        ["duration"] = "Latency", ["reads"] = "Rows examined", ["writes"] = "Rows affected", ["rows"] = "Rows sent", ["spills"] = "Temp tables on disk",
    };

    private static readonly DbaChoice DigestChoice = new("digest", "Statement digests (all schemas)");

    public async Task<DbaSection<DbaTopQueries>> TopQueriesAsync(DbaSession session, DbaTopQueriesRequest request, CancellationToken ct)
    {
        var sources = new List<DbaChoice>();
        if (session.Capabilities.Has(DbaCapabilityFlags.PerformanceSchema)) sources.Add(DigestChoice);
        sources.Add(TopQueryShape.RecordingChoice);
        if (request.Source == "recording")
            return await TopQueryShape.RecordedAsync(session, request, sources, ct);
        if (Refusal<DbaTopQueries>(session) is { } refused)
            return refused;

        var hasCpu = HasCpu(session);
        var orders = TopQueryShape.Orders(Orders.Keys.Where(k => hasCpu || k != "cpu"), OrderLabels);
        var partial = new List<DbaUnavailable>();
        var order = TopQueryShape.Resolve(request.OrderBy, orders, partial);
        var per = request.PerExecution;
        var (total, perCall) = Orders[order];
        var orderSql = per && perCall ? total + " / NULLIF(COUNT_STAR, 0)" : total;
        var sql = Shape(session, TopSql).Replace(OrderToken, orderSql, StringComparison.Ordinal);

        var rows = new List<DbaQueryStat>();
        var truncated = false;
        await using var conn = await session.OpenAsync(ct);
        await using (var cmd = session.Command(conn, sql))
        {
            DbaSession.Param(cmd, "@take", request.Limit + 1);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (rows.Count == request.Limit) { truncated = true; break; }
                var schema = r.IsDBNull(0) ? null : r.GetString(0);
                var execs = TopQueryShape.Dbl(r, 3);
                rows.Add(new DbaQueryStat(
                    QueryRef.Make(QueryRef.MyDigest, schema ?? "", r.GetString(1)),
                    TopQueryShape.Preview(r.IsDBNull(2) ? "" : r.GetString(2)),
                    schema,
                    new Dictionary<string, object?>
                    {
                        ["executions"] = TopQueryShape.Lng(r, 3),
                        ["durationMs"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 4) / PicosPerMs, execs, per),
                        ["cpuMs"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 5) / PicosPerMs, execs, per),
                        ["lockMs"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 6) / PicosPerMs, execs, per),
                        ["rowsExamined"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 7), execs, per),
                        ["rows"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 8), execs, per),
                        ["writes"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 9), execs, per),
                        ["spills"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 10), execs, per),
                        ["noIndexUsed"] = TopQueryShape.Lng(r, 11),
                        ["lastExecuted"] = TopQueryShape.Iso(r.IsDBNull(13) ? null : r.GetDateTime(13)),
                    }));
            }
        }
        string? since;
        await using (var cmd = session.Command(conn, SinceSql))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            await r.ReadAsync(ct);
            since = TopQueryShape.Iso(r.IsDBNull(0) ? null : r.GetDateTime(0));
            if (!r.IsDBNull(1))
                partial.Add(new DbaUnavailable(DbaReasonCode.NotApplicable,
                    TableFullSentence + " " + Convert.ToInt64(r.GetValue(1), CultureInfo.InvariantCulture).ToString("N0", CultureInfo.InvariantCulture) + " runs are in that overflow.",
                    TableFullRemedy, DbaFeatures.TopQueries));
        }

        var columns = new List<DbaColumnSpec>
        {
            TopQueryShape.Metric("executions", "Executions", DbaUnit.Count, per),
            TopQueryShape.Metric("durationMs", "Latency", DbaUnit.Milliseconds, per),
        };
        if (hasCpu) columns.Add(TopQueryShape.Metric("cpuMs", "CPU", DbaUnit.Milliseconds, per));
        columns.AddRange(
        [
            TopQueryShape.Metric("lockMs", "Lock time", DbaUnit.Milliseconds, per),
            TopQueryShape.Metric("rowsExamined", "Rows examined", DbaUnit.Count, per),
            TopQueryShape.Metric("rows", "Rows sent", DbaUnit.Count, per),
            TopQueryShape.Metric("writes", "Rows affected", DbaUnit.Count, per),
            TopQueryShape.Metric("spills", "Temp tables on disk", DbaUnit.Count, per),
            new("noIndexUsed", "Runs with no index", DbaUnit.Count),
            new("lastExecuted", "Last run", DbaUnit.Time),
        ]);
        return DbaSection<DbaTopQueries>.PartialOf(
            new DbaTopQueries(TopQueryShape.InShownOrder(rows, order, ShownKeys), columns, since, truncated, "digest", sources, orders), partial);
    }

    public async Task<DbaSection<DbaQueryDetail>> QueryDetailAsync(DbaSession session, DbaQueryDetailRequest request, CancellationToken ct)
    {
        if (QueryRef.KindOf(request.QueryRef) == QueryRef.Recorded)
            return await TopQueryShape.RecordedDetailAsync(session, request.QueryRef, ct);
        if (Refusal<DbaQueryDetail>(session) is { } refused)
            return refused;
        var parts = QueryRef.Parse(request.QueryRef, QueryRef.MyDigest);
        await using var conn = await session.OpenAsync(ct);
        await using var cmd = session.Command(conn, Shape(session, DetailSql));
        Bind(cmd, parts);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
            throw QueryRef.Gone(request.QueryRef, nameof(MySqlQueryStats));
        var execs = TopQueryShape.Dbl(r, 3);
        var sample = r.IsDBNull(2) ? null : r.GetString(2);
        var stats = new Dictionary<string, object?>
        {
            ["database"] = r.IsDBNull(0) ? null : r.GetString(0),
            ["executions"] = TopQueryShape.Lng(r, 3),
            ["durationMs"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 4) / PicosPerMs, execs, false),
            ["avgDurationMs"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 4) / PicosPerMs, execs, true),
            ["minDurationMs"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 5) / PicosPerMs, null, false),
            ["maxDurationMs"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 6) / PicosPerMs, null, false),
            ["cpuMs"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 7) / PicosPerMs, execs, false),
            ["lockMs"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 8) / PicosPerMs, execs, false),
            ["rowsExamined"] = TopQueryShape.Lng(r, 9),
            ["avgRowsExamined"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 9), execs, true),
            ["rows"] = TopQueryShape.Lng(r, 10),
            ["writes"] = TopQueryShape.Lng(r, 11),
            ["tmpTables"] = TopQueryShape.Lng(r, 12),
            ["tmpDiskTables"] = TopQueryShape.Lng(r, 13),
            ["sortRows"] = TopQueryShape.Lng(r, 14),
            ["sortMergePasses"] = TopQueryShape.Lng(r, 15),
            ["noIndexUsed"] = TopQueryShape.Lng(r, 16),
            ["noGoodIndexUsed"] = TopQueryShape.Lng(r, 17),
            ["fullJoins"] = TopQueryShape.Lng(r, 18),
            ["firstSeen"] = TopQueryShape.Iso(r.IsDBNull(19) ? null : r.GetDateTime(19)),
            ["lastExecuted"] = TopQueryShape.Iso(r.IsDBNull(20) ? null : r.GetDateTime(20)),
        };
        var text = sample ?? (r.IsDBNull(1) ? "" : r.GetString(1));
        DbaColumnSpec[] statColumns =
        [
            new("database", "Schema", DbaUnit.Text), new("executions", "Executions", DbaUnit.Count),
            new("durationMs", "Total latency", DbaUnit.Milliseconds), new("avgDurationMs", "Avg latency", DbaUnit.Milliseconds),
            new("minDurationMs", "Fastest run", DbaUnit.Milliseconds), new("maxDurationMs", "Slowest run", DbaUnit.Milliseconds),
            new("cpuMs", "CPU", DbaUnit.Milliseconds), new("lockMs", "Lock time", DbaUnit.Milliseconds),
            new("rowsExamined", "Rows examined", DbaUnit.Count), new("avgRowsExamined", "Avg rows examined", DbaUnit.Count),
            new("rows", "Rows sent", DbaUnit.Count), new("writes", "Rows affected", DbaUnit.Count),
            new("tmpTables", "Temp tables", DbaUnit.Count), new("tmpDiskTables", "Temp tables on disk", DbaUnit.Count),
            new("sortRows", "Rows sorted", DbaUnit.Count), new("sortMergePasses", "Sort merge passes", DbaUnit.Count),
            new("noIndexUsed", "Runs with no index", DbaUnit.Count), new("noGoodIndexUsed", "Runs with no good index", DbaUnit.Count),
            new("fullJoins", "Full joins", DbaUnit.Count),
            new("firstSeen", "First seen", DbaUnit.Time), new("lastExecuted", "Last run", DbaUnit.Time),
        ];
        var plans = new List<DbaPlanListItem>();
        var partial = new List<DbaUnavailable>();
        if (sample is not null)
            plans.Add(new DbaPlanListItem(QueryRef.Make(QueryRef.MyDigestPlan, parts[0], parts[1]), "Estimated plan (explains the latest sample)", null));
        else
            partial.Add(DbaUnavailable.NotApplicable(DbaFeatures.Plans, "MySQL kept no sample of this statement, so it cannot be explained."));
        return DbaSection<DbaQueryDetail>.PartialOf(new DbaQueryDetail(text, stats, statColumns, plans, null), partial);
    }

    public async Task<DbaSection<DbaPlanResult>> StoredPlanAsync(DbaSession session, string planRef, CancellationToken ct)
    {
        if (QueryRef.KindOf(planRef) == QueryRef.RecordedPlan)
            return await TopQueryShape.RecordedPlanAsync(session, planRef, ct);
        if (Refusal<DbaPlanResult>(session) is { } refused)
            return refused;
        if (PlanGate.Refusal(session, actual: false) is { } noPlans)
            return noPlans;
        var parts = QueryRef.Parse(planRef, QueryRef.MyDigestPlan);
        string? schema, sample;
        await using (var conn = await session.OpenAsync(ct))
        await using (var cmd = session.Command(conn, Shape(session, DetailSql)))
        {
            Bind(cmd, parts);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct))
                throw QueryRef.Gone(planRef, nameof(MySqlQueryStats));
            schema = r.IsDBNull(0) ? null : r.GetString(0);
            sample = r.IsDBNull(2) ? null : r.GetString(2);
        }
        if (sample is null)
            return DbaSection<DbaPlanResult>.Missing(DbaUnavailable.NotApplicable(DbaFeatures.Plans, "MySQL kept no sample of this statement, so it cannot be explained."));
        var single = Safety.DbaStatementGuard.RequireSingle(sample, session.Engine);
        // The sample ran in its own schema: explain it there (the name is the digest table's).
        await using var target = await session.OpenAsync(schema, ct);
        try
        {
            return await MySqlPlanner.ExplainOnAsync(session, target, single, actual: false, ct);
        }
        catch (MySqlException ex) when (ex.ErrorCode is MySqlErrorCode.ParseError)
        {
            return DbaSection<DbaPlanResult>.Missing(DbaUnavailable.NotApplicable(DbaFeatures.Plans,
                "This statement has no plan to show, or its sample was cut short by performance_schema_max_sql_text_length."));
        }
    }

    // ---- helpers --------------------------------------------------------------------------------

    private static bool HasCpu(DbaSession session) => VersionAtLeast(session.Capabilities.Version, 8, 0, 28);

    private static string Shape(DbaSession session, string sql) =>
        sql.Replace(CpuToken, HasCpu(session) ? "SUM_CPU_TIME" : "CAST(NULL AS UNSIGNED)", StringComparison.Ordinal);

    private static DbaSection<T>? Refusal<T>(DbaSession session)
    {
        if (session.Capabilities.Has(DbaCapabilityFlags.PerformanceSchema))
            return null;
        if (session.Capabilities.Features.TryGetValue(DbaFeatures.TopQueries, out var f) && f.Unavailable is { } why)
            return DbaSection<T>.Missing(why);
        return DbaSection<T>.Missing(new DbaUnavailable(DbaReasonCode.FeatureOff, MySqlProbe.PerformanceSchemaOff, null, DbaFeatures.TopQueries));
    }

    private static void Bind(System.Data.Common.DbCommand cmd, string[] parts)
    {
        if (parts[1].Length is 0 or > 128 || !parts[1].All(char.IsAsciiHexDigit))
            throw new ArgumentException(QueryRef.InvalidMessage);
        DbaSession.Param(cmd, "@digest", parts[1]);
        DbaSession.Param(cmd, "@schema", parts[0].Length == 0 ? null : parts[0]);
    }

    private static bool VersionAtLeast(string version, int major, int minor, int patch)
    {
        var p = version.Split('-')[0].Split('.');
        int Part(int i) => i < p.Length && int.TryParse(p[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
        return (Part(0), Part(1), Part(2)).CompareTo((major, minor, patch)) >= 0;
    }
}
