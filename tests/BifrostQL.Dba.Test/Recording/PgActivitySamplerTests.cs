using BifrostQL.Dba.Recording;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.Recording;

/// <summary>
/// The Postgres sampling state machine: active → idle emits once with the exact duration; a
/// backend that starts another statement emits each; what ran before the recording is never
/// emitted; a statement that started and ended between samples is still caught.
/// </summary>
public sealed class PgActivitySamplerTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-09T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    private static PgActivityRow Row(int pid, string state, double startS, double? changeS, string query, double atS) =>
        new(pid, "shop", "app", "web", state, T0.AddSeconds(startS), changeS is null ? null : T0.AddSeconds(changeS.Value), query, T0.AddSeconds(atS));

    [Fact]
    public void Active_then_idle_emits_once_with_state_change_minus_query_start()
    {
        var s = new PgActivitySampler();
        s.Sample([]).Should().BeEmpty();
        s.Sample([Row(10, "active", 1.0, 1.0, "SELECT pg_sleep(0.6)", 1.2)]).Should().BeEmpty();
        var done = s.Sample([Row(10, "idle", 1.0, 1.6, "SELECT pg_sleep(0.6)", 1.8)]);
        done.Should().ContainSingle();
        done[0].Duration.Should().Be(TimeSpan.FromMilliseconds(600));
        done[0].Exact.Should().BeTrue();
        done[0].Row.Query.Should().Be("SELECT pg_sleep(0.6)");
        s.Sample([Row(10, "idle", 1.0, 1.6, "SELECT pg_sleep(0.6)", 2.0)]).Should().BeEmpty("the same statement is reported once");
    }

    [Fact]
    public void The_same_backend_with_a_new_query_start_emits_two()
    {
        var s = new PgActivitySampler();
        s.Sample([]);
        s.Sample([Row(10, "active", 1.0, 1.0, "SELECT a", 1.3)]);
        var first = s.Sample([Row(10, "active", 1.5, 1.5, "SELECT b", 1.6)]);
        first.Should().ContainSingle().Which.Row.Query.Should().Be("SELECT a");
        first[0].Exact.Should().BeFalse("its end was not observed");
        first[0].Duration.Should().Be(TimeSpan.FromMilliseconds(300), "a lower bound: last seen active");
        var second = s.Sample([Row(10, "idle", 1.5, 1.9, "SELECT b", 2.0)]);
        second.Should().ContainSingle().Which.Row.Query.Should().Be("SELECT b");
        second[0].Duration.Should().Be(TimeSpan.FromMilliseconds(400));
    }

    [Fact]
    public void What_ran_before_the_recording_is_never_reported()
    {
        var s = new PgActivitySampler();
        s.Sample([Row(10, "idle", -5, -4.9, "SELECT before", 0)]).Should().BeEmpty();
        s.Sample([Row(10, "idle", -5, -4.9, "SELECT before", 0.25)]).Should().BeEmpty();
    }

    [Fact]
    public void A_statement_that_ran_entirely_between_two_samples_is_caught()
    {
        var s = new PgActivitySampler();
        s.Sample([Row(10, "idle", -5, -4.9, "SELECT before", 0)]);
        var done = s.Sample([Row(10, "idle", 0.05, 0.08, "SELECT fast", 0.25)]);
        done.Should().ContainSingle().Which.Duration.Should().Be(TimeSpan.FromMilliseconds(30));
    }

    [Fact]
    public void A_backend_that_disconnects_while_active_reports_a_lower_bound()
    {
        var s = new PgActivitySampler();
        s.Sample([]);
        s.Sample([Row(11, "active", 1.0, 1.0, "SELECT long", 1.5)]);
        var gone = s.Sample([]);
        gone.Should().ContainSingle();
        gone[0].Exact.Should().BeFalse();
        gone[0].Duration.Should().Be(TimeSpan.FromMilliseconds(500));
    }

    [Fact]
    public void A_statement_running_when_the_recording_started_is_reported_when_it_ends()
    {
        var s = new PgActivitySampler();
        s.Sample([Row(12, "active", -1, -1, "SELECT running", 0)]).Should().BeEmpty();
        s.Sample([Row(12, "idle", -1, 0.4, "SELECT running", 0.5)]).Should().ContainSingle()
            .Which.Duration.Should().Be(TimeSpan.FromMilliseconds(1400));
    }

    // A backend missing from one sample used to lose its "already reported" mark in the same
    // sample, so the statement was reported again when the backend came back with the same
    // query_start (seen as a duplicated marker in the Postgres integration test).
    [Fact]
    public void A_backend_missing_from_one_sample_is_not_reported_twice_when_it_returns()
    {
        var s = new PgActivitySampler();
        s.Sample([]);
        s.Sample([Row(10, "active", 1.0, 1.0, "SELECT pg_sleep(0.6)", 1.2)]).Should().BeEmpty();
        s.Sample([]).Should().ContainSingle("it vanished while active: a lower bound")
            .Which.Exact.Should().BeFalse();
        s.Sample([Row(10, "idle", 1.0, 1.6, "SELECT pg_sleep(0.6)", 1.8)]).Should().BeEmpty("the same statement was already reported");

        s.Sample([Row(11, "active", 2.0, 2.0, "SELECT b", 2.1)]);
        s.Sample([Row(11, "idle", 2.0, 2.3, "SELECT b", 2.4)]).Should().ContainSingle();
        s.Sample([]).Should().BeEmpty();
        s.Sample([Row(11, "idle", 2.0, 2.3, "SELECT b", 2.6)]).Should().BeEmpty("an idle backend that comes back is not a new statement");
        s.Sample([Row(11, "idle", 3.0, 3.1, "SELECT c", 3.2)]).Should().ContainSingle("a new query_start is");
    }

    private static PgActivityRow InXact(int pid, string state, double startS, double? changeS, string query, double atS, double? xactS) =>
        Row(pid, state, startS, changeS, query, atS) with { XactStart = xactS is null ? null : T0.AddSeconds(xactS.Value) };

    // Postgres restamps query_start at Parse, Bind and Execute. A sample during Parse/Bind (wide on
    // a loaded server) and the next during Execute saw two query_starts, and the sampler reported
    // the statement twice: once as an unobserved 55 µs statement, once again when it ended.
    [Fact]
    public void A_statement_restamped_between_protocol_messages_is_reported_once_from_its_first_stamp()
    {
        var s = new PgActivitySampler();
        s.Sample([]);
        s.Sample([InXact(10, "active", 1.0, 1.0, "SELECT pg_sleep(0.6)", 1.00005, 1.0)]).Should().BeEmpty("parsing");
        s.Sample([InXact(10, "active", 1.0001, 1.0001, "SELECT pg_sleep(0.6)", 1.3, 1.0)]).Should().BeEmpty("the same statement, now executing");
        var done = s.Sample([InXact(10, "idle", 1.0001, 1.6, "SELECT pg_sleep(0.6)", 1.8, null)]);
        done.Should().ContainSingle();
        done[0].Exact.Should().BeTrue();
        done[0].Duration.Should().Be(TimeSpan.FromMilliseconds(600), "timed from the Parse stamp");
    }

    [Fact]
    public void A_restamp_seen_only_once_active_then_idle_is_reported_once()
    {
        var s = new PgActivitySampler();
        s.Sample([]);
        s.Sample([InXact(10, "active", 1.0, 1.0, "SELECT pg_sleep(0.6)", 1.00005, 1.0)]);
        s.Sample([InXact(10, "idle", 1.0001, 1.6, "SELECT pg_sleep(0.6)", 1.8, null)]).Should().ContainSingle()
            .Which.Duration.Should().Be(TimeSpan.FromMilliseconds(600));
    }

    [Fact]
    public void The_same_text_run_again_in_a_new_transaction_is_two_statements()
    {
        var s = new PgActivitySampler();
        s.Sample([]);
        s.Sample([InXact(10, "active", 1.0, 1.0, "SELECT pg_sleep(0.6)", 1.3, 1.0)]);
        s.Sample([InXact(10, "active", 2.0, 2.0, "SELECT pg_sleep(0.6)", 2.25, 2.0)]).Should().ContainSingle("the first run ended unobserved")
            .Which.Exact.Should().BeFalse();
        s.Sample([InXact(10, "idle", 2.0, 2.5, "SELECT pg_sleep(0.6)", 2.75, null)]).Should().ContainSingle()
            .Which.Duration.Should().Be(TimeSpan.FromMilliseconds(500));
    }
}
