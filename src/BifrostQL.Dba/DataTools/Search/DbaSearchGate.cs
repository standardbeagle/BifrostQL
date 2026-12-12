using BifrostQL.Dba.Catalog;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.DataTools.Search;

/// <summary>
/// The knobs of the whole-database search's content part. The defaults are
/// <see cref="DbaSearchRequest"/>'s constants; tests and hosts may narrow them.
/// </summary>
public sealed record DbaSearchOptions
{
    /// <summary>Above this many bytes in use, row data is searched only in the tables an <c>in:</c> names.</summary>
    public long ContentSizeLimitBytes { get; init; } = DbaSearchRequest.ContentSizeLimitBytes;

    /// <summary>The time every content statement of one search may take together.</summary>
    public TimeSpan ContentBudget { get; init; } = DbaSearchRequest.ContentBudget;

    public int ContentRowsPerTable { get; init; } = DbaSearchRequest.ContentRowsPerTable;

    public int ContentMaxHits { get; init; } = DbaSearchRequest.ContentMaxHits;

    public int ContentStatementTimeoutSeconds { get; init; } = DbaSearchRequest.ContentStatementTimeoutSeconds;

    /// <summary>How long one size measurement answers for the same connection (each keystroke is a search).</summary>
    public TimeSpan SizeCacheFor { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>The clock of the size cache and of the content budget.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;
}

/// <summary>
/// The database's size as the content gate reads it. <see cref="Bytes"/> null: unknown, with the
/// reason in <see cref="Unknown"/>. <see cref="AtLeast"/>: the space read was cut at its object
/// ceiling, so the real size is larger.
/// </summary>
public sealed record DbaDatabaseSize(long? Bytes, bool AtLeast, string? Unknown);

/// <summary>
/// Measures the connected database for the content gate with the Performance pane's own space
/// read (<see cref="IDbaCatalog.SpaceAsync"/> at the database root, the bytes in use that
/// <c>DbaSpaceBuilder</c> totals), never a second size routine, and keeps the answer per
/// connection for <see cref="DbaSearchOptions.SizeCacheFor"/>.
/// </summary>
public sealed class DbaSearchGate
{
    private readonly object _lock = new();
    private (object Key, DateTimeOffset At, DbaDatabaseSize Size)? _cached;

    public DbaSearchGate(DbaSearchOptions? options = null) => Options = options ?? new DbaSearchOptions();

    public DbaSearchOptions Options { get; }

    public async Task<DbaDatabaseSize> MeasureAsync(DbaSession session, CancellationToken ct)
    {
        var now = Options.Clock.GetUtcNow();
        lock (_lock)
        {
            if (_cached is { } c && ReferenceEquals(c.Key, session.ConnectionKey) && now - c.At < Options.SizeCacheFor)
                return c.Size;
        }
        var size = await ReadAsync(session, ct);
        lock (_lock)
            _cached = (session.ConnectionKey, now, size);
        return size;
    }

    private static async Task<DbaDatabaseSize> ReadAsync(DbaSession session, CancellationToken ct)
    {
        DbaSection<DbaSpace> space;
        try
        {
            space = await session.Provider.Catalog.SpaceAsync(session, new DbaSpaceRequest(null, 1), ct);
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or ArgumentException
            && !ct.IsCancellationRequested)
        {
            Core.Resolvers.BifrostErrorSink.Handled(nameof(DbaSearchGate), "the content gate could not read the database size.", ex);
            return new DbaDatabaseSize(null, false, "the database size could not be read");
        }
        if (space.Data is null)
            return new DbaDatabaseSize(null, false, space.Unavailable?.Sentence.TrimEnd('.') ?? "the database size could not be read");
        var cut = space.Partial.Any(p => p.Sentence == DbaSpaceKinds.TruncatedSentence);
        return new DbaDatabaseSize(space.Data.Tree.UsedBytes, cut, null);
    }
}
