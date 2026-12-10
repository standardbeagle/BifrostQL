using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;

namespace BifrostQL.Dba.Recording;

/// <summary>
/// Pairs bifrostui's own statements (<c>api</c>, <c>console</c>, <c>builder</c>) with the
/// <c>server</c> events that measured them (spec 2e: the raw-vs-API view). Two events pair when a
/// fingerprint of one (the batch or any statement in it, <see cref="DbaFingerprint.OfBatch"/>)
/// equals a fingerprint of the other, they finished within <see cref="Window"/> of each other,
/// and their databases agree (an event that names none matches any). Each event pairs at most
/// once, with the closest candidate in time. One instance per recording; not thread-safe (the
/// recording's own lock guards it).
/// </summary>
public sealed class WorkloadCorrelator
{
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(2);

    /// <summary>Most unpaired events remembered per side.</summary>
    public const int MaxPending = 1024;

    private readonly BifrostDbProvider _engine;
    private readonly LinkedList<Candidate> _own = new();
    private readonly LinkedList<Candidate> _server = new();

    private sealed record Candidate(long Seq, DateTimeOffset At, IReadOnlyList<string> Fingerprints, string? Database);

    public WorkloadCorrelator(BifrostDbProvider engine) => _engine = engine;

    public static bool IsServer(string source) => string.Equals(source, "server", StringComparison.Ordinal);

    /// <summary>
    /// Offers a newly recorded event; returns the seq of the event it pairs with, or null. An
    /// unpaired event is remembered for later arrivals on the other side.
    /// </summary>
    public long? Offer(DbaCapturedStatement statement, DateTimeOffset at)
    {
        var mine = new Candidate(statement.Seq, at, DbaFingerprint.OfBatch(statement.Text, _engine), statement.Database);
        var server = IsServer(statement.Source);
        var others = server ? _own : _server;
        var same = server ? _server : _own;

        Expire(others, at);
        Expire(same, at);

        LinkedListNode<Candidate>? best = null;
        var bestGap = TimeSpan.MaxValue;
        for (var node = others.First; node is not null; node = node.Next)
        {
            var c = node.Value;
            var gap = (c.At - at).Duration();
            if (gap > Window || gap >= bestGap)
                continue;
            if (!SameDatabase(c.Database, mine.Database) || !Overlap(c.Fingerprints, mine.Fingerprints))
                continue;
            best = node;
            bestGap = gap;
        }
        if (best is not null)
        {
            others.Remove(best);
            return best.Value.Seq;
        }

        same.AddLast(mine);
        while (same.Count > MaxPending)
            same.RemoveFirst();
        return null;
    }

    /// <summary>The pure pairing rule, for tests and for offline grouping.</summary>
    public static bool Matches(DbaCapturedStatement a, DateTimeOffset aAt, DbaCapturedStatement b, DateTimeOffset bAt, BifrostDbProvider engine) =>
        IsServer(a.Source) != IsServer(b.Source)
        && (aAt - bAt).Duration() <= Window
        && SameDatabase(a.Database, b.Database)
        && Overlap(DbaFingerprint.OfBatch(a.Text, engine), DbaFingerprint.OfBatch(b.Text, engine));

    private static void Expire(LinkedList<Candidate> list, DateTimeOffset now)
    {
        // Events arrive roughly in order; anything older than twice the window cannot pair.
        while (list.First is { } first && now - first.Value.At > Window + Window)
            list.RemoveFirst();
    }

    private static bool SameDatabase(string? a, string? b) =>
        a is null || b is null || string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool Overlap(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        foreach (var x in a)
        {
            foreach (var y in b)
            {
                if (string.Equals(x, y, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }
}
