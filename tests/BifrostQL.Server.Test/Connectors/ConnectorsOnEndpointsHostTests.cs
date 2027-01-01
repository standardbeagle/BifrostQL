using BifrostQL.Server;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace BifrostQL.Server.Test.Connectors;

/// <summary>
/// A host built with <c>AddBifrostEndpoints</c> does not serve the connect endpoints, so a
/// <c>Connectors</c> section that asks for them stops it. The providers alone, which the HTTP
/// connector sink reads on such a host too, do not.
/// </summary>
public sealed class ConnectorsOnEndpointsHostTests
{
    private static async Task StartAsync(params (string Key, string Value)[] settings)
    {
        using var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureAppConfiguration(c => c.AddInMemoryCollection(
                settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value))));
            web.ConfigureServices(services => services.AddBifrostEndpoints(o => o.AddEndpoint(e =>
            {
                e.ConnectionString = "Data Source=:memory:";
                e.Provider = "sqlite";
                e.Path = "/graphql/shop";
                e.DisableAuth = true;
            })));
            web.Configure(app => app.UseBifrostEndpoints());
        }).StartAsync();
        await host.StopAsync();
    }

    [Theory]
    [InlineData("Connectors:Endpoint", "/graphql/shop")]
    [InlineData("Connectors:PublicBaseUrl", "https://app.test")]
    [InlineData("Connectors:ConnectRequires", "integrations.manage")]
    [InlineData("Connectors:Providers:books:OAuth:AuthorizeUrl", "https://idp.test/authorize")]
    [InlineData("Connectors:Providers:books:Credentials:0", "api_key")]
    public async Task Settings_of_the_connect_endpoints_stop_the_host(string key, string value)
    {
        var start = () => StartAsync(("Connectors:ConnectionsTable", "public.integration_connections"), (key, value));

        (await start.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*AddBifrostEndpoints*").And.Message.Should().Contain(key.Split(":0")[0]);
    }

    [Fact]
    public async Task Providers_for_the_http_sink_alone_start()
    {
        var start = () => StartAsync(
            ("Connectors:ConnectionsTable", "public.integration_connections"),
            ("Connectors:Providers:books:BaseUrl", "https://api.test"),
            ("Connectors:Providers:books:Auth", "oauth2"),
            ("Connectors:Providers:books:OAuth:TokenUrl", "https://idp.test/token"),
            ("Connectors:Providers:books:OAuth:ClientId", "cid"),
            ("Connectors:Providers:books:OAuth:ClientSecret", "made-up"));

        await start.Should().NotThrowAsync();
    }
}
