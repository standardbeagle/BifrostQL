using System.Text.Json;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// X-22: a pattern filter (<c>_contains</c>, <c>_starts_with</c>, <c>_ends_with</c>) on a
/// <c>citext</c> column compares as the column does, case-insensitively. The UI-009 fix matched
/// a pattern against the text of every column the dialect casts for reading, and a
/// <c>citext</c> column reaches the filter by its catalog type (<c>"public"."citext"</c>), which
/// was cast with <c>format('%s', …)</c> to <c>text</c>: "desig" no longer found "Designer". A
/// plain <c>text</c> column stays case-sensitive, so the match is the column's, not a rewrite.
/// </summary>
public sealed class PostgresCitextPatternFilterTests : IAsyncLifetime
{
    private const string Ddl =
        """
        CREATE EXTENSION IF NOT EXISTS citext;
        CREATE TYPE clob AS ENUM ('alpha', 'beta');
        CREATE TABLE roles (id INT PRIMARY KEY, name citext NOT NULL, email citext NULL, code text NOT NULL, kind clob NULL);
        INSERT INTO roles VALUES
            (1, 'Designer', 'ada@studio.test', 'Designer', 'alpha'),
            (2, 'Developer', 'bob@studio.test', 'Developer', 'beta'),
            (3, 'Acme Dental', NULL, 'Acme Dental', NULL);
        """;

    private PostgresGraphQlHost? _host;

    public async ValueTask InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync("citext_pattern_filter", Ddl, Array.Empty<string>());
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    [Theory]
    [InlineData("name", "_contains", "desig", 1)]
    [InlineData("name", "_contains", "DESIG", 1)]
    [InlineData("name", "_contains", "acme", 3)]
    [InlineData("name", "_starts_with", "dev", 2)]
    [InlineData("name", "_ends_with", "DENTAL", 3)]
    [InlineData("email", "_contains", "ADA@", 1)]
    [InlineData("email", "_icontains", "ADA@", 1)]
    [InlineData("name", "_eq", "designer", 1)]
    public async Task A_pattern_on_a_citext_column_matches_whatever_case_is_typed(string column, string op, string value, int expected)
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        var reply = await _host!.PostAsync($$"""{ roles(filter: { {{column}}: { {{op}}: "{{value}}" } }, sort: [id_asc]) { data { id } } }""");

        Ids(reply).Should().Equal(expected);
    }

    [Fact]
    public async Task A_negated_pattern_on_a_citext_column_is_case_insensitive_too()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        var reply = await _host!.PostAsync("""{ roles(filter: { name: { _ncontains: "DESIG" } }, sort: [id_asc]) { data { id } } }""");

        Ids(reply).Should().Equal(2, 3);
    }

    [Fact]
    public async Task A_pattern_on_a_text_column_stays_case_sensitive()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        Ids(await _host!.PostAsync("""{ roles(filter: { code: { _contains: "desig" } }) { data { id } } }""")).Should().BeEmpty();
        Ids(await _host.PostAsync("""{ roles(filter: { code: { _contains: "Desig" } }) { data { id } } }""")).Should().Equal(1);
    }

    [Fact]
    public async Task A_pattern_on_an_enum_named_like_a_character_type_is_matched_as_its_text()
    {
        // An enum that happens to be called clob (a character type on other engines) has no
        // LIKE; only citext is compared uncast by its catalog name.
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        Ids(await _host!.PostAsync("""{ roles(filter: { kind: { _contains: "lph" } }) { data { id } } }""")).Should().Equal(1);
    }

    [Fact]
    public async Task A_citext_column_still_reads_as_its_text()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        var reply = await _host!.PostAsync("""{ roles(filter: { id: { _eq: 1 } }) { data { name email } } }""");

        PostgresGraphQlHost.AssertNoErrors(reply);
        var row = reply.RootElement.GetProperty("data").GetProperty("roles").GetProperty("data")[0];
        row.GetProperty("name").GetString().Should().Be("Designer");
        row.GetProperty("email").GetString().Should().Be("ada@studio.test");
    }

    private static List<int> Ids(JsonDocument reply)
    {
        PostgresGraphQlHost.AssertNoErrors(reply);
        return reply.RootElement.GetProperty("data").GetProperty("roles").GetProperty("data").EnumerateArray()
            .Select(r => r.GetProperty("id").GetInt32()).ToList();
    }
}
