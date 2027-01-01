using System.Net;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Crypto;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Test.ApiTokens;
using BifrostQL.TestDb;
using FluentAssertions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Xunit;

namespace BifrostQL.Server.Test.Connectors;

/// <summary>
/// The connect and API-token endpoints when a stored data key cannot be used (the root key does not
/// open it, or its file is lost): each says what starting a connection says, status 500 where it
/// answers JSON, and only the log names the key. It is never "No such connection.", and the answer
/// does not depend on whether the connection exists.
/// </summary>
[Collection(ErrorSinkLoggerCollection.Name)]
public sealed class EncryptionKeyFaultTests : IAsyncLifetime
{
    private const string Sentence =
        "The server's encryption keys are unavailable; an operator must correct them. The server log names the key.";
    private const string KeyRef = "config:connectors";
    private const string CatsConnection = "99999999-0000-0000-0000-000000000003";
    private const string AnnsConnection = "99999999-0000-0000-0000-000000000001";

    private static readonly (string Subject, string Email) Ann = ("google|ann", "ann@example.com");
    private static readonly (string Subject, string Email) Bob = ("google|bob", "bob@example.com");

    private readonly string _otherKeys = Directory.CreateTempSubdirectory("bifrost-other-keys").FullName;
    private readonly FakeLogger _log = new();
    private IDisposable _sink = null!;
    private ApiTokenHost? _host;
    private string _keyDirectory = null!;

    public ValueTask InitializeAsync()
    {
        _sink = BifrostErrorSink.OverrideForTesting(_log);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _sink.Dispose();
        if (_host is not null)
            await _host.DisposeAsync();
        Directory.Delete(_otherKeys, recursive: true);
    }

    private async Task<ApiTokenHost> StartHostAsync(bool wrongRootKey, Action<Dictionary<string, string?>>? configure = null)
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        // Two versions wrapped by a root key the host does not have.
        var other = new EnvelopeKeyManager(
            new ConfigRootKeyProvider(Enumerable.Repeat((byte)9, FieldCipher.KeySize).ToArray()), new FileDataEncryptionKeyStore(_otherKeys));
        (await other.RotateAsync(KeyRef)).Should().Be(2);
        _host = await ApiTokenHost.StartAsync(configure: settings =>
        {
            _keyDirectory = settings["Encryption:KeyDirectory"]!;
            if (wrongRootKey)
                AddKeysOfAnotherRoot();
            configure?.Invoke(settings);
        });
        await _host.ExecAsync(
            $"INSERT INTO integration_connections (id, account_id, provider, status) VALUES " +
            $"('{CatsConnection}', 'acct-b', 'fake', 'connected')");
        return _host;
    }

    // Puts in the host's key directory what it does not hold yet: both versions, or the second.
    private void AddKeysOfAnotherRoot()
    {
        foreach (var file in Directory.GetFiles(_otherKeys))
        {
            var target = Path.Combine(_keyDirectory, Path.GetFileName(file));
            if (!File.Exists(target))
                File.Copy(file, target);
        }
    }

    private async Task<(HttpStatusCode Status, string Body)> PostAsync(string path, (string Subject, string Email) who, string json = "{}")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        ApiTokenHost.AsSession(request, who.Subject, who.Email);
        var (status, body) = await _host!.SendAsync(request);
        return (status, body.RootElement.GetRawText());
    }

    private async Task<HttpResponseMessage> GetAsync(string path, string? cookie = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        ApiTokenHost.AsSession(request, Ann.Subject, Ann.Email);
        if (cookie is not null)
            request.Headers.Add("Cookie", cookie);
        return await _host!.Client.SendAsync(request);
    }

    private static string? ErrorOf(HttpResponseMessage redirect)
    {
        redirect.StatusCode.Should().Be(HttpStatusCode.Redirect);
        redirect.Headers.Location!.OriginalString.Should().StartWith("/settings/integrations?");
        return QueryHelpers.ParseQuery(redirect.Headers.Location!.OriginalString.Split('?')[1])["error"];
    }

    private static string Body(string sentence) => JsonSerializer.Serialize(new { error = sentence });

    private void LogNamesTheKey(string what)
        => _log.Collector.GetSnapshot().Should().Contain(r => r.Level == LogLevel.Error && r.Message.Contains(what) && r.Message.Contains(KeyRef));

    [Fact]
    public async Task Disconnect_reports_the_key_fault_as_start_does_whichever_connection_was_named()
    {
        var host = await StartHostAsync(wrongRootKey: true);
        await host.ExecAsync($"INSERT INTO integration_connections (id, account_id, provider, status) VALUES ('{AnnsConnection}', 'acct-a', 'fake', 'connected')");
        using (var start = await GetAsync("/connect/fake/start?return=/settings/integrations"))
            ErrorOf(start).Should().Be(Sentence);

        foreach (var who in new[] { Ann, Bob })
        foreach (var id in new[] { AnnsConnection, CatsConnection, Guid.NewGuid().ToString() })
            (await PostAsync($"/connect/{id}/disconnect", who)).Should().Be((HttpStatusCode.InternalServerError, Body(Sentence)));

        (await host.ScalarAsync($"SELECT status FROM integration_connections WHERE id = '{AnnsConnection}'")).Should().Be("connected");
        LogNamesTheKey("The root key does not open");
        host.Responses.Should().NotContain(r => r.Contains(KeyRef));
    }

    [Fact]
    public async Task A_connection_out_of_reach_and_one_that_is_not_there_are_answered_alike()
    {
        await StartHostAsync(wrongRootKey: false);

        var missing = await PostAsync($"/connect/{Guid.NewGuid()}/disconnect", Ann);
        var anotherTenants = await PostAsync($"/connect/{CatsConnection}/disconnect", Ann);

        missing.Should().Be((HttpStatusCode.NotFound, """{"error":"No such connection.","code":"NOT_FOUND"}"""));
        anotherTenants.Should().Be(missing);
    }

    [Fact]
    public async Task Disconnect_keeps_a_token_it_cannot_revoke_because_its_key_is_lost()
    {
        var host = await StartHostAsync(wrongRootKey: false);
        // Sealed under version 2, which this host's key directory does not hold.
        var aad = CryptoAad.Build("public", "integration_connections", "refresh_token");
        var sealedToken = FieldCipher.Encrypt(new byte[FieldCipher.KeySize], ApiTokenHost.RefreshToken, aad, 2);
        await host.ExecAsync(
            "INSERT INTO integration_connections (id, account_id, provider, status, refresh_token) VALUES " +
            $"('{AnnsConnection}', 'acct-a', 'fake', 'connected', '{sealedToken}')");

        (await PostAsync($"/connect/{AnnsConnection}/disconnect", Ann)).Should().Be((HttpStatusCode.InternalServerError, Body(Sentence)));

        (await host.ScalarAsync($"SELECT status || '/' || refresh_token FROM integration_connections WHERE id = '{AnnsConnection}'"))
            .Should().Be("connected/" + sealedToken, "the token is still valid at the provider, and clearing it would lose the way to revoke it");
        host.Provider.Requests.Should().BeEmpty();
        LogNamesTheKey("version 2 is missing");
    }

    [Fact]
    public async Task Pasted_credentials_report_the_key_fault_as_the_servers()
    {
        var host = await StartHostAsync(wrongRootKey: true);

        (await PostAsync("/connect/paypal/credentials", Ann, """{"fields":{"api_key":"k","api_secret":"s"}}"""))
            .Should().Be((HttpStatusCode.InternalServerError, Body(Sentence)));

        (await host.ScalarAsync("SELECT count(*) FROM integration_connections WHERE provider = 'paypal'")).Should().Be(0L);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_key_that_breaks_during_the_flow_sends_the_person_back_with_the_sentence(bool duringExchange)
    {
        var host = await StartHostAsync(wrongRootKey: false);
        using var start = await GetAsync("/connect/fake/start?return=/settings/integrations");
        var state = QueryHelpers.ParseQuery(start.Headers.Location!.Query)["state"].ToString();
        var cookie = start.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("bifrost_connect=", StringComparison.Ordinal)).Split(';')[0];
        async Task BreakKeyAsync()
        {
            AddKeysOfAnotherRoot();
            // The host looks for a version another process stored once per probe interval.
            await Task.Delay(EnvelopeKeyManager.VersionProbeInterval + TimeSpan.FromMilliseconds(200));
        }
        if (duringExchange)
            host.Provider.BeforeToken = BreakKeyAsync;
        else
            await BreakKeyAsync();

        using var callback = await GetAsync($"/connect/fake/callback?code=c&state={Uri.EscapeDataString(state)}", cookie);

        ErrorOf(callback).Should().Be(Sentence);
        host.Provider.Requests.Select(r => r.Uri.AbsolutePath).Should()
            .Equal(duringExchange ? new[] { "/token", "/revoke" } : Array.Empty<string>(), "tokens nobody will hold do not stay valid");
        (await host.ScalarAsync("SELECT count(*) FROM integration_connections WHERE access_token IS NOT NULL")).Should().Be(0L);
        LogNamesTheKey("The root key does not open");
    }

    [Fact]
    public async Task Minting_a_token_reports_the_key_fault_as_the_servers()
    {
        var host = await StartHostAsync(wrongRootKey: true, settings =>
            settings["BifrostQL:Metadata:6"] = $"public.api_tokens.name {{ encrypt: aes-256-gcm; key-ref: {KeyRef} }}");

        (await PostAsync("/auth/api-tokens", Ann, """{"name":"t","read_only":false}"""))
            .Should().Be((HttpStatusCode.InternalServerError, Body(Sentence)));

        (await host.ScalarAsync("SELECT count(*) FROM api_tokens")).Should().Be(0L);
    }
}
