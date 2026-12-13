using System.Data.Common;
using System.Globalization;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Queries;

/// <summary>
/// What every engine's top-queries answer shares (spec 2c): the sort-order labels, the column
/// specs (totals or per-execution averages), the cap+1 truncation, the recording source (any
/// engine: what bifrostui itself ran, grouped by fingerprint) and plan lookups of a recorded
/// statement. Each engine supplies only its SQL and which orders and sources it has.
/// </summary>
internal static class TopQueryShape
{
    public const int PreviewLength = 300;

    // Value keys every engine's top-query row uses for the figures the workload source
    // (Recording/DbaWorkloadSource) reads back: executions, total duration in milliseconds
    // (fractional), and total logical reads where the engine counts them (SQL Server, PG;
    // MySQL reports rows examined instead, so its rows carry no LogicalReadsKey).
    public const string ExecutionsKey = "executions";
    public const string DurationMsKey = "durationMs";
    public const string LogicalReadsKey = "logicalReads";

    public static readonly IReadOnlyDictionary<string, string> OrderLabels = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["cpu"] = "CPU time",
        ["duration"] = "Duration",
        ["reads"] = "Logical reads",
        ["physicalReads"] = "Physical reads",
        ["writes"] = "Writes",
        ["executions"] = "Executions",
        ["rows"] = "Rows",
        ["spills"] = "Spills to disk",
    };

    public static readonly DbaChoice RecordingChoice = new("recording", "Recording (what bifrostui ran)");

    public static IReadOnlyList<DbaChoice> Orders(IEnumerable<string> keys, IReadOnlyDictionary<string, string>? relabel = null) =>
        keys.Select(k => new DbaChoice(k, relabel is not null && relabel.TryGetValue(k, out var l) ? l : OrderLabels[k])).ToList();

    /// <summary>
    /// The order to sort by: the requested one when this source has it, else duration (every
    /// source has it) with a note naming what was asked for.
    /// </summary>
    public static string Resolve(string requested, IReadOnlyCollection<DbaChoice> supported, List<DbaUnavailable> partial)
    {
        if (supported.Any(c => c.Key == requested))
            return requested;
        partial.Add(new DbaUnavailable(DbaReasonCode.NotApplicable,
            OrderLabels[requested] + " is not recorded by this source; sorted by duration.", null, DbaFeatures.TopQueries));
        return "duration";
    }

    public static DbaColumnSpec Metric(string key, string label, DbaUnit unit, bool perExecution) =>
        new(key, perExecution && key != "executions" && unit != DbaUnit.Time ? "Avg " + char.ToLowerInvariant(label[0]) + label[1..] : label, unit);

    public static string Preview(string text)
    {
        var flat = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return flat.Length <= PreviewLength ? flat : flat[..(PreviewLength - 1)] + "…";
    }

    public static string? Iso(object? value) => value switch
    {
        DateTime dt => DateTime.SpecifyKind(dt, dt.Kind == DateTimeKind.Unspecified ? DateTimeKind.Utc : dt.Kind).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        DateTimeOffset dto => dto.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        _ => null,
    };

    public static double? Dbl(DbDataReader r, int i) =>
        r.IsDBNull(i) ? null : Convert.ToDouble(r.GetValue(i), CultureInfo.InvariantCulture);

    public static long? Lng(DbDataReader r, int i) =>
        r.IsDBNull(i) ? null : Convert.ToInt64(r.GetValue(i), CultureInfo.InvariantCulture);

    /// <summary>A total, or the per-execution average, rounded for display.</summary>
    public static double? Per(double? total, double? executions, bool perExecution) =>
        total is not { } t ? null : perExecution ? (executions is > 0 ? Math.Round(t / executions.Value, 3) : null) : Math.Round(t, 3);

    /// <summary>The row value each sort order shows, where the engine names it the common way.</summary>
    public static readonly IReadOnlyDictionary<string, string> ShownKeys = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["cpu"] = "cpuMs",
        ["duration"] = DurationMsKey,
        ["reads"] = LogicalReadsKey,
        ["physicalReads"] = "physicalReads",
        ["writes"] = "writes",
        ["executions"] = ExecutionsKey,
        ["rows"] = "rows",
        ["spills"] = "spills",
    };

    /// <summary>
    /// The capped rows in the order of the value each row shows for <paramref name="order"/>
    /// (the per-execution value when the rows carry it), highest first, missing values last, ties
    /// in the server's order. The server's <c>ORDER BY ... LIMIT</c> still picks which rows make
    /// the cap; this makes the shown order agree with the shown numbers.
    /// <para>
    /// MySQL's performance_schema tables are live: a filesort over
    /// <c>events_statements_summary_by_digest</c> carries DIGEST_TEXT (LONGTEXT), so it sorts
    /// (key, row position) and re-reads each row after the sort, and a statement that ran in
    /// between returns a COUNT_STAR newer than the one it was sorted on.
    /// </para>
    /// </summary>
    public static List<DbaQueryStat> InShownOrder(IEnumerable<DbaQueryStat> rows, string order, IReadOnlyDictionary<string, string>? rekey = null)
    {
        var key = rekey is not null && rekey.TryGetValue(order, out var k) ? k : ShownKeys[order];
        // OrderBy is a stable sort: equal values keep the server's tie-break.
        return rows
            .OrderBy(r => ShownValue(r, key) is null ? 1 : 0)
            .ThenByDescending(r => ShownValue(r, key) ?? 0)
            .ToList();
    }

    private static double? ShownValue(DbaQueryStat row, string key) =>
        row.Values.TryGetValue(key, out var v) && v is not null ? Convert.ToDouble(v, CultureInfo.InvariantCulture) : null;

    // ---- the recording source (every engine) --------------------------------------------------

    public static readonly IReadOnlyList<DbaChoice> RecordingOrders = Orders(["duration", "executions", "reads"]);

    public static async Task<DbaSection<DbaTopQueries>> RecordedAsync(
        DbaSession session, DbaTopQueriesRequest request, IReadOnlyList<DbaChoice> sources, CancellationToken ct)
    {
        var workload = await session.Workload.GetWorkloadAsync(session, request.RecordingId, false, ct);
        if (workload.Data is not { } statements)
            return new DbaSection<DbaTopQueries>(workload.Status, null, workload.Unavailable, workload.Partial);

        var partial = new List<DbaUnavailable>(workload.Partial);
        var order = Resolve(request.OrderBy, RecordingOrders, partial);
        var per = request.PerExecution;
        double? SortValue(DbaWorkloadStatement s) => order switch
        {
            "executions" => s.Executions,
            "reads" => Per(s.LogicalReads, s.Executions, per),
            _ => Per(s.TotalDurationUs / 1000.0, s.Executions, per),
        };
        var sorted = statements.OrderByDescending(s => SortValue(s) ?? -1).ThenBy(s => s.Fingerprint, StringComparer.Ordinal).ToList();
        var rows = sorted.Take(request.Limit).Select(s => new DbaQueryStat(
            QueryRef.Make(QueryRef.Recorded, request.RecordingId ?? "", s.Fingerprint),
            Preview(s.Text),
            s.Database,
            new Dictionary<string, object?>
            {
                ["executions"] = s.Executions,
                ["durationMs"] = Per(s.TotalDurationUs / 1000.0, s.Executions, per),
                ["logicalReads"] = Per(s.LogicalReads, s.Executions, per),
            })).ToList();
        DbaColumnSpec[] columns =
        [
            Metric("executions", "Executions", DbaUnit.Count, per),
            Metric("durationMs", "Duration", DbaUnit.Milliseconds, per),
            Metric("logicalReads", "Logical reads", DbaUnit.Count, per),
        ];
        var top = new DbaTopQueries(rows, columns, null, sorted.Count > request.Limit, "recording", sources, RecordingOrders);
        return DbaSection<DbaTopQueries>.PartialOf(top, partial);
    }

    public static async Task<DbaSection<DbaQueryDetail>> RecordedDetailAsync(DbaSession session, string queryRef, CancellationToken ct)
    {
        var (statement, failure) = await RecordedStatementAsync(session, queryRef, QueryRef.Recorded, ct);
        if (statement is null)
            return new DbaSection<DbaQueryDetail>(failure!.Status, null, failure.Unavailable, failure.Partial);
        var parts = QueryRef.Parse(queryRef, QueryRef.Recorded);
        var stats = new Dictionary<string, object?>
        {
            ["executions"] = statement.Executions,
            ["durationMs"] = Math.Round(statement.TotalDurationUs / 1000.0, 3),
            ["avgDurationMs"] = statement.Executions > 0 ? Math.Round(statement.TotalDurationUs / 1000.0 / statement.Executions, 3) : null,
            ["logicalReads"] = statement.LogicalReads,
            ["database"] = statement.Database,
        };
        DbaColumnSpec[] statColumns =
        [
            new("executions", "Executions", DbaUnit.Count), new("durationMs", "Total duration", DbaUnit.Milliseconds),
            new("avgDurationMs", "Avg duration", DbaUnit.Milliseconds), new("logicalReads", "Logical reads", DbaUnit.Count),
            new("database", "Database", DbaUnit.Text),
        ];
        return DbaSection<DbaQueryDetail>.Ok(new DbaQueryDetail(statement.Text, stats, statColumns,
            [new DbaPlanListItem(QueryRef.Make(QueryRef.RecordedPlan, parts[0], parts[1]), "Estimated plan (explains the recorded text)", null)], null));
    }

    public static async Task<DbaSection<DbaPlanResult>> RecordedPlanAsync(DbaSession session, string planRef, CancellationToken ct)
    {
        var (statement, failure) = await RecordedStatementAsync(session, planRef, QueryRef.RecordedPlan, ct);
        if (statement is null)
            return new DbaSection<DbaPlanResult>(failure!.Status, null, failure.Unavailable, failure.Partial);
        return await ExplainTextAsync(session, statement.Text, ct);
    }

    /// <summary>
    /// The estimated plan of a statement text the server or a recording holds (never client text):
    /// through the same one-statement guard as Explain, so a stored batch is refused, not run.
    /// </summary>
    public static Task<DbaSection<DbaPlanResult>> ExplainTextAsync(DbaSession session, string text, CancellationToken ct)
    {
        var single = DbaStatementGuard.RequireSingle(text, session.Engine);
        return session.Provider.Planner.ExplainAsync(session, single, actual: false, ct);
    }

    private static async Task<(DbaWorkloadStatement? Statement, DbaSection<IReadOnlyList<DbaWorkloadStatement>>? Failure)> RecordedStatementAsync(
        DbaSession session, string reference, string kind, CancellationToken ct)
    {
        var parts = QueryRef.Parse(reference, kind);
        var workload = await session.Workload.GetWorkloadAsync(session, parts[0].Length == 0 ? null : parts[0], false, ct);
        if (workload.Data is not { } statements)
            return (null, workload);
        var hit = statements.FirstOrDefault(s => string.Equals(s.Fingerprint, parts[1], StringComparison.Ordinal));
        return hit is null ? throw QueryRef.Gone(reference, nameof(TopQueryShape)) : (hit, null);
    }
}
