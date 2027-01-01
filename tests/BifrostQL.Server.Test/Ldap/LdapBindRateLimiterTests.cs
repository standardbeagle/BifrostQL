using System;
using BifrostQL.Server.Ldap;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test.Ldap;

/// <summary>
/// The bind rate-limiter's counter map is bounded on both axes (per source, per account)
/// AND HARD-bounded in SIZE: entries were never removed, so an account-spraying or IP-churning
/// peer would grow it without limit on the unauthenticated bind path (and re-scan it O(n) on
/// every attempt). An already-tracked counter now updates in place and is never evicted (a live
/// rate-limit decision can never be bypassed), a throttled sweep reclaims rolled-over counters,
/// and a brand-new counter past the cap is refused when no slot can be freed.
/// </summary>
public class LdapBindRateLimiterTests
{
    private sealed class Clock
    {
        public DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public DateTimeOffset Get() => Now;
    }

    /// <summary>One bind with a wrong password; returns whether it was admitted.</summary>
    private static bool Fails(LdapBindRateLimiter limiter, string source, string account) =>
        Bind(limiter, source, account, signsIn: false);

    /// <summary>One bind with the right password; returns whether it was admitted.</summary>
    private static bool SignsIn(LdapBindRateLimiter limiter, string source, string account) =>
        Bind(limiter, source, account, signsIn: true);

    private static bool Bind(LdapBindRateLimiter limiter, string source, string account, bool signsIn)
    {
        if (!limiter.TryBegin(source, account, out var attempt))
            return false;
        limiter.Complete(attempt, signsIn ? LdapBindRateLimiter.Outcome.SignedIn : LdapBindRateLimiter.Outcome.Failed);
        return true;
    }

    private static LdapBindRateLimiter Limiter(Clock clock, int perSource, int perSourceAndAccount, int perAccount, int maxTrackedKeys = 1000) =>
        new(perSource, perSourceAndAccount, perAccount, TimeSpan.FromMinutes(1), clock.Get, maxTrackedKeys);

    [Fact]
    public void SignIns_CountInNoWindow()
    {
        var limiter = Limiter(new Clock(), perSource: 3, perSourceAndAccount: 2, perAccount: 2);

        for (var i = 0; i < 20; i++)
            SignsIn(limiter, $"10.0.0.{i % 4}", "svc").Should().BeTrue();

        Fails(limiter, "10.0.0.1", "svc").Should().BeTrue();
        Fails(limiter, "10.0.0.1", "svc").Should().BeTrue();
        Fails(limiter, "10.0.0.1", "svc").Should().BeFalse("the third failure is over the cap of two");
    }

    [Fact]
    public void PerSourceAndAccountCap_LeavesOtherSourcesAndAccountsAlone()
    {
        var limiter = Limiter(new Clock(), perSource: 100, perSourceAndAccount: 2, perAccount: 100);

        Fails(limiter, "a", "svc").Should().BeTrue();
        Fails(limiter, "a", "svc").Should().BeTrue();

        Fails(limiter, "a", "svc").Should().BeFalse();
        Fails(limiter, "b", "svc").Should().BeTrue("another source has its own window");
        Fails(limiter, "a", "other").Should().BeTrue("another account has its own window");
    }

    [Fact]
    public void KnownSource_IsNotHeldToTheAccountsWindow_ButKeepsItsOwn()
    {
        var limiter = Limiter(new Clock(), perSource: 100, perSourceAndAccount: 2, perAccount: 3);
        SignsIn(limiter, "home", "svc").Should().BeTrue();
        for (var i = 0; i < 3; i++)
            Fails(limiter, $"far-{i}", "svc").Should().BeTrue();

        SignsIn(limiter, "new", "svc").Should().BeFalse("the account's window is at its cap");
        SignsIn(limiter, "home", "svc").Should().BeTrue();
        Fails(limiter, "home", "svc").Should().BeTrue();
        Fails(limiter, "home", "svc").Should().BeTrue();
        SignsIn(limiter, "home", "svc").Should().BeFalse("a known source has a cap on its own failures");
    }

    [Fact]
    public void KnownSource_FailuresCountInTheAccountsWindow()
    {
        var limiter = Limiter(new Clock(), perSource: 100, perSourceAndAccount: 100, perAccount: 2);
        SignsIn(limiter, "home", "svc").Should().BeTrue();

        Fails(limiter, "home", "svc").Should().BeTrue();
        Fails(limiter, "home", "svc").Should().BeTrue();

        Fails(limiter, "new", "svc").Should().BeFalse();
    }

    [Fact]
    public void KnownSource_IsForgotten_WhenItHasNotSignedInForItsLifetime()
    {
        var clock = new Clock();
        var limiter = Limiter(clock, perSource: 100, perSourceAndAccount: 100, perAccount: 1);
        SignsIn(limiter, "home", "svc").Should().BeTrue();
        SignsIn(limiter, "old", "svc").Should().BeTrue();

        clock.Now += LdapBindRateLimiter.KnownSourceLifetime - TimeSpan.FromMinutes(1);
        SignsIn(limiter, "home", "svc").Should().BeTrue("a sign-in starts the lifetime again");
        clock.Now += TimeSpan.FromMinutes(1);
        Fails(limiter, "far", "svc").Should().BeTrue();

        SignsIn(limiter, "old", "svc").Should().BeFalse();
        SignsIn(limiter, "home", "svc").Should().BeTrue();
    }

    [Fact]
    public void KnownSource_ParallelSignIns_AreBoundedByThePerSourceWindowOnly()
    {
        var limiter = Limiter(new Clock(), perSource: 5, perSourceAndAccount: 2, perAccount: 2);
        SignsIn(limiter, "home", "svc").Should().BeTrue();

        var running = new List<LdapBindRateLimiter.Attempt>();
        while (running.Count < 50 && limiter.TryBegin("home", "svc", out var attempt))
            running.Add(attempt);

        running.Should().HaveCount(5, "each bind in progress takes a slot in the per-source window");
        running.ForEach(attempt => limiter.Complete(attempt, LdapBindRateLimiter.Outcome.SignedIn));
        SignsIn(limiter, "home", "svc").Should().BeTrue();
    }

    [Fact]
    public void UnknownSource_ParallelBinds_AreBoundedByItsWindowWithTheAccount()
    {
        var limiter = Limiter(new Clock(), perSource: 50, perSourceAndAccount: 2, perAccount: 50);

        Enumerable.Range(0, 10).Count(_ => limiter.TryBegin("far", "svc", out var _)).Should().Be(2);
    }

    [Fact]
    public void KnownSource_ParallelFailures_AllCount()
    {
        var limiter = Limiter(new Clock(), perSource: 5, perSourceAndAccount: 2, perAccount: 100);
        SignsIn(limiter, "home", "svc").Should().BeTrue();
        limiter.TryBegin("home", "svc", out var first).Should().BeTrue();
        limiter.TryBegin("home", "svc", out var second).Should().BeTrue();
        limiter.TryBegin("home", "svc", out var third).Should().BeTrue();

        limiter.Complete(first, LdapBindRateLimiter.Outcome.Failed);
        limiter.Complete(second, LdapBindRateLimiter.Outcome.Failed);
        limiter.Complete(third, LdapBindRateLimiter.Outcome.SignedIn);

        SignsIn(limiter, "home", "svc").Should().BeFalse("two failures reach the cap, and the sign-in took none back");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnAttemptThatWasNotChecked_CountsInNoWindow_AndMakesNoSourceKnown(bool signedInBefore)
    {
        var limiter = Limiter(new Clock(), perSource: 1, perSourceAndAccount: 1, perAccount: 1);
        if (signedInBefore)
            SignsIn(limiter, "home", "svc").Should().BeTrue();

        for (var i = 0; i < 5; i++)
        {
            limiter.TryBegin("home", "svc", out var attempt).Should().BeTrue();
            limiter.Complete(attempt, LdapBindRateLimiter.Outcome.NotChecked);
        }

        limiter.Counts("home", "svc").Should().Be((signedInBefore, 0, 0, 0));
    }

    [Fact]
    public void KnownSource_HasItsOwnWindows_WhenTheMapIsFull()
    {
        var limiter = Limiter(new Clock(), perSource: 3, perSourceAndAccount: 3, perAccount: 3, maxTrackedKeys: 4);
        SignsIn(limiter, "home", "svc").Should().BeTrue();
        for (var i = 0; i < 50; i++)
            Fails(limiter, $"flood-src-{i}", $"flood-acct-{i}");

        SignsIn(limiter, "home", "svc").Should().BeTrue();
        Fails(limiter, "home", "svc").Should().BeTrue();
        Fails(limiter, "home", "svc").Should().BeTrue();
        Fails(limiter, "home", "svc").Should().BeTrue();
        Fails(limiter, "home", "svc").Should().BeFalse("its own cap still holds");
    }

    [Fact]
    public void KnownSources_AreBounded_AndTheLongestUnusedGoesFirst()
    {
        var clock = new Clock();
        var limiter = new LdapBindRateLimiter(maxPerSource: 100, maxPerSourceAndAccount: 100, maxPerAccount: 1,
            window: TimeSpan.FromMinutes(1), clock: clock.Get, maxKnownSourcesPerAccount: 2);
        SignsIn(limiter, "oldest", "other").Should().BeTrue();
        foreach (var source in new[] { "first", "second", "first", "third" })
        {
            clock.Now += TimeSpan.FromMinutes(2);
            SignsIn(limiter, source, "svc").Should().BeTrue();
        }
        Fails(limiter, "far", "svc").Should().BeTrue();
        Fails(limiter, "far", "other").Should().BeTrue();

        SignsIn(limiter, "oldest", "other").Should().BeTrue("another account's sources are not pushed out");
        SignsIn(limiter, "second", "svc").Should().BeFalse("the account keeps two, and it was unused the longest");
        SignsIn(limiter, "first", "svc").Should().BeTrue();
        SignsIn(limiter, "third", "svc").Should().BeTrue();
    }

    [Fact]
    public void PerSourceCap_IsEnforced_ThenResetsAfterTheWindow()
    {
        var clock = new Clock();
        var limiter = new LdapBindRateLimiter(maxPerSource: 2, maxPerSourceAndAccount: 100, maxPerAccount: 100,
            window: TimeSpan.FromMinutes(1), clock: clock.Get);

        Fails(limiter, "1.2.3.4", "alice").Should().BeTrue();
        Fails(limiter, "1.2.3.4", "bob").Should().BeTrue();
        Fails(limiter, "1.2.3.4", "carol").Should().BeFalse("the per-source window is at its cap");

        clock.Now = clock.Now.AddMinutes(2); // window rolled over
        Fails(limiter, "1.2.3.4", "carol").Should().BeTrue("a new window admits again");
    }

    [Fact]
    public void PerAccountCap_IsEnforced_AcrossSources()
    {
        var clock = new Clock();
        var limiter = new LdapBindRateLimiter(maxPerSource: 100, maxPerSourceAndAccount: 100, maxPerAccount: 2,
            window: TimeSpan.FromMinutes(1), clock: clock.Get);

        Fails(limiter, "a", "victim").Should().BeTrue();
        Fails(limiter, "b", "victim").Should().BeTrue();
        Fails(limiter, "c", "victim").Should().BeFalse("the per-account window is at its cap");
    }

    [Fact]
    public void OverCap_ExpiredCounters_ArePruned()
    {
        var clock = new Clock();
        // Small cap so a handful of distinct accounts exceeds it.
        var limiter = new LdapBindRateLimiter(maxPerSource: 100, maxPerSourceAndAccount: 100, maxPerAccount: 100,
            window: TimeSpan.FromMinutes(1), clock: clock.Get, maxTrackedKeys: 4);

        // Each distinct (source, account) adds three counters (s:, p: and a:). Three distinct pairs
        // would create nine, exceeding the cap of 4.
        for (var i = 0; i < 3; i++)
            Fails(limiter, $"src-{i}", $"acct-{i}");

        // Roll every window over, then do one more bind: the prune (over cap) reclaims the
        // expired counters, so only the fresh pair's counters remain.
        clock.Now = clock.Now.AddMinutes(2);
        Fails(limiter, "src-fresh", "acct-fresh");

        limiter.TrackedKeyCount.Should().BeLessThanOrEqualTo(3,
            "an unbounded map is the bug; expired counters must be reclaimed once over the cap");
    }

    [Fact]
    public void SourceKey_DropsTheEphemeralPort_SoTheCapIsPerClientIp()
    {
        var a = LdapConnectionHandler.SourceKey(new System.Net.IPEndPoint(System.Net.IPAddress.Parse("1.2.3.4"), 54321));
        var b = LdapConnectionHandler.SourceKey(new System.Net.IPEndPoint(System.Net.IPAddress.Parse("1.2.3.4"), 12345));

        a.Should().Be("1.2.3.4");
        b.Should().Be("1.2.3.4");
        a.Should().Be(b, "two connections from one client IP must share the per-source rate-limit key");
    }

    [Fact]
    public void SourceKey_NullEndpoint_IsStableSentinel()
    {
        LdapConnectionHandler.SourceKey(null).Should().Be("unknown");
    }

    [Fact]
    public void PerAccountCap_CaseAndWhitespaceVariantsOfOneDn_ShareOneWindow()
    {
        // The account axis must key on the DN's canonical form (RFC 4514: attribute types and
        // values match case-insensitively, separator whitespace is insignificant). Keyed on the
        // raw string, every respelling of one DN opens a FRESH per-account window and the cap
        // never trips on the brute force it exists to bound.
        var clock = new Clock();
        var limiter = new LdapBindRateLimiter(maxPerSource: 100, maxPerSourceAndAccount: 100, maxPerAccount: 2,
            window: TimeSpan.FromMinutes(1), clock: clock.Get);

        Fails(limiter, "a", "CN=Alice, DC=Example, DC=com").Should().BeTrue();
        Fails(limiter, "b", "cn=alice,dc=example,dc=com").Should().BeTrue(
            "the same DN spelled differently is the same account");
        Fails(limiter, "c", "cn=ALICE,dc=EXAMPLE,dc=com").Should().BeFalse(
            "case/whitespace variants of one DN must share its per-account window");
    }

    [Fact]
    public void OverCap_LiveFlood_MapStaysBounded_AndTrackedCounterStillCaps()
    {
        var clock = new Clock();
        // Per-account cap of 2, a tiny map cap, a long window so nothing rolls over.
        var limiter = new LdapBindRateLimiter(maxPerSource: 100, maxPerSourceAndAccount: 100, maxPerAccount: 2,
            window: TimeSpan.FromHours(1), clock: clock.Get, maxTrackedKeys: 4);

        // Bring a victim account to its per-account cap BEFORE the flood.
        Fails(limiter, "src", "victim").Should().BeTrue();
        Fails(limiter, "src", "victim").Should().BeTrue();
        Fails(limiter, "src", "victim").Should().BeFalse("the per-account window is at its cap");

        // Flood with many distinct live (source, account) pairs — far past the map cap.
        for (var i = 0; i < 50; i++)
            Fails(limiter, $"flood-src-{i}", $"flood-acct-{i}");

        limiter.TrackedKeyCount.Should().BeLessThanOrEqualTo(4,
            "a live-key flood must not grow the counter map past its hard cap (the unbounded-growth bug)");
        Fails(limiter, "src", "victim").Should().BeFalse(
            "a counter already tracked is never evicted to admit a new key, so its cap is never bypassed");
    }
    [Fact]
    public void SaturatedMap_StillCapsANewAccountFromANewSource()
    {
        var clock = new Clock();
        var limiter = new LdapBindRateLimiter(maxPerSource: 100, maxPerSourceAndAccount: 100, maxPerAccount: 2,
            window: TimeSpan.FromHours(1), clock: clock.Get, maxTrackedKeys: 4);

        // Fill the map with live counters first, as an attacker spreading over many addresses
        // and account names would, so neither the target account nor the next source is tracked.
        for (var i = 0; i < 50; i++)
            Fails(limiter, $"flood-src-{i}", $"flood-acct-{i}");

        var admitted = Enumerable.Range(0, 10).Count(_ => Fails(limiter, "fresh-src", "victim"));

        // The flood itself spends the shared overflow budget, so the victim may get fewer than
        // the cap (fail closed during a flood) — never more.
        admitted.Should().BeLessThanOrEqualTo(2,
            "a key the full map cannot track must still be counted, or a saturated map is no limit at all");
        limiter.TrackedKeyCount.Should().BeLessThanOrEqualTo(4, "the map stays bounded");
    }
}
