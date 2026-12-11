using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.IndexHealth;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.IndexHealthTests;

/// <summary>The one home of the duplicate/overlap rules (spec 2b), over hand-built key lists.</summary>
public sealed class IndexOverlapTests
{
    private static readonly DbaNodeRef Table = new(DbaNodeKinds.Table, "t");

    private static IndexInfo Ix(string name, string[] keys, string[]? includes = null, bool unique = false, string? filter = null,
        string[]? suffix = null, string type = "NONCLUSTERED", bool covers = false, bool primary = false, bool comparable = true) =>
        new(new DbaNodeRef(DbaNodeKinds.Index, "t:" + name), Table, "dbo", "orders", name, type,
            keys.Select(k => k.EndsWith(" DESC", StringComparison.Ordinal) ? new IndexKeyColumn(k[..^5], true) : new IndexKeyColumn(k)).ToList(),
            includes ?? [], suffix ?? [], filter, unique, primary, primary, covers, comparable);

    private static IReadOnlyList<DbaOverlapGroup> Find(bool include, params IndexInfo[] indexes) => IndexOverlap.Find(indexes, include);

    [Fact]
    public void Same_keys_includes_and_filter_are_an_exact_duplicate_and_the_copy_is_the_one_to_drop()
    {
        var groups = Find(true, Ix("ix_a", ["customer_id"]), Ix("ix_a_dup", ["customer_id"]));

        groups.Should().ContainSingle();
        groups[0].Kind.Should().Be(IndexOverlap.ExactDuplicate);
        groups[0].IndexNames.Should().Equal("ix_a_dup", "ix_a");
        groups[0].Suggestion.Should().Contain("Drop ix_a_dup");
    }

    [Fact]
    public void A_different_direction_include_set_filter_or_uniqueness_is_not_a_duplicate()
    {
        Find(true, Ix("a", ["x"]), Ix("b", ["x DESC"])).Should().NotContain(g => g.Kind == IndexOverlap.ExactDuplicate);
        Find(true, Ix("a", ["x"], ["y"]), Ix("b", ["x"], ["z"])).Should().NotContain(g => g.Kind == IndexOverlap.ExactDuplicate);
        Find(true, Ix("a", ["x"], filter: "([y] IS NOT NULL)"), Ix("b", ["x"])).Should().BeEmpty();
        Find(true, Ix("a", ["x"], unique: true), Ix("b", ["x"], unique: true, filter: "x > 0")).Should().BeEmpty();
    }

    [Fact]
    public void Filters_that_differ_only_in_spacing_and_outer_parentheses_compare_equal()
    {
        var groups = Find(true, Ix("a", ["x"], filter: "([y] IS NOT NULL)"), Ix("b", ["x"], filter: "[y]  IS NOT NULL"));
        groups.Should().ContainSingle(g => g.Kind == IndexOverlap.ExactDuplicate);
    }

    [Fact]
    public void A_non_unique_left_prefix_whose_includes_the_longer_index_carries_is_redundant()
    {
        var groups = Find(true, Ix("ix_customer", ["customer_id"], ["total"]), Ix("ix_customer_status", ["customer_id", "status"], ["total"]));

        groups.Should().ContainSingle();
        groups[0].Kind.Should().Be(IndexOverlap.LeftPrefix);
        groups[0].IndexNames.Should().Equal("ix_customer", "ix_customer_status");
        groups[0].Suggestion.Should().Contain("drop ix_customer.");
    }

    [Fact]
    public void A_prefix_is_not_redundant_when_it_is_unique_includes_more_or_filters_differently()
    {
        Find(true, Ix("a", ["x"], unique: true), Ix("b", ["x", "y"])).Should().BeEmpty("a unique index enforces something");
        Find(true, Ix("a", ["x"], ["z"]), Ix("b", ["x", "y"])).Should().BeEmpty("b does not carry z");
        Find(true, Ix("a", ["x"], filter: "x > 0"), Ix("b", ["x", "y"])).Should().BeEmpty();
        Find(true, Ix("a", ["y"]), Ix("b", ["x", "y"])).Should().BeEmpty("y is not b's leading key");
    }

    [Fact]
    public void A_secondary_on_a_clustered_key_prefix_is_redundant_because_the_clustered_leaf_carries_every_column()
    {
        var groups = Find(true, Ix("ix_id", ["id"], ["name"]), Ix("pk", ["id"], unique: true, type: "CLUSTERED", covers: true, primary: true));
        groups.Should().ContainSingle(g => g.Kind == IndexOverlap.LeftPrefix && g.IndexNames[0] == "ix_id");
    }

    [Fact]
    public void Same_keys_with_different_includes_suggest_one_index_with_the_union()
    {
        var groups = Find(true, Ix("ix_lines_order_qty", ["order_id"], ["qty"]), Ix("ix_lines_order_price", ["order_id"], ["price"]));

        groups.Should().ContainSingle();
        groups[0].Kind.Should().Be(IndexOverlap.IncludeOverlap);
        groups[0].Suggestion.Should().Contain("INCLUDE (price, qty)");
    }

    [Fact]
    public void Without_include_a_shared_leading_key_with_different_last_columns_is_an_overlap()
    {
        var groups = Find(false, Ix("ix_lines_order_qty", ["order_id", "qty"]), Ix("ix_lines_order_price", ["order_id", "price"]));

        groups.Should().ContainSingle();
        groups[0].Kind.Should().Be(IndexOverlap.IncludeOverlap);
        groups[0].Suggestion.Should().Contain("(order_id, price, qty)");
        Find(true, Ix("a", ["order_id", "qty"]), Ix("b", ["order_id", "price"])).Should().BeEmpty("with INCLUDE, different keys are different indexes");
    }

    [Fact]
    public void InnoDB_counts_the_implicit_primary_key_suffix_so_a_and_a_id_are_duplicates()
    {
        var groups = Find(false,
            Ix("ix_a", ["a"], suffix: ["id"], type: "BTREE"),
            Ix("ix_a_id", ["a", "id"], suffix: ["id"], type: "BTREE"));

        groups.Should().Contain(g => g.Kind == IndexOverlap.ExactDuplicate && g.IndexNames.Contains("ix_a") && g.IndexNames.Contains("ix_a_id"));
    }

    [Fact]
    public void Without_the_suffix_a_and_a_id_are_only_a_prefix_pair()
    {
        var groups = Find(true, Ix("ix_a", ["a"]), Ix("ix_a_id", ["a", "id"]));
        groups.Should().ContainSingle(g => g.Kind == IndexOverlap.LeftPrefix);
    }

    [Fact]
    public void Indexes_the_rules_cannot_reason_about_take_no_part()
    {
        Find(true, Ix("a", ["x"], comparable: false), Ix("b", ["x"], comparable: false)).Should().BeEmpty();
    }

    [Fact]
    public void A_duplicate_pair_both_under_a_longer_index_gives_one_duplicate_group_and_one_prefix_group_each()
    {
        var groups = Find(true, Ix("ix_orders_customer", ["customer_id"]), Ix("ix_orders_customer_dup", ["customer_id"]),
            Ix("ix_orders_customer_status", ["customer_id", "status"]));

        groups.Count(g => g.Kind == IndexOverlap.ExactDuplicate).Should().Be(1);
        groups.Where(g => g.Kind == IndexOverlap.LeftPrefix).Select(g => g.IndexNames[0])
            .Should().BeEquivalentTo("ix_orders_customer", "ix_orders_customer_dup");
    }

    [Fact]
    public void Overlap_badges_mark_both_twins_of_a_duplicate_and_say_which_to_keep()
    {
        var a = Ix("a", ["x"]);
        var b = Ix("b", ["x"]);
        var c = Ix("c", ["y"]);
        var badges = IndexHealthAssembler.OverlapBadges(Find(true, a, b, c));

        // H-15: only the copy carried a badge. Neither enforces anything, so the first by name is
        // kept and the other is the one to drop; both say they are a pair.
        badges[b.Ref.Id].Should().Equal("duplicate");
        badges[a.Ref.Id].Should().Equal(IndexHealthAssembler.KeptDuplicateBadge);
        badges.Should().NotContainKey(c.Ref.Id);
    }

    [Fact]
    public void Three_copies_keep_one_and_mark_the_other_two_to_drop()
    {
        var badges = IndexHealthAssembler.OverlapBadges(Find(true, Ix("a", ["x"]), Ix("b", ["x"]), Ix("d", ["x"])));
        badges.Values.Count(v => v.SequenceEqual(["duplicate"])).Should().Be(2);
        badges.Values.Count(v => v.SequenceEqual([IndexHealthAssembler.KeptDuplicateBadge])).Should().Be(1);
    }
}
