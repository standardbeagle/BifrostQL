using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Ddl;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BifrostQL.Dba.Test;

/// <summary>
/// Apply runs only what a confirmed preview rendered (spec 2f): a token is single use, expires
/// after ten minutes, and belongs to the connection it was rendered on.
/// </summary>
public sealed class DdlPreviewStoreTests
{
    private static readonly DbaDdlPlan Plan = new(
        "reindex", ["REINDEX \"ix_orders_customer\""], false, [], true, null, new DbaDdlEstimate(null, "seconds"));

    private readonly FakeTimeProvider _clock = new(DateTimeOffset.Parse("2026-12-09T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    private readonly object _connection = new();

    [Fact]
    public void A_token_returns_exactly_the_stored_statements_once()
    {
        var store = new DbaDdlPreviewStore(_clock);
        var token = store.Store(Plan, _connection);

        store.Take(token, _connection).Statements.Should().Equal(Plan.Statements);
        var again = () => store.Take(token, _connection);
        again.Should().Throw<ArgumentException>().WithMessage(DbaDdlPreviewStore.ExpiredMessage);
    }

    [Fact]
    public void A_token_expires_after_its_lifetime_and_not_before()
    {
        var store = new DbaDdlPreviewStore(_clock);
        var early = store.Store(Plan, _connection);
        var late = store.Store(Plan, _connection);

        _clock.Advance(DbaDdlPreviewStore.Lifetime - TimeSpan.FromSeconds(1));
        store.Take(early, _connection).Should().BeSameAs(Plan);

        _clock.Advance(TimeSpan.FromSeconds(1));
        var expired = () => store.Take(late, _connection);
        expired.Should().Throw<ArgumentException>().WithMessage(DbaDdlPreviewStore.ExpiredMessage);
    }

    [Fact]
    public void A_token_from_another_connection_is_refused_and_burned()
    {
        var store = new DbaDdlPreviewStore(_clock);
        var token = store.Store(Plan, _connection);

        var other = () => store.Take(token, new object());
        other.Should().Throw<ArgumentException>().WithMessage(DbaDdlPreviewStore.ExpiredMessage);
        var original = () => store.Take(token, _connection);
        original.Should().Throw<ArgumentException>("a refused take consumes the token too");
    }

    [Fact]
    public void A_connection_change_clears_every_token()
    {
        var store = new DbaDdlPreviewStore(_clock);
        var token = store.Store(Plan, _connection);
        store.Clear();
        var act = () => store.Take(token, _connection);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Tokens_are_unguessable_and_distinct()
    {
        var store = new DbaDdlPreviewStore(_clock);
        var tokens = Enumerable.Range(0, 50).Select(_ => store.Store(Plan, _connection)).ToList();
        tokens.Should().OnlyHaveUniqueItems();
        tokens.Should().AllSatisfy(t => t.Should().MatchRegex("^[A-Za-z0-9_-]{32}$"));
        var guess = () => store.Take("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", _connection);
        guess.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void The_store_is_bounded()
    {
        var store = new DbaDdlPreviewStore(_clock);
        var first = store.Store(Plan, _connection);
        for (var i = 0; i < DbaDdlPreviewStore.MaxEntries + 10; i++)
            store.Store(Plan, _connection);
        store.Count.Should().BeLessThanOrEqualTo(DbaDdlPreviewStore.MaxEntries);
        var evicted = () => store.Take(first, _connection);
        evicted.Should().Throw<ArgumentException>("the oldest preview is evicted first");
    }
}
