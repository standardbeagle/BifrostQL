using BifrostQL.Dba.Monitor;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.MonitorTests;

public sealed class BlockingChainTests
{
    [Fact]
    public void A_chain_roots_at_its_head_blocker_in_tree_order()
    {
        // 60 waits on 55, which waits on 52: 52 is the head, two sessions wait on it.
        var chain = BlockingChain.Build([("60", "55"), ("55", "52")]);

        chain.HasCycle.Should().BeFalse();
        chain.Nodes.Select(n => (n.Session, n.BlockedBy, n.Depth, n.IsHead, n.Head, n.BlockedCount)).Should().Equal(
            ("52", (string?)null, 0, true, "52", 2),
            ("55", "52", 1, false, "52", 1),
            ("60", "55", 2, false, "52", 0));
    }

    [Fact]
    public void A_fan_out_lists_every_waiter_under_the_head_numerically()
    {
        // Ids order as numbers: 9 before 117 (ordinal order would put "117" first).
        var chain = BlockingChain.Build([("117", "51"), ("9", "51"), ("64", "51")]);

        chain.Nodes.Select(n => n.Session).Should().Equal("51", "9", "64", "117");
        chain.Nodes[0].BlockedCount.Should().Be(3);
        chain.Nodes.Skip(1).Should().OnlyContain(n => n.Depth == 1 && n.Head == "51" && !n.IsHead);
    }

    [Fact]
    public void Two_heads_make_two_trees()
    {
        var chain = BlockingChain.Build([("70", "61"), ("71", "62")]);

        chain.Nodes.Where(n => n.IsHead).Select(n => n.Session).Should().Equal("61", "62");
        chain.Nodes.Select(n => n.Session).Should().Equal("61", "70", "62", "71");
    }

    [Fact]
    public void A_session_waiting_on_two_blockers_names_both()
    {
        // Postgres: pg_blocking_pids(300) = {100, 200}.
        var chain = BlockingChain.Build([("300", "200"), ("300", "100")]);

        var waiter = chain.Nodes.Single(n => n.Session == "300");
        waiter.BlockedBy.Should().Be("100, 200");
        waiter.Head.Should().Be("100");
        chain.Nodes.Count(n => n.Session == "300").Should().Be(1, "a waiter appears once, under its first blocker");
        chain.Nodes.Where(n => n.IsHead).Select(n => n.Session).Should().Equal("100", "200");
    }

    [Fact]
    public void A_ring_is_a_deadlock_in_progress_with_no_head()
    {
        // 80 -> 81 -> 82 -> 80, and 90 waits on the ring.
        var chain = BlockingChain.Build([("80", "81"), ("81", "82"), ("82", "80"), ("90", "82")]);

        chain.HasCycle.Should().BeTrue();
        chain.Nodes.Should().NotContain(n => n.IsHead);
        chain.Nodes.Where(n => n.InCycle).Select(n => n.Session).Should().BeEquivalentTo(["80", "81", "82"]);
        chain.Nodes.Single(n => n.Session == "90").InCycle.Should().BeFalse("it waits on the ring but is not on it");
        chain.Nodes.Should().HaveCount(4, "every session appears once");
        chain.Nodes[0].Session.Should().Be("80", "a ring is rooted at its lowest session");
    }

    [Fact]
    public void A_ring_beside_a_plain_chain_flags_only_the_ring()
    {
        var chain = BlockingChain.Build([("2", "1"), ("10", "11"), ("11", "10")]);

        chain.HasCycle.Should().BeTrue();
        chain.Nodes.Where(n => n.InCycle).Select(n => n.Session).Should().BeEquivalentTo(["10", "11"]);
        chain.Nodes.Single(n => n.Session == "1").IsHead.Should().BeTrue();
    }

    [Fact]
    public void No_pairs_is_an_empty_chain()
    {
        var chain = BlockingChain.Build([]);
        chain.Nodes.Should().BeEmpty();
        chain.HasCycle.Should().BeFalse();
    }
}

public sealed class WaitExclusionsTests
{
    [Theory]
    [InlineData("LAZYWRITER_SLEEP")]
    [InlineData("SQLTRACE_INCREMENTAL_FLUSH_SLEEP")]
    [InlineData("XE_TIMER_EVENT")]
    [InlineData("BROKER_TASK_STOP")]
    [InlineData("waitfor")]
    public void Benign_sql_server_waits_are_excluded(string wait) =>
        WaitExclusions.IsBenign(WaitExclusions.SqlServer, wait).Should().BeTrue();

    [Theory]
    [InlineData("PAGEIOLATCH_SH")]
    [InlineData("LCK_M_X")]
    [InlineData("CXPACKET")]
    [InlineData("WRITELOG")]
    [InlineData("ASYNC_NETWORK_IO")]
    [InlineData(null)]
    public void Workload_waits_are_kept(string? wait) =>
        WaitExclusions.IsBenign(WaitExclusions.SqlServer, wait).Should().BeFalse();

    [Fact]
    public void Mysql_idle_is_excluded_and_io_is_kept()
    {
        WaitExclusions.IsBenign(WaitExclusions.MySql, "idle").Should().BeTrue();
        WaitExclusions.IsBenign(WaitExclusions.MySql, "wait/io/file/innodb/innodb_data_file").Should().BeFalse();
    }
}
