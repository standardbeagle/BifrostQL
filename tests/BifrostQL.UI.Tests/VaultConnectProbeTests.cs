using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Ngsql;
using BifrostQL.SqlServer;
using BifrostQL.UI.Vault;
using BifrostQL.UI.Web;
using FluentAssertions;
using Xunit;

namespace BifrostQL.UI.Tests;

/// <summary>
/// UI-024: connecting a saved server that is down bound it anyway. The editor opened, its
/// schema load spun for SqlClient's 15 s of retries, and it ended on "Check your connection
/// string" (server-side detail: "Success") with no way back. /api/vault/connect now reaches
/// the database first, with the real probe: an unreachable server fails the connect in
/// seconds, names the reason, and binds nothing. The endpoint, vault file and probe are real;
/// the "servers" are local sockets.
/// </summary>
public sealed class VaultConnectProbeTests : IAsyncLifetime
{
    private readonly string _dir = Path.Join(Path.GetTempPath(), $"bifrost-vault-probe-{Guid.NewGuid():N}");
    private readonly ConnectionState _state = new();
    private readonly SshTunnelManager _tunnel = new();
    private readonly TcpListener _silent = new(IPAddress.Loopback, 0);
    private int _closedPort;
    private WebApplication? _app;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));

        // A port nothing listens on: bind one, note it, release it.
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        _closedPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        // A port that accepts TCP and never speaks: the driver open has to time out.
        _silent.Start();
        var silentPort = ((IPEndPoint)_silent.LocalEndpoint).Port;

        Directory.CreateDirectory(_dir);
        _state.VaultPath = Path.Join(_dir, "vault.enc");
        await VaultStore.Save(new VaultData
        {
            Servers =
            [
                new VaultServer("Offline server", "sqlserver", "127.0.0.1", _closedPort, "app", "sa", "p", null, null, []),
                new VaultServer("Offline postgres", "postgres", "127.0.0.1", _closedPort, "app", "u", "p", null, null, []),
                new VaultServer("Silent postgres", "postgres", "127.0.0.1", silentPort, "app", "u", "p", null, null, []),
            ],
        }, _state.VaultPath);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        _app.MapVaultEndpoints(_state, _tunnel);
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        _silent.Stop();
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
        await _tunnel.DisposeAsync();
        Directory.Delete(_dir, recursive: true);
    }

    private async Task<(HttpStatusCode Status, JsonElement Body, TimeSpan Took)> Connect(string name)
    {
        var clock = Stopwatch.StartNew();
        using var content = new StringContent(JsonSerializer.Serialize(new { name }), Encoding.UTF8, "application/json");
        var response = await _client.PostAsync("/api/vault/connect", content);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
        return (response.StatusCode, body, clock.Elapsed);
    }

    [Theory]
    [InlineData("Offline server")]
    [InlineData("Offline postgres")]
    public async Task A_closed_port_fails_the_connect_fast_with_the_reason_and_binds_nothing(string name)
    {
        var (status, body, took) = await Connect(name);

        status.Should().Be(HttpStatusCode.BadRequest, "an unreachable database must not be bound");
        took.Should().BeLessThan(TimeSpan.FromSeconds(8));
        var error = body.GetProperty("error").GetString();
        error.Should().Be($"Could not connect to '{name}': the connection to 127.0.0.1:{_closedPort} was refused. "
            + "Check that the database server is running and listening on that port.");
        body.GetProperty("retryable").GetBoolean().Should().BeTrue();
        _state.Active.Should().BeNull("the failed connect bound nothing");
    }

    [Fact]
    public async Task A_server_that_accepts_but_never_answers_times_out_within_the_probe_budget()
    {
        var (status, body, took) = await Connect("Silent postgres");

        status.Should().Be(HttpStatusCode.BadRequest);
        took.Should().BeLessThan(TimeSpan.FromSeconds(10), "the driver's connect timeout is capped at the probe's");
        body.GetProperty("error").GetString().Should().StartWith("Could not connect to 'Silent postgres': ")
            .And.NotContain("Password").And.NotContain("connection string");
        _state.Active.Should().BeNull();
    }

    [Theory]
    [InlineData(BifrostDbProvider.SqlServer, "Server=h;Database=d", "connect timeout=5")]
    [InlineData(BifrostDbProvider.SqlServer, "Server=h;Connect Timeout=30", "connect timeout=5")]
    [InlineData(BifrostDbProvider.SqlServer, "Server=h;Connect Timeout=2", "Connect Timeout=2")]
    [InlineData(BifrostDbProvider.PostgreSql, "Host=h;Timeout=15", "timeout=5")]
    [InlineData(BifrostDbProvider.MySql, "Server=h;Connection Timeout=60", "connection timeout=5")]
    public void The_driver_connect_timeout_is_capped_not_raised(BifrostDbProvider provider, string connectionString, string expected)
    {
        var capped = ConnectionProbe.WithConnectTimeout(new ActiveConnection(connectionString, provider), TimeSpan.FromSeconds(5));

        capped.Should().ContainEquivalentOf(expected);
        capped.Should().NotContainEquivalentOf("=30").And.NotContainEquivalentOf("=60").And.NotContainEquivalentOf("=15");
    }
}
