using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using BifrostQL.UI.Web;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Xunit;

namespace BifrostQL.UI.Tests;

/// <summary>
/// POST /api/vault/connect logs the requested name when the connect fails. When the vault
/// file itself cannot be read, that happens before any vault entry matched the name, so the
/// logged value is whatever the caller sent. Logged raw, a name holding CR/LF ended the log
/// line and started a forged one (CodeQL cs/log-forging, alert 615). The endpoint, the vault
/// read and the logging pipeline are real; the vault file is corrupt on purpose.
/// </summary>
public sealed class VaultConnectLogForgingTests : IAsyncLifetime
{
    private readonly string _dir = Path.Join(Path.GetTempPath(), $"bifrost-vault-logforge-{Guid.NewGuid():N}");
    private readonly ConnectionState _state = new();
    private readonly SshTunnelManager _tunnel = new();
    private WebApplication? _app;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _state.VaultPath = Path.Join(_dir, "vault.enc");
        await File.WriteAllBytesAsync(_state.VaultPath, "not an encrypted vault"u8.ToArray());

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Logging.AddFakeLogging();
        _app = builder.Build();
        _app.MapVaultEndpoints(_state, _tunnel);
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
        await _tunnel.DisposeAsync();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task A_name_holding_CRLF_is_logged_escaped_when_the_vault_cannot_be_read()
    {
        using var content = new StringContent(JsonSerializer.Serialize(new { name = "prod\r\nERROR forged entry" }), Encoding.UTF8, "application/json");
        var response = await _client.PostAsync("/api/vault/connect", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a vault that cannot be read fails the connect");
        var entry = _app!.Services.GetFakeLogCollector().GetSnapshot()
            .Should().ContainSingle(e => e.Message.StartsWith("Vault connect failed for", StringComparison.Ordinal)).Subject;
        var nameRegion = entry.Message[..entry.Message.IndexOf(" [", StringComparison.Ordinal)];
        nameRegion.Should().NotContain("\r").And.NotContain("\n", "a raw CR/LF would start a forged log line");
        nameRegion.Should().Be("Vault connect failed for 'prod\\u000d\\u000aERROR forged entry'");
    }
}
