using System.Data;
using System.Data.Common;
using BifrostQL.Core.Resolvers;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;
using BifrostQL.Server.Logging;

namespace BifrostQL.Dba.IndexHealth;

/// <summary>
/// The shape every engine's index health shares (spec 2b): resolve the scope, read the index
/// catalog once, then the physical, usage and overlap parts, each as its own section so a
/// missing permission greys one part rather than the view. A part the probe already knows is
/// unavailable is answered from the capabilities without a query; a permission or extension
/// error from a query becomes that part's reason (<see cref="DbaErrorClassifier"/>).
/// </summary>
public abstract class IndexHealthBase<TScope> : IDbaIndexHealth where TScope : IndexHealthScope
{
    public const string NotRequestedSentence = "Not requested.";
    public const string MissingObjectMessage = "This object no longer exists. Refresh the tree.";

    protected abstract IndexHealthStyle Style { get; }

    /// <summary>Re-resolves the client's scope ref against the catalog; a miss throws <see cref="Missing"/>.</summary>
    protected abstract Task<TScope> ResolveScopeAsync(DbaSession session, DbaNodeId? scope, CancellationToken ct);

    protected abstract Task<IReadOnlyList<IndexInfo>> IndexesAsync(DbaSession session, DbConnection conn, TScope scope, CancellationToken ct);

    protected abstract Task<DbaSection<IReadOnlyList<IndexPhysical>>> PhysicalAsync(
        DbaSession session, DbConnection conn, TScope scope, IReadOnlyList<IndexInfo> indexes, DbaScanMode mode, CancellationToken ct);

    protected abstract Task<DbaSection<UsageResult>> UsageAsync(
        DbaSession session, DbConnection conn, TScope scope, IReadOnlyList<IndexInfo> indexes, CancellationToken ct);

    public async Task<DbaIndexHealthResponse> AnalyzeAsync(DbaSession session, DbaIndexHealthRequest request, CancellationToken ct)
    {
        var id = request.Scope is null ? null : DbaNodeRefCodec.Parse(request.Scope, session.Engine);
        var scope = await ResolveScopeAsync(session, id, ct);
        await using var conn = await session.OpenAsync(scope.Database, ct);
        var indexes = await IndexesAsync(session, conn, scope, ct);
        var style = Style;

        IReadOnlyList<DbaOverlapGroup>? groups = null;
        var overlap = request.Include.Contains("overlap")
            ? DbaSection<IReadOnlyList<DbaOverlapGroup>>.Ok(groups = IndexOverlap.Find(indexes, style.SupportsInclude))
            : NotRequested<IReadOnlyList<DbaOverlapGroup>>();
        groups ??= request.Include.Contains("physical") || request.Include.Contains("usage") ? IndexOverlap.Find(indexes, style.SupportsInclude) : null;
        var badges = IndexHealthAssembler.OverlapBadges(groups);

        var physicalRaw = request.Include.Contains("physical")
            ? await Part(session, DbaFeatures.IndexHealth, () => PhysicalAsync(session, conn, scope, indexes, request.Mode, ct))
            : NotRequested<IReadOnlyList<IndexPhysical>>();
        var usageRaw = request.Include.Contains("usage")
            ? await Part(session, DbaFeatures.IndexUsage, () => UsageAsync(session, conn, scope, indexes, ct))
            : NotRequested<UsageResult>();

        var countersSince = usageRaw.Data?.CountersSince;
        var now = DateTimeOffset.UtcNow;
        var physical = Map(physicalRaw, list => IndexHealthAssembler.RowSet(list.Select(p => IndexHealthAssembler.PhysicalRow(p, style, badges))));
        var usage = Map(usageRaw, u => IndexHealthAssembler.RowSet(u.Rows.Select(r => IndexHealthAssembler.UsageRow(r, style, badges, countersSince, now))));
        var densityEstimated = physicalRaw.Data?.Any(p => p.Basis == "estimated" && p.DensityPct is not null) ?? false;

        return new DbaIndexHealthResponse(physical, usage, overlap, IndexHealthAssembler.Iso(countersSince),
            IndexHealthAssembler.Columns(style, densityEstimated));
    }

    /// <summary>Usage rows and when the counters started.</summary>
    public sealed record UsageResult(IReadOnlyList<IndexUsage> Rows, DateTimeOffset? CountersSince);

    /// <summary>The refusal for a scope ref that no longer resolves. The wire text names nothing.</summary>
    protected static Exception Missing(DbaNodeId id) =>
        BifrostErrorSink.LookupMiss(MissingObjectMessage,
            $"dba-index-health: scope {LogText.Escape(id.ToString())} did not resolve.", "DbaIndexHealth");

    protected static DbaSection<T> NotRequested<T>() =>
        DbaSection<T>.Missing(DbaUnavailable.NotApplicable(DbaFeatures.IndexHealth, NotRequestedSentence));

    /// <summary>
    /// Runs one part: answered from the capabilities when the probe found it unavailable;
    /// otherwise the query, with a permission or extension error as its reason, and the
    /// probe's partial notes carried on the section.
    /// </summary>
    private static async Task<DbaSection<T>> Part<T>(DbaSession session, string feature, Func<Task<DbaSection<T>>> run)
    {
        if (session.Capabilities.Features.TryGetValue(feature, out var known) && known.Status == DbaStatus.Unavailable && known.Unavailable is { } why)
            return DbaSection<T>.Missing(why);
        DbaSection<T> section;
        try
        {
            section = await run();
        }
        catch (Exception ex) when (DbaErrorClassifier.TryUnavailable(ex, session.Engine, feature, out var reason))
        {
            return DbaSection<T>.Missing(reason);
        }
        if (section.Data is null || known is null || known.Partial.Count == 0)
            return section;
        var partial = section.Partial.ToList();
        foreach (var note in known.Partial)
        {
            if (!partial.Any(p => p.Sentence == note.Sentence))
                partial.Add(note);
        }
        return DbaSection<T>.PartialOf(section.Data, partial);
    }

    private static DbaSection<TOut> Map<TIn, TOut>(DbaSection<TIn> section, Func<TIn, TOut> map) =>
        section.Data is { } data
            ? new DbaSection<TOut>(section.Status, map(data), section.Unavailable, section.Partial)
            : new DbaSection<TOut>(section.Status, default, section.Unavailable, section.Partial);

    // ---- small reader/parameter helpers the engines share --------------------------------

    protected static DbParameter Long(DbCommand cmd, string name, long? value)
    {
        var p = DbaSession.Param(cmd, name, value);
        p.DbType = DbType.Int64;
        return p;
    }

    protected static DbParameter Text(DbCommand cmd, string name, string? value)
    {
        var p = DbaSession.Param(cmd, name, value);
        p.DbType = DbType.String;
        return p;
    }

    protected static long? GetLong(DbDataReader r, int i) =>
        r.IsDBNull(i) ? null : Convert.ToInt64(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture);

    protected static double? GetDouble(DbDataReader r, int i)
    {
        if (r.IsDBNull(i))
            return null;
        var value = Convert.ToDouble(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture);
        return double.IsNaN(value) || double.IsInfinity(value) ? null : value;
    }

    protected static string? GetString(DbDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture);

    protected static bool GetBool(DbDataReader r, int i) =>
        !r.IsDBNull(i) && Convert.ToInt64(r.GetValue(i) is bool b ? (b ? 1 : 0) : r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture) != 0;

    protected static double? Percent(long? part, long? whole) =>
        part is null || whole is null or 0 ? null : 100.0 * part.Value / whole.Value;
}

/// <summary>A resolved scope: the database to open (null = the connection's own) and the engine's filters.</summary>
public abstract record IndexHealthScope(string? Database);
