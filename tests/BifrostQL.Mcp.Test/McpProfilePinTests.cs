using System.Security.Claims;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server;
using BifrostQL.Server.Auth;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace BifrostQL.Mcp.Test;

/// <summary>
/// <see cref="McpAuthOptions.Profile"/>: every MCP tool call runs under a profile the server pins
/// (here <c>orders.secret</c> hidden), on both transports. The GraphQL profile selectors
/// (<c>X-BifrostQL-Profile</c>, <c>?profile=</c>) do not reach MCP, and a caller without the
/// profile's <c>requireRole</c> gets the sanitized identity refusal.
/// </summary>
public sealed class McpProfilePinTests : IAsyncLifetime
{
    private const string EndpointPath = "/graphql";
    private const string Sanitized = "sanitized";
    private const string Raw = "raw";
    private const string Gated = "gated";
    private const string GateRole = "analyst";
    private const string PlainToken = "plain-token";
    private const string AnalystToken = "analyst-token";
    private const string RefusalText = "Authentication failed: this request did not present a valid identity for the session.";

    private static readonly string[] HideSecret = { "*.orders.secret { visibility: hidden }" };

    private readonly string _connString = $"Data Source=mcp_profile_pin_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;
    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connString);
        await _keepAlive.OpenAsync();
        await using var cmd = new SqliteCommand(
            "CREATE TABLE orders (id INTEGER PRIMARY KEY, tenant_id TEXT NOT NULL, name TEXT NOT NULL, secret TEXT NULL);" +
            "INSERT INTO orders VALUES (1, 'tenant-a', 'a-first', 'launch code 4471'), (2, 'tenant-b', 'b-only', 'b-secret');",
            _keepAlive);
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

    private static ClaimsPrincipal Principal(params string[] roles) => new(new ClaimsIdentity(
        new[] { new Claim(ClaimTypes.NameIdentifier, "user-a"), new Claim(LocalAuthClaims.Tenant, "tenant-a") }
            .Concat(roles.Select(r => new Claim(ClaimTypes.Role, r))),
        authenticationType: "test"));

    private static McpAuthOptions Auth(string? profile) => new()
    {
        Mode = McpAuthMode.Bearer,
        Profile = profile,
        ValidateBearerToken = token => token switch
        {
            PlainToken => Principal(),
            AnalystToken => Principal(GateRole),
            _ => null,
        },
    };

    private async Task StartAsync(McpAuthOptions auth)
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
                        e.Metadata = new[] { "*.orders { tenant-filter: tenant_id }" };
                        e.DisableAuth = true;
                    });
                    o.AddProfile(new BifrostProfile { Name = Sanitized, Modules = Array.Empty<string>(), Metadata = HideSecret });
                    o.AddProfile(new BifrostProfile { Name = Raw, Modules = Array.Empty<string>() });
                    o.AddProfile(new BifrostProfile
                    {
                        Name = Gated, Modules = Array.Empty<string>(), Metadata = HideSecret, RequireRole = GateRole,
                    });
                });
                services.AddRouting();
                services.AddBifrostMcpHttp(auth, EndpointPath);
            });
            web.Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(endpoints => endpoints.MapBifrostMcp("/mcp"));
            });
        }).StartAsync();
    }

    private async Task<CallToolResult> HttpQueryAsync(string token, bool selectRaw)
    {
        var headers = new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" };
        if (selectRaw)
            headers["X-BifrostQL-Profile"] = Raw;
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri("http://localhost/mcp" + (selectRaw ? $"?profile={Raw}" : "")),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = headers,
        }, _host!.GetTestClient());
        var client = await McpClient.CreateAsync(transport, new McpClientOptions { DiscoverProbeTimeout = Timeout.InfiniteTimeSpan });
        try
        {
            return await client.CallToolAsync("bifrost_query",
                new Dictionary<string, object?> { ["table"] = "orders", ["detail"] = "full" });
        }
        finally { await client.DisposeAsync(); }
    }

    private static string RowsJson(CallToolResult result)
    {
        result.IsError.Should().NotBeTrue(result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text);
        return result.StructuredContent!.Value.GetProperty("rows").GetRawText();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Http_a_pinned_profile_shapes_every_read_whatever_the_client_selects(bool selectRaw)
    {
        await StartAsync(Auth(Sanitized));

        var rows = RowsJson(await HttpQueryAsync(PlainToken, selectRaw));

        rows.Should().Contain("a-first").And.NotContain("launch code").And.NotContain("secret");
    }

    [Fact]
    public async Task Http_without_a_pin_the_column_is_published()
    {
        // Control: the base model publishes orders.secret to the same caller.
        await StartAsync(Auth(profile: null));

        RowsJson(await HttpQueryAsync(PlainToken, selectRaw: true)).Should().Contain("launch code 4471");
    }

    [Fact]
    public async Task Http_a_caller_without_the_pinned_profiles_role_is_refused()
    {
        await StartAsync(Auth(Gated));

        var refused = await HttpQueryAsync(PlainToken, selectRaw: false);
        refused.IsError.Should().BeTrue();
        refused.Content.OfType<TextContentBlock>().Single().Text.Should().Contain(RefusalText)
            .And.NotContain(Gated).And.NotContain(GateRole);

        // Control: the role holder is served, under the profile.
        RowsJson(await HttpQueryAsync(AnalystToken, selectRaw: false))
            .Should().Contain("a-first").And.NotContain("launch code");
    }

    [Fact]
    public async Task Http_a_pinned_profile_the_registry_does_not_hold_stops_the_host()
    {
        var start = () => StartAsync(Auth("sanitised"));

        (await start.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("AddBifrostMcpHttp: McpAuthOptions.Profile names profile 'sanitised', which is not registered*");
    }

    [Fact]
    public async Task Stdio_a_pinned_profile_is_stamped_and_its_role_is_checked()
    {
        await StartAsync(Auth(profile: null));
        var services = _host!.Services;
        var factory = services.GetRequiredService<IBifrostAuthContextFactory>();
        var registry = services.GetRequiredService<BifrostProfileRegistry>();

        var pinned = Auth(Sanitized);
        pinned.BearerToken = PlainToken;
        var context = await BifrostMcpAdapter.CreateUserContextProvider(factory, services, pinned)(CancellationToken.None);
        context[BifrostProfile.UserContextKey].Should().BeSameAs(registry.Get(Sanitized));
        var executor = services.GetRequiredService<IQueryIntentExecutor>();
        (await executor.GetModelAsync(EndpointPath, context)).GetTableFromDbName("orders").ColumnLookup["secret"]
            .CompareMetadata(MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden).Should().BeTrue();

        var gated = Auth(Gated);
        gated.BearerToken = PlainToken;
        var refuse = async () => await BifrostMcpAdapter.CreateUserContextProvider(factory, services, gated)(CancellationToken.None);
        (await refuse.Should().ThrowAsync<McpIdentityException>()).Which.Message.Should().Be(RefusalText);

        gated.BearerToken = AnalystToken;
        (await BifrostMcpAdapter.CreateUserContextProvider(factory, services, gated)(CancellationToken.None))
            [BifrostProfile.UserContextKey].Should().BeSameAs(registry.Get(Gated));

        var misspelled = Auth("sanitised");
        var build = () => BifrostMcpAdapter.CreateUserContextProvider(factory, services, misspelled);
        build.Should().Throw<InvalidOperationException>().WithMessage("BifrostMcpAdapter: McpAuthOptions.Profile*'sanitised'*");
    }
}
