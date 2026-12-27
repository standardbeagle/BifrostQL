using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace BifrostQL.Mcp.Test
{
    /// <summary>
    /// A declared read tool run end to end: MCP tools/call → DeclarativeToolSurface →
    /// the real <see cref="IQueryIntentExecutor"/> over SQLite. Pins that aggregate
    /// includes come back with the values the output schema requires, and that each
    /// collection include reads its table once.
    /// </summary>
    public sealed class McpDeclaredReadToolExecutionTests : IAsyncLifetime
    {
        private const string EndpointPath = "/graphql";

        private readonly string _connString =
            $"Data Source=mcpdeclread_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";

        private SqliteConnection _keepAlive = null!;
        private IHost _host = null!;

        public async ValueTask InitializeAsync()
        {
            _keepAlive = new SqliteConnection(_connString);
            await _keepAlive.OpenAsync();
            foreach (var sql in new[]
            {
                "CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT NOT NULL)",
                """
                CREATE TABLE orders (
                    id INTEGER PRIMARY KEY,
                    customer_id INTEGER NOT NULL REFERENCES customers(id),
                    status TEXT NOT NULL,
                    total REAL NOT NULL
                )
                """,
                "INSERT INTO customers(id, name) VALUES (1,'Acme Corp'),(2,'Globex'),(3,'Initech')",
                """
                INSERT INTO orders(id, customer_id, status, total) VALUES
                    (1, 1, 'open', 100.0),
                    (2, 1, 'open', 50.0),
                    (3, 1, 'closed', 30.0),
                    (4, 2, 'open', 20.0)
                """,
            })
            {
                await using var cmd = new SqliteCommand(sql, _keepAlive);
                await cmd.ExecuteNonQueryAsync();
            }

            DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
            var builder = new HostBuilder().ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services => services.AddBifrostEndpoints(o => o.AddEndpoint(e =>
                {
                    e.ConnectionString = _connString;
                    e.Provider = "sqlite";
                    e.Path = EndpointPath;
                    e.DisableAuth = true;
                })));
                web.Configure(_ => { });
            });
            _host = await builder.StartAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _host.StopAsync();
            _host.Dispose();
            await _keepAlive.DisposeAsync();
        }

        private const string AggregateDocument = """
            {
              "version": 1,
              "tools": [
                {
                  "name": "get_customer_order_summary",
                  "description": "One customer with the count and total of their open orders.",
                  "params": { "customerId": { "type": "id", "table": "main.customers" } },
                  "root": { "table": "main.customers", "byId": "customerId", "fields": ["id", "name"] },
                  "include": [
                    {
                      "relation": "orders", "as": "openOrders",
                      "filter": { "status": { "_eq": "open" } },
                      "aggregate": { "count": true, "sum": "total", "max": "total" }
                    }
                  ]
                }
              ]
            }
            """;

        private const string CollectionDocument = """
            {
              "version": 1,
              "tools": [
                {
                  "name": "get_customer_orders",
                  "description": "One customer with their orders.",
                  "params": { "customerId": { "type": "id", "table": "main.customers" } },
                  "root": { "table": "main.customers", "byId": "customerId", "fields": ["id", "name"] },
                  "include": [
                    { "relation": "orders", "as": "orders", "fields": ["id", "total"], "sort": "id" }
                  ]
                }
              ]
            }
            """;

        [Fact]
        public async Task AggregateInclude_ReturnsEveryValueTheOutputSchemaRequires()
        {
            var (result, _) = await CallAsync(AggregateDocument, "get_customer_order_summary", 1);

            result.IsError.Should().NotBe(true);
            var data = result.StructuredContent!.Value.GetProperty("data");
            data.GetProperty("openOrders_count").GetInt64().Should().Be(2,
                "customer 1 has two open orders; the closed one is outside the declared filter");
            data.GetProperty("openOrders_sum").GetDouble().Should().Be(150.0);
            data.GetProperty("openOrders_max").GetDouble().Should().Be(100.0);
        }

        [Fact]
        public async Task AggregateInclude_CorrelatesToTheRequestedRow_AndNoRelatedRowsCountsZeroWithANullSum()
        {
            var (other, _) = await CallAsync(AggregateDocument, "get_customer_order_summary", 2);
            var otherData = other.StructuredContent!.Value.GetProperty("data");
            otherData.GetProperty("openOrders_count").GetInt64().Should().Be(1);
            otherData.GetProperty("openOrders_sum").GetDouble().Should().Be(20.0);

            var (none, _) = await CallAsync(AggregateDocument, "get_customer_order_summary", 3);
            var noneData = none.StructuredContent!.Value.GetProperty("data");
            noneData.GetProperty("openOrders_sum").ValueKind.Should().Be(JsonValueKind.Null,
                "a customer with no orders has no value to aggregate, as on GraphQL _agg");
            noneData.GetProperty("openOrders_count").GetRawText().Should().Be("0",
                "a count of no rows is 0, as on GraphQL _agg");
        }

        [Fact]
        public async Task CollectionInclude_ReadsItsTableOnce()
        {
            var (result, intents) = await CallAsync(CollectionDocument, "get_customer_orders", 1);

            result.IsError.Should().NotBe(true);
            result.StructuredContent!.Value.GetProperty("data").GetProperty("orders").GetArrayLength()
                .Should().Be(3);

            var rootIntent = intents.Single(i => i.Intent.Query.DbTable!.DbName == "customers");
            rootIntent.Intent.Query.Joins.Should().BeEmpty(
                "the collection is read by its own scoped query; joining it into the root as well ran it twice");
            rootIntent.Sql.Should().NotContain("orders");
            intents.Count(i => i.Sql.Contains("\"orders\"", StringComparison.Ordinal)).Should().Be(1,
                "one declared collection include is one read of its table");
        }

        private async Task<(CallToolResult Result, IReadOnlyList<(QueryIntent Intent, string Sql)> Intents)> CallAsync(
            string document, string tool, int customerId)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(document));
            var declared = await new DeclarativeToolDocumentLoader(
                new StreamDeclarativeToolDocumentSource(_ => Task.FromResult<Stream>(stream), "declared-read"))
                .LoadAsync(CancellationToken.None);

            var executor = new RecordingIntentExecutor(_host.Services.GetRequiredService<IQueryIntentExecutor>());
            var options = BifrostMcpServerFactory.CreateServerOptions(
                executor, EndpointPath,
                userContextProvider: () => new Dictionary<string, object?>(),
                declarativeTools: declared);

            var clientToServer = new Pipe();
            var serverToClient = new Pipe();
            var transport = new StreamServerTransport(
                clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream(), serverName: "BifrostQL-declared-read");
            await using var server = McpServer.Create(transport, options, loggerFactory: null, serviceProvider: null);
            using var stop = new CancellationTokenSource();
            var run = server.RunAsync(stop.Token);
            var client = await McpClient.CreateAsync(new StreamClientTransport(
                serverInput: clientToServer.Writer.AsStream(), serverOutput: serverToClient.Reader.AsStream()));
            try
            {
                var result = await client.CallToolAsync(tool, new Dictionary<string, object?> { ["customerId"] = customerId });
                return (result, executor.Calls);
            }
            finally
            {
                await client.DisposeAsync();
                await stop.CancelAsync();
                try { await run; } catch (OperationCanceledException) { }
            }
        }

        private sealed class RecordingIntentExecutor(IQueryIntentExecutor inner) : IQueryIntentExecutor
        {
            private readonly List<(QueryIntent Intent, string Sql)> _calls = new();
            public IReadOnlyList<(QueryIntent Intent, string Sql)> Calls => _calls;

            public Task<IDbModel> GetModelAsync(string? endpoint = null) => inner.GetModelAsync(endpoint);

            public async Task<QueryIntentResult> ExecuteAsync(QueryIntent intent, CancellationToken cancellationToken = default)
            {
                var result = await inner.ExecuteAsync(intent, cancellationToken);
                _calls.Add((intent, result.Sql));
                return result;
            }
        }
    }
}
