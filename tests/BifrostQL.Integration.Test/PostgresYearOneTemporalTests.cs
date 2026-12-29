using BifrostQL.Core.Resolvers;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Integration.Test;

/// <summary>
/// Npgsql writes <see cref="DateTime.MinValue"/>, <see cref="DateOnly.MinValue"/> and
/// <see cref="DateTimeOffset.MinValue"/> as PostgreSQL's <c>-infinity</c>, not as year 0001
/// (and the MaxValues as <c>infinity</c>), unless the process sets
/// <c>Npgsql.DisableDateTimeInfinityConversions</c>. A typed year-0001 value from a front door
/// that decodes temporal values (gRPC's Timestamp, an adapter's intent) therefore stored
/// <c>-infinity</c> and, as a key, found nothing: gRPC Get of a <c>0001-01-01</c> date key
/// answered NOT_FOUND. Every bind now sends those values as the text PostgreSQL reads as the
/// year-0001 (or year-9999) value.
/// </summary>
public sealed class PostgresYearOneTemporalTests : IAsyncLifetime
{
    private const string Ddl =
        """
        CREATE TABLE days (k DATE PRIMARY KEY, label TEXT NOT NULL);
        CREATE TABLE moments (k TIMESTAMP(6) PRIMARY KEY, at TIMESTAMPTZ(6) NULL, label TEXT NOT NULL);
        INSERT INTO days VALUES ('0001-01-01', 'first'), ('9999-12-31', 'last');
        INSERT INTO moments VALUES ('0001-01-01 00:00:00', NULL, 'first');
        """;

    private PostgresGraphQlHost? _host;

    public async ValueTask InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync("year_one_temporal", Ddl, Array.Empty<string>());
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    private Task<MutationIntentResult> UpdateAsync(string table, object key, Dictionary<string, object?> data) =>
        _host!.Services.GetRequiredService<IMutationIntentExecutor>().ExecuteAsync(new MutationIntent
        {
            Table = table,
            Action = MutationIntentAction.Update,
            Data = data,
            PrimaryKey = [key],
        });

    [Fact]
    public async Task A_year_one_date_key_addresses_its_row()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        var result = await UpdateAsync("days", DateOnly.MinValue, new() { ["label"] = "first!" });

        result.AffectedRows.Should().Be(1);
        (await _host!.RowsAsync("SELECT k::text AS k, label FROM days ORDER BY k")).Select(r => $"{r["k"]}={r["label"]}")
            .Should().Equal("0001-01-01=first!", "9999-12-31=last");
    }

    [Fact]
    public async Task A_year_9999_date_key_addresses_its_row()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        var result = await UpdateAsync("days", DateOnly.MaxValue, new() { ["label"] = "last!" });

        result.AffectedRows.Should().Be(1);
        (await _host!.CountAsync("SELECT count(*) FROM days WHERE k = '9999-12-31' AND label = 'last!'")).Should().Be(1);
    }

    [Fact]
    public async Task A_year_one_timestamp_key_addresses_its_row_and_a_year_one_instant_is_stored_as_year_one()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        var result = await UpdateAsync("moments", DateTime.MinValue, new() { ["at"] = DateTimeOffset.MinValue });

        result.AffectedRows.Should().Be(1);
        var row = (await _host!.RowsAsync("SELECT k::text AS k, (at AT TIME ZONE 'UTC')::text AS at FROM moments")).Single();
        row["k"].Should().Be("0001-01-01 00:00:00");
        row["at"].Should().Be("0001-01-01 00:00:00", "the instant is year 0001, not -infinity");
    }
}
