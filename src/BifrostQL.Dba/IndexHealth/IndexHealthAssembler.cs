using System.Globalization;
using BifrostQL.Dba.Contracts;

namespace BifrostQL.Dba.IndexHealth;

/// <summary>
/// Turns one engine's catalog facts into the <c>dba-index-health</c> response (spec 2b, 3.4): the
/// physical rows with their recommendation, the usage rows with unused flags, the overlap
/// groups, and one column list. Each engine only reads its catalog; the rules, the row shape
/// and the wording live here, so the frontend renders every engine with one table.
/// </summary>
/// <remarks>
/// Row value keys (a physical row and a usage row of one index share <see cref="IndexKey"/>):
/// <c>index</c>, <c>table</c>, <c>type</c>, <c>sizeBytes</c>, <c>pages</c>, <c>fragmentationPct</c>,
/// <c>densityPct</c>, <c>ghostPct</c>, <c>seeks</c>, <c>scans</c>, <c>lookups</c>, <c>writes</c>,
/// <c>reads</c>, <c>readWriteRatio</c>, <c>lastRead</c>, <c>keyColumns</c>, <c>includeColumns</c>,
/// <c>recommendation</c>, and the machine keys <c>indexKey</c>, <c>tableId</c>, <c>partition</c>,
/// <c>recommendedAction</c>, <c>actions</c> (comma-separated), <c>badges</c> (comma-separated),
/// <c>basis</c>.
/// </remarks>
public static class IndexHealthAssembler
{
    public const string IndexKey = "indexKey";

    /// <summary>The cap on rows per section; the SQL asks for one more to know it was cut.</summary>
    public const int RowCap = 2000;

    public static IReadOnlyList<DbaColumnSpec> Columns(IndexHealthStyle style, bool densityEstimated)
    {
        var columns = new List<DbaColumnSpec>
        {
            new("index", "Index", DbaUnit.Text),
            new("table", "Table", DbaUnit.Text),
            new("type", "Type", DbaUnit.Text),
            new("sizeBytes", "Size", DbaUnit.Bytes),
            new("pages", "Pages", DbaUnit.Count),
            new("fragmentationPct", "Fragmentation", DbaUnit.Percent, style.FragmentationEstimated ? true : null),
            new("densityPct", "Page density", DbaUnit.Percent, densityEstimated ? true : null),
            new("ghostPct", style.GhostLabel, DbaUnit.Percent),
        };
        if (style.HasSeeks)
            columns.Add(new("seeks", "Seeks", DbaUnit.Count));
        columns.Add(new("scans", style.ScansLabel, DbaUnit.Count));
        if (style.HasLookups)
            columns.Add(new("lookups", "Lookups", DbaUnit.Count));
        columns.Add(new("writes", style.WritesEstimated ? "Writes (table)" : "Writes", DbaUnit.Count, style.WritesEstimated ? true : null));
        columns.Add(new("readWriteRatio", "Reads per write", DbaUnit.Count));
        columns.Add(new("lastRead", "Last read", DbaUnit.Time));
        columns.Add(new("keyColumns", "Key columns", DbaUnit.Text));
        columns.Add(new("includeColumns", "Included columns", DbaUnit.Text));
        columns.Add(new("recommendation", "Recommendation", DbaUnit.Text));
        return columns;
    }

    /// <summary>
    /// Badges per index ref id from the overlap groups: <c>duplicate</c> on the index a group would
    /// drop and <c>duplicate (keep)</c> on its twin, so both rows of a pair say they are one (only
    /// the copy carried a badge, and its twin looked healthy).
    /// </summary>
    public static IReadOnlyDictionary<string, List<string>> OverlapBadges(IReadOnlyList<DbaOverlapGroup>? groups)
    {
        var badges = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (groups is null)
            return badges;
        foreach (var group in groups)
        {
            var (badge, droppable) = group.Kind switch
            {
                IndexOverlap.ExactDuplicate => ("duplicate", group.Indexes.Take(group.Indexes.Count - 1)),
                IndexOverlap.LeftPrefix => ("redundant", group.Indexes.Take(1)),
                _ => ("overlapping", group.Indexes),
            };
            foreach (var index in droppable)
                Add(index.Id, badge);
            if (group.Kind == IndexOverlap.ExactDuplicate)
                Add(group.Indexes[^1].Id, KeptDuplicateBadge);
        }
        // A twin dropped in one group and kept in another is one to drop.
        foreach (var list in badges.Values)
            if (list.Contains("duplicate"))
                list.Remove(KeptDuplicateBadge);
        return badges;

        void Add(string id, string badge)
        {
            if (!badges.TryGetValue(id, out var list))
                badges[id] = list = [];
            if (!list.Contains(badge))
                list.Add(badge);
        }
    }

    /// <summary>The badge on the index an exact-duplicate group keeps.</summary>
    public const string KeptDuplicateBadge = "duplicate (keep)";

    public static DbaRow PhysicalRow(IndexPhysical p, IndexHealthStyle style, IReadOnlyDictionary<string, List<string>> overlapBadges)
    {
        var index = p.Index;
        var recommendation = HealthRules.Recommend(
            p.Pages, p.FragmentationPct, p.DensityPct,
            index.IsTable ? null : style.LightAction,
            index.IsTable ? style.TableAction : style.HeavyAction);
        var values = Identity(index, style, overlapBadges);
        values["sizeBytes"] = p.SizeBytes;
        values["pages"] = p.Pages;
        values["fragmentationPct"] = Round(p.FragmentationPct);
        values["densityPct"] = Round(p.DensityPct);
        values["ghostPct"] = Round(p.GhostPct);
        values["partition"] = p.Partition;
        values["basis"] = p.Basis;
        values["recommendedAction"] = recommendation?.Action;
        values["recommendation"] = recommendation is null ? null : $"{Verb(recommendation.Action)}: {recommendation.Reason}";
        return new DbaRow(p.RowRef, values);
    }

    public static DbaRow UsageRow(IndexUsage u, IndexHealthStyle style, IReadOnlyDictionary<string, List<string>> overlapBadges,
        DateTimeOffset? countersSince, DateTimeOffset now)
    {
        var index = u.Index;
        var values = Identity(index, style, overlapBadges);
        var reads = u.Reads;
        values["seeks"] = u.Seeks;
        values["scans"] = u.Scans;
        values["lookups"] = u.Lookups;
        values["writes"] = u.Writes;
        values["reads"] = reads;
        values["readWriteRatio"] = HealthRules.ReadWriteRatio(reads, u.Writes);
        values["lastRead"] = u.LastRead;
        if (HealthRules.IsUnused(index, reads, u.Writes))
        {
            var badges = (string)values["badges"]!;
            var unused = HealthRules.UnusedBadgeFor(countersSince, now);
            values["badges"] = badges.Length == 0 ? unused : unused + "," + badges;
            values["unused"] = true;
        }
        else
        {
            values["unused"] = false;
        }
        return new DbaRow(index.Ref, values);
    }

    /// <summary>The section's rows, cut at <see cref="RowCap"/> with the sentinel the SQL read.</summary>
    public static DbaRowSet RowSet(IEnumerable<DbaRow> rows)
    {
        var list = rows.Take(RowCap + 1).ToList();
        var truncated = list.Count > RowCap;
        return new DbaRowSet(truncated ? list.Take(RowCap).ToList() : list, truncated);
    }

    public static string? Iso(DateTimeOffset? at) => at?.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static string? Iso(DateTime? at) => at is null ? null : Iso(new DateTimeOffset(DateTime.SpecifyKind(at.Value, DateTimeKind.Utc)));

    /// <summary>The verb a recommendation shows (rebuild → Rebuild).</summary>
    public static string Verb(string action) => action switch
    {
        "update-statistics" => "Update statistics",
        "reindex" => "Reindex",
        _ => char.ToUpperInvariant(action[0]) + action[1..],
    };

    private static Dictionary<string, object?> Identity(IndexInfo index, IndexHealthStyle style, IReadOnlyDictionary<string, List<string>> overlapBadges)
    {
        var badges = new List<string>();
        if (overlapBadges.TryGetValue(index.Ref.Id, out var o))
            badges.AddRange(o);
        if (index.Primary) badges.Add("primary key");
        else if (index.Unique) badges.Add("unique");
        if (index.Disabled) badges.Add("disabled");
        if (index.Invalid) badges.Add("invalid");
        if (index.Filter is not null) badges.Add("filtered");
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [IndexKey] = index.Ref.Id,
            ["tableId"] = index.TableRef.Id,
            ["index"] = index.Name,
            ["table"] = index.QualifiedTable,
            ["type"] = index.Type,
            ["keyColumns"] = string.Join(", ", index.Keys.Select(k => k.ToString())),
            ["includeColumns"] = index.Includes.Count == 0 ? null : string.Join(", ", index.Includes),
            ["actions"] = string.Join(",", index.IsTable ? style.TableActions : style.IndexActions),
            ["badges"] = string.Join(",", badges),
        };
    }

    private static double? Round(double? value) => value is null || double.IsNaN(value.Value) ? null : Math.Round(value.Value, 1);
}
