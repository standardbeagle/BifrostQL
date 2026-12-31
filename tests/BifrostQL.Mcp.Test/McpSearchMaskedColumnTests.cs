using System.IO.Pipelines;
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
    /// <c>bifrost_search</c> over a table with a MASKED column (<c>deny-mode: null</c>): the caller
    /// may select it and gets null, but the pipeline refuses a filter on it. Comparing it dropped
    /// the whole table from the results; searching the other columns must still find its rows, and
    /// a term that is only in the masked column must find nothing.
    /// </summary>
    public sealed class McpSearchMaskedColumnTests : IAsyncLifetime
    {
        private readonly string _connection = $"Data Source=mcpmask_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        private SqliteConnection _keepAlive = null!;
        private IHost _host = null!;

        public async ValueTask InitializeAsync()
        {
            _keepAlive = new SqliteConnection(_connection);
            await _keepAlive.OpenAsync();
            await using (var cmd = new SqliteCommand(
                "CREATE TABLE staff (id INTEGER PRIMARY KEY, name TEXT NOT NULL, phone TEXT NOT NULL);" +
                "INSERT INTO staff VALUES (1, 'Ann', '555-0101'), (2, 'Ben', '555-0102');", _keepAlive))
                await cmd.ExecuteNonQueryAsync();

            DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
            _host = await new HostBuilder().ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services => services.AddBifrostEndpoints(o => o.AddEndpoint(e =>
                {
                    e.ConnectionString = _connection;
                    e.Provider = "sqlite";
                    e.Path = "/graphql";
                    e.Metadata =
                    [
                        "*.staff { policy-actions: read; policy-read-deny: phone }",
                        "*.staff.phone { deny-mode: null }",
                    ];
                    e.DisableAuth = true;
                })))
                .Configure(_ => { })).StartAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _host.StopAsync();
            _host.Dispose();
            await _keepAlive.DisposeAsync();
        }

        [Theory]
        [InlineData("ann", 1)]
        [InlineData("555-01", 0)]
        public async Task Search_ComparesTheOtherColumns_AndNeverTheMaskedOne(string term, int hits)
        {
            var options = BifrostMcpServerFactory.CreateServerOptions(
                _host.Services.GetRequiredService<IQueryIntentExecutor>(), "/graphql");
            var (toServer, toClient) = (new Pipe(), new Pipe());
            await using var server = McpServer.Create(new StreamServerTransport(
                toServer.Reader.AsStream(), toClient.Writer.AsStream(), "BifrostQL-mask"), options);
            using var stop = new CancellationTokenSource();
            var run = server.RunAsync(stop.Token);
            await using (var client = await McpClient.CreateAsync(new StreamClientTransport(
                toServer.Writer.AsStream(), toClient.Reader.AsStream())))
            {
                var found = await client.CallToolAsync("bifrost_search", new Dictionary<string, object?> { ["term"] = term });

                found.IsError.Should().NotBe(true, found.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text);
                found.StructuredContent!.Value.GetProperty("results").GetArrayLength().Should().Be(hits);
            }
            await stop.CancelAsync();
            try { await run; } catch (OperationCanceledException) { }
        }
    }
}
