using System.Diagnostics;
using BifrostQL.Dba.Recording;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.Recording;

/// <summary>
/// Which recording sessions the capability sweep drops. Two bifrostui windows of one user on one
/// machine share a host tag; the sweep used to drop every session of this host that its own
/// registry did not hold, so one window's sweep ended the other's live recording. A session now
/// names its owning process, and the sweep drops a session of this host only when that owner is
/// this one (a leak) or provably gone.
/// </summary>
public sealed class XeSessionOwnershipTests
{
    private const string Host = "0123abcd";
    private static readonly XeSessionOwner Self = new(1000, 1_700_000_000, 0xaaaa0001);
    private static readonly XeSessionOwner OtherLive = new(2000, 1_700_000_100, 0xbbbb0002);
    private static readonly XeSessionOwner OtherGone = new(3000, 1_700_000_200, 0xcccc0003);
    private static readonly HashSet<string> NoneOwned = [];

    private static bool Alive(XeSessionOwner o) => o == Self || o == OtherLive;

    private static bool Drop(string name, bool running = true, int? age = 1, IReadOnlySet<string>? owned = null, IReadOnlySet<string>? liveHere = null) =>
        SqlServerXeSql.ShouldDrop(name, running, age, owned ?? NoneOwned, Host, Self, liveHere ?? NoneOwned, Alive);

    [Fact]
    public void Another_live_process_s_running_session_on_this_host_is_kept()
    {
        Drop(SqlServerXeSql.SessionName(Host, OtherLive, "1111111100000000")).Should().BeFalse("its window is still recording into it");
    }

    [Fact]
    public void A_session_whose_owner_is_gone_is_dropped()
    {
        Drop(SqlServerXeSql.SessionName(Host, OtherGone, "2222222200000000")).Should().BeTrue();
    }

    [Fact]
    public void This_process_s_session_no_recorder_holds_is_a_leak_and_dropped_and_one_another_registry_holds_is_kept()
    {
        var name = SqlServerXeSql.SessionName(Host, Self, "3333333300000000");
        Drop(name).Should().BeTrue();
        Drop(name, owned: new HashSet<string> { name }).Should().BeFalse("the sweeping registry records into it");
        Drop(name, liveHere: new HashSet<string> { name }).Should().BeFalse("another registry of this process records into it");
    }

    [Fact]
    public void An_older_build_s_session_on_this_host_has_no_owner_and_is_dropped()
    {
        const string legacy = "bifrostui_rec_0123abcd_44444444";
        SqlServerXeSql.IsOurs(legacy).Should().BeTrue();
        SqlServerXeSql.OwnerOf(legacy).Should().BeNull();
        Drop(legacy).Should().BeTrue();
    }

    [Fact]
    public void Another_host_s_session_is_kept_while_running_and_young_and_dropped_when_stopped_or_past_the_cap()
    {
        var other = SqlServerXeSql.SessionName("fedcba98", OtherGone, "5555555500000000");
        Drop(other).Should().BeFalse("whether its owner runs can't be asked from this machine");
        Drop(other, running: false).Should().BeTrue();
        Drop(other, age: SqlServerXeSql.SweepAgeMinutes).Should().BeTrue();
        Drop(SqlServerXeSql.SessionName(Host, OtherLive, "6666666600000000"), age: SqlServerXeSql.SweepAgeMinutes).Should().BeTrue();
    }

    [Fact]
    public void The_owner_round_trips_through_the_name()
    {
        var owner = new XeSessionOwner(int.MaxValue, uint.MaxValue, 7);
        SqlServerXeSql.OwnerOf(SqlServerXeSql.SessionName(Host, owner, "7777777700000000")).Should().Be(owner);
    }

    [Fact]
    public void This_process_is_alive_and_a_process_id_no_system_hands_out_is_not()
    {
        XeSessionOwner.IsAlive(XeSessionOwner.Current).Should().BeTrue();
        XeSessionOwner.IsAlive(XeSessionOwner.Current with { Instance = XeSessionOwner.Current.Instance + 1 }).Should().BeTrue("another registry of this process");
        XeSessionOwner.IsAlive(XeSessionOwner.Current with { StartedUnixSeconds = XeSessionOwner.Current.StartedUnixSeconds - 3600 })
            .Should().BeFalse("the same id with another start time is a reused id: the owner is gone");
        XeSessionOwner.IsAlive(DeadOwner()).Should().BeFalse();
    }

    [Fact]
    public async Task Another_process_is_alive_while_it_runs_and_gone_once_it_exits()
    {
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/c ping -n 60 127.0.0.1")
            : new ProcessStartInfo("sleep", "60");
        psi.UseShellExecute = false;
        psi.RedirectStandardOutput = true;
        using var child = Process.Start(psi)!;
        var owner = new XeSessionOwner(child.Id, (uint)new DateTimeOffset(child.StartTime.ToUniversalTime()).ToUnixTimeSeconds(), 1);
        try
        {
            XeSessionOwner.IsAlive(owner).Should().BeTrue("the other window still runs");
            var name = SqlServerXeSql.SessionName(Host, owner, "8888888800000000");
            SqlServerXeSql.ShouldDrop(name, true, 1, NoneOwned, Host, Self, NoneOwned, XeSessionOwner.IsAlive)
                .Should().BeFalse("the sweep keeps a live process's recording");
        }
        finally
        {
            child.Kill();
            await child.WaitForExitAsync();
        }
        XeSessionOwner.IsAlive(owner).Should().BeFalse("its process has exited");
    }

    /// <summary>An owner no process can be: Linux ids stop at 2^22 and Windows ids are multiples of 4.</summary>
    internal static XeSessionOwner DeadOwner() => new(0x7FFFFFFE, XeSessionOwner.Current.StartedUnixSeconds, 0xdead0001);
}
