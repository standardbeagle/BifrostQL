using BifrostQL.Dba.Recording;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.Recording;

/// <summary>MySQL's per-thread history cursor: primed rows stay read, each new EVENT_ID is read once per thread, threads are independent.</summary>
public sealed class MySqlHistoryCursorTests
{
    [Fact]
    public void Primed_events_are_not_read_and_new_ones_are_read_once()
    {
        var c = new MySqlHistoryCursor();
        c.Prime(1, 10);
        c.Accept(1, 9).Should().BeFalse();
        c.Accept(1, 10).Should().BeFalse();
        c.Accept(1, 11).Should().BeTrue();
        c.Accept(1, 11).Should().BeFalse("history and history_long both return it");
        c.LastOf(1).Should().Be(11);
    }

    [Fact]
    public void Threads_keep_their_own_positions()
    {
        var c = new MySqlHistoryCursor();
        c.Prime(1, 50);
        c.Accept(2, 3).Should().BeTrue("a thread that was not primed starts after nothing");
        c.Accept(1, 4).Should().BeFalse("thread 1 is past 4");
        c.Accept(2, 4).Should().BeTrue();
    }

    [Fact]
    public void Priming_never_moves_a_cursor_back()
    {
        var c = new MySqlHistoryCursor();
        c.Prime(1, 20);
        c.Prime(1, 5);
        c.LastOf(1).Should().Be(20);
    }
}
