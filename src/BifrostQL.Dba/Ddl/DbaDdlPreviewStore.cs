using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace BifrostQL.Dba.Ddl;

/// <summary>
/// Holds each rendered DDL plan under a single-use preview token (spec 2f): apply runs exactly
/// the stored statements, so no client SQL text ever reaches <c>dba-ddl-apply</c>. A token
/// expires after <see cref="Lifetime"/>, is consumed by its first take (success or not), and is
/// bound to the <c>ActiveConnection</c> instance it was rendered on: a take from another
/// connection, or after <see cref="Clear"/> (called on every activation), is refused.
/// </summary>
public sealed class DbaDdlPreviewStore
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>The one refusal: the token is client text and is never echoed.</summary>
    public const string ExpiredMessage = "This preview has expired or was already applied. Preview it again.";

    /// <summary>Most plans held at once; the oldest is evicted past it.</summary>
    public const int MaxEntries = 256;

    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    private sealed record Entry(DbaDdlPlan Plan, object ConnectionKey, DateTimeOffset ExpiresAt, long Order);

    private long _order;

    public DbaDdlPreviewStore(TimeProvider? clock = null) => _clock = clock ?? TimeProvider.System;

    public int Count => _entries.Count;

    /// <summary>Stores <paramref name="plan"/> for <paramref name="connectionKey"/> and returns its token.</summary>
    public string Store(DbaDdlPlan plan, object connectionKey)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(connectionKey);
        Sweep();
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        _entries[token] = new Entry(plan, connectionKey, _clock.GetUtcNow() + Lifetime, Interlocked.Increment(ref _order));
        return token;
    }

    /// <summary>
    /// Removes and returns the plan for <paramref name="token"/>. Throws the client-caused
    /// <see cref="ExpiredMessage"/> when the token is unknown, already taken, expired, or from
    /// another connection.
    /// </summary>
    public DbaDdlPlan Take(string token, object connectionKey)
    {
        if (string.IsNullOrEmpty(token) || !_entries.TryRemove(token, out var entry))
            throw new ArgumentException(ExpiredMessage);
        if (entry.ExpiresAt <= _clock.GetUtcNow() || !ReferenceEquals(entry.ConnectionKey, connectionKey))
            throw new ArgumentException(ExpiredMessage);
        return entry.Plan;
    }

    /// <summary>Forgets every plan (a connection change).</summary>
    public void Clear() => _entries.Clear();

    private void Sweep()
    {
        var now = _clock.GetUtcNow();
        foreach (var (key, entry) in _entries)
        {
            if (entry.ExpiresAt <= now)
                _entries.TryRemove(key, out _);
        }
        while (_entries.Count >= MaxEntries)
        {
            var oldest = _entries.MinBy(e => e.Value.Order);
            _entries.TryRemove(oldest.Key, out _);
        }
    }
}
