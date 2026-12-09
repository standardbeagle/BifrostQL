namespace BifrostQL.Dba.Recording;

/// <summary>
/// MySQL's per-thread read position in <c>events_statements_history[_long]</c> (spec 2e). The
/// history tables keep each thread's last N statements, so a poll sees them again; a statement
/// is new when its <c>EVENT_ID</c> is past the thread's last one. <see cref="Prime"/> marks
/// what existed before the recording as read. Rows from history and history_long overlap and are
/// deduplicated here. Not thread-safe.
/// </summary>
public sealed class MySqlHistoryCursor
{
    private readonly Dictionary<long, long> _last = new();

    /// <summary>Most threads remembered; the cursor of a thread beyond it restarts (a thread id is never reused).</summary>
    public const int MaxThreads = 100_000;

    public void Prime(long threadId, long eventId)
    {
        if (!_last.TryGetValue(threadId, out var last) || eventId > last)
            _last[threadId] = eventId;
    }

    /// <summary>True (and the cursor moves) when this event has not been read yet.</summary>
    public bool Accept(long threadId, long eventId)
    {
        if (_last.TryGetValue(threadId, out var last) && eventId <= last)
            return false;
        if (_last.Count >= MaxThreads && !_last.ContainsKey(threadId))
            _last.Clear();
        _last[threadId] = eventId;
        return true;
    }

    public long LastOf(long threadId) => _last.TryGetValue(threadId, out var last) ? last : 0;
}
