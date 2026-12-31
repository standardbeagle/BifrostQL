using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using GraphQL.SystemTextJson;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// A nested GraphQL read costs one statement per table, however many rows it returns. The
/// root's row count is a statement of its own, so it is sent only when the caller selects
/// <c>total</c>, in whatever form the selection takes.
///
/// Revert-proof: always sending the count makes the four-table request five statements;
/// never sending it answers 0 for every <c>total</c>.
/// </summary>
public sealed class StatementsPerRequestTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_statements_per_request_test;Mode=Memory;Cache=Shared";
    private const string FourTables =
        "id customers { name } order_items { data { quantity products { name } } }";
    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        await using (var cmd = new SqliteCommand(
            """
            DROP TABLE IF EXISTS order_items; DROP TABLE IF EXISTS orders;
            DROP TABLE IF EXISTS products; DROP TABLE IF EXISTS customers;
            CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT NOT NULL);
            CREATE TABLE products (id INTEGER PRIMARY KEY, name TEXT NOT NULL);
            CREATE TABLE orders (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customers(id));
            CREATE TABLE order_items (id INTEGER PRIMARY KEY, order_id INTEGER NOT NULL REFERENCES orders(id),
                product_id INTEGER NOT NULL REFERENCES products(id), quantity INTEGER NOT NULL);
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 300)
                INSERT INTO customers SELECT i, 'c' || i FROM n;
            INSERT INTO products VALUES (1, 'Trail tent'), (2, 'Headlamp');
            INSERT INTO orders SELECT id, id FROM customers;
            INSERT INTO order_items SELECT id * 2, id, 1, 1 FROM orders UNION ALL SELECT id * 2 + 1, id, 2, 2 FROM orders;
            """, _keepAlive))
            await cmd.ExecuteNonQueryAsync();
        _model = await new DbModelLoader(new SqliteDbConnFactory(ConnString),
            new MetadataLoader(Array.Empty<string>())).LoadAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    [Theory]
    [InlineData(1)]
    [InlineData(300)]
    public async Task FourConnectedTables_AreFourStatements_ForAnyNumberOfRows(int orders)
    {
        var (statements, root) = await QueryAsync($"{{ orders(limit: {orders}) {{ data {{ {FourTables} }} }} }}");

        statements.Should().HaveCount(4, "one statement per table: orders, customers, order_items, products");
        var rows = root.GetProperty("data").EnumerateArray().ToList();
        rows.Should().HaveCount(orders);
        rows.Should().OnlyContain(r => r.GetProperty("order_items").GetProperty("data").GetArrayLength() == 2
            && r.GetProperty("customers").GetProperty("name").GetString() == $"c{r.GetProperty("id").GetInt32()}");
    }

    [Theory]
    [InlineData("{ orders(limit: 1) { data { id } total } }")]
    [InlineData("{ orders(limit: 1) { data { id } total: total offset } }")]
    [InlineData("{ orders(limit: 1) { data { id } ... { total } } }")]
    [InlineData("query { orders(limit: 1) { data { id } ...page } } fragment page on orders_paged { total }")]
    [InlineData("query($yes: Boolean = true) { orders(limit: 1) { data { id } total @include(if: $yes) } }")]
    [InlineData("{ orders(limit: 1) { total } }")]
    public async Task ASelectedTotal_IsCounted(string query)
    {
        var (statements, root) = await QueryAsync(query);

        statements.Should().ContainSingle(s => s.StartsWith("SELECT COUNT(*)", StringComparison.Ordinal));
        root.GetProperty("total").GetInt32().Should().Be(300);
    }

    [Fact]
    public async Task AnAliasedTotal_IsCounted()
    {
        var (_, root) = await QueryAsync("{ orders(limit: 1) { data { id } matching: total } }");

        root.GetProperty("matching").GetInt32().Should().Be(300);
    }

    [Fact]
    public async Task ARequestWithoutRowsOrTotal_StillAnswers()
    {
        var (_, root) = await QueryAsync("{ orders(limit: 7) { limit } }");

        root.GetProperty("limit").GetInt32().Should().Be(7);
    }

    [Theory]
    [InlineData("{ orders(limit: 7) { data { __typename } } }", 1)]
    [InlineData("{ orders(limit: 7) { total data { __typename } } }", 2)]
    public async Task RowsSelectedWithoutAColumn_AreReturned(string query, int statementCount)
    {
        var (statements, root) = await QueryAsync(query);

        statements.Should().HaveCount(statementCount);
        root.GetProperty("data").EnumerateArray().Select(r => r.GetProperty("__typename").GetString())
            .Should().Equal(Enumerable.Repeat("orders", 7));
    }

    private async Task<(IReadOnlyList<string> Statements, JsonElement Orders)> QueryAsync(string query)
    {
        var observer = new SqlObserver();
        var schema = DbSchema.FromModel(_model);
        var manager = new SqlExecutionManager(_model, schema, NullQueryTransformerService.Instance,
            new QueryObserversWrap { Observers = new IQueryObserver[] { observer } });
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var result = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = query;
            options.RequestServices = provider;
            options.UserContext = new Dictionary<string, object?>();
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(ConnString),
                ["model"] = _model,
                ["tableReaderFactory"] = manager,
            });
        });
        result.Errors.Should().BeNullOrEmpty();
        using var json = JsonDocument.Parse(new GraphQLSerializer().Serialize(result));
        observer.Batches.Should().ContainSingle("the whole request is one round trip");
        var statements = observer.Batches[0].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return (statements, json.RootElement.GetProperty("data").GetProperty("orders").Clone());
    }

    private sealed class SqlObserver : IQueryObserver
    {
        public List<string> Batches { get; } = new();
        public QueryPhase[] Phases { get; } = { QueryPhase.BeforeExecute };

        public ValueTask OnQueryPhaseAsync(QueryPhase phase, QueryObserverContext context)
        {
            Batches.Add(context.Sql!);
            return ValueTask.CompletedTask;
        }
    }
}
