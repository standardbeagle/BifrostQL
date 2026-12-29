using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A binary key is named by the base64 its column reads as. A filter compared the column with
/// that text (PostgreSQL cast it to bytea as escape-format text: other bytes), so <c>_eq</c> and
/// <c>_in</c> on a bytea key found nothing. The base64 now binds as the bytes it names.
/// </summary>
public sealed class PostgresBinaryKeyFilterTests : IAsyncLifetime
{
    private const string Ddl =
        """
        CREATE TABLE keyed (k BYTEA PRIMARY KEY, label TEXT NOT NULL);
        INSERT INTO keyed VALUES ('\x00', 'zero'), ('\xdead', 'dead'), ('\x', 'empty');
        """;

    private PostgresGraphQlHost? _host;

    public async ValueTask InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync("binary_key_filter", Ddl, Array.Empty<string>());
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    private async Task<List<string?>> LabelsAsync(string filter)
    {
        using var reply = await _host!.PostAsync($"{{ keyed(filter: {filter}, sort: [label_asc]) {{ data {{ label }} }} }}");
        PostgresGraphQlHost.AssertNoErrors(reply);
        return reply.RootElement.GetProperty("data").GetProperty("keyed").GetProperty("data").EnumerateArray()
            .Select(r => r.GetProperty("label").GetString()).ToList();
    }

    [Fact]
    public async Task Eq_with_the_base64_a_key_reads_as_finds_its_row()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        (await LabelsAsync("""{ k: { _eq: "3q0=" } }""")).Should().Equal("dead");
        (await LabelsAsync("""{ k: { _eq: "AA==" } }""")).Should().Equal("zero");
        (await LabelsAsync("""{ k: { _eq: "" } }""")).Should().Equal("empty");
    }

    [Fact]
    public async Task In_and_neq_compare_the_bytes()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        (await LabelsAsync("""{ k: { _in: ["AA==", "3q0="] } }""")).Should().Equal("dead", "zero");
        (await LabelsAsync("""{ k: { _neq: "3q0=" } }""")).Should().Equal("empty", "zero");
    }

    [Fact]
    public async Task A_hex_literal_still_reaches_the_engine_as_text()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        // Control: \x hex is not base64, so PostgreSQL parses it, as before.
        (await LabelsAsync("""{ k: { _eq: "\\xdead" } }""")).Should().Equal("dead");
    }
}
