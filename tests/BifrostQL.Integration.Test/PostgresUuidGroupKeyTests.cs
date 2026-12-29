using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A <c>uuid</c> column's field is a GraphQL <c>String</c>, and Npgsql reads a grouped <c>uuid</c>
/// key as a <see cref="Guid"/>, which the String scalar refuses. A row read turned it into text;
/// a group row did not, so <c>&lt;table&gt;Aggregate(groupBy: [person_id]) { person_id _sum { … } }</c>
/// answered every key as null with "Error trying to resolve field 'person_id'." while the sums were
/// answered. Every foreign key of a uuid-keyed schema is a group key a report merges rows by.
/// </summary>
public sealed class PostgresUuidGroupKeyTests : IAsyncLifetime
{
    private const string PersonOne = "0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0";
    private const string PersonTwo = "22222222-2222-2222-2222-222222222222";

    private const string Ddl =
        $"""
        CREATE TABLE people (id UUID PRIMARY KEY, name TEXT NOT NULL);
        CREATE TABLE time_entries (
            id INT PRIMARY KEY,
            person_id UUID NULL REFERENCES people (id),
            spent_date DATE NOT NULL,
            minutes INT NOT NULL);
        INSERT INTO people VALUES ('{PersonOne}', 'one'), ('{PersonTwo}', 'two');
        INSERT INTO time_entries VALUES
            (1, '{PersonOne}', '2026-12-07', 90),
            (2, '{PersonOne}', '2026-12-08', 30),
            (3, '{PersonTwo}', '2026-12-07', 45),
            (4, NULL, '2026-12-08', 5);
        CREATE VIEW person_day_minutes AS
            SELECT person_id, spent_date, SUM(minutes)::int AS minutes FROM time_entries GROUP BY person_id, spent_date;
        """;

    private PostgresGraphQlHost? _host;

    public async ValueTask InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync("uuid_group_key", Ddl, []);
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    [Fact]
    public async Task GroupedByAUuidForeignKey_AnswersEachKeyAsText_BesideItsSum()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        using var reply = await _host!.PostAsync(
            "{ time_entriesAggregate(groupBy: [person_id], orderBy: [{ measure: sum, column: minutes, direction: desc }]) { person_id _count _sum { minutes } } }");
        PostgresGraphQlHost.AssertNoErrors(reply);

        // The key reads as the same lower-case text a row read of person_id gives; the NULL key stays null.
        reply.RootElement.GetProperty("data").GetRawText().Should().Be(
            "{\"time_entriesAggregate\":[" +
            $"{{\"person_id\":\"{PersonOne}\",\"_count\":2,\"_sum\":{{\"minutes\":120}}}}," +
            $"{{\"person_id\":\"{PersonTwo}\",\"_count\":1,\"_sum\":{{\"minutes\":45}}}}," +
            "{\"person_id\":null,\"_count\":1,\"_sum\":{\"minutes\":5}}]}");
    }

    [Fact]
    public async Task GroupedByAUuidAndADate_OnAViewWithAFilter_AnswersBothKeys()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        using var reply = await _host!.PostAsync(
            $"{{ person_day_minutesAggregate(filter: {{ person_id: {{ _eq: \"{PersonOne}\" }} }}, groupBy: [person_id, spent_date], orderBy: [{{ measure: sum, column: minutes, direction: desc }}]) {{ person_id spent_date _sum {{ minutes }} }} }}");
        PostgresGraphQlHost.AssertNoErrors(reply);

        reply.RootElement.GetProperty("data").GetRawText().Should().Be(
            "{\"person_day_minutesAggregate\":[" +
            $"{{\"person_id\":\"{PersonOne}\",\"spent_date\":\"2026-12-07\",\"_sum\":{{\"minutes\":90}}}}," +
            $"{{\"person_id\":\"{PersonOne}\",\"spent_date\":\"2026-12-08\",\"_sum\":{{\"minutes\":30}}}}]}}");
    }

    [Fact]
    public async Task AGroupKeyAnswersTheTextARowReadOfTheSameColumnGives()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        using var rows = await _host!.PostAsync("{ time_entries(filter: { id: { _eq: 1 } }) { data { person_id } } }");
        using var groups = await _host!.PostAsync(
            $"{{ time_entriesAggregate(filter: {{ id: {{ _eq: 1 }} }}, groupBy: [person_id]) {{ person_id }} }}");
        PostgresGraphQlHost.AssertNoErrors(rows);
        PostgresGraphQlHost.AssertNoErrors(groups);

        var rowKey = rows.RootElement.GetProperty("data").GetProperty("time_entries").GetProperty("data")[0].GetProperty("person_id").GetString();
        var groupKey = groups.RootElement.GetProperty("data").GetProperty("time_entriesAggregate")[0].GetProperty("person_id").GetString();
        groupKey.Should().Be(rowKey).And.Be(PersonOne);
    }
}
