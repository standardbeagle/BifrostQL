using System.Text.Json;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A column of a PostgreSQL enum type (<c>CREATE TYPE ... AS ENUM</c>) is written and filtered
/// with its labels as strings. Npgsql binds a string as <c>text</c>, and PostgreSQL has no
/// implicit cast from text to an enum, so the parameter must be cast to the column's own type,
/// read from <c>udt_schema</c>/<c>udt_name</c>. Without the cast an insert, an update, a small
/// batch and a filter all failed with <c>DATABASE_ERROR</c> ("column is of type order_side but
/// expression is of type text"), while a batch above <c>bulk-batch-threshold</c> succeeded through
/// its staging table.
/// <para>A bulk-sized batch did not take the fast path either: binary COPY found no
/// <c>NpgsqlDbType</c> for the enum staging column, and the chunked load's text parameters
/// failed the same way, so the batch fell back to the per-row path with a warning.</para>
/// </summary>
public sealed class PostgresEnumTypeColumnWriteTests : IAsyncLifetime
{
    private const string Ddl =
        """
        CREATE SCHEMA trading;
        CREATE TYPE trading."Order Side" AS ENUM ('buy', 'sell');
        CREATE TABLE orders (id INT PRIMARY KEY, side trading."Order Side" NOT NULL, note TEXT);
        INSERT INTO orders VALUES (1, 'buy', 'seed'), (2, 'buy', 'seed');
        """;

    private PostgresGraphQlHost? _host;
    private readonly CapturingLoggerProvider _logs = new();

    public async ValueTask InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync("enum_type_writes", Ddl,
            new[] { "public.orders { bulk-batch-threshold: 50 }" },
            services: s => s.AddSingleton<ILoggerProvider>(_logs));
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    [Fact]
    public async Task Insert_writes_the_label()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        PostgresGraphQlHost.AssertNoErrors(await _host!.PostAsync("""mutation { orders(insert: { id: 3, side: "sell" }) }"""));
        (await SidesAsync()).Should().Equal("1:buy", "2:buy", "3:sell");
    }

    [Fact]
    public async Task Update_writes_the_label()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        PostgresGraphQlHost.AssertNoErrors(await _host!.PostAsync("""mutation { orders(update: { id: 1, side: "sell" }) }"""));
        (await SidesAsync()).Should().Equal("1:sell", "2:buy");
    }

    [Fact]
    public async Task A_batch_of_two_inserts_and_an_update_writes_the_labels()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        var reply = await _host!.PostAsync(
            """mutation { orders_batch(actions: [{ insert: { id: 3, side: "sell" } }, { insert: { id: 4, side: "buy" } }, { update: { id: 2, side: "sell" } }]) }""");
        PostgresGraphQlHost.AssertNoErrors(reply);
        reply.RootElement.GetProperty("data").GetProperty("orders_batch").GetInt32().Should().Be(3);
        (await SidesAsync()).Should().Equal("1:buy", "2:sell", "3:sell", "4:buy");
    }

    [Fact]
    public async Task A_bulk_sized_batch_stages_the_labels_without_falling_back()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        var actions = Enumerable.Range(10, 55).Select(i => $"{{ insert: {{ id: {i}, side: \"{(i % 2 == 0 ? "buy" : "sell")}\" }} }}");

        var reply = await _host!.PostAsync($"mutation {{ orders_batch(actions: [{string.Join(", ", actions)}]) }}");

        PostgresGraphQlHost.AssertNoErrors(reply);
        (await _host.CountAsync("SELECT count(*) FROM orders WHERE id >= 10 AND side::text = CASE WHEN id % 2 = 0 THEN 'buy' ELSE 'sell' END")).Should().Be(55);
        var bulk = _logs.Lines.Where(l => l.Category == "BifrostQL.BulkBatch").Select(l => l.Message).ToList();
        bulk.Should().NotContain(m => m.Contains("staging failed", StringComparison.Ordinal), "the enum column stages by binary COPY");
        bulk.Should().NotContain(m => m.Contains("skipped for orders", StringComparison.Ordinal), "control: the planner offered the fast path");
    }

    [Fact]
    public async Task Filters_compare_the_label()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        await _host!.CountAsync("UPDATE orders SET side = 'sell' WHERE id = 2 RETURNING 1");

        var eq = await _host.PostAsync("""{ orders(filter: { side: { _eq: "sell" } }) { data { id side } } }""");
        Ids(eq).Should().Equal(2);
        var inList = await _host.PostAsync("""{ orders(filter: { side: { _in: ["buy", "sell"] } }, sort: [id_asc]) { data { id } } }""");
        Ids(inList).Should().Equal(1, 2);
        var neq = await _host.PostAsync("""{ orders(filter: { side: { _neq: "sell" } }) { data { id side } } }""");
        Ids(neq).Should().Equal(1);
    }

    [Fact]
    public async Task A_label_the_type_lacks_is_an_invalid_value()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        var error = PostgresGraphQlHost.FirstError(await _host!.PostAsync("""mutation { orders(insert: { id: 5, side: "hold" }) }"""));
        error.GetProperty("extensions").GetProperty("code").GetString().Should().Be("INVALID_VALUE");
        (await _host.CountAsync("SELECT count(*) FROM orders WHERE id = 5")).Should().Be(0);
    }

    private async Task<List<string>> SidesAsync() =>
        (await _host!.RowsAsync("SELECT id, side::text AS side FROM orders ORDER BY id")).Select(r => $"{r["id"]}:{r["side"]}").ToList();

    private static List<int> Ids(JsonDocument reply)
    {
        PostgresGraphQlHost.AssertNoErrors(reply);
        return reply.RootElement.GetProperty("data").GetProperty("orders").GetProperty("data").EnumerateArray()
            .Select(r => r.GetProperty("id").GetInt32()).ToList();
    }
}
