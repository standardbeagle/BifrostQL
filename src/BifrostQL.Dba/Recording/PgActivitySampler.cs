namespace BifrostQL.Dba.Recording;

/// <summary>One <c>pg_stat_activity</c> row as the sampler sees it.</summary>
public sealed record PgActivityRow(
    int Pid,
    string? Database,
    string? User,
    string? App,
    string? State,
    DateTimeOffset? QueryStart,
    DateTimeOffset? StateChange,
    string? Query,
    DateTimeOffset SampledAt);

/// <summary>A statement the sampler saw finish. <see cref="Exact"/> false: its end was not observed, the duration is a lower bound.</summary>
public sealed record PgFinishedStatement(PgActivityRow Row, DateTimeOffset EndedAt, TimeSpan Duration, bool Exact);

/// <summary>
/// The Postgres sampling state machine (spec 2e). Postgres keeps no statement history, only each
/// backend's current (or last) statement with its <c>query_start</c> and <c>state_change</c>, so
/// each sample is diffed against the last:
/// <list type="bullet">
/// <item>a backend that is idle with a <c>query_start</c> not yet reported finished a statement:
/// duration = <c>state_change − query_start</c> (exact). That includes statements that began and
/// ended between two samples, as long as the backend ran nothing else meanwhile;</item>
/// <item>a backend that is active with a new <c>query_start</c> while an older one was being
/// watched: the older one ended unobserved; its duration is a lower bound (last seen active);</item>
/// <item>a backend that vanished while active: the same lower bound.</item>
/// </list>
/// The first sample only primes: what backends ran before the recording is never reported.
/// Statements shorter than the interval that are followed by another statement on the same
/// backend before the next sample are missed; the UI says so. Not thread-safe.
/// </summary>
public sealed class PgActivitySampler
{
    private sealed record Watch(PgActivityRow Row, DateTimeOffset LastSeenActive);

    private readonly Dictionary<int, Watch> _active = new();
    private readonly Dictionary<int, DateTimeOffset> _reported = new();
    private readonly Dictionary<int, int> _missed = new();
    private bool _primed;

    /// <summary>
    /// Samples a backend may be missing from before its "already reported" mark is forgotten. A
    /// mark dropped on the first miss re-reported the statement when the backend came back with
    /// the same query_start; keeping it costs one entry per departed backend for this long.
    /// </summary>
    public const int ForgetAfterMissedSamples = 50;

    public IReadOnlyList<PgFinishedStatement> Sample(IReadOnlyList<PgActivityRow> rows)
    {
        var finished = new List<PgFinishedStatement>();
        var seen = new HashSet<int>();
        foreach (var row in rows)
        {
            seen.Add(row.Pid);
            if (row.QueryStart is not { } start || string.IsNullOrWhiteSpace(row.Query))
                continue;

            if (IsActive(row.State))
            {
                if (_active.TryGetValue(row.Pid, out var watched) && watched.Row.QueryStart != start)
                    ReportUnobserved(watched, finished);
                _active[row.Pid] = new Watch(row, row.SampledAt);
                continue;
            }

            // Not active: its query_start / state_change describe the last statement it ran.
            if (!_primed)
            {
                _reported[row.Pid] = start;
                continue;
            }
            if (_active.TryGetValue(row.Pid, out var was) && was.Row.QueryStart != start)
                ReportUnobserved(was, finished);
            _active.Remove(row.Pid);
            if (_reported.TryGetValue(row.Pid, out var last) && last == start)
                continue;
            _reported[row.Pid] = start;
            var end = row.StateChange is { } sc && sc >= start ? sc : row.SampledAt;
            finished.Add(new PgFinishedStatement(row, end, end - start, row.StateChange is not null));
        }

        foreach (var pid in _active.Keys.Where(p => !seen.Contains(p)).ToArray())
        {
            ReportUnobserved(_active[pid], finished);
            _active.Remove(pid);
        }
        foreach (var pid in _reported.Keys.ToArray())
        {
            if (seen.Contains(pid))
            {
                _missed.Remove(pid);
                continue;
            }
            var missed = _missed.GetValueOrDefault(pid) + 1;
            if (missed < ForgetAfterMissedSamples)
            {
                _missed[pid] = missed;
                continue;
            }
            _reported.Remove(pid);
            _missed.Remove(pid);
        }

        _primed = true;
        return finished;
    }

    private void ReportUnobserved(Watch watched, List<PgFinishedStatement> finished)
    {
        var start = watched.Row.QueryStart!.Value;
        if (_reported.TryGetValue(watched.Row.Pid, out var last) && last == start)
            return;
        _reported[watched.Row.Pid] = start;
        var duration = watched.LastSeenActive - start;
        finished.Add(new PgFinishedStatement(watched.Row, watched.LastSeenActive, duration < TimeSpan.Zero ? TimeSpan.Zero : duration, false));
    }

    private static bool IsActive(string? state) =>
        string.Equals(state, "active", StringComparison.Ordinal) || string.Equals(state, "fastpath function call", StringComparison.Ordinal);
}
