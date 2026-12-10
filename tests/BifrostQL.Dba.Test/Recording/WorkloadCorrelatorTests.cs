using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Recording;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.Recording;

/// <summary>
/// The raw-vs-API pairing: an own event and a server event pair on a shared fingerprint within
/// ±2 s in the same database, closest first, each at most once, in either arrival order.
/// </summary>
public sealed class WorkloadCorrelatorTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-09T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    private static DbaCapturedStatement Ev(long seq, string source, string text, string? db = "shop") =>
        new(seq, "", source, 1000, text, false, Database: db);

    private const string Api = "SELECT id, total FROM orders WHERE customer_id = @p0";
    private const string Server = "exec sp_executesql N'SELECT id, total FROM orders WHERE customer_id = @p0',N'@p0 int',@p0=7";

    [Fact]
    public void A_server_event_pairs_with_the_api_event_that_sent_it()
    {
        var c = new WorkloadCorrelator(BifrostDbProvider.SqlServer);
        c.Offer(Ev(1, "api", Api), T0).Should().BeNull();
        c.Offer(Ev(2, "server", Server), T0.AddMilliseconds(1500)).Should().Be(1);
    }

    [Fact]
    public void The_pair_forms_whichever_half_arrives_first()
    {
        var c = new WorkloadCorrelator(BifrostDbProvider.SqlServer);
        c.Offer(Ev(1, "server", Server), T0).Should().BeNull();
        c.Offer(Ev(2, "console", Api), T0.AddMilliseconds(300)).Should().Be(1);
    }

    [Fact]
    public void Outside_two_seconds_nothing_pairs()
    {
        var c = new WorkloadCorrelator(BifrostDbProvider.SqlServer);
        c.Offer(Ev(1, "api", Api), T0);
        c.Offer(Ev(2, "server", Server), T0.AddMilliseconds(2100)).Should().BeNull();

        var control = new WorkloadCorrelator(BifrostDbProvider.SqlServer);
        control.Offer(Ev(1, "api", Api), T0);
        control.Offer(Ev(2, "server", Server), T0.AddMilliseconds(1900)).Should().Be(1, "the same pair inside the window does pair");
    }

    [Fact]
    public void The_same_text_in_another_database_does_not_pair()
    {
        var c = new WorkloadCorrelator(BifrostDbProvider.SqlServer);
        c.Offer(Ev(1, "api", Api, "shop"), T0);
        c.Offer(Ev(2, "server", Server, "archive"), T0.AddMilliseconds(100)).Should().BeNull();
        c.Offer(Ev(3, "server", Server, "SHOP"), T0.AddMilliseconds(200)).Should().Be(1, "database names compare case-insensitively");
    }

    [Fact]
    public void Each_event_pairs_once_and_with_the_closest_candidate()
    {
        var c = new WorkloadCorrelator(BifrostDbProvider.SqlServer);
        c.Offer(Ev(1, "api", Api), T0);
        c.Offer(Ev(2, "api", Api), T0.AddMilliseconds(900));
        c.Offer(Ev(3, "server", Server), T0.AddMilliseconds(1000)).Should().Be(2, "seq 2 is 100 ms away, seq 1 is 1 s away");
        c.Offer(Ev(4, "server", Server), T0.AddMilliseconds(1100)).Should().Be(1);
        c.Offer(Ev(5, "server", Server), T0.AddMilliseconds(1200)).Should().BeNull("both api events are taken");
    }

    [Fact]
    public void Two_own_sources_never_pair_with_each_other()
    {
        var c = new WorkloadCorrelator(BifrostDbProvider.SqlServer);
        c.Offer(Ev(1, "api", Api), T0);
        c.Offer(Ev(2, "console", Api), T0).Should().BeNull();
    }

    [Fact]
    public void A_statement_of_an_api_batch_pairs_with_the_server_event_for_that_statement()
    {
        // BifrostQL sends one batch per GraphQL query; Postgres reports each statement alone.
        var c = new WorkloadCorrelator(BifrostDbProvider.PostgreSql);
        c.Offer(Ev(1, "api", "SELECT id FROM orders WHERE customer_id = @p0;\r\nSELECT COUNT(*) FROM orders WHERE customer_id = @p0"), T0);
        c.Offer(Ev(2, "server", "SELECT COUNT(*) FROM orders WHERE customer_id = $1"), T0.AddMilliseconds(50)).Should().Be(1);
    }

    [Fact]
    public void Matches_is_the_same_rule()
    {
        WorkloadCorrelator.Matches(Ev(1, "api", Api), T0, Ev(2, "server", Server), T0.AddSeconds(1), BifrostDbProvider.SqlServer).Should().BeTrue();
        WorkloadCorrelator.Matches(Ev(1, "api", Api), T0, Ev(2, "server", Server), T0.AddSeconds(3), BifrostDbProvider.SqlServer).Should().BeFalse();
        WorkloadCorrelator.Matches(Ev(1, "api", Api), T0, Ev(2, "api", Api), T0, BifrostDbProvider.SqlServer).Should().BeFalse();
    }
}
