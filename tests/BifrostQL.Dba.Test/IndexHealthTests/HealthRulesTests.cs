using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.IndexHealth;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.IndexHealthTests;

/// <summary>The thresholds (spec 2b) and the pure helpers behind the engine readers.</summary>
public sealed class HealthRulesTests
{
    [Theory]
    [InlineData(999L, 90.0, 20.0, null)]          // too small to matter
    [InlineData(5000L, 4.0, 95.0, null)]          // fine
    [InlineData(5000L, 12.0, 95.0, "reorganize")] // moderate: the light action
    [InlineData(5000L, 30.0, 95.0, "reorganize")] // 30 % is still moderate
    [InlineData(5000L, 30.1, 95.0, "rebuild")]    // heavy
    [InlineData(5000L, 2.0, 54.0, "rebuild")]     // mostly air
    [InlineData(5000L, null, 69.9, "rebuild")]
    [InlineData(5000L, null, null, null)]         // nothing measured
    public void Recommend_follows_the_ssms_thresholds(long pages, double? fragmentation, double? density, string? expected)
    {
        HealthRules.Recommend(pages, fragmentation, density, "reorganize", "rebuild")?.Action.Should().Be(expected);
        if (expected is null)
            HealthRules.Recommend(pages, fragmentation, density, "reorganize", "rebuild").Should().BeNull();
    }

    [Fact]
    public void Without_a_light_action_moderate_fragmentation_is_left_alone()
    {
        HealthRules.Recommend(5000, 12, 95, null, "reindex").Should().BeNull();
        HealthRules.Recommend(5000, 45, 95, null, "reindex")!.Action.Should().Be("reindex");
    }

    private static IndexInfo Index(bool unique = false, bool primary = false, bool table = false, bool covers = false) =>
        new(new DbaNodeRef("index", "i"), new DbaNodeRef("table", "t"), "s", "t", "ix", "NONCLUSTERED", [new("a")], [], [], null,
            unique, primary, primary, covers, true, table);

    [Fact]
    public void Unused_means_never_read_but_written_and_not_enforcing_anything()
    {
        HealthRules.IsUnused(Index(), 0, 5).Should().BeTrue();
        HealthRules.IsUnused(Index(), 1, 5).Should().BeFalse("it was read");
        HealthRules.IsUnused(Index(), 0, 0).Should().BeFalse("an idle index costs nothing to keep");
        HealthRules.IsUnused(Index(), 0, null).Should().BeFalse("writes are unknown");
        HealthRules.IsUnused(Index(unique: true), 0, 5).Should().BeFalse();
        HealthRules.IsUnused(Index(primary: true), 0, 5).Should().BeFalse();
        HealthRules.IsUnused(Index(table: true), 0, 5).Should().BeFalse();
        HealthRules.IsUnused(Index(covers: true), 0, 5).Should().BeFalse("a clustered index is the table");
    }

    [Fact]
    public void Counters_younger_than_seven_days_weaken_the_unused_badge()
    {
        var now = new DateTimeOffset(2026, 12, 9, 0, 0, 0, TimeSpan.Zero);
        HealthRules.UnusedBadgeFor(now.AddDays(-2), now).Should().Be(HealthRules.UnusedShortWindowBadge);
        HealthRules.UnusedBadgeFor(now.AddDays(-30), now).Should().Be(HealthRules.UnusedBadge);
        HealthRules.UnusedBadgeFor(null, now).Should().Be(HealthRules.UnusedBadge);
    }

    [Fact]
    public void A_usage_row_carries_the_unused_badge_and_the_physical_row_its_recommendation()
    {
        var index = Index();
        var style = SqlServerIndexHealth.HealthStyle;
        var none = IndexHealthAssembler.OverlapBadges(null);
        var now = DateTimeOffset.UtcNow;

        var usage = IndexHealthAssembler.UsageRow(new IndexUsage(index, 0, 0, 0, 12, null), style, none, now.AddDays(-30), now);
        usage.Values["unused"].Should().Be(true);
        usage.Values["badges"].Should().Be(HealthRules.UnusedBadge);
        usage.Values[IndexHealthAssembler.IndexKey].Should().Be("i");

        var physical = IndexHealthAssembler.PhysicalRow(new IndexPhysical(index, index.Ref, null, 8192L * 4000, 4000, 99, 54, null, "measured"), style, none);
        physical.Values["recommendedAction"].Should().Be("rebuild");
        physical.Values["recommendation"].Should().Be("Rebuild: 99 % fragmented");
        physical.Values["actions"].Should().Be("rebuild,reorganize,update-statistics");
    }

    [Fact]
    public void A_row_set_over_the_cap_is_cut_and_marked_truncated()
    {
        var rows = Enumerable.Range(0, IndexHealthAssembler.RowCap + 1).Select(i => new DbaRow(null, new Dictionary<string, object?>()));
        var set = IndexHealthAssembler.RowSet(rows);
        set.Truncated.Should().BeTrue();
        set.Rows.Should().HaveCount(IndexHealthAssembler.RowCap);
        IndexHealthAssembler.RowSet(rows.Take(3)).Truncated.Should().BeFalse();
    }

    [Theory]
    [InlineData(20000.0, 4.0, 60L, 8192, 83.0, 83.4)]   // 20k int keys: 8 B data → 20 B tuples in 59 leaf pages of 8152 B
    [InlineData(20000.0, 4.0, 600L, 8192, 8.1, 8.3)]    // the same tuples in ten times the pages: mostly air
    public void The_postgres_density_estimate_is_the_share_of_leaf_space_the_tuples_fill(double tuples, double width, long pages, int block, double low, double high)
    {
        PostgresIndexHealth.EstimateDensity(tuples, width, pages, block).Should().BeInRange(low, high);
    }

    [Fact]
    public void The_postgres_estimate_is_null_for_a_never_analyzed_table_or_an_empty_index()
    {
        PostgresIndexHealth.EstimateDensity(-1, 4, 60, 8192).Should().BeNull();
        PostgresIndexHealth.EstimateDensity(100, null, 60, 8192).Should().BeNull();
        PostgresIndexHealth.EstimateDensity(0, 4, 1, 8192).Should().BeNull();
    }

    [Fact]
    public void Sqlite_fragmentation_is_the_share_of_leaf_transitions_that_go_backwards()
    {
        var m = new SqliteIndexHealth.PageMeasure();
        m.Add(2, "internal", 100, 4096);
        foreach (var page in new long[] { 3, 4, 9, 5, 6, 10, 7 })
            m.Add(page, "leaf", 1024, 4096);
        m.Add(11, "overflow", 0, 4096);

        m.Pages.Should().Be(9);
        m.FragmentationPct.Should().BeApproximately(100.0 * 2 / 6, 0.01, "9→5 and 10→7 go backwards");
        (100.0 * m.Used / m.Measured).Should().BeApproximately(100.0 * (8 * 4096 - 100 - 7 * 1024) / (8 * 4096), 0.01);
    }

    [Theory]
    [InlineData("CREATE INDEX ix ON t (a) WHERE b IS NOT NULL", "b IS NOT NULL")]
    [InlineData("CREATE INDEX ix ON t (a)\n  where   (b > 0)", "b > 0")]
    [InlineData("CREATE INDEX \"wherever\" ON t (a)", null)]
    [InlineData(null, null)]
    public void The_sqlite_partial_filter_is_the_text_after_the_top_level_where(string? sql, string? expected)
    {
        SqliteIndexHealth.PartialFilter(sql).Should().Be(expected);
    }

    [Theory]
    [InlineData("orders", "orders")]
    [InlineData("events#p#p1", "events")]
    [InlineData("events#P#p2", "events")]
    public void A_mysql_partitions_index_stats_belong_to_its_table(string stats, string table)
    {
        MySqlIndexHealth.BaseTableName(stats).Should().Be(table);
    }
}
