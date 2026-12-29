using System.Text.Json;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// An array column whose element is an extension type (<c>citext[]</c>) or an enum
/// (<c>trading."Order Side"[]</c>) is written and filtered through <c>/graphql</c> with its
/// PostgreSQL array literal as a string (<c>"{A@x,b@x}"</c>). Npgsql binds that string as
/// <c>text</c>, and PostgreSQL has no implicit cast from text to such an array, so the parameter
/// is cast to the column's own array type, read from <c>udt_schema</c>/<c>udt_name</c>
/// (<c>"public"."_citext"</c>). Before, only a fixed list of built-in element types was cast, and
/// an insert into a <c>citext[]</c> column failed with <c>DATABASE_ERROR</c> ("column is of type
/// citext[] but expression is of type text", 42804).
/// </summary>
public sealed class PostgresExtensionArrayColumnWriteTests : IAsyncLifetime
{
    private const string Ddl =
        """
        CREATE EXTENSION IF NOT EXISTS citext;
        CREATE SCHEMA trading;
        CREATE TYPE trading."Order Side" AS ENUM ('buy', 'sell');
        CREATE TABLE messages (id INT PRIMARY KEY, recipients citext[] NOT NULL, sides trading."Order Side"[]);
        INSERT INTO messages VALUES (1, '{seed@x}', '{buy}');
        """;

    private PostgresGraphQlHost? _host;

    public async ValueTask InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync("extension_array_writes", Ddl, Array.Empty<string>());
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    [Fact]
    public async Task Insert_of_a_citext_array_answers_the_row()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        PostgresGraphQlHost.AssertNoErrors(await _host!.PostAsync("""mutation { messages(insert: { id: 2, recipients: "{A@x,b@x}" }) }"""));

        var reply = await _host.PostAsync("""{ messages(filter: { id: { _eq: 2 } }) { data { id recipients } } }""");
        Rows(reply).Should().Equal("2:{A@x,b@x}");
        (await _host.CountAsync("SELECT count(*) FROM messages WHERE id = 2 AND recipients = ARRAY['A@x','b@x']::citext[]")).Should().Be(1);
    }

    [Fact]
    public async Task A_filter_on_a_citext_array_compares_case_insensitively()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        await _host!.CountAsync("INSERT INTO messages (id, recipients) VALUES (3, '{A@x,b@x}'), (4, '{c@x}') RETURNING 1");

        var eq = await _host.PostAsync("""{ messages(filter: { recipients: { _eq: "{a@X,B@x}" } }) { data { id recipients } } }""");
        Rows(eq).Should().Equal("3:{A@x,b@x}");
        var neq = await _host.PostAsync("""{ messages(filter: { recipients: { _neq: "{a@X,B@x}" } }, sort: [id_asc]) { data { id recipients } } }""");
        Rows(neq).Should().Equal("1:{seed@x}", "4:{c@x}");
    }

    [Fact]
    public async Task Update_writes_a_citext_array()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        PostgresGraphQlHost.AssertNoErrors(await _host!.PostAsync("""mutation { messages(update: { id: 1, recipients: "{Z@x}" }) }"""));
        (await _host.CountAsync("SELECT count(*) FROM messages WHERE id = 1 AND recipients = '{z@X}'::citext[]")).Should().Be(1);
    }

    [Fact]
    public async Task An_enum_array_is_cast_to_its_own_array_type_too()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        PostgresGraphQlHost.AssertNoErrors(await _host!.PostAsync("""mutation { messages(insert: { id: 5, recipients: "{e@x}", sides: "{buy,sell}" }) }"""));
        (await _host.CountAsync("""SELECT count(*) FROM messages WHERE id = 5 AND sides = '{buy,sell}'::trading."Order Side"[]""")).Should().Be(1);
    }

    private static List<string> Rows(JsonDocument reply)
    {
        PostgresGraphQlHost.AssertNoErrors(reply);
        return reply.RootElement.GetProperty("data").GetProperty("messages").GetProperty("data").EnumerateArray()
            .Select(r => $"{r.GetProperty("id").GetInt32()}:{r.GetProperty("recipients").GetString()}").ToList();
    }
}
