using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Server;
using BifrostQL.Server.Auth;
using BifrostQL.Server.SchemaReload;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Client;
using System.Security.Claims;
using Xunit;

namespace BifrostQL.Mcp.Test;

/// <summary>
/// The MCP server describes the caller's own model: the tool list, the schema tools and the
/// schema resources leave out the column and the table a pinned profile hides, and a reload that
/// tightens the metadata applies to the next request of an open session.
/// </summary>
public sealed class McpProfileSchemaListingTests : IAsyncLifetime
{
    private const string EndpointPath = "/graphql";
    private const string Curated = "curated";

    private const string Document = """
        {
          "version": 1,
          "tools": [
            {
              "name": "get_customer_name",
              "description": "One customer's name.",
              "params": { "customerId": { "type": "id", "table": "main.customers" } },
              "root": { "table": "main.customers", "byId": "customerId", "fields": ["id", "name"] }
            }
          ]
        }
        """;

    private readonly string _connString = $"Data Source=mcp_profile_listing_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private readonly SwitchableMetadataSource _source = new();
    private SqliteConnection _keepAlive = null!;
    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connString);
        await _keepAlive.OpenAsync();
        await using var cmd = new SqliteCommand(
            "CREATE TABLE customers (id INTEGER PRIMARY KEY, email TEXT NULL, name TEXT NOT NULL);" +
            "CREATE TABLE order_items (id INTEGER PRIMARY KEY, sku TEXT NOT NULL);", _keepAlive);
        await cmd.ExecuteNonQueryAsync();
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
        await _keepAlive.DisposeAsync();
    }

    private async Task<McpClient> StartAsync(string? profile)
    {
        _host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddBifrostEndpoints(o =>
                {
                    o.AddEndpoint(e =>
                    {
                        e.ConnectionString = _connString;
                        e.Provider = "sqlite";
                        e.Path = EndpointPath;
                        e.MetadataSources = new[] { _source };
                        e.DisableAuth = true;
                    });
                    o.AddProfile(new BifrostProfile
                    {
                        Name = Curated,
                        Metadata = new[]
                        {
                            "*.customers.email { visibility: hidden }", "*.order_items { visibility: hidden }",
                        },
                    });
                });
                services.AddRouting();
                services.AddBifrostMcpTools(
                    _ => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(Document))), "profile-listing");
                services.AddBifrostMcpHttp(new McpAuthOptions
                {
                    Mode = McpAuthMode.Bearer,
                    Profile = profile,
                    ValidateBearerToken = _ => new ClaimsPrincipal(new ClaimsIdentity(
                        new[] { new Claim(ClaimTypes.NameIdentifier, "user-a") }, authenticationType: "test")),
                }, EndpointPath);
            });
            web.Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(endpoints => endpoints.MapBifrostMcp("/mcp"));
            });
        }).StartAsync();
        return await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri("http://localhost/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer token" },
        }, _host.GetTestClient()), new McpClientOptions { DiscoverProbeTimeout = Timeout.InfiniteTimeSpan });
    }

    private static async Task AssertDescribesAsync(McpClient client, bool tightened)
    {
        var overview = await client.CallToolAsync("bifrost_schema_overview",
            new Dictionary<string, object?> { ["detail"] = "full" });
        overview.IsError.Should().NotBeTrue();
        var customers = await client.CallToolAsync("bifrost_describe_table",
            new Dictionary<string, object?> { ["table"] = "customers" });
        customers.IsError.Should().NotBeTrue();
        var items = await client.CallToolAsync("bifrost_describe_table",
            new Dictionary<string, object?> { ["table"] = "order_items" });
        var resources = (await client.ListResourcesAsync()).Select(r => r.Uri).ToList();
        var tools = JsonSerializer.Serialize((await client.ListToolsAsync()).Select(t => t.ProtocolTool));

        var texts = new[] { overview.StructuredContent!.Value.GetRawText(), customers.StructuredContent!.Value.GetRawText() };
        texts.Should().OnlyContain(t => t.Contains("customers") && t.Contains("\"name\""));
        resources.Should().Contain("bifrost://schema/customers");
        tools.Should().Contain("get_customer_name").And.NotContain("order_items").And.NotContain("email");
        if (tightened)
        {
            texts.Should().OnlyContain(t => !t.Contains("email") && !t.Contains("order_items"));
            items.IsError.Should().BeTrue();
            resources.Should().NotContain(r => r.Contains("order_items"));
        }
        else
        {
            texts.Should().OnlyContain(t => t.Contains("email"));
            items.IsError.Should().NotBeTrue();
            resources.Should().Contain("bifrost://schema/order_items");
        }
    }

    [Fact]
    public async Task A_pinned_profile_shapes_what_the_server_lists_and_describes()
    {
        await using var client = await StartAsync(Curated);
        await AssertDescribesAsync(client, tightened: true);
    }

    [Fact]
    public async Task A_reload_that_tightens_shapes_the_next_listing_of_an_open_session()
    {
        await using var client = await StartAsync(profile: null);
        await AssertDescribesAsync(client, tightened: false);

        _source.Tables = new Dictionary<string, IDictionary<string, object?>>
        {
            ["main.customers"] = new Dictionary<string, object?>
            {
                ["policy-actions"] = "read", ["policy-read-deny"] = "email",
            },
            ["main.order_items"] = new Dictionary<string, object?> { ["visibility"] = "hidden" },
        };
        (await _host!.Services.GetRequiredService<IBifrostSchemaReloader>().ReloadAsync(EndpointPath))
            .Succeeded.Should().BeTrue();

        await AssertDescribesAsync(client, tightened: true);
    }

    /// <summary>Database-sourced metadata the test changes between loads, as a migration would.</summary>
    private sealed class SwitchableMetadataSource : IMetadataSource
    {
        public IDictionary<string, IDictionary<string, object?>> Tables { get; set; } =
            new Dictionary<string, IDictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);

        public int Priority => 100;

        public Task<IDictionary<string, IDictionary<string, object?>>> LoadTableMetadataAsync()
            => Task.FromResult(Tables);
    }
}
