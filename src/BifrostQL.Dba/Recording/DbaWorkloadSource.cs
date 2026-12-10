using System.Globalization;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Queries;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Recording;

/// <summary>
/// The advisor's workload input (spec 2f, slice E): a recording's statements grouped by
/// fingerprint, or the engine's top queries. A correlated own/server pair counts once (the
/// server half carries the measured reads); exact aggregate deltas (pg_stat_statements, MySQL
/// digests) raise a family's execution count where sampling missed some. Families are ordered by
/// total duration, at most <see cref="MaxStatements"/>.
/// </summary>
public sealed class DbaWorkloadSource : IDbaWorkloadSource
{
    public const int MaxStatements = 500;
    public const string NoInputSentence = "Choose a recording or the top queries as the workload.";

    /// <summary>The top-query sources tried in order; the engine's own one answers, the others are not applicable.</summary>
    private static readonly string[] TopQuerySources = ["cache", "statements", "digest"];

    private readonly DbaRecorderRegistry _registry;

    public DbaWorkloadSource(DbaRecorderRegistry registry) => _registry = registry;

    /// <summary>The registry whose recordings this source reads.</summary>
    public DbaRecorderRegistry Registry => _registry;

    public async Task<DbaSection<IReadOnlyList<DbaWorkloadStatement>>> GetWorkloadAsync(DbaSession session, string? recordingId, bool topQueries, CancellationToken ct)
    {
        if (recordingId is not null)
            return DbaSection<IReadOnlyList<DbaWorkloadStatement>>.Ok(Group(_registry.Snapshot(recordingId, session.ConnectionKey)));
        if (topQueries)
            return await FromTopQueriesAsync(session, ct);
        return DbaSection<IReadOnlyList<DbaWorkloadStatement>>.Missing(DbaUnavailable.NotApplicable(DbaFeatures.Recording, NoInputSentence));
    }

    /// <summary>Groups one recording's content into statement families (pure; tested directly).</summary>
    public static IReadOnlyList<DbaWorkloadStatement> Group(DbaRecordingPollResponse recording)
    {
        var bySeq = recording.Events.ToDictionary(e => e.Seq);
        // The own half of a pair is dropped: its server half has the same statement, measured.
        var paired = new HashSet<long>();
        foreach (var e in recording.Events)
        {
            if (e.CorrelatedSeq is not { } other || !bySeq.TryGetValue(other, out var partner))
                continue;
            paired.Add(WorkloadCorrelator.IsServer(e.Source) ? partner.Seq : e.Seq);
        }

        var families = new Dictionary<string, Family>(StringComparer.Ordinal);
        foreach (var e in recording.Events)
        {
            if (paired.Contains(e.Seq) || e.Error is not null)
                continue;
            var key = e.Fingerprint ?? DbaFingerprint.Of(e.Text);
            if (!families.TryGetValue(key, out var f))
                families[key] = f = new Family(key);
            f.Add(e);
        }
        foreach (var a in recording.Aggregates)
        {
            if (!families.TryGetValue(a.Fingerprint, out var f))
                families[a.Fingerprint] = f = new Family(a.Fingerprint);
            f.Add(a);
        }
        return families.Values
            .Select(f => f.ToStatement())
            .OrderByDescending(s => s.TotalDurationUs)
            .ThenByDescending(s => s.Executions)
            .Take(MaxStatements)
            .ToArray();
    }

    private static async Task<DbaSection<IReadOnlyList<DbaWorkloadStatement>>> FromTopQueriesAsync(DbaSession session, CancellationToken ct)
    {
        DbaSection<DbaTopQueries>? last = null;
        foreach (var source in TopQuerySources)
        {
            DbaSection<DbaTopQueries> section;
            try
            {
                section = await session.Provider.QueryStats.TopQueriesAsync(
                    session, new DbaTopQueriesRequest(source, "duration", false, null, 100, null), ct);
            }
            catch (ArgumentException)
            {
                continue; // not this engine's source
            }
            last = section;
            if (section.Data is not { } data)
            {
                if (section.Unavailable?.Code is DbaReasonCode.NotApplicable)
                    continue;
                break;
            }
            var rows = data.Rows
                .Select(r => new DbaWorkloadStatement(
                    DbaFingerprint.Of(r.TextPreview),
                    r.TextPreview,
                    (long?)Number(r.Values, TopQueryShape.ExecutionsKey) ?? 1,
                    (long)Math.Round((Number(r.Values, TopQueryShape.DurationMsKey) ?? 0) * 1000m),
                    (long?)Number(r.Values, TopQueryShape.LogicalReadsKey),
                    r.Database))
                .ToArray();
            return new DbaSection<IReadOnlyList<DbaWorkloadStatement>>(section.Status, rows, null, section.Partial);
        }
        return last?.Unavailable is { } why
            ? DbaSection<IReadOnlyList<DbaWorkloadStatement>>.Missing(why)
            : DbaSection<IReadOnlyList<DbaWorkloadStatement>>.Missing(DbaUnavailable.NotApplicable(DbaFeatures.TopQueries, NoInputSentence));
    }

    // Decimal, not long: a duration of 0.4 ms is 400 µs, not 0.
    private static decimal? Number(IReadOnlyDictionary<string, object?> values, string key) =>
        values.TryGetValue(key, out var v) && v is not null && v is not string
        && decimal.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var d)
            ? d
            : null;

    private sealed class Family(string fingerprint)
    {
        private string? _text;
        private bool _textFromServer;
        private long _events;
        private long _durationUs;
        private long? _reads;
        private long? _rowsExamined;
        private long _examinedRuns;
        private bool? _noIndexUsed;
        private string? _database;
        private long _aggregateCalls;
        private long _aggregateTimeUs;

        public void Add(DbaCapturedStatement e)
        {
            _events++;
            _durationUs += e.DurationUs;
            if (e.LogicalReads is { } reads)
                _reads = (_reads ?? 0) + reads;
            _database ??= e.Database;
            if (e.RowsExamined is { } examined)
            {
                _rowsExamined = (_rowsExamined ?? 0) + examined;
                _examinedRuns++;
            }
            if (e.NoIndexUsed is { } noIndex)
                _noIndexUsed = (_noIndexUsed ?? false) || noIndex;
            // Prefer the server's text: it is what ran (and, on MySQL, carries the literals an
            // explain needs). A sp_executesql wrapper is unwrapped to the statement inside.
            var server = WorkloadCorrelator.IsServer(e.Source);
            if (_text is null || (server && !_textFromServer))
            {
                _text = server ? DbaFingerprint.Unwrap(e.Text) : e.Text;
                _textFromServer = server;
            }
        }

        public void Add(DbaAggregateDelta a)
        {
            _aggregateCalls += a.Calls;
            _aggregateTimeUs += a.TotalTimeUs;
            _database ??= a.Database;
            _text ??= a.Text;
        }

        public DbaWorkloadStatement ToStatement() => new(
            fingerprint,
            _text ?? "",
            Math.Max(_events, _aggregateCalls),
            Math.Max(_durationUs, _aggregateTimeUs),
            _reads,
            _database,
            _rowsExamined,
            _noIndexUsed,
            _examinedRuns);
    }
}
