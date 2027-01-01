using System.IO.Pipelines;
using System.Security.Claims;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server;
using BifrostQL.Server.Auth;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace BifrostQL.Mcp.Test
{
    /// <summary>
    /// An MCP caller whose identity carries more than one tenant value is refused with the adapter's
    /// fixed text on every op class, and the same value twice is served.
    /// </summary>
    public sealed class McpSingleValueClaimTests : IAsyncLifetime
    {
        private const string EndpointPath = "/graphql";
        private const string Refusal = "Authentication failed: the presented token could not be resolved to an identity.";

        private readonly string _connString =
            $"Data Source=mcpsinglevalue_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";

        private SqliteConnection _keepAlive = null!;
        private IHost _host = null!;

        public async ValueTask InitializeAsync()
        {
            _keepAlive = new SqliteConnection(_connString);
            await _keepAlive.OpenAsync();
            await using (var cmd = new SqliteCommand(
                "CREATE TABLE widgets (id INTEGER PRIMARY KEY, name TEXT NOT NULL)", _keepAlive))
                await cmd.ExecuteNonQueryAsync();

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

        [Fact]
        public Task TwoDifferentTenants_AreRefusedOnToolsAndResources_WithTheFixedText()
            => WithClientAsync("tenant-one", "tenant-two", gateQuery: false, async client =>
            {
                foreach (var tool in new[] { "bifrost_query", "bifrost_schema_overview" })
                {
                    var result = await client.CallToolAsync(tool, new Dictionary<string, object?> { ["table"] = "widgets" });
                    result.IsError.Should().BeTrue();
                    result.Content.OfType<TextContentBlock>().Single().Text.Should().Be(Refusal);
                }

                var read = () => client.ReadResourceAsync("bifrost://schema/widgets").AsTask();
                (await read.Should().ThrowAsync<McpException>()).Which.Message.Should().Contain(Refusal);
            });

        [Fact]
        public Task TwoDifferentTenants_HoldNoRoles_SoAGatedToolStaysHidden()
            => WithClientAsync("tenant-one", "tenant-two", gateQuery: true, async client =>
            {
                var listed = await client.ListToolsAsync();
                listed.Select(t => t.Name).Should().NotContain("bifrost_query").And.Contain("bifrost_schema_overview");
            });

        [Fact]
        public Task SameTenantTwice_IsServed()
            => WithClientAsync("tenant-one", "tenant-one", gateQuery: true, async client =>
            {
                var result = await client.CallToolAsync(
                    "bifrost_query", new Dictionary<string, object?> { ["table"] = "widgets" });
                result.IsError.Should().NotBe(true, result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text);
            });

        private async Task WithClientAsync(string firstTenant, string secondTenant, bool gateQuery, Func<McpClient, Task> body)
        {
            var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "user-1"),
                new Claim(ClaimTypes.Role, "analyst"),
                new Claim(LocalAuthClaims.Tenant, firstTenant),
                new Claim(LocalAuthClaims.Tenant, secondTenant),
            }, authenticationType: "test"));
            var options = BifrostMcpServerFactory.CreateServerOptions(
                _host.Services.GetRequiredService<IQueryIntentExecutor>(), EndpointPath,
                toolPolicy: gateQuery
                    ? new McpToolPolicyOptions
                    {
                        RoleToolAllowList = new Dictionary<string, IReadOnlyList<string>> { ["analyst"] = ["bifrost_query"] },
                    }
                    : null,
                userContextProviderAsync: McpTestIdentities.ProviderFor(
                    _host.Services.GetRequiredService<IBifrostAuthContextFactory>(), _host.Services, principal));

            var clientToServer = new Pipe();
            var serverToClient = new Pipe();
            var transport = new StreamServerTransport(
                clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream(), serverName: "BifrostQL-single-value-test");
            await using var server = McpServer.Create(transport, options, loggerFactory: null, serviceProvider: null);
            using var stop = new CancellationTokenSource();
            var run = server.RunAsync(stop.Token);
            var client = await McpClient.CreateAsync(new StreamClientTransport(
                serverInput: clientToServer.Writer.AsStream(), serverOutput: serverToClient.Reader.AsStream()));
            try { await body(client); }
            finally
            {
                await client.DisposeAsync();
                await stop.CancelAsync();
                try { await run; } catch (OperationCanceledException) { }
            }
        }
    }
}
