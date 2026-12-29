using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using BifrostQL.UI.Web;
using FluentAssertions;
using Xunit;

namespace BifrostQL.UI.Tests;

/// <summary>
/// <c>POST /api/databases</c> opens a connection to whatever server a caller names (or shells
/// out to psql), and <c>GET /api/databases/peer-users</c> lists OS user names. Under
/// <c>--expose</c> the host binds the LAN with no authentication, so both answer loopback
/// callers only. A test header stands in for the caller's remote address.
/// </summary>
public sealed class ConnectionEndpointsLoopbackTests : IAsyncLifetime
{
    private const string RemoteIpHeader = "X-Test-Remote-Ip";
    private WebApplication? _app;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        _app.Use((context, next) =>
        {
            if (context.Request.Headers.TryGetValue(RemoteIpHeader, out var ip))
                context.Connection.RemoteIpAddress = IPAddress.Parse(ip.ToString());
            return next();
        });
        _app.MapConnectionEndpoints(new ConnectionState());
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? remoteIp, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (remoteIp is not null)
            request.Headers.Add(RemoteIpHeader, remoteIp);
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        return await _client.SendAsync(request);
    }

    // A SQLite string: the lister answers an empty list without opening anything, so the
    // loopback control needs no database server.
    private static readonly object ListRequest = new { connectionString = "Data Source=probe.db", provider = "sqlite" };

    [Theory]
    [InlineData("10.0.0.5")]
    [InlineData("192.168.1.20")]
    public async Task ListDatabases_FromALanPeer_IsRefused(string remoteIp)
    {
        var response = await SendAsync(HttpMethod.Post, "/api/databases", remoteIp, ListRequest);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("databases").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task ListDatabases_FromLoopback_IsServed()
    {
        var response = await SendAsync(HttpMethod.Post, "/api/databases", remoteIp: null, ListRequest);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task PeerUsers_FromALanPeer_IsRefused_AndNamesNoUser()
    {
        var lan = await SendAsync(HttpMethod.Get, "/api/databases/peer-users", "10.0.0.5");
        var local = await SendAsync(HttpMethod.Get, "/api/databases/peer-users", remoteIp: null);

        lan.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        JsonDocument.Parse(await lan.Content.ReadAsStringAsync()).RootElement
            .TryGetProperty("current", out _).Should().BeFalse("the refusal carries no OS user name");
        local.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonDocument.Parse(await local.Content.ReadAsStringAsync()).RootElement
            .GetProperty("current").GetString().Should().Be(Environment.UserName);
    }
}
