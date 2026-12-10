using System.Globalization;

namespace BifrostQL.Dba.IndexHealth;

/// <summary>A maintenance suggestion: the action to preview and the reason shown beside it.</summary>
public sealed record HealthRecommendation(string Action, string Reason);

/// <summary>
/// The index-health thresholds (spec 2b), SSMS-equivalent defaults in one place. They are
/// always suggestions: an action opens the preview dialog and runs only on confirm.
/// </summary>
public static class HealthRules
{
    /// <summary>Below this many pages fragmentation costs nothing worth a rebuild.</summary>
    public const long MinPages = 1000;

    /// <summary>Fragmentation above this (and up to <see cref="RebuildAbovePct"/>) suggests the light action.</summary>
    public const double ReorganizeAbovePct = 5;

    /// <summary>Fragmentation above this suggests the heavy action.</summary>
    public const double RebuildAbovePct = 30;

    /// <summary>Page density below this suggests the heavy action (pages are mostly air).</summary>
    public const double MinDensityPct = 70;

    /// <summary>Usage counters younger than this make "unused" a weak claim.</summary>
    public static readonly TimeSpan ShortWindow = TimeSpan.FromDays(7);

    public const string UnusedBadge = "unused";
    public const string UnusedShortWindowBadge = "unused (short window)";

    /// <summary>
    /// The suggestion for one index or partition, or null when it needs nothing (or is too small
    /// to matter). <paramref name="lightAction"/> null means the engine has no light action, so
    /// moderate fragmentation is left alone.
    /// </summary>
    public static HealthRecommendation? Recommend(long? pages, double? fragmentationPct, double? densityPct, string? lightAction, string? heavyAction)
    {
        if (heavyAction is null || pages is null || pages < MinPages)
            return null;
        if (fragmentationPct > RebuildAbovePct)
            return new(heavyAction, $"{Pct(fragmentationPct.Value)} fragmented");
        if (densityPct < MinDensityPct)
            return new(heavyAction, $"pages {Pct(densityPct.Value)} full");
        if (fragmentationPct > ReorganizeAbovePct && lightAction is not null)
            return new(lightAction, $"{Pct(fragmentationPct.Value)} fragmented");
        return null;
    }

    /// <summary>
    /// Unused (spec 2b): never read since the counters reset, written to, and not the table's
    /// storage (a heap or a clustered index) nor a primary key, unique index or constraint.
    /// </summary>
    public static bool IsUnused(IndexInfo index, long reads, long? writes) =>
        reads == 0 && writes > 0 && !index.IsTable && !index.CoversAllColumns && !index.Primary && !index.Unique && !index.ConstraintBacking;

    /// <summary>The unused badge, weakened when the counters are younger than <see cref="ShortWindow"/>.</summary>
    public static string UnusedBadgeFor(DateTimeOffset? countersSince, DateTimeOffset now) =>
        countersSince is { } since && now - since < ShortWindow ? UnusedShortWindowBadge : UnusedBadge;

    /// <summary>Reads per write; null when nothing was written.</summary>
    public static double? ReadWriteRatio(long reads, long? writes) =>
        writes is > 0 ? Math.Round((double)reads / writes.Value, 2) : null;

    private static string Pct(double value) => value.ToString("0.#", CultureInfo.InvariantCulture) + " %";
}
