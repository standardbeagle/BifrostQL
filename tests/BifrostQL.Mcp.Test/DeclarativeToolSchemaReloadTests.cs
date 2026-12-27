using System.IO.Pipelines;
using System.Text;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Server;
using BifrostQL.Server.SchemaReload;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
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
    /// Declarative MCP tools after the endpoint's model changes. Startup refuses a model that
    /// breaks a declared tool, so a schema reload refuses it too and keeps the model the tools
    /// match. A model loaded after a reset is checked by neither: a tool it breaks is withheld
    /// from tools/list and answers a clear error, and the other tools keep working.
    /// </summary>
    public sealed class DeclarativeToolSchemaReloadTests : IAsyncLifetime
    {
        private const string EndpointPath = "/graphql";

        private const string Document = """
            {
              "version": 1,
              "tools": [
                {
                  "name": "get_customer_contact",
                  "description": "One customer with their email.",
                  "params": { "customerId": { "type": "id", "table": "main.customers" } },
                  "root": { "table": "main.customers", "byId": "customerId", "fields": ["id", "name", "email"] }
                },
                {
                  "name": "get_customer_name",
                  "description": "One customer's name.",
                  "params": { "customerId": { "type": "id", "table": "main.customers" } },
                  "root": { "table": "main.customers", "byId": "customerId", "fields": ["id", "name"] }
                }
              ]
            }
            """;

        private readonly string _connString =
            $"Data Source=mcpdeclreload_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";

        private SqliteConnection _keepAlive = null!;
        private IHost _host = null!;

        public async ValueTask InitializeAsync()
        {
            _keepAlive = new SqliteConnection(_connString);
            await _keepAlive.OpenAsync();
            await ExecAsync("CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT NOT NULL, email TEXT)");
            await ExecAsync("INSERT INTO customers(id, name, email) VALUES (1, 'Acme Corp', 'ops@acme.test')");

            DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
            var builder = new HostBuilder().ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddBifrostEndpoints(o => o.AddEndpoint(e =>
                    {
                        e.ConnectionString = _connString;
                        e.Provider = "sqlite";
                        e.Path = EndpointPath;
                        e.DisableAuth = true;
                    }));
                    services.AddBifrostMcpTools(
                        _ => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(Document))),
                        "declared-reload");
                });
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

        [Fact]
        public async Task A_reload_whose_model_breaks_a_declared_tool_fails_and_keeps_the_model_the_tools_match()
        {
            var executor = _host.Services.GetRequiredService<IQueryIntentExecutor>();
            var before = await executor.GetModelAsync(EndpointPath);
            await ExecAsync("ALTER TABLE customers DROP COLUMN email");

            var result = await _host.Services.GetRequiredService<IBifrostSchemaReloader>().ReloadAsync(EndpointPath);

            result.Succeeded.Should().BeFalse("startup would have refused this model: a declared tool reads customers.email");
            result.Superseded.Should().BeFalse();
            (await executor.GetModelAsync(EndpointPath)).Should().BeSameAs(before);
        }

        [Fact]
        public async Task A_reload_whose_model_keeps_every_declared_tool_is_served()
        {
            // Control: the check refuses only a model that breaks a tool.
            var executor = _host.Services.GetRequiredService<IQueryIntentExecutor>();
            var before = await executor.GetModelAsync(EndpointPath);
            await ExecAsync("ALTER TABLE customers ADD COLUMN phone TEXT");

            var result = await _host.Services.GetRequiredService<IBifrostSchemaReloader>().ReloadAsync(EndpointPath);

            result.Succeeded.Should().BeTrue();
            var after = await executor.GetModelAsync(EndpointPath);
            after.Should().NotBeSameAs(before);
            after.GetTableFromDbName("main", "customers").ColumnLookup.Should().ContainKey("phone");
        }

        [Fact]
        public async Task After_a_reset_to_a_model_that_breaks_a_tool_that_tool_is_unavailable_and_the_others_serve()
        {
            await ExecAsync("ALTER TABLE customers DROP COLUMN email");
            _host.Services.GetRequiredService<PathCache<Inputs>>().Reset(EndpointPath);

            await using var session = await McpSession.StartAsync(_host.Services);

            var listed = await session.Client.ListToolsAsync();
            listed.Select(t => t.Name).Should().Contain("get_customer_name")
                .And.NotContain("get_customer_contact");

            var broken = await session.Client.CallToolAsync("get_customer_contact",
                new Dictionary<string, object?> { ["customerId"] = 1 });
            broken.IsError.Should().BeTrue();
            ToolText(broken).Should().Be(DeclarativeToolAvailability.UnavailableMessage("get_customer_contact"));

            var served = await session.Client.CallToolAsync("get_customer_name",
                new Dictionary<string, object?> { ["customerId"] = 1 });
            served.IsError.Should().NotBe(true);
            served.StructuredContent!.Value.GetProperty("data").GetProperty("name").GetString().Should().Be("Acme Corp");
        }

        private static string ToolText(ModelContextProtocol.Protocol.CallToolResult result) =>
            string.Concat(result.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Select(c => c.Text));

        private async Task ExecAsync(string sql)
        {
            await using var cmd = new SqliteCommand(sql, _keepAlive);
            await cmd.ExecuteNonQueryAsync();
        }

        private sealed class McpSession : IAsyncDisposable
        {
            private readonly McpServer _server;
            private readonly CancellationTokenSource _stop = new();
            private Task _run = Task.CompletedTask;
            public McpClient Client { get; private set; } = null!;

            private McpSession(McpServer server) => _server = server;

            public static async Task<McpSession> StartAsync(IServiceProvider services)
            {
                var declared = await services.GetRequiredService<DeclarativeToolDocumentProvider>().GetAsync(CancellationToken.None);
                var options = BifrostMcpServerFactory.CreateServerOptions(
                    services.GetRequiredService<IQueryIntentExecutor>(), EndpointPath,
                    userContextProvider: () => new Dictionary<string, object?>(),
                    declarativeTools: declared);
                var clientToServer = new Pipe();
                var serverToClient = new Pipe();
                var transport = new StreamServerTransport(
                    clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream(), serverName: "BifrostQL-declared-reload");
                var session = new McpSession(McpServer.Create(transport, options, loggerFactory: null, serviceProvider: null));
                session._run = session._server.RunAsync(session._stop.Token);
                session.Client = await McpClient.CreateAsync(new StreamClientTransport(
                    serverInput: clientToServer.Writer.AsStream(), serverOutput: serverToClient.Reader.AsStream()));
                return session;
            }

            public async ValueTask DisposeAsync()
            {
                await Client.DisposeAsync();
                await _stop.CancelAsync();
                try { await _run; } catch (OperationCanceledException) { }
                await _server.DisposeAsync();
                _stop.Dispose();
            }
        }
    }
}
