using System.Data.Common;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Monitor;

/// <summary>
/// The monitor snapshot's shape (spec 2g), shared by the four engines.
/// <para>
/// Counters: a key ending in <see cref="TotalSuffix"/> is a raw cumulative counter (the client
/// turns two samples into a rate and treats a drop as a reset); any other key is a gauge read
/// as is. Row sets that carry cumulative columns give every row a <see cref="KeyColumn"/> value so
/// the client can pair a row with its previous sample. A row set cut at its cap sets the
/// <see cref="TruncatedCounter"/> counter to 1 (cap+1 sentinel in the SQL, ORDER BY first).
/// </para>
/// </summary>
public abstract class DbaMonitorBase : IDbaMonitor
{
    public const string TotalSuffix = "Total";
    public const string KeyColumn = "key";
    public const string TruncatedCounter = "truncated";

    /// <summary>Row cap for every row set (sessions, waits, files, flows).</summary>
    public const int RowCap = 500;

    /// <summary>Statement text in a session or running-request row is cut to this many characters.</summary>
    public const int TextPreviewChars = 400;

    public const string FkFlowPart = "fkflow";

    protected abstract Task<DbaSection<DbaMonitorData>> PartAsync(DbaSession session, DbConnection conn, string part, CancellationToken ct);

    /// <summary>A section this engine cannot have (SQLite's sessions, ...). Null = the engine has it.</summary>
    protected virtual DbaUnavailable? NotApplicable(string part) => null;

    public async Task<IReadOnlyDictionary<string, DbaSection<DbaMonitorData>>> SnapshotAsync(DbaSession session, DbaMonitorRequest request, CancellationToken ct)
    {
        var parts = request.Include.Count == 0
            ? DbaMonitorRequest.Parts.Where(p => p != FkFlowPart).ToList()
            : DbaMonitorRequest.Parts.Where(request.Include.Contains).ToList();
        var result = new Dictionary<string, DbaSection<DbaMonitorData>>(StringComparer.Ordinal);
        var live = parts.Where(p => NotApplicable(p) is null).ToList();
        foreach (var part in parts)
            if (NotApplicable(part) is { } why)
                result[part] = DbaSection<DbaMonitorData>.Missing(why);
        if (live.Count == 0)
            return result;

        await using var conn = await session.OpenAsync(ct);
        foreach (var part in live)
        {
            try
            {
                result[part] = await PartAsync(session, conn, part, ct);
            }
            catch (Exception ex) when (DbaErrorClassifier.TryUnavailable(ex, session.Engine, DbaFeatures.Monitor, out var why))
            {
                // One missing permission greys one tile, never the dashboard.
                result[part] = DbaSection<DbaMonitorData>.Missing(why);
            }
        }
        return result;
    }

    /// <summary>The probe's partial notes for the monitor (e.g. "only your own session is visible").</summary>
    protected static IReadOnlyList<DbaUnavailable> ProbePartial(DbaSession session) =>
        session.Capabilities.Features.TryGetValue(DbaFeatures.Monitor, out var feature) ? feature.Partial : [];

    /// <summary>A section with the probe's partial notes and any of the part's own.</summary>
    protected static DbaSection<DbaMonitorData> Section(DbaMonitorData data, IReadOnlyList<DbaUnavailable> partial) =>
        DbaSection<DbaMonitorData>.PartialOf(data, partial);

    protected static DbaMonitorData Data(IReadOnlyList<DbaColumnSpec> columns, IReadOnlyList<DbaRow> rows, IReadOnlyDictionary<string, double>? counters = null) =>
        new(columns, rows, counters ?? new Dictionary<string, double>(StringComparer.Ordinal));

    /// <summary>
    /// Reads every row of constant <paramref name="sql"/> (with a cap+1 sentinel in it) as a
    /// dictionary keyed by the reader's column names, which the SQL aliases to the column-spec keys.
    /// </summary>
    protected static Task<(List<Dictionary<string, object?>> Rows, bool Truncated)> ReadAsync(
        DbaSession session, DbConnection conn, string sql, CancellationToken ct, Action<DbCommand>? bind = null, int cap = RowCap) =>
        // Server-wide views: a deadlock with other sessions' DDL, or a database in transition, is run again.
        DbaErrorClassifier.ReadAgainAsync(() => ReadOnceAsync(session, conn, sql, ct, bind, cap), ct);

    private static async Task<(List<Dictionary<string, object?>> Rows, bool Truncated)> ReadOnceAsync(
        DbaSession session, DbConnection conn, string sql, CancellationToken ct, Action<DbCommand>? bind, int cap)
    {
        await using var cmd = session.Command(conn, sql);
        bind?.Invoke(cmd);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<Dictionary<string, object?>>();
        var truncated = false;
        while (await r.ReadAsync(ct))
        {
            if (rows.Count == cap)
            {
                truncated = true;
                break;
            }
            var row = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (var i = 0; i < r.FieldCount; i++)
                row[r.GetName(i)] = Normalize(r.IsDBNull(i) ? null : r.GetValue(i));
            rows.Add(row);
        }
        return (rows, truncated);
    }

    /// <summary>Wire-safe values: numbers as long/double, times as ISO strings, text as is.</summary>
    internal static object? Normalize(object? value) => value switch
    {
        null => null,
        bool b => b,
        byte or short or int or long or sbyte or ushort or uint => Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture),
        ulong u => u > long.MaxValue ? (double)u : (long)u,
        decimal d => (double)d,
        float f => (double)f,
        double d => d,
        DateTime dt => DateTime.SpecifyKind(dt, dt.Kind == DateTimeKind.Unspecified ? DateTimeKind.Utc : dt.Kind).ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        DateTimeOffset dto => dto.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        TimeSpan ts => ts.TotalMilliseconds,
        string s => s,
        System.Net.IPAddress ip => ip.ToString(),
        _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture),
    };

    protected static double? Number(object? value) => value switch
    {
        null => null,
        long l => l,
        double d => d,
        string s when double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => null,
    };

    protected static string? Text(object? value) => value is null ? null : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);

    protected static List<DbaRow> Rows(IEnumerable<Dictionary<string, object?>> rows) =>
        rows.Select(row => new DbaRow(null, row)).ToList();

    protected static Dictionary<string, double> Counters(params (string Key, double? Value)[] values)
    {
        var counters = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (key, value) in values)
            if (value is { } v && !double.IsNaN(v) && !double.IsInfinity(v))
                counters[key] = v;
        return counters;
    }

    protected static void MarkTruncated(Dictionary<string, double> counters, bool truncated)
    {
        if (truncated)
            counters[TruncatedCounter] = 1;
    }

    public const string WaitingNowColumn = "waitingNow";
    public const string WaitingNowMsColumn = "waitingNowMs";

    /// <summary>The two "in progress" wait columns every cumulative-waits engine adds.</summary>
    public static readonly IReadOnlyList<DbaColumnSpec> WaitingNowColumns =
    [
        new(WaitingNowColumn, "Waiting now", DbaUnit.Count),
        new(WaitingNowMsColumn, "Longest current wait", DbaUnit.Milliseconds),
    ];

    /// <summary>
    /// Joins the waits in progress (<paramref name="now"/>: <c>waitType</c>, <c>waitingNow</c>,
    /// <c>waitingNowMs</c>) onto the cumulative wait rows. The cumulative views count a wait only
    /// when it ends, so a session blocked for 30 s adds nothing to them until it is released: the
    /// Waits tile said "Nothing is waiting." beside a live blocking chain. A wait type that is only
    /// in progress gets a row of its own, with no totals (so no rate is computed from zero).
    /// </summary>
    internal static List<Dictionary<string, object?>> WithWaitingNow(List<Dictionary<string, object?>> rows, IEnumerable<Dictionary<string, object?>> now)
    {
        var byType = rows.Where(r => Text(r.GetValueOrDefault("waitType")) is not null)
            .GroupBy(r => Text(r["waitType"])!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var w in now)
        {
            if (Text(w.GetValueOrDefault("waitType")) is not { } type || (Number(w.GetValueOrDefault(WaitingNowColumn)) ?? 0) <= 0)
                continue;
            if (!byType.TryGetValue(type, out var row))
            {
                // Same keys as the cumulative rows (null totals: it has none yet), so every reader that
                // indexes a column finds it.
                row = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var key in rows.FirstOrDefault()?.Keys ?? Enumerable.Empty<string>())
                    row[key] = null;
                foreach (var key in new[] { "waitsTotal", "waitTimeMsTotal" })
                    row.TryAdd(key, null);
                row["waitType"] = type;
                rows.Add(row);
                byType[type] = row;
            }
            row[WaitingNowColumn] = Normalize(w[WaitingNowColumn]);
            row[WaitingNowMsColumn] = Normalize(w.GetValueOrDefault(WaitingNowMsColumn));
        }
        // In-progress waits first: they are what the tile exists to show.
        return rows.OrderByDescending(r => Number(r.GetValueOrDefault(WaitingNowColumn)) ?? 0).ToList();
    }

    /// <summary>A section of session rows with active / idle / idle-in-transaction / blocked counts.</summary>
    protected static DbaSection<DbaMonitorData> SessionSection(
        DbaSession session, IReadOnlyList<DbaColumnSpec> columns, List<Dictionary<string, object?>> rows, bool truncated)
    {
        var counters = Counters(
            ("sessions", rows.Count),
            ("active", rows.Count(r => Text(r.GetValueOrDefault("state")) == SessionStates.Active)),
            ("idle", rows.Count(r => Text(r.GetValueOrDefault("state")) == SessionStates.Idle)),
            ("idleInTransaction", rows.Count(r => Text(r.GetValueOrDefault("state")) == SessionStates.IdleInTransaction)),
            ("blocked", rows.Count(r => r.GetValueOrDefault("blockedBy") is not null)));
        MarkTruncated(counters, truncated);
        return Section(Data(columns, Rows(rows), counters), ProbePartial(session));
    }

    /// <summary>Builds the blocking section from (session, blocked-by) pairs and per-session detail.</summary>
    protected static DbaSection<DbaMonitorData> BlockingSection(
        DbaSession session, IEnumerable<(string Session, string Blocker)> pairs, IReadOnlyDictionary<string, Dictionary<string, object?>> detail)
    {
        var chain = BlockingChain.Build(pairs);
        var rows = new List<DbaRow>();
        foreach (var node in chain.Nodes)
        {
            var values = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["sessionId"] = node.Session,
                ["blockedBy"] = node.BlockedBy,
                ["depth"] = (long)node.Depth,
                ["head"] = node.IsHead,
                ["headBlocker"] = node.Head,
                ["inCycle"] = node.InCycle,
                ["blockedCount"] = (long)node.BlockedCount,
            };
            if (detail.TryGetValue(node.Session, out var info))
                foreach (var (key, value) in info)
                    values.TryAdd(key, value);
            rows.Add(new DbaRow(null, values));
        }
        var counters = Counters(
            ("blocked", chain.Nodes.Count(n => n.BlockedBy is not null)),
            ("headBlockers", chain.Nodes.Count(n => n.IsHead)),
            ("deadlock", chain.HasCycle ? 1 : 0));
        return Section(Data(BlockingColumns, rows, counters), ProbePartial(session));
    }

    public static readonly IReadOnlyList<DbaColumnSpec> BlockingColumns =
    [
        new("sessionId", "Session", DbaUnit.Text),
        new("blockedBy", "Blocked by", DbaUnit.Text),
        new("headBlocker", "Head blocker", DbaUnit.Text),
        new("blockedCount", "Sessions waiting on it", DbaUnit.Count),
        new("login", "Login", DbaUnit.Text),
        new("program", "Program", DbaUnit.Text),
        new("database", "Database", DbaUnit.Text),
        new("state", "State", DbaUnit.Text),
        new("waitType", "Wait", DbaUnit.Text),
        new("waitMs", "Waiting", DbaUnit.Milliseconds),
        new("statement", "Last statement", DbaUnit.Text),
    ];

    public static readonly IReadOnlyList<DbaColumnSpec> FkFlowColumns =
    [
        new("parentSchema", "Parent schema", DbaUnit.Text),
        new("parentTable", "Parent table", DbaUnit.Text),
        new("childSchema", "Child schema", DbaUnit.Text),
        new("childTable", "Child table", DbaUnit.Text),
        new("childRows", "Child rows", DbaUnit.Count, Estimated: true),
    ];

    /// <summary>One FK flow row per (parent, child) pair; the client drops self-references and cycles (flows.ts).</summary>
    protected static DbaSection<DbaMonitorData> FkFlowSection(List<Dictionary<string, object?>> rows, bool truncated, IReadOnlyList<DbaUnavailable>? partial = null)
    {
        foreach (var row in rows)
            row[KeyColumn] = $"{Text(row.GetValueOrDefault("parentSchema"))}.{Text(row.GetValueOrDefault("parentTable"))}>{Text(row.GetValueOrDefault("childSchema"))}.{Text(row.GetValueOrDefault("childTable"))}";
        var counters = Counters(("edges", rows.Count));
        MarkTruncated(counters, truncated);
        return Section(Data(FkFlowColumns, Rows(rows), counters), partial ?? []);
    }
}

/// <summary>The session states every engine maps onto (the Sessions tile's counts).</summary>
public static class SessionStates
{
    public const string Active = "active";
    public const string Idle = "idle";
    public const string IdleInTransaction = "idle in transaction";
}
