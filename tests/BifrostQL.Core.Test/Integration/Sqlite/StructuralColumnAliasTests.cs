using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using GraphQL.SystemTextJson;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// The reader correlates a link's rows by result-set column NAME: the parent's foreign-key
/// column (projected under its DB name) and the child's <c>src_id</c>. A client alias that
/// takes one of those names used to displace the engine's column. <c>customer_id: id</c>
/// beside a <c>customers</c> link dropped the real <c>customer_id</c> from the SELECT, so
/// each order was handed the customer whose id equals the ORDER's id; <c>src_id: name</c>
/// in the child's selection made the result set carry two <c>src_id</c> columns. Such an
/// alias is now refused with a client error naming it, and the same query with another
/// alias resolves correctly.
/// </summary>
public sealed class StructuralColumnAliasTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_structural_alias_test;Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        await Exec("CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        await Exec(
            """
            CREATE TABLE orders (
                id INTEGER PRIMARY KEY,
                customer_id INTEGER NOT NULL,
                FOREIGN KEY (customer_id) REFERENCES customers(id)
            )
            """);
        // Order ids and customer ids overlap, crossed: order 1 -> customer 2, order 2 -> customer 1.
        await Exec("INSERT INTO customers(id, name) VALUES (1, 'one'), (2, 'two')");
        await Exec("INSERT INTO orders(id, customer_id) VALUES (1, 2), (2, 1)");

        var loader = new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(Array.Empty<string>()));
        _model = await loader.LoadAsync();
    }

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task<ExecutionResult> RunAsync(string query)
    {
        var schema = DbSchema.FromModel(_model);
        return await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = query;
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(ConnString),
                ["model"] = _model,
                ["tableReaderFactory"] = new SqlExecutionManager(_model, schema, BifrostQL.Core.Modules.NullQueryTransformerService.Instance),
            });
        });
    }

    private static void RootFieldIsNull(ExecutionResult result, string field)
    {
        using var doc = JsonDocument.Parse(new GraphQLSerializer().Serialize(result));
        if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            data.GetProperty(field).ValueKind.Should().Be(JsonValueKind.Null, "the field must be refused, not answered with {0}", data.GetProperty(field).GetRawText());
    }

    private static string? SingleErrorMessage(ExecutionResult result)
    {
        result.Errors.Should().NotBeNull().And.HaveCount(1);
        return result.Errors![0].Message;
    }

    [Fact]
    public async Task Control_AnotherAlias_ResolvesEachOrdersOwnCustomer()
    {
        var result = await RunAsync("{ orders(sort: [id_asc]) { data { orderId: id customers { id } } } }");

        result.Errors.Should().BeNullOrEmpty();
        using var doc = JsonDocument.Parse(new GraphQLSerializer().Serialize(result));
        var rows = doc.RootElement.GetProperty("data").GetProperty("orders").GetProperty("data").EnumerateArray().ToList();
        rows.Select(r => r.GetProperty("customers").GetProperty("id").GetInt32()).Should().Equal(2, 1);
    }

    [Fact]
    public async Task ParentAlias_NamedLikeTheLinksForeignKey_IsRefused()
    {
        var result = await RunAsync("{ orders(sort: [id_asc]) { data { customer_id: id customers { id } } } }");

        // Never the other row's customer (order 1 -> customer 1) handed back as data.
        RootFieldIsNull(result, "orders");
        SingleErrorMessage(result).Should().Contain("'customer_id'").And.Contain("alias");
    }

    [Fact]
    public async Task ChildAlias_NamedLikeTheLinkKey_IsRefused()
    {
        var result = await RunAsync("{ customers(sort: [id_asc]) { data { id orders { data { src_id: id } } } } }");

        RootFieldIsNull(result, "customers");
        SingleErrorMessage(result).Should().Contain("'src_id'").And.Contain("alias");
    }
}
