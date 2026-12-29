using System.Text.Json;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A PostgreSQL enum column sorted by its label text, not by the type's declared order, on a
/// table and on a materialized view alike. The read projects such a column as text under its own
/// name, and a bare <c>ORDER BY "priority"</c> binds to that output column first, so the rows
/// came back <c>critical, high, low, medium</c>. The same held for every column the read casts to
/// text whose native order differs from its text: <c>inet</c> (<c>10.0.0.10</c> before
/// <c>10.0.0.2</c>) and <c>interval</c> (<c>1 day</c> before <c>10:00:00</c>). A range filter
/// compares the native value, so a sort and a <c>_gt</c> filter disagreed about the order, and a
/// page sorted on the column took its rows from the text order.
/// </summary>
public sealed class PostgresNativeSortOrderTests : IAsyncLifetime
{
    // Declared order low < medium < high < critical; as text: critical < high < low < medium.
    private const string Ddl =
        """
        CREATE TYPE priority AS ENUM ('low', 'medium', 'high', 'critical');
        CREATE TABLE ticket (id INT PRIMARY KEY, priority priority NOT NULL, addr inet, span interval);
        INSERT INTO ticket VALUES
            (1, 'high',     '10.0.0.10', '1 day'),
            (2, 'low',      '10.0.0.2',  '10:00:00'),
            (3, 'critical', '9.0.0.1',   '2 days'),
            (4, 'medium',   '10.0.0.3',  '00:30:00'),
            (5, 'low',      '192.168.0.1', '3 hours');
        CREATE MATERIALIZED VIEW ticket_mv AS SELECT id, priority FROM ticket;
        """;

    private PostgresGraphQlHost? _host;

    public async ValueTask InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync("native_sort_order", Ddl, Array.Empty<string>());
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    private async Task<List<string>> ReadAsync(string table, string args, string column)
    {
        var reply = await _host!.PostAsync("{ " + table + "(" + args + ") { data { id " + column + " } } }");
        PostgresGraphQlHost.AssertNoErrors(reply);
        return reply.RootElement.GetProperty("data").GetProperty(table).GetProperty("data").EnumerateArray()
            .Select(r => $"{r.GetProperty("id").GetInt32()}:{r.GetProperty(column).GetString()}").ToList();
    }

    [Fact]
    public async Task An_enum_column_sorts_in_its_declared_order_on_a_table()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        (await ReadAsync("ticket", "sort: [priority_asc]", "priority"))
            .Should().Equal("2:low", "5:low", "4:medium", "1:high", "3:critical");
        // Desc is the control that the sort reaches the query at all; the key tie-break stays asc.
        (await ReadAsync("ticket", "sort: [priority_desc]", "priority"))
            .Should().Equal("3:critical", "1:high", "4:medium", "2:low", "5:low");
    }

    [Fact]
    public async Task An_enum_column_sorts_in_its_declared_order_on_a_materialized_view()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        // A view has no key, so ties keep no order: compare the labels alone.
        (await ReadAsync("ticket_mv", "sort: [priority_asc]", "priority")).Select(r => r.Split(':')[1])
            .Should().Equal("low", "low", "medium", "high", "critical");
        (await ReadAsync("ticket_mv", "sort: [priority_desc]", "priority")).Select(r => r.Split(':')[1])
            .Should().Equal("critical", "high", "medium", "low", "low");
    }

    [Fact]
    public async Task Pages_sorted_on_an_enum_follow_the_declared_order_and_agree_with_a_range_filter()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        var pages = new List<string>();
        for (var offset = 0; offset < 5; offset += 2)
            pages.AddRange(await ReadAsync("ticket", $"sort: [priority_asc], limit: 2, offset: {offset}", "priority"));
        pages.Should().Equal("2:low", "5:low", "4:medium", "1:high", "3:critical");

        // The filter compares the enum natively: what sorts after "medium" is what _gt returns.
        (await ReadAsync("ticket", """sort: [priority_asc], filter: { priority: { _gt: "medium" } }""", "priority"))
            .Should().Equal("1:high", "3:critical");
    }

    [Fact]
    public async Task Inet_and_interval_columns_sort_by_their_values_not_their_text()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        (await ReadAsync("ticket", "sort: [addr_asc]", "addr")).Select(r => r.Split(':')[0])
            .Should().Equal(new[] { "3", "2", "4", "1", "5" }, "9.0.0.1 < 10.0.0.2 < 10.0.0.3 < 10.0.0.10 < 192.168.0.1");
        (await ReadAsync("ticket", "sort: [span_asc]", "span")).Select(r => r.Split(':')[0])
            .Should().Equal(new[] { "4", "5", "2", "1", "3" }, "30 min < 3 h < 10 h < 1 day < 2 days");
    }
}
