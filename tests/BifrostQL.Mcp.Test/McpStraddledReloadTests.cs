using System.IO.Pipelines;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server;
using BifrostQL.Server.SchemaReload;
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
    /// An MCP tool call whose read a schema reload overtook (built against the model the endpoint
    /// served when the call started, refused because a reload swapped models before it ran)
    /// answers a tool error <c>schema_reloaded: The schema was reloaded while this request ran;
    /// send the request again.</c>, and the identical call sent again is served. Before the fix
    /// the untagged refusal fell to <c>execution_error</c>, whose text tells the agent that
    /// "retrying the identical call is unlikely to help".
    /// The executor is the real one; a wrapper runs a real reload before the first read.
    /// </summary>
    public sealed class McpStraddledReloadTests : IAsyncLifetime
    {
        private const string EndpointPath = "/graphql";
        private readonly string _connString = $"Data Source=mcp_straddle_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        private SqliteConnection _keepAlive = null!;
        private IHost _host = null!;

        public async ValueTask InitializeAsync()
        {
            _keepAlive = new SqliteConnection(_connString);
            await _keepAlive.OpenAsync();
            foreach (var sql in new[]
                     {
                         "CREATE TABLE heroes (id INTEGER PRIMARY KEY, name TEXT NOT NULL)",
                         "INSERT INTO heroes (id, name) VALUES (1, 'ash'), (2, 'brim')",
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
                    e.DisableAuth = true;
                })));
                web.Configure(_ => { });
            }).StartAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _host.StopAsync();
            _host.Dispose();
            await _keepAlive.DisposeAsync();
        }

        /// <summary>Runs a real reload before the first read, then passes through.</summary>
        private sealed class ReloadBeforeFirstRead : IQueryIntentExecutor
        {
            private readonly IQueryIntentExecutor _inner;
            private readonly IBifrostSchemaReloader _reloader;
            private int _armed = 1;

            public ReloadBeforeFirstRead(IQueryIntentExecutor inner, IBifrostSchemaReloader reloader)
            {
                _inner = inner;
                _reloader = reloader;
            }

            public int Reloads { get; private set; }

            public Task<IDbModel> GetModelAsync(string? endpoint = null) => _inner.GetModelAsync(endpoint);

            public async Task<QueryIntentResult> ExecuteAsync(QueryIntent intent, CancellationToken cancellationToken = default)
            {
                if (Interlocked.Exchange(ref _armed, 0) == 1)
                {
                    (await _reloader.ReloadAsync(EndpointPath)).Succeeded.Should().BeTrue();
                    Reloads++;
                }
                return await _inner.ExecuteAsync(intent, cancellationToken);
            }
        }

        [Fact]
        public async Task A_tool_call_a_reload_overtook_answers_schema_reloaded_and_the_retry_is_served()
        {
            var reads = new ReloadBeforeFirstRead(
                _host.Services.GetRequiredService<IQueryIntentExecutor>(),
                _host.Services.GetRequiredService<IBifrostSchemaReloader>());
            var options = BifrostMcpServerFactory.CreateServerOptions(
                reads, EndpointPath, userContextProvider: () => new Dictionary<string, object?>());
            var clientToServer = new Pipe();
            var serverToClient = new Pipe();
            var transport = new StreamServerTransport(
                clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream(), serverName: "BifrostQL-straddle");
            await using var server = McpServer.Create(transport, options, loggerFactory: null, serviceProvider: null);
            using var stop = new CancellationTokenSource();
            var run = server.RunAsync(stop.Token);
            var client = await McpClient.CreateAsync(new StreamClientTransport(
                serverInput: clientToServer.Writer.AsStream(), serverOutput: serverToClient.Reader.AsStream()));
            try
            {
                var args = new Dictionary<string, object?> { ["table"] = "heroes", ["detail"] = "full" };

                var stale = await client.CallToolAsync("bifrost_query", args);
                reads.Reloads.Should().Be(1, "the reload really landed between the model fetch and the read");
                stale.IsError.Should().BeTrue();
                stale.Content.OfType<TextContentBlock>().Single().Text
                    .Should().Be("schema_reloaded: " + QueryIntentExecutor.StaleModelMessage);

                var retry = await client.CallToolAsync("bifrost_query", args);
                retry.IsError.Should().NotBe(true);
                retry.StructuredContent!.Value.GetProperty("rows").EnumerateArray()
                    .Select(r => r.GetProperty("name").GetString()).Should().BeEquivalentTo("ash", "brim");
            }
            finally
            {
                await client.DisposeAsync();
                await stop.CancelAsync();
                try { await run; } catch (OperationCanceledException) { }
            }
        }
    }
}
