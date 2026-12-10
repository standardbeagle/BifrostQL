using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using BifrostQL.Dba.Contracts;

namespace BifrostQL.Dba.Advisor;

/// <summary>
/// The suggestions the advisor last handed out, per connection (spec 2f): <c>dba-ddl-preview
/// {action: 'create-index', suggestionId}</c> renders from the stored suggestion, never from
/// client-sent column lists, and the renderer still re-reads every name from the catalog. Entries
/// are keyed by the <c>ActiveConnection</c> instance (weakly), so a connection change orphans them;
/// each connection keeps at most <see cref="MaxPerConnection"/>, oldest dropped first.
/// </summary>
public static class DbaSuggestionStore
{
    public const int MaxPerConnection = 500;

    public const string UnknownMessage = "This suggestion is no longer available. Analyze again, then preview it.";

    /// <summary>What create-index needs from a suggestion.</summary>
    public sealed record Stored(DbaNodeRef Table, string IndexName, IReadOnlyList<DbaIndexKeyColumn> Keys, IReadOnlyList<string> Includes, DbaIndexFilter? Filter, bool ReadMostly, long EstSizeBytes, string BuildClass);

    private sealed class Bucket
    {
        public readonly ConcurrentDictionary<string, (Stored Value, long Order)> Items = new(StringComparer.Ordinal);
        public long Order;
    }

    private static readonly ConditionalWeakTable<object, Bucket> Buckets = new();

    public static void Remember(object connectionKey, IEnumerable<DbaIndexSuggestion> suggestions, bool readMostly)
    {
        var bucket = Buckets.GetValue(connectionKey, _ => new Bucket());
        foreach (var s in suggestions)
        {
            var stored = new Stored(s.Table, s.IndexName, s.KeyColumns, s.IncludeColumns, s.Filter, readMostly, s.Cost.EstSizeBytes, s.Cost.BuildClass);
            bucket.Items[s.Id] = (stored, Interlocked.Increment(ref bucket.Order));
        }
        while (bucket.Items.Count > MaxPerConnection)
        {
            var oldest = bucket.Items.MinBy(e => e.Value.Order);
            bucket.Items.TryRemove(oldest.Key, out _);
        }
    }

    /// <summary>The stored suggestion; the client-caused refusal when it is unknown on this connection.</summary>
    public static Stored Get(object connectionKey, string? suggestionId)
    {
        if (suggestionId is null || !Buckets.TryGetValue(connectionKey, out var bucket) || !bucket.Items.TryGetValue(suggestionId, out var entry))
            throw new ArgumentException(UnknownMessage);
        return entry.Value;
    }
}
