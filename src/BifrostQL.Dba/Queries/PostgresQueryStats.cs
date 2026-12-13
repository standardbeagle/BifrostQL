using System.Globalization;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Plans;
using BifrostQL.Dba.Probe;
using BifrostQL.Dba.Session;
using Npgsql;

namespace BifrostQL.Dba.Queries;

/// <summary>
/// PostgreSQL top queries from <c>pg_stat_statements</c> (spec 1.2, 2c): every database's
/// normalized statements since the last reset, by execution time, buffer reads, writes, rows or
/// temp spills. PostgreSQL does not time CPU separately, so there is no CPU order. A statement's
/// plan is the generic plan of its normalized <c>$n</c> text (12+, see
/// <see cref="PostgresPlanner.GenericPlanOnAsync"/>), run on a
/// connection to that statement's database inside a read-only transaction that is rolled back.
/// Text the login may not read comes back as "hidden by the server".
/// </summary>
public sealed class PostgresQueryStats : IDbaQueryStats
{
    internal const string OrderToken = "/*ORDER*/";
    private const string TimeToken = "/*TIME*/";
    private const string TopLevelToken = "/*TOPLEVEL*/";
    public const string HiddenText = "<insufficient privilege>";
    public const string HiddenPreview = "(statement text hidden by the server)";

    /// <summary>
    /// Leads every statement the Performance pane runs against pg_stat_statements, which keeps
    /// the comment in its text, so the top-queries list leaves the pane's own reads out. The
    /// recorder's tag (<see cref="Recording.PostgresRecorder.Marker"/>) is the one home.
    /// </summary>
    public const string OwnQueryTag = Recording.PostgresRecorder.Marker;

    internal const string OwnQueryPattern = OwnQueryTag + "%";

    internal const string TopSql = OwnQueryTag + """
         SELECT s.queryid, s.dbid::bigint, s.userid::bigint, d.datname, s.query, s.calls, s./*TIME*/, s.rows,
               s.shared_blks_hit, s.shared_blks_read, s.shared_blks_dirtied, s.shared_blks_written, s.temp_blks_written,
               r.rolname
        FROM pg_stat_statements AS s
        LEFT JOIN pg_database AS d ON d.oid = s.dbid
        LEFT JOIN pg_roles AS r ON r.oid = s.userid
        WHERE s.queryid IS NOT NULL AND s.query NOT LIKE @own_tag /*TOPLEVEL*/
        ORDER BY /*ORDER*/ DESC NULLS LAST, s.queryid
        LIMIT @take
        """;

    internal const string DetailSql = OwnQueryTag + """
         SELECT s.query, d.datname, r.rolname, s.calls, s./*TIME*/, s.rows,
               s.shared_blks_hit, s.shared_blks_read, s.shared_blks_dirtied, s.shared_blks_written,
               s.temp_blks_read, s.temp_blks_written
        FROM pg_stat_statements AS s
        LEFT JOIN pg_database AS d ON d.oid = s.dbid
        LEFT JOIN pg_roles AS r ON r.oid = s.userid
        WHERE s.queryid = @queryid AND s.dbid::bigint = @dbid AND s.userid::bigint = @userid /*TOPLEVEL*/
        LIMIT 1
        """;

    internal const string SinceSql = OwnQueryTag + " SELECT stats_reset FROM pg_stat_statements_info";

    private static readonly IReadOnlyDictionary<string, (string Total, bool PerCall)> Orders = new Dictionary<string, (string, bool)>(StringComparer.Ordinal)
    {
        ["duration"] = ("s./*TIME*/", true),
        ["reads"] = ("(s.shared_blks_hit + s.shared_blks_read)", true),
        ["physicalReads"] = ("s.shared_blks_read", true),
        ["writes"] = ("(s.shared_blks_dirtied + s.shared_blks_written)", true),
        ["executions"] = ("s.calls", false),
        ["rows"] = ("s.rows", true),
        ["spills"] = ("s.temp_blks_written", true),
    };

    private static readonly IReadOnlyList<DbaChoice> OrderChoices = TopQueryShape.Orders(Orders.Keys,
        new Dictionary<string, string>
        {
            ["duration"] = "Execution time", ["reads"] = "Buffer reads (hit + read)", ["physicalReads"] = "Blocks read from disk",
            ["writes"] = "Blocks dirtied + written", ["spills"] = "Temp blocks written",
        });

    private static readonly DbaChoice StatementsChoice = new("statements", "pg_stat_statements (all databases)");

    public async Task<DbaSection<DbaTopQueries>> TopQueriesAsync(DbaSession session, DbaTopQueriesRequest request, CancellationToken ct)
    {
        var sources = new List<DbaChoice>();
        if (Loaded(session)) sources.Add(StatementsChoice);
        sources.Add(TopQueryShape.RecordingChoice);
        if (request.Source == "recording")
            return await TopQueryShape.RecordedAsync(session, request, sources, ct);
        if (Refusal<DbaTopQueries>(session) is { } refused)
            return refused;

        var partial = new List<DbaUnavailable>(Partials(session));
        if (request.OrderBy == "cpu")
            partial.Add(new DbaUnavailable(DbaReasonCode.NotApplicable, "PostgreSQL does not time CPU separately; sorted by execution time.", null, DbaFeatures.TopQueries));
        var order = request.OrderBy == "cpu" ? "duration" : TopQueryShape.Resolve(request.OrderBy, OrderChoices, partial);
        var per = request.PerExecution;
        var (total, perCall) = Orders[order];
        var orderSql = per && perCall ? total + "::float8 / NULLIF(s.calls, 0)" : total;

        var rows = new List<DbaQueryStat>();
        var truncated = false;
        string? since = null;
        await using var conn = await session.OpenAsync(ct);
        await using (var cmd = session.Command(conn, Shape(session, TopSql).Replace(OrderToken, Shape(session, orderSql), StringComparison.Ordinal)))
        {
            DbaSession.Param(cmd, "@take", request.Limit + 1);
            DbaSession.Param(cmd, "@own_tag", OwnQueryPattern);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (rows.Count == request.Limit) { truncated = true; break; }
                var calls = TopQueryShape.Dbl(r, 5);
                var text = r.IsDBNull(4) ? "" : r.GetString(4);
                rows.Add(new DbaQueryStat(
                    QueryRef.Make(QueryRef.PgStatement, Inv(r.GetInt64(0)), Inv(r.GetInt64(1)), Inv(r.GetInt64(2))),
                    text == HiddenText ? HiddenPreview : TopQueryShape.Preview(text),
                    r.IsDBNull(3) ? null : r.GetString(3),
                    new Dictionary<string, object?>
                    {
                        ["executions"] = TopQueryShape.Lng(r, 5),
                        ["durationMs"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 6), calls, per),
                        ["logicalReads"] = TopQueryShape.Per(Sum(TopQueryShape.Dbl(r, 8), TopQueryShape.Dbl(r, 9)), calls, per),
                        ["physicalReads"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 9), calls, per),
                        ["writes"] = TopQueryShape.Per(Sum(TopQueryShape.Dbl(r, 10), TopQueryShape.Dbl(r, 11)), calls, per),
                        ["rows"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 7), calls, per),
                        ["spills"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 12), calls, per),
                        ["user"] = r.IsDBNull(13) ? null : r.GetString(13),
                    }));
            }
        }
        if (session.Capabilities.MajorVersion >= 14)
        {
            await using var cmd = session.Command(conn, SinceSql);
            since = TopQueryShape.Iso(await cmd.ExecuteScalarAsync(ct));
        }
        DbaColumnSpec[] columns =
        [
            TopQueryShape.Metric("executions", "Calls", DbaUnit.Count, per),
            TopQueryShape.Metric("durationMs", "Execution time", DbaUnit.Milliseconds, per),
            TopQueryShape.Metric("logicalReads", "Buffer reads", DbaUnit.Count, per),
            TopQueryShape.Metric("physicalReads", "Blocks from disk", DbaUnit.Count, per),
            TopQueryShape.Metric("writes", "Blocks written", DbaUnit.Count, per),
            TopQueryShape.Metric("rows", "Rows", DbaUnit.Count, per),
            TopQueryShape.Metric("spills", "Temp blocks", DbaUnit.Count, per),
            new("user", "User", DbaUnit.Text),
        ];
        return DbaSection<DbaTopQueries>.PartialOf(new DbaTopQueries(TopQueryShape.InShownOrder(rows, order), columns, since, truncated, "statements", sources, OrderChoices), partial);
    }

    public async Task<DbaSection<DbaQueryDetail>> QueryDetailAsync(DbaSession session, DbaQueryDetailRequest request, CancellationToken ct)
    {
        if (QueryRef.KindOf(request.QueryRef) == QueryRef.Recorded)
            return await TopQueryShape.RecordedDetailAsync(session, request.QueryRef, ct);
        if (Refusal<DbaQueryDetail>(session) is { } refused)
            return refused;
        var parts = QueryRef.Parse(request.QueryRef, QueryRef.PgStatement);
        await using var conn = await session.OpenAsync(ct);
        await using var cmd = session.Command(conn, Shape(session, DetailSql));
        Bind(cmd, parts);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
            throw QueryRef.Gone(request.QueryRef, nameof(PostgresQueryStats));
        var text = r.IsDBNull(0) ? "" : r.GetString(0);
        var calls = TopQueryShape.Dbl(r, 3);
        var hit = TopQueryShape.Dbl(r, 6);
        var read = TopQueryShape.Dbl(r, 7);
        var stats = new Dictionary<string, object?>
        {
            ["database"] = r.IsDBNull(1) ? null : r.GetString(1),
            ["user"] = r.IsDBNull(2) ? null : r.GetString(2),
            ["executions"] = TopQueryShape.Lng(r, 3),
            ["durationMs"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 4), calls, false),
            ["avgDurationMs"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 4), calls, true),
            ["rows"] = TopQueryShape.Lng(r, 5),
            ["avgRows"] = TopQueryShape.Per(TopQueryShape.Dbl(r, 5), calls, true),
            ["sharedHit"] = TopQueryShape.Lng(r, 6),
            ["sharedRead"] = TopQueryShape.Lng(r, 7),
            ["cacheHitPct"] = hit is { } h && read is { } rd && h + rd > 0 ? Math.Round(h / (h + rd) * 100, 2) : null,
            ["sharedDirtied"] = TopQueryShape.Lng(r, 8),
            ["sharedWritten"] = TopQueryShape.Lng(r, 9),
            ["tempRead"] = TopQueryShape.Lng(r, 10),
            ["tempWritten"] = TopQueryShape.Lng(r, 11),
        };
        DbaColumnSpec[] statColumns =
        [
            new("database", "Database", DbaUnit.Text), new("user", "User", DbaUnit.Text),
            new("executions", "Calls", DbaUnit.Count),
            new("durationMs", "Total execution time", DbaUnit.Milliseconds), new("avgDurationMs", "Avg execution time", DbaUnit.Milliseconds),
            new("rows", "Rows", DbaUnit.Count), new("avgRows", "Avg rows", DbaUnit.Count),
            new("sharedHit", "Buffer hits", DbaUnit.Count), new("sharedRead", "Blocks read from disk", DbaUnit.Count),
            new("cacheHitPct", "Cache hit", DbaUnit.Percent),
            new("sharedDirtied", "Blocks dirtied", DbaUnit.Count), new("sharedWritten", "Blocks written", DbaUnit.Count),
            new("tempRead", "Temp blocks read", DbaUnit.Count), new("tempWritten", "Temp blocks written", DbaUnit.Count),
        ];
        var hidden = text == HiddenText;
        var plans = new List<DbaPlanListItem>();
        var partial = new List<DbaUnavailable>();
        if (hidden)
            partial.Add(new DbaUnavailable(DbaReasonCode.Permission, "This statement's text is hidden by the server, so it cannot be explained.", "GRANT pg_read_all_stats TO <your login>;", DbaFeatures.Plans));
        else if (session.Capabilities.MajorVersion >= 12)
            plans.Add(new DbaPlanListItem(QueryRef.Make(QueryRef.PgGenericPlan, parts[0], parts[1], parts[2]), "Generic plan (of the normalized text)", null));
        else
            partial.Add(new DbaUnavailable(DbaReasonCode.Version, "Plans of normalized statements need PostgreSQL 12 (plan_cache_mode). Paste the statement into the SQL console and press Explain.", null, DbaFeatures.Plans));
        return DbaSection<DbaQueryDetail>.PartialOf(new DbaQueryDetail(hidden ? HiddenPreview : text, stats, statColumns, plans, null), partial);
    }

    public async Task<DbaSection<DbaPlanResult>> StoredPlanAsync(DbaSession session, string planRef, CancellationToken ct)
    {
        if (QueryRef.KindOf(planRef) == QueryRef.RecordedPlan)
            return await TopQueryShape.RecordedPlanAsync(session, planRef, ct);
        if (Refusal<DbaPlanResult>(session) is { } refused)
            return refused;
        if (PlanGate.Refusal(session, actual: false) is { } noPlans)
            return noPlans;
        if (session.Capabilities.MajorVersion < 12)
            return DbaSection<DbaPlanResult>.Missing(new DbaUnavailable(DbaReasonCode.Version, "Plans of normalized statements need PostgreSQL 12 (plan_cache_mode).", null, DbaFeatures.Plans));
        var parts = QueryRef.Parse(planRef, QueryRef.PgGenericPlan);

        string text, database;
        await using (var conn = await session.OpenAsync(ct))
        await using (var cmd = session.Command(conn, Shape(session, DetailSql)))
        {
            Bind(cmd, parts);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct) || r.IsDBNull(1))
                throw QueryRef.Gone(planRef, nameof(PostgresQueryStats));
            text = r.IsDBNull(0) ? "" : r.GetString(0);
            database = r.GetString(1);
        }
        if (text == HiddenText)
            return DbaSection<DbaPlanResult>.Missing(new DbaUnavailable(DbaReasonCode.Permission, "This statement's text is hidden by the server, so it cannot be explained.", "GRANT pg_read_all_stats TO <your login>;", DbaFeatures.Plans));

        var single = Safety.DbaStatementGuard.RequireSingle(text, session.Engine);
        // The statement ran in its own database: plan it there (the name is pg_database's, by oid).
        await using var target = await session.OpenAsync(database, ct);
        try
        {
            return await PostgresPlanner.GenericPlanOnAsync(session, target, single, ct);
        }
        catch (PostgresException ex) when (ex.SqlState is "42601" or "0A000")
        {
            return DbaSection<DbaPlanResult>.Missing(DbaUnavailable.NotApplicable(DbaFeatures.Plans,
                "This statement has no plan to show: PostgreSQL explains SELECT, INSERT, UPDATE, DELETE, MERGE, VALUES and similar statements."));
        }
    }

    // ---- helpers --------------------------------------------------------------------------------

    private static bool Loaded(DbaSession session) => session.Capabilities.Has(DbaCapabilityFlags.PgStatStatementsPreloaded);

    private static DbaSection<T>? Refusal<T>(DbaSession session)
    {
        if (session.Capabilities.Has(DbaCapabilityFlags.PgStatStatementsPreloaded))
            return null;
        if (session.Capabilities.Features.TryGetValue(DbaFeatures.TopQueries, out var f) && f.Unavailable is { } why)
            return DbaSection<T>.Missing(why);
        return DbaSection<T>.Missing(new DbaUnavailable(DbaReasonCode.ExtensionMissing, "pg_stat_statements is not installed.", PostgresProbe.StatementsRemedy, DbaFeatures.TopQueries));
    }

    private static IEnumerable<DbaUnavailable> Partials(DbaSession session) =>
        session.Capabilities.Features.TryGetValue(DbaFeatures.TopQueries, out var f) ? f.Partial : [];

    internal static string Shape(DbaSession session, string sql) => sql
        .Replace(TimeToken, session.Capabilities.MajorVersion >= 13 ? "total_exec_time" : "total_time", StringComparison.Ordinal)
        .Replace(TopLevelToken, session.Capabilities.MajorVersion >= 14 ? "AND s.toplevel" : "", StringComparison.Ordinal);

    private static void Bind(System.Data.Common.DbCommand cmd, string[] parts)
    {
        DbaSession.Param(cmd, "@queryid", QueryRef.Long(parts[0]));
        DbaSession.Param(cmd, "@dbid", QueryRef.Long(parts[1]));
        DbaSession.Param(cmd, "@userid", QueryRef.Long(parts[2]));
    }

    private static double? Sum(double? a, double? b) => a is null && b is null ? null : (a ?? 0) + (b ?? 0);

    private static string Inv(long v) => v.ToString(CultureInfo.InvariantCulture);
}
