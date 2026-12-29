using System.IO.Pipelines;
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
    /// <c>bifrost_aggregate</c> gains what the shared <see cref="AggregateIntentCompiler"/> compiles
    /// for chat's <c>aggregate_&lt;table&gt;</c>: <c>groupByGrain</c>, <c>countDistinct</c>,
    /// <c>orderBy</c> a measure and <c>limit</c>, over the real SDK client/server pair and the
    /// tenant and soft-delete transformers.
    /// <para>Seed (tenant A, live): 2025-02 north 100 (customer 1) and 50 (customer 2); 2025-05
    /// north 400 (customer 1), east 900 (customer 3); 2025-08 west 10. A soft-deleted tenant-A
    /// east order of 50000 in 2025-05 and a tenant-B east order of 77777 must not count.</para>
    /// </summary>
    public sealed class McpAggregateGrainOrderTests : IAsyncLifetime
    {
        private const string EndpointPath = "/graphql";

        private readonly string _connString = $"Data Source=mcpagggrain_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        private readonly CancellationTokenSource _serverStop = new();
        private SqliteConnection _keepAlive = null!;
        private IHost _host = null!;
        private McpServer _server = null!;
        private Task _serverRun = null!;
        private McpClient _client = null!;

        public async ValueTask InitializeAsync()
        {
            _keepAlive = new SqliteConnection(_connString);
            await _keepAlive.OpenAsync();
            foreach (var sql in new[]
            {
                """
                CREATE TABLE orders (
                    id INTEGER PRIMARY KEY,
                    tenant_id TEXT NOT NULL,
                    region TEXT NOT NULL,
                    customer_id INTEGER NOT NULL,
                    total REAL NOT NULL,
                    order_date DATETIME NOT NULL,
                    deleted_at TEXT NULL
                )
                """,
                """
                INSERT INTO orders(id, tenant_id, region, customer_id, total, order_date, deleted_at) VALUES
                    (1, 'A', 'north', 1, 100, '2025-02-03 10:00:00', NULL),
                    (2, 'A', 'north', 2, 50, '2025-02-20 10:00:00', NULL),
                    (3, 'A', 'north', 1, 400, '2025-05-14 10:00:00', NULL),
                    (4, 'A', 'east', 3, 900, '2025-05-01 10:00:00', NULL),
                    (5, 'A', 'west', 4, 10, '2025-08-08 10:00:00', NULL),
                    (6, 'A', 'east', 5, 50000, '2025-05-02 10:00:00', '2025-06-01'),
                    (7, 'B', 'east', 6, 77777, '2025-05-03 10:00:00', NULL)
                """,
            })
            {
                await using var cmd = new SqliteCommand(sql, _keepAlive);
                await cmd.ExecuteNonQueryAsync();
            }

            DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
            _host = await new HostBuilder().ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services => services.AddBifrostEndpoints(o => o.AddEndpoint(e =>
                {
                    e.ConnectionString = _connString;
                    e.Provider = "sqlite";
                    e.Path = EndpointPath;
                    e.Metadata = new[] { "*.orders { tenant-filter: tenant_id; soft-delete: deleted_at }" };
                    e.DisableAuth = true;
                })));
                web.Configure(_ => { });
            }).StartAsync();

            var options = BifrostMcpServerFactory.CreateServerOptions(
                _host.Services.GetRequiredService<IQueryIntentExecutor>(),
                userContextProvider: () => new Dictionary<string, object?> { ["tenant_id"] = "A" });
            var clientToServer = new Pipe();
            var serverToClient = new Pipe();
            _server = McpServer.Create(new StreamServerTransport(
                clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream(), serverName: "BifrostQL-aggregate-grain-test"),
                options, loggerFactory: null, serviceProvider: null);
            _serverRun = _server.RunAsync(_serverStop.Token);
            _client = await McpClient.CreateAsync(new StreamClientTransport(
                serverInput: clientToServer.Writer.AsStream(), serverOutput: serverToClient.Reader.AsStream()));
        }

        public async ValueTask DisposeAsync()
        {
            await _client.DisposeAsync();
            await _serverStop.CancelAsync();
            try
            {
                await _serverRun;
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown path for a stream-transport session.
            }
            await _server.DisposeAsync();
            await _host.StopAsync();
            _host.Dispose();
            await _keepAlive.DisposeAsync();
            _serverStop.Dispose();
        }

        [Fact]
        public async Task Grain_quarter_ordered_by_sum_desc_limit_2_returns_the_top_2_with_distinct_customers()
        {
            var result = await _client.CallToolAsync("bifrost_aggregate", new Dictionary<string, object?>
            {
                ["table"] = "orders",
                ["groupBy"] = new[] { "region" },
                ["groupByGrain"] = new[] { new Dictionary<string, object?> { ["column"] = "order_date", ["grain"] = "quarter" } },
                ["measures"] = new object[]
                {
                    new Dictionary<string, object?> { ["fn"] = "sum", ["column"] = "total" },
                    new Dictionary<string, object?> { ["fn"] = "countDistinct", ["column"] = "customer_id" },
                },
                ["orderBy"] = new[] { new Dictionary<string, object?> { ["fn"] = "sum", ["column"] = "total", ["direction"] = "desc" } },
                ["limit"] = 2,
            });

            result.IsError.Should().NotBeTrue(result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text);
            var payload = result.StructuredContent!.Value;
            var groups = payload.GetProperty("groups").EnumerateArray().Select(g => (
                Region: g.GetProperty("group").GetProperty("region").GetString(),
                Quarter: g.GetProperty("group").GetProperty("order_date").GetString(),
                Sum: g.GetProperty("measures").GetProperty("sum_total").GetDouble(),
                Customers: g.GetProperty("measures").GetProperty("countDistinct_customer_id").GetInt32())).ToList();

            groups.Should().Equal(
                ("east", "2025-04-01T00:00:00", 900d, 1),
                ("north", "2025-04-01T00:00:00", 400d, 1));
            payload.GetProperty("truncated").GetBoolean().Should().BeTrue("north Q1 (150) and west Q3 (10) exist past the limit");
            payload.GetRawText().Should().NotContain("77777").And.NotContain("50000");
        }
    }
}
