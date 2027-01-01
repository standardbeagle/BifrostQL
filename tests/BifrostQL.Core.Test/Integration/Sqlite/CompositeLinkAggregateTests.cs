using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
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
/// <c>_agg</c> over a composite foreign key joins on every column pair. The rows share each half
/// of the key, so a join on the first column alone counts other customers' orders.
/// </summary>
public sealed class CompositeLinkAggregateTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_composite_link_agg;Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        foreach (var sql in new[]
        {
            "DROP TABLE IF EXISTS lines",
            "DROP TABLE IF EXISTS orders",
            "DROP TABLE IF EXISTS customers",
            "CREATE TABLE customers (tenant_id INTEGER NOT NULL, id INTEGER NOT NULL, PRIMARY KEY (tenant_id, id))",
            """
            CREATE TABLE orders (
                id INTEGER PRIMARY KEY, tenant_id INTEGER NOT NULL, customer_id INTEGER NULL, total INTEGER NOT NULL,
                FOREIGN KEY (tenant_id, customer_id) REFERENCES customers(tenant_id, id))
            """,
            "CREATE TABLE lines (id INTEGER PRIMARY KEY, order_id INTEGER NOT NULL REFERENCES orders(id), qty INTEGER NOT NULL)",
            "INSERT INTO customers (tenant_id, id) VALUES (1, 1), (1, 2), (2, 1)",
            "INSERT INTO orders (id, tenant_id, customer_id, total) VALUES (10, 1, 1, 5), (11, 1, 2, 7), (12, 2, 1, 11), (13, 2, 1, 13), (14, 1, NULL, 17)",
            "INSERT INTO lines (id, order_id, qty) VALUES (1, 10, 1), (2, 11, 2), (3, 12, 4), (4, 13, 8)",
        })
        {
            await using var cmd = new SqliteCommand(sql, _keepAlive);
            await cmd.ExecuteNonQueryAsync();
        }
        _model = await new DbModelLoader(
            new SqliteDbConnFactory(ConnString), new MetadataLoader(Array.Empty<string>())).LoadAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    [Fact]
    public async Task ToMany_AggregatesEachParentsOwnRows()
    {
        (await RunAsync("customers", "[tenant_id_asc, id_asc]",
                "_agg(operation: Sum, value: { orders: { column: total } })"))
            .Should().Equal(5, 7, 24);
    }

    [Fact]
    public async Task ToOne_ReadsTheReferencedRow()
    {
        (await RunAsync("orders", "[id_asc]", "_agg(operation: Sum, value: { customers: { column: id } })"))
            .Should().Equal(1, 2, 1, 1, null);
    }

    [Fact]
    public async Task ACompositeHop_CarriesIntoTheNextHop()
    {
        (await RunAsync("customers", "[tenant_id_asc, id_asc]",
                "_agg(operation: Sum, value: { orders: { lines: { column: qty } } })"))
            .Should().Equal(1, 2, 12);
    }

    [Fact]
    public async Task ACompositeLaterHop_JoinsOnEveryColumn()
    {
        (await RunAsync("orders", "[id_asc]",
                "_agg(operation: Count, value: { customers: { orders: { column: id } } })"))
            .Should().Equal(1, 1, 2, 2, 0);
    }

    private async Task<List<int?>> RunAsync(string table, string sort, string aggregate)
    {
        var schema = DbSchema.FromModel(_model);
        var result = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = $"{{ {table}(sort: {sort}) {{ data {{ value: {aggregate} }} }} }}";
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(ConnString),
                ["model"] = _model,
                ["tableReaderFactory"] = new SqlExecutionManager(_model, schema, NullQueryTransformerService.Instance),
            });
        });
        result.Errors.Should().BeNullOrEmpty();
        using var document = JsonDocument.Parse(new GraphQLSerializer().Serialize(result));
        return document.RootElement.GetProperty("data").GetProperty(table).GetProperty("data").EnumerateArray()
            .Select(row => row.GetProperty("value"))
            .Select(value => value.ValueKind == JsonValueKind.Null ? (int?)null : (int)value.GetDouble())
            .ToList();
    }
}
