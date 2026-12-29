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
/// A per-row <c>_agg</c> path of two hops must join each hop on the NEXT link's source
/// column. The intermediate hop used to project the CURRENT link's source column name
/// against the hop's destination table: <c>customers -> orders -> products</c> joined
/// products on <c>orders.id</c> (the name of customers' key) instead of
/// <c>orders.product_id</c>, and <c>orders -> customers -> regions</c> read a
/// <c>customers.customer_id</c> column that does not exist.
/// Key values are disjoint across tables (order ids 1..3 vs product ids 100/200, and
/// products 1..3 exist with a decoy price) so a wrong join column yields wrong numbers.
/// </summary>
public sealed class AggregateMultiHopTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_agg_multihop_test;Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();

        await Exec("CREATE TABLE regions (id INTEGER PRIMARY KEY, weight INTEGER NOT NULL)");
        await Exec(
            """
            CREATE TABLE customers (
                id INTEGER PRIMARY KEY,
                region_id INTEGER NOT NULL,
                FOREIGN KEY (region_id) REFERENCES regions(id)
            )
            """);
        await Exec("CREATE TABLE products (id INTEGER PRIMARY KEY, price INTEGER NOT NULL)");
        await Exec(
            """
            CREATE TABLE orders (
                id INTEGER PRIMARY KEY,
                customer_id INTEGER NOT NULL,
                product_id INTEGER NOT NULL,
                FOREIGN KEY (customer_id) REFERENCES customers(id),
                FOREIGN KEY (product_id) REFERENCES products(id)
            )
            """);
        await Exec("INSERT INTO regions(id, weight) VALUES (7, 70), (8, 80), (10, 9999), (20, 9999)");
        await Exec("INSERT INTO customers(id, region_id) VALUES (10, 7), (20, 8)");
        // Decoy products 1..3 share ids with the orders: joining on orders.id finds them.
        await Exec("INSERT INTO products(id, price) VALUES (1, 1000), (2, 1000), (3, 1000), (100, 5), (200, 7)");
        await Exec("INSERT INTO orders(id, customer_id, product_id) VALUES (1, 10, 100), (2, 10, 200), (3, 20, 100)");

        var factory = new SqliteDbConnFactory(ConnString);
        var loader = new DbModelLoader(factory, new MetadataLoader(Array.Empty<string>()));
        _model = await loader.LoadAsync();
    }

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task<JsonDocument> RunAsync(string query)
    {
        var schema = DbSchema.FromModel(_model);
        var executor = new DocumentExecuter();
        var factory = new SqliteDbConnFactory(ConnString);
        var execution = await executor.ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = query;
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = factory,
                ["model"] = _model,
                ["tableReaderFactory"] = new SqlExecutionManager(_model, schema, BifrostQL.Core.Modules.NullQueryTransformerService.Instance),
            });
        });

        execution.Errors.Should().BeNullOrEmpty();
        return JsonDocument.Parse(new GraphQLSerializer().Serialize(execution));
    }

    private static List<JsonElement> Rows(JsonDocument doc, string table) =>
        doc.RootElement.GetProperty("data").GetProperty(table).GetProperty("data").EnumerateArray().ToList();

    [Fact]
    public async Task OneToManyThenManyToOne_JoinsOnTheSecondLinksForeignKey()
    {
        using var doc = await RunAsync(
            """
            {
              customers(sort: [id_asc]) {
                data { id spend: _agg(value: { orders: { products: { column: price } } } operation: Sum) }
              }
            }
            """);

        var rows = Rows(doc, "customers");
        rows.Should().HaveCount(2);
        // customer 10: orders 1 (product 100, 5) + 2 (product 200, 7) = 12.
        double.Parse(rows[0].GetProperty("spend").ToString()).Should().Be(12);
        // customer 20: order 3 (product 100, 5) = 5.
        double.Parse(rows[1].GetProperty("spend").ToString()).Should().Be(5);
    }

    [Fact]
    public async Task ManyToOneThenManyToOne_JoinsOnTheSecondLinksForeignKey()
    {
        using var doc = await RunAsync(
            """
            {
              orders(sort: [id_asc]) {
                data { id w: _agg(value: { customers: { regions: { column: weight } } } operation: Max) }
              }
            }
            """);

        var rows = Rows(doc, "orders");
        rows.Should().HaveCount(3);
        // orders 1, 2 -> customer 10 -> region 7 (70); order 3 -> customer 20 -> region 8 (80).
        double.Parse(rows[0].GetProperty("w").ToString()).Should().Be(70);
        double.Parse(rows[1].GetProperty("w").ToString()).Should().Be(70);
        double.Parse(rows[2].GetProperty("w").ToString()).Should().Be(80);
    }
}
