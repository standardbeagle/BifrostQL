using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A PostgreSQL <c>bytea</c> column reads as base64, the form every other engine's binary column
/// reads as and the form a write takes. It read as PostgreSQL's <c>\x</c> hex text, because the
/// dialect projected bytea through a text cast, so a value read from one engine could not be
/// compared with, or written back to, another.
/// </summary>
public sealed class PostgresByteaReadTests : IAsyncLifetime
{
    private const string Ddl =
        """
        CREATE TABLE blobs (id INT PRIMARY KEY, data BYTEA NULL);
        INSERT INTO blobs VALUES (1, '\x00ff10'), (2, '\x'), (3, NULL), (4, decode(repeat('ab', 100), 'hex'));
        """;

    private PostgresGraphQlHost? _host;

    public async ValueTask InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync("bytea_read", Ddl, Array.Empty<string>());
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    [Fact]
    public async Task GraphQl_reads_bytea_as_base64()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        using var reply = await _host!.PostAsync("{ blobs(sort: [id_asc]) { data { id data } } }");
        PostgresGraphQlHost.AssertNoErrors(reply);

        var values = reply.RootElement.GetProperty("data").GetProperty("blobs").GetProperty("data").EnumerateArray()
            .Select(r => r.GetProperty("data").GetString()).ToList();
        values.Should().Equal(
            Convert.ToBase64String([0x00, 0xFF, 0x10]),
            "",
            null,
            // Longer than encode()'s 76-character line: one unbroken base64 string.
            Convert.ToBase64String(Enumerable.Repeat((byte)0xAB, 100).ToArray()));
    }

    [Fact]
    public async Task A_bytea_value_read_back_writes_the_same_bytes()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        using var reply = await _host!.PostAsync("{ blobs(filter: { id: { _eq: 1 } }) { data { data } } }");
        var read = reply.RootElement.GetProperty("data").GetProperty("blobs").GetProperty("data")[0].GetProperty("data").GetString();

        PostgresGraphQlHost.AssertNoErrors(await _host.PostAsync($$"""mutation { blobs(insert: { id: 5, data: "{{read}}" }) }"""));

        (await _host.RowsAsync("SELECT encode(data, 'hex') AS hex FROM blobs WHERE id = 5"))[0]["hex"].Should().Be("00ff10");
    }
}
