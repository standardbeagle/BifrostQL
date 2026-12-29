using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// PostgreSQL columns BifrostQL reads as text (uuid, bytea, enums, dates and timestamps,
/// user-defined types) go through the dialect's text projection. That projection was
/// <c>format('%s', x)</c>, and PostgreSQL's <c>format</c> renders a NULL argument as an empty
/// string, so a SQL NULL in any of them reached every front door as <c>""</c>. Found by the
/// TypeMuseum scenario.
/// </summary>
public sealed class PostgresTextReadNullTests : IAsyncLifetime
{
    private const string Ddl =
        """
        CREATE TYPE mood AS ENUM ('calm', 'ecstatic');
        CREATE TABLE exhibits (
            id INT PRIMARY KEY,
            tag UUID NULL,
            blob BYTEA NULL,
            feeling mood NULL,
            opened DATE NULL,
            seen TIMESTAMPTZ NULL,
            name TEXT NULL);
        INSERT INTO exhibits VALUES
            (1, '0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0', '\x00ff', 'calm', '2024-02-29', '2024-03-10 02:30:00+00', 'set'),
            (2, NULL, NULL, NULL, NULL, NULL, NULL);
        """;

    private PostgresGraphQlHost? _host;

    public async ValueTask InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync("text_read_null", Ddl, []);
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    [Fact]
    public async Task NullInATextReadColumn_ReadsAsNull_NotEmpty()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        using var reply = await _host!.PostAsync("{ exhibits(filter: { id: { _eq: 2 } }) { data { tag blob feeling opened seen name } } }");
        PostgresGraphQlHost.AssertNoErrors(reply);

        reply.RootElement.GetProperty("data").GetRawText().Should().Be(
            """{"exhibits":{"data":[{"tag":null,"blob":null,"feeling":null,"opened":null,"seen":null,"name":null}]}}""");
    }

    [Fact]
    public async Task ValuesInTextReadColumns_StillReadAsText()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        // Paired control: the same projection still carries a present value.
        using var reply = await _host!.PostAsync("{ exhibits(filter: { id: { _eq: 1 } }) { data { tag feeling opened name } } }");
        PostgresGraphQlHost.AssertNoErrors(reply);

        reply.RootElement.GetProperty("data").GetRawText().Should().Be(
            """{"exhibits":{"data":[{"tag":"0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0","feeling":"calm","opened":"2024-02-29","name":"set"}]}}""");
    }
}
