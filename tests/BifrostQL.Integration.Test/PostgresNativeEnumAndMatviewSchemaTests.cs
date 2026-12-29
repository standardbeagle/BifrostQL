using System.Text.Json;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// H-54: a column of a PostgreSQL enum type reported only <c>USER-DEFINED</c> and no
/// <c>enumValues</c>, so the editor's form gave it a free-text box. Its labels come from
/// <c>pg_enum</c> in their declared order, and an <c>enum-values</c> rule still wins.
/// <para>Seen in the same pass: a materialized view was missing from the model altogether, because
/// information_schema lists none. It is read from pg_class/pg_attribute, and offered read-only.</para>
/// </summary>
public sealed class PostgresNativeEnumAndMatviewSchemaTests : IAsyncLifetime
{
    private const string Ddl =
        """
        CREATE SCHEMA shop;
        CREATE TYPE shop."Order Status" AS ENUM ('pending', 'it''s shipped', 'delivered');
        CREATE TYPE mood AS ENUM ('sad', 'ok', 'happy');
        ALTER TYPE mood ADD VALUE 'meh' BEFORE 'ok';
        CREATE TABLE orders (id INT PRIMARY KEY, status shop."Order Status" NOT NULL, mood mood, overridden mood, note TEXT);
        INSERT INTO orders VALUES (1, 'pending', 'ok', 'sad', 'a'), (2, 'delivered', 'happy', NULL, 'b');
        CREATE MATERIALIZED VIEW order_summary AS
            SELECT status, count(*)::int AS order_count, max(note)::varchar(20) AS last_note FROM orders GROUP BY status;
        """;

    private PostgresGraphQlHost? _host;

    public async ValueTask InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync("native_enum_matview", Ddl,
            new[] { "public.orders.overridden { enum-values: sad, happy }" });
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    private async Task<Dictionary<string, JsonElement>> ColumnsAsync(string table)
    {
        var reply = await _host!.PostAsync("{ _dbSchema { dbName allowedActions columns { dbName dbType enumValues } } }");
        PostgresGraphQlHost.AssertNoErrors(reply);
        var schema = reply.RootElement.GetProperty("data").GetProperty("_dbSchema").EnumerateArray()
            .Single(t => t.GetProperty("dbName").GetString() == table);
        return schema.GetProperty("columns").EnumerateArray().ToDictionary(c => c.GetProperty("dbName").GetString()!, c => c);
    }

    private static string[]? Values(JsonElement column)
        => column.GetProperty("enumValues").ValueKind == JsonValueKind.Null
            ? null
            : column.GetProperty("enumValues").EnumerateArray().Select(v => v.GetString()!).ToArray();

    [Fact]
    public async Task An_enum_column_publishes_its_labels_in_declared_order()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        var columns = await ColumnsAsync("orders");

        Values(columns["status"]).Should().Equal("pending", "it's shipped", "delivered");
        Values(columns["mood"]).Should().Equal("sad", "meh", "ok", "happy");
        Values(columns["note"]).Should().BeNull("control: a text column has no values");
    }

    [Fact]
    public async Task An_enum_values_rule_wins_over_the_native_labels()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        Values((await ColumnsAsync("orders"))["overridden"]).Should().Equal("sad", "happy");
    }

    [Fact]
    public async Task A_write_outside_the_labels_is_refused_with_the_values_it_accepts()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        var reply = await _host!.PostAsync("""mutation { orders(insert: { id: 3, status: "lost" }) }""");

        var error = PostgresGraphQlHost.FirstError(reply);
        error.GetProperty("message").GetString().Should().Contain("must be one of: pending, it's shipped, delivered");
        // The database refuses a label its type lacks with INVALID_VALUE; refused first by server
        // validation, it keeps that code (protocol-adapter-security invariant 10)...
        error.GetProperty("extensions").GetProperty("code").GetString().Should().Be("INVALID_VALUE");
        // ...while a declared enum-values rule, which the database would not enforce, keeps a rule's code.
        var ruled = PostgresGraphQlHost.FirstError(await _host.PostAsync("""mutation { orders(insert: { id: 4, status: "pending", overridden: "ok" }) }"""));
        ruled.GetProperty("message").GetString().Should().Contain("must be one of: sad, happy");
        ruled.GetProperty("extensions").GetProperty("code").GetString().Should().NotBe("INVALID_VALUE");
        PostgresGraphQlHost.AssertNoErrors(await _host.PostAsync("""mutation { orders(insert: { id: 3, status: "it's shipped" }) }"""));
    }

    [Fact]
    public async Task A_materialized_view_is_in_the_model_with_its_columns_and_reads()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        var columns = await ColumnsAsync("order_summary");

        columns.Keys.Should().Equal("status", "order_count", "last_note");
        Values(columns["status"]).Should().Equal("pending", "it's shipped", "delivered");
        columns["order_count"].GetProperty("dbType").GetString().Should().Be("integer");
        columns["last_note"].GetProperty("dbType").GetString().Should().Be("character varying");

        // Reads, sorted on the server in the enum's declared order (pending before delivered, the
        // reverse of their text), as the owner's table sorts the same column; desc is the control
        // that the sort reaches the query at all.
        (await SummaryAsync("status_asc")).Should().Equal("pending:1", "delivered:1");
        (await SummaryAsync("status_desc")).Should().Equal("delivered:1", "pending:1");
        // Rows 1 and 2 only: the write fact in this class may already have added row 3.
        var table = await _host!.PostAsync("{ orders(sort: [status_asc], filter: { id: { _in: [1, 2] } }) { data { status } } }");
        PostgresGraphQlHost.AssertNoErrors(table);
        table.RootElement.GetProperty("data").GetProperty("orders").GetProperty("data").EnumerateArray()
            .Select(r => r.GetProperty("status").GetString()).Should().Equal("pending", "delivered");
    }

    private async Task<List<string>> SummaryAsync(string sort)
    {
        var reply = await _host!.PostAsync("{ order_summary(sort: [" + sort + "]) { data { status order_count } } }");
        PostgresGraphQlHost.AssertNoErrors(reply);
        return reply.RootElement.GetProperty("data").GetProperty("order_summary").GetProperty("data").EnumerateArray()
            .Select(r => $"{r.GetProperty("status").GetString()}:{r.GetProperty("order_count").GetInt32()}").ToList();
    }

    [Fact]
    public async Task A_materialized_view_offers_no_write()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        var reply = await _host!.PostAsync("{ _dbSchema { dbName allowedActions } }");
        PostgresGraphQlHost.AssertNoErrors(reply);
        var actions = reply.RootElement.GetProperty("data").GetProperty("_dbSchema").EnumerateArray()
            .ToDictionary(t => t.GetProperty("dbName").GetString()!, t => t.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()).ToArray());

        actions["order_summary"].Should().Equal("read");
        actions["orders"].Should().Contain("create", "control: the owner's table takes writes");
    }
}
