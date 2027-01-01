using System.Net;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Crypto;
using BifrostQL.Server.Test.ApiTokens;
using BifrostQL.TestDb;
using FluentAssertions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Server.Test.Connectors;

/// <summary>
/// X-92 end to end on PostgreSQL behind a configuration-only host, against a fake OAuth provider:
/// start → callback stores the tokens sealed (the stored text is ciphertext that decrypts under the
/// column's key-ref) and the account name; a forged, replayed or another person's state is refused;
/// an account connection needs the grant; pasted credentials name only the provider's columns;
/// disconnect revokes and clears every secret; no response or log line carries a secret.
/// </summary>
[Collection(nameof(ApiTokenPostgresCollection))]
public sealed class ProviderConnectionPostgresTests : IAsyncLifetime
{
    private static readonly (string Subject, string Email) Ann = ("google|ann", "ann@example.com");
    private static readonly (string Subject, string Email) Bob = ("google|bob", "bob@example.com");

    private ApiTokenHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        if (TestDatabases.IsConfigured(TestEngine.Postgres))
            _host = await ApiTokenHost.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
            await _host.DisposeAsync();
    }

    private static void SkipUnlessConfigured()
        => Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));

    private async Task<HttpResponseMessage> GetAsync(string path, (string Subject, string Email) who, string? cookie = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        ApiTokenHost.AsSession(request, who.Subject, who.Email);
        if (cookie is not null)
            request.Headers.Add("Cookie", cookie);
        var response = await _host.Client.SendAsync(request);
        _host.Responses.Add(await response.Content.ReadAsStringAsync());
        foreach (var header in response.Headers)
            _host.Responses.Add(header.Key + ": " + string.Join(",", header.Value));
        return response;
    }

    private async Task<(HttpStatusCode Status, JsonDocument Body)> PostAsync(string path, (string Subject, string Email) who, string json)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        ApiTokenHost.AsSession(request, who.Subject, who.Email);
        return await _host.SendAsync(request);
    }

    // Starts a flow and returns the state and the flow cookie, as the browser would carry them.
    private async Task<(string State, string Cookie, Uri Authorize)> StartAsync((string Subject, string Email) who, string query = "")
    {
        using var response = await GetAsync("/connect/fake/start?return=/settings/integrations" + query, who);
        response.StatusCode.Should().Be(HttpStatusCode.Redirect, await response.Content.ReadAsStringAsync());
        var location = response.Headers.Location!;
        location.GetLeftPart(UriPartial.Path).Should().Be("https://idp.test/authorize");
        var parameters = QueryHelpers.ParseQuery(location.Query);
        var cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("bifrost_connect=", StringComparison.Ordinal));
        return (parameters["state"].ToString(), cookie.Split(';')[0], location);
    }

    private static Dictionary<string, Microsoft.Extensions.Primitives.StringValues> QueryOf(Uri location)
    {
        var text = location.OriginalString;
        var q = text.IndexOf('?');
        return QueryHelpers.ParseQuery(q < 0 ? "" : text[q..]);
    }

    private async Task<string> DecryptAsync(string column)
    {
        var envelope = (string)(await _host.ScalarAsync($"SELECT {column} FROM integration_connections WHERE provider = 'fake'"))!;
        var keys = _host.Services.GetRequiredService<EnvelopeKeyManager>();
        var version = FieldCipher.PeekKeyVersion(envelope);
        var dek = version is null ? await keys.GetDataKeyAsync("config:connectors") : await keys.GetDataKeyAsync("config:connectors", version.Value);
        return FieldCipher.Decrypt(dek, envelope, CryptoAad.Build("public", "integration_connections", column));
    }

    [Fact]
    public async Task Start_then_callback_stores_sealed_tokens_and_the_account_name()
    {
        SkipUnlessConfigured();
        var (state, cookie, authorize) = await StartAsync(Ann);

        var parameters = QueryHelpers.ParseQuery(authorize.Query);
        parameters["client_id"].ToString().Should().Be("cid-fake");
        parameters["redirect_uri"].ToString().Should().Be("https://app.test/connect/fake/callback");
        parameters["code_challenge_method"].ToString().Should().Be("S256");
        parameters.ContainsKey("client_secret").Should().BeFalse("the client secret never reaches the browser");
        (await _host.ScalarAsync("SELECT status || '/' || account_id FROM integration_connections")).Should().Be("connecting/acct-a");

        using var callback = await GetAsync($"/connect/fake/callback?code=code-1&state={Uri.EscapeDataString(state)}", Ann, cookie);

        callback.StatusCode.Should().Be(HttpStatusCode.Redirect);
        callback.Headers.Location!.ToString().Should().Be("/settings/integrations?connected=fake");
        (await _host.ScalarAsync("SELECT status || '/' || external_account_id || '/' || external_account_name FROM integration_connections"))
            .Should().Be("connected/T-42/Acme Team");
        (await _host.ScalarAsync("SELECT token_expires_at IS NOT NULL AND connected_at IS NOT NULL FROM integration_connections")).Should().Be(true);

        var storedAccess = (string)(await _host.ScalarAsync("SELECT access_token FROM integration_connections"))!;
        storedAccess.Should().NotContain(ApiTokenHost.AccessToken, "the column's stored text is ciphertext");
        (await DecryptAsync("access_token")).Should().Be(ApiTokenHost.AccessToken, "it is sealed under the column's key-ref");
        (await DecryptAsync("refresh_token")).Should().Be(ApiTokenHost.RefreshToken);

        var exchange = _host.Provider.Requests.Single(r => r.Uri.AbsolutePath == "/token");
        var form = QueryHelpers.ParseQuery("?" + exchange.Body);
        form["code"].ToString().Should().Be("code-1");
        form["client_secret"].ToString().Should().Be(ApiTokenHost.ClientSecret);
        form["code_verifier"].ToString().Should().NotBeEmpty();
        form["redirect_uri"].ToString().Should().Be("https://app.test/connect/fake/callback");
    }

    [Fact]
    public async Task A_forged_replayed_or_another_persons_state_is_refused()
    {
        SkipUnlessConfigured();
        var (state, cookie, _) = await StartAsync(Ann);

        using (var forged = await GetAsync("/connect/fake/callback?code=c&state=forged-state", Ann, cookie))
            forged.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        // Tamper the protected bytes, not the text: Data Protection's base64url decoder ignores the
        // last character's unused bits, so rewriting the last characters could leave the bytes
        // (and so a valid state) unchanged.
        var stateBytes = WebEncoders.Base64UrlDecode(state);
        stateBytes[stateBytes.Length / 2] ^= 0x01;
        var tamperedState = WebEncoders.Base64UrlEncode(stateBytes);
        using (var tampered = await GetAsync($"/connect/fake/callback?code=c&state={Uri.EscapeDataString(tamperedState)}", Ann, cookie))
            tampered.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using (var otherPerson = await GetAsync($"/connect/fake/callback?code=c&state={Uri.EscapeDataString(state)}", Bob, cookie))
            otherPerson.StatusCode.Should().Be(HttpStatusCode.BadRequest, "the state is bound to the person who started the flow");
        using (var noCookie = await GetAsync($"/connect/fake/callback?code=c&state={Uri.EscapeDataString(state)}", Ann))
            noCookie.StatusCode.Should().Be(HttpStatusCode.BadRequest, "the state is bound to the browser that started the flow");
        _host.Provider.Requests.Should().BeEmpty("no refused state reaches the provider");

        using (var first = await GetAsync($"/connect/fake/callback?code=c&state={Uri.EscapeDataString(state)}", Ann, cookie))
            first.StatusCode.Should().Be(HttpStatusCode.Redirect, "the control: the genuine callback connects");
        // A replay that still carries the flow cookie (a browser that ignored its deletion, or a
        // thief who copied it) finds the connection no longer connecting: refused, nothing exchanged.
        using (var replay = await GetAsync($"/connect/fake/callback?code=c&state={Uri.EscapeDataString(state)}", Ann, cookie))
        {
            replay.StatusCode.Should().Be(HttpStatusCode.Redirect);
            QueryOf(replay.Headers.Location!).Should().ContainKey("error", "a spent state is refused");
        }
        (await _host.ScalarAsync("SELECT status FROM integration_connections")).Should().Be("connected");
        _host.Provider.Requests.Count(r => r.Uri.AbsolutePath == "/token").Should().Be(1);
    }

    [Fact]
    public async Task A_person_without_the_grant_cannot_start_an_account_connection_but_can_connect_their_own()
    {
        SkipUnlessConfigured();
        using (var refused = await GetAsync("/connect/fake/start?return=/settings", Bob))
        {
            refused.StatusCode.Should().Be(HttpStatusCode.Redirect);
            QueryOf(refused.Headers.Location!)["error"].ToString()
                .Should().Be("You don't have permission to connect this for the account.");
        }
        (await _host.ScalarAsync("SELECT count(*) FROM integration_connections")).Should().Be(0L);

        await StartAsync(Bob, "&scope=person");
        (await _host.ScalarAsync("SELECT person_id::text FROM integration_connections")).Should().Be(ApiTokenHost.Bob);
    }

    [Fact]
    public async Task Start_refuses_an_open_redirect_a_cross_site_start_and_an_unset_provider()
    {
        SkipUnlessConfigured();
        foreach (var target in new[] { "https://evil.test/x", "//evil.test/x", "/\\evil.test", "" })
        {
            using var response = await GetAsync("/connect/fake/start?return=" + Uri.EscapeDataString(target), Ann);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, target);
        }

        using var crossSite = new HttpRequestMessage(HttpMethod.Get, "/connect/fake/start?return=/x");
        ApiTokenHost.AsSession(crossSite, Ann.Subject, Ann.Email);
        crossSite.Headers.Add("Sec-Fetch-Site", "cross-site");
        (await _host.Client.SendAsync(crossSite)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var unset = await GetAsync("/connect/unset/start?return=/x", Ann);
        QueryOf(unset.Headers.Location!)["error"].ToString().Should().Be("Not set up on this installation.");
        (await _host.ScalarAsync("SELECT count(*) FROM integration_connections")).Should().Be(0L);
    }

    [Fact]
    public async Task Credentials_name_only_the_providers_columns_and_are_sealed()
    {
        SkipUnlessConfigured();
        var (badStatus, _) = await PostAsync("/connect/paypal/credentials", Ann,
            """{"fields":{"api_key":"k","access_token":"smuggled"}}""");
        badStatus.Should().Be(HttpStatusCode.BadRequest);
        (await PostAsync("/connect/paypal/credentials", Ann, """{"fields":{"api_key":"k"}}""")).Status
            .Should().Be(HttpStatusCode.BadRequest, "every credential the provider names is needed");
        (await _host.ScalarAsync("SELECT count(*) FROM integration_connections")).Should().Be(0L);

        var (status, body) = await PostAsync("/connect/paypal/credentials", Ann,
            """{"fields":{"api_key":"key-SECRET-1","api_secret":"sec-SECRET-1"}}""");
        status.Should().Be(HttpStatusCode.OK, body.RootElement.GetRawText());
        body.RootElement.GetProperty("status").GetString().Should().Be("connected");
        var stored = (string)(await _host.ScalarAsync("SELECT api_key || api_secret FROM integration_connections"))!;
        stored.Should().NotContain("SECRET");

        // The on-connected function judges the keys; a refusal is the row's own sentence.
        await PostAsync($"/connect/{await IdAsync("paypal")}/disconnect", Ann, "{}");
        await _host.ExecAsync("INSERT INTO reject_keys VALUES ('PayPal did not accept these keys.')");
        var (_, refused) = await PostAsync("/connect/paypal/credentials", Ann,
            """{"fields":{"api_key":"bad-key","api_secret":"x"}}""");
        refused.RootElement.GetProperty("status").GetString().Should().Be("error");
        refused.RootElement.GetProperty("error").GetString().Should().Be("PayPal did not accept these keys.");
    }

    private async Task<string> IdAsync(string provider)
        => (string)(await _host.ScalarAsync($"SELECT id::text FROM integration_connections WHERE provider = '{provider}'"))!;

    [Fact]
    public async Task Disconnect_revokes_and_clears_every_secret_and_only_its_owner_may()
    {
        SkipUnlessConfigured();
        var (state, cookie, _) = await StartAsync(Ann);
        (await GetAsync($"/connect/fake/callback?code=c&state={Uri.EscapeDataString(state)}", Ann, cookie)).Dispose();
        var id = await IdAsync("fake");

        (await PostAsync($"/connect/{id}/disconnect", Bob, "{}")).Status
            .Should().Be(HttpStatusCode.NotFound, "an account connection needs the grant to disconnect too");
        (await PostAsync($"/connect/{Guid.NewGuid()}/disconnect", Ann, "{}")).Status.Should().Be(HttpStatusCode.NotFound);

        var (status, _) = await PostAsync($"/connect/{id}/disconnect", Ann, "{}");
        status.Should().Be(HttpStatusCode.OK);
        (await _host.ScalarAsync(
            "SELECT status || '/' || coalesce(access_token, refresh_token, api_key, api_secret, webhook_secret, token_expires_at::text, 'cleared') FROM integration_connections"))
            .Should().Be("disconnected/cleared");
        var revoke = _host.Provider.Requests.Single(r => r.Uri.AbsolutePath == "/revoke");
        QueryHelpers.ParseQuery("?" + revoke.Body)["token"].ToString().Should().Be(ApiTokenHost.RefreshToken);

        // Connecting again reuses the row.
        await StartAsync(Ann);
        (await _host.ScalarAsync("SELECT count(*) || '/' || min(status) FROM integration_connections")).Should().Be("1/connecting");
    }

    [Fact]
    public async Task Secret_columns_are_hidden_and_no_response_or_log_line_carries_a_secret()
    {
        SkipUnlessConfigured();
        var (state, cookie, _) = await StartAsync(Ann);
        (await GetAsync($"/connect/fake/callback?code=c&state={Uri.EscapeDataString(state)}", Ann, cookie)).Dispose();
        await PostAsync("/connect/paypal/credentials", Ann, """{"fields":{"api_key":"key-SECRET-2","api_secret":"sec-SECRET-2"}}""");
        using (var providers = await GetAsync("/connect/providers", Ann))
            providers.StatusCode.Should().Be(HttpStatusCode.OK);
        await PostAsync($"/connect/{await IdAsync("fake")}/disconnect", Ann, "{}");

        var (_, read) = await _host.GraphQlAsync("{ integration_connections { data { access_token } } }", session: Ann);
        read.RootElement.TryGetProperty("errors", out _).Should().BeTrue("a hidden column is refused by name, to an administrator too");
        var (_, listed) = await _host.GraphQlAsync("{ integration_connections { data { provider status } } }", session: Ann);
        listed.RootElement.GetProperty("data").GetProperty("integration_connections").GetProperty("data").GetArrayLength().Should().Be(2);

        var secrets = new[] { ApiTokenHost.AccessToken, ApiTokenHost.RefreshToken, ApiTokenHost.ClientSecret, "key-SECRET-2", "sec-SECRET-2" };
        _host.Logs.Lines.Should().NotBeEmpty("the control: the host logs");
        foreach (var secret in secrets)
        {
            _host.Responses.Should().NotContain(r => r.Contains(secret), secret);
            _host.Logs.Lines.Should().NotContain(l => l.Contains(secret), secret);
        }
    }

    [Fact]
    public async Task A_bearer_caller_cannot_connect()
    {
        SkipUnlessConfigured();
        var token = await _host.MintTokenAsync(Ann.Subject, Ann.Email);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/connect/fake/start?return=/x");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        (await _host.Client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _host.ScalarAsync("SELECT count(*) FROM integration_connections")).Should().Be(0L);
    }

    // A host whose setup differs from the shared one, in place of it.
    private async Task RestartAsync(string? extraDdl = null, IReadOnlyDictionary<string, string>? replaceInMetadata = null,
        Action<Dictionary<string, string?>>? configure = null)
    {
        await _host.DisposeAsync();
        _host = null!;
        _host = await ApiTokenHost.StartAsync(extraDdl, replaceInMetadata: replaceInMetadata, configure: configure);
    }

    private async Task StartIsRefusedAsNotSetUpAsync()
    {
        using var response = await GetAsync("/connect/fake/start?return=/settings/integrations", Ann);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.OriginalString.Should().StartWith("/settings/integrations?", "the person is not sent to the provider");
        QueryOf(response.Headers.Location!)["error"].ToString().Should().Be("Not set up on this installation.");
        (await _host.ScalarAsync("SELECT count(*) FROM integration_connections")).Should().Be(0L);
    }

    [Theory]
    [InlineData("access_token")]
    [InlineData("refresh_token")]
    public async Task Start_refuses_before_the_provider_when_a_token_column_is_not_sealed(string column)
    {
        SkipUnlessConfigured();
        await RestartAsync(replaceInMetadata: new Dictionary<string, string> { [$"public.integration_connections.{column}, "] = "" });

        await StartIsRefusedAsNotSetUpAsync();

        _host.Logs.Lines.Should().Contain(l => l.Contains($"integration_connections.{column}"), "the operator's log names the column");
    }

    [Fact]
    public async Task Start_refuses_before_the_provider_when_there_is_no_encryption_key()
    {
        SkipUnlessConfigured();
        await RestartAsync(configure: settings =>
        {
            settings.Remove("Encryption:RootKey");
            settings.Remove("Encryption:KeyDirectory");
        });

        await StartIsRefusedAsNotSetUpAsync();

        var (status, body) = await PostAsync("/connect/paypal/credentials", Ann, """{"fields":{"api_key":"k","api_secret":"s"}}""");
        status.Should().Be(HttpStatusCode.InternalServerError);
        body.RootElement.GetRawText().Should().Be("""{"error":"Not set up on this installation."}""");
        (await _host.ScalarAsync("SELECT count(*) FROM integration_connections")).Should().Be(0L);
    }

    [Fact]
    public async Task A_connections_table_that_is_not_there_is_an_answer_not_a_crash()
    {
        SkipUnlessConfigured();
        await RestartAsync(configure: settings => settings["Connectors:ConnectionsTable"] = "public.no_such_table");

        await StartIsRefusedAsNotSetUpAsync();

        foreach (var path in new[] { "/connect/paypal/credentials", $"/connect/{Guid.NewGuid()}/disconnect" })
        {
            var (status, body) = await PostAsync(path, Ann, """{"fields":{"api_key":"k","api_secret":"s"}}""");
            status.Should().Be(HttpStatusCode.InternalServerError, path);
            body.RootElement.GetRawText().Should().Be("""{"error":"Not set up on this installation."}""", path);
        }
    }

    [Fact]
    public async Task Tokens_that_cannot_be_stored_are_revoked_and_the_row_says_error()
    {
        SkipUnlessConfigured();
        await RestartAsync("""
            CREATE FUNCTION refuse_tokens() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN RAISE EXCEPTION 'refused by a trigger for %', NEW.access_token; END $fn$;
            CREATE TRIGGER refuse_tokens BEFORE UPDATE ON integration_connections
              FOR EACH ROW WHEN (NEW.access_token IS NOT NULL) EXECUTE FUNCTION refuse_tokens();
            """);
        var (state, cookie, _) = await StartAsync(Ann);

        using var callback = await GetAsync($"/connect/fake/callback?code=c&state={Uri.EscapeDataString(state)}", Ann, cookie);

        QueryOf(callback.Headers.Location!)["error"].ToString().Should().Be("The connection could not be saved. Try again.");
        (await _host.ScalarAsync("SELECT status || '/' || error || '/' || coalesce(access_token, 'none') FROM integration_connections"))
            .Should().Be("error/The connection could not be saved. Try again./none");
        var revoke = _host.Provider.Requests.Where(r => r.Uri.AbsolutePath == "/revoke").Should().ContainSingle().Subject;
        QueryHelpers.ParseQuery("?" + revoke.Body)["token"].ToString().Should().Be(ApiTokenHost.RefreshToken);
        var line = _host.Logs.Lines.Should().ContainSingle(l => l.Contains("the tokens could not be stored")).Subject;
        line.Should().Contain("P0001", "the line says why").And.NotContain("refused by a trigger", "a database's text can quote the row");
        _host.Logs.Lines.Should().NotContain(l => l.Contains(ApiTokenHost.AccessToken) || l.Contains(ApiTokenHost.RefreshToken));
    }

    [Fact]
    public async Task A_read_only_person_is_told_about_their_sign_in_not_about_a_token()
    {
        SkipUnlessConfigured();
        var rita = ("google|rita", "rita@example.com");
        using var start = await GetAsync("/connect/fake/start?return=/x&scope=person", rita);
        start.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await start.Content.ReadAsStringAsync()).Should()
            .Be("""{"error":"Your sign-in can only read, so it cannot do this.","code":"TOKEN_READ_ONLY"}""");
    }
}
