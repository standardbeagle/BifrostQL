using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BifrostQL.Core.Crypto;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Cdc;
using BifrostQL.Core.Modules.Connectors;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Ngsql;
using BifrostQL.TestDb;
using FluentAssertions;
using GraphQL;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Npgsql;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// X-90, the HTTP connector sink, end to end on PostgreSQL: outbox rows drained by the real
/// <see cref="OutboxDispatcher"/> through <see cref="HttpConnectorSink"/> to an in-process fake HTTP
/// server (a scripted message handler), with the outcome applied by a real SQL result function.
/// Each auth mode sends what it says; tokens are cached, refreshed once and written back encrypted;
/// transient failures retry and the result function runs once on the final outcome, in the row's
/// transaction; a failing result function leaves the row to retry; a signed request verifies with
/// the documented algorithm; an absolute url with a connection is refused; no secret is logged.
/// </summary>
public sealed class HttpConnectorSinkTests : IAsyncLifetime
{
    private const string Ddl =
        """
        CREATE TABLE __outbox (
            id bigserial PRIMARY KEY, aggregate text NOT NULL, op text NOT NULL, payload text NOT NULL,
            tenant text, created_at timestamptz NOT NULL DEFAULT now(), dispatched_at timestamptz,
            attempts int NOT NULL DEFAULT 0, dead boolean NOT NULL DEFAULT false);
        CREATE TABLE integration_connections (
            id uuid PRIMARY KEY, provider text NOT NULL, access_token text, refresh_token text,
            token_expires_at timestamptz, external_account_id text, api_key text, api_secret text);
        CREATE TABLE results (id serial PRIMARY KEY, request_id text, status int, headers jsonb, body text, tenant text);
        CREATE TABLE flags (name text PRIMARY KEY);
        CREATE FUNCTION public.http_result(payload jsonb, status int, headers jsonb, body text)
        RETURNS void LANGUAGE plpgsql AS $fn$
        BEGIN
          IF payload->>'request_id' = 'fragile' AND NOT EXISTS (SELECT 1 FROM flags WHERE name = 'healed') THEN
            RAISE EXCEPTION 'result function failed';
          END IF;
          INSERT INTO results (request_id, status, headers, body, tenant)
          VALUES (payload->>'request_id', status, headers, body, current_setting('bifrost.tenant', true));
        END $fn$;
        """;

    private const string OAuthConnection = "11111111-1111-1111-1111-111111111111";
    private const string StripeConnection = "22222222-2222-2222-2222-222222222222";
    private const string PasteConnection = "33333333-3333-3333-3333-333333333333";
    private const string ClientCredentialsConnection = "44444444-4444-4444-4444-444444444444";
    private const string XeroConnection = "55555555-5555-5555-5555-555555555555";

    // Every secret the configuration and the connection rows hold: none may reach a log line.
    private static readonly string[] Secrets =
    {
        "op-client-secret", "sk_platform_key", "kc-admin-secret", "stored-access", "stored-refresh",
        "new-access", "new-refresh", "reconnected-access", "reconnected-refresh", "pasted-key", "pasted-secret", "cc-token", "kc-token", "hook-secret",
        "xero-access",
    };

    private TestDatabase? _database;
    private PostgresDbConnFactory _factory = null!;
    private IDbModel _model = null!;
    private EnvelopeKeyManager _keys = null!;
    private readonly FakeHttp _http = new();
    private readonly FakeLogger _log = new();
    private FakeTime _time = null!;

    public async ValueTask InitializeAsync()
    {
        if (TestDatabases.MasterConnectionString(TestEngine.Postgres) is null)
            return;
        _database = await TestDatabases.CreateAsync(TestEngine.Postgres, "http_sink");
        await ExecAsync(Ddl);
        _factory = new PostgresDbConnFactory(_database.ConnectionString);
        _model = await new DbModelLoader(_factory, new MetadataLoader(new[]
        {
            ":root { outbox-table: public.__outbox }",
            "public.integration_connections.access_token { encrypt: aes-256-gcm; key-ref: config:connections }",
            "public.integration_connections.refresh_token { encrypt: aes-256-gcm; key-ref: config:connections }",
        })).LoadAsync();
        _keys = new EnvelopeKeyManager(
            ConfigRootKeyProvider.FromBase64(Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray())),
            new InMemoryDataEncryptionKeyStore());
        _time = new FakeTime(DateTimeOffset.Parse("2026-12-10T12:00:00Z"));

        await ExecAsync(
            $"""
            INSERT INTO integration_connections (id, provider, access_token, refresh_token, token_expires_at) VALUES
              ('{OAuthConnection}', 'quickbooks', '{await EncryptAsync("access_token", "stored-access")}',
               '{await EncryptAsync("refresh_token", "stored-refresh")}', '2026-12-10T13:00:00Z');
            INSERT INTO integration_connections (id, provider, external_account_id) VALUES
              ('{StripeConnection}', 'stripe', 'acct_123');
            INSERT INTO integration_connections (id, provider, api_key) VALUES ('{PasteConnection}', 'paste', 'pasted-key');
            INSERT INTO integration_connections (id, provider, api_key, api_secret) VALUES
              ('{ClientCredentialsConnection}', 'paypal', 'pasted-key', 'pasted-secret');
            INSERT INTO integration_connections (id, provider, access_token, token_expires_at, external_account_id) VALUES
              ('{XeroConnection}', 'xero', '{await EncryptAsync("access_token", "xero-access")}', '2026-12-10T13:00:00Z', 'tenant-9');
            """);
    }

    public async ValueTask DisposeAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
    }

    private HttpConnectorSink Sink(Action<Dictionary<string, string?>>? configure = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Cdc:Http:ResultFunction"] = "public.http_result",
            ["Cdc:Http:TimeoutSeconds"] = "5",
            ["Connectors:ConnectionsTable"] = "public.integration_connections",
            ["Connectors:Providers:quickbooks:BaseUrl"] = "https://qb.example/v3",
            ["Connectors:Providers:quickbooks:Auth"] = "oauth2",
            ["Connectors:Providers:quickbooks:TokenUrl"] = "https://auth.qb.example/token",
            ["Connectors:Providers:quickbooks:ClientId"] = "op-client",
            ["Connectors:Providers:quickbooks:ClientSecret"] = "op-client-secret",
            ["Connectors:Providers:stripe:BaseUrl"] = "https://api.stripe.example",
            ["Connectors:Providers:stripe:Auth"] = "platform-bearer",
            ["Connectors:Providers:stripe:ApiKey"] = "sk_platform_key",
            ["Connectors:Providers:stripe:AccountHeader"] = "Stripe-Account",
            ["Connectors:Providers:paste:BaseUrl"] = "https://paste.example/api",
            ["Connectors:Providers:paste:Auth"] = "credentials",
            ["Connectors:Providers:paypal:BaseUrl"] = "https://paypal.example",
            ["Connectors:Providers:paypal:Auth"] = "client-credentials",
            ["Connectors:Providers:paypal:TokenPath"] = "v1/oauth2/token",
            ["Connectors:Providers:xero:BaseUrl"] = "https://xero.example/api.xro/2.0",
            ["Connectors:Providers:xero:Auth"] = "oauth2",
            ["Connectors:Providers:xero:TokenUrl"] = "https://identity.xero.example/connect/token",
            ["Connectors:Providers:xero:ClientId"] = "op-client",
            ["Connectors:Providers:xero:ClientSecret"] = "op-client-secret",
            ["Connectors:Providers:xero:TenantHeader"] = "Xero-tenant-id",
            ["Connectors:Providers:keycloak:BaseUrl"] = "https://auth.example/admin/realms/five",
            ["Connectors:Providers:keycloak:Auth"] = "client-credentials",
            ["Connectors:Providers:keycloak:TokenUrl"] = "https://auth.example/realms/five/protocol/openid-connect/token",
            ["Connectors:Providers:keycloak:ClientId"] = "five-admin",
            ["Connectors:Providers:keycloak:ClientSecret"] = "kc-admin-secret",
            ["Connectors:Providers:dns:BaseUrl"] = "https://dns.example",
            ["Connectors:Providers:dns:Auth"] = "none",
        };
        configure?.Invoke(settings);
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var client = new HttpClient(_http);
        return new HttpConnectorSink(client, client, HttpSinkSettings.FromConfiguration(config)!,
            ConnectorSettings.FromConfiguration(config), () => _keys, _time, _log);
    }

    private Task<DrainOutcome> DrainAsync(HttpConnectorSink sink, int maxAttempts = 5)
        => OutboxDispatcher.DrainOnceAsync(_model, _factory, sink, _log, 50, maxAttempts, CancellationToken.None);

    // ---- auth modes ------------------------------------------------------------------------

    [Fact]
    public async Task EachAuthMode_SendsWhatItSays()
    {
        Assert.SkipWhen(_database is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        _http.Respond("POST", "https://paypal.example/v1/oauth2/token", 200, """{"access_token":"cc-token","expires_in":3600}""");
        _http.Default(200, """{"ok":true}""");
        await QueueAsync("http.quickbooks.get", new { request_id = "oauth", connection_id = OAuthConnection,
            request = new { method = "GET", path = "company/1/invoice", query = new { minorversion = "70" } } });
        await QueueAsync("http.stripe.create", new { request_id = "platform", connection_id = StripeConnection,
            request = new { method = "POST", path = "/v1/checkout/sessions", body = new { amount = 100 }, body_format = "form" } });
        await QueueAsync("http.paste.get", new { request_id = "credentials", connection_id = PasteConnection,
            request = new { method = "GET", path = "me" } });
        await QueueAsync("http.paypal.post", new { request_id = "client-credentials", connection_id = ClientCredentialsConnection,
            request = new { method = "POST", path = "v2/checkout/orders", body = new { intent = "CAPTURE" } } });
        await QueueAsync("http.xero.get", new { request_id = "tenant", connection_id = XeroConnection,
            request = new { method = "GET", path = "Invoices" } });
        await QueueAsync("http.dns.lookup", new { request_id = "none", provider = "dns",
            request = new { method = "GET", path = "dns-query", query = new { name = "_five-verify.acme.example", type = "TXT" } } });

        await DrainAsync(Sink());

        var oauth = _http.Single("https://qb.example/v3/company/1/invoice?minorversion=70");
        oauth.Authorization.Should().Be("Bearer stored-access", "an unexpired OAuth token is used as it is");
        var platform = _http.Single("https://api.stripe.example/v1/checkout/sessions");
        platform.Authorization.Should().Be("Bearer sk_platform_key");
        platform.Headers["Stripe-Account"].Should().Be("acct_123");
        platform.ContentType.Should().StartWith("application/x-www-form-urlencoded");
        platform.Body.Should().Be("amount=100");
        _http.Single("https://paste.example/api/me").Authorization.Should().Be("Bearer pasted-key");
        var token = _http.Single("https://paypal.example/v1/oauth2/token");
        token.Body.Should().Contain("grant_type=client_credentials").And.Contain("client_id=pasted-key");
        var order = _http.Single("https://paypal.example/v2/checkout/orders");
        order.Authorization.Should().Be("Bearer cc-token");
        order.Body.Should().Be("""{"intent":"CAPTURE"}""");
        var xero = _http.Single("https://xero.example/api.xro/2.0/Invoices");
        xero.Headers["Xero-tenant-id"].Should().Be("tenant-9");
        xero.Authorization.Should().Be("Bearer xero-access");
        var dns = _http.Single("https://dns.example/dns-query?name=_five-verify.acme.example&type=TXT");
        dns.Authorization.Should().BeNull("Auth none sends no credentials");

        (await ResultsAsync()).Select(r => (r.RequestId, r.Status)).Should().BeEquivalentTo(new[]
        {
            ("oauth", 200), ("platform", 200), ("credentials", 200), ("client-credentials", 200), ("tenant", 200), ("none", 200),
        });
        (await ScalarAsync("SELECT count(*) FROM __outbox WHERE dispatched_at IS NULL")).Should().Be(0L);
        AssertNoSecretLogged();
    }

    [Fact]
    public async Task AnInstallationLevelProvider_TakesItsClientCredentialsTokenFromConfiguration_AndCachesIt()
    {
        Assert.SkipWhen(_database is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        _http.Respond("POST", "https://auth.example/realms/five/protocol/openid-connect/token", 200,
            """{"access_token":"kc-token","expires_in":300}""");
        _http.Default(201, "");
        await QueueAsync("http.keycloak.create_organization", new { request_id = "org", provider = "keycloak",
            request = new { method = "POST", path = "organizations", body = new { name = "acme" } } }, tenant: "acct-a");
        await QueueAsync("http.keycloak.create_idp", new { request_id = "idp", provider = "keycloak",
            request = new { method = "POST", path = "identity-provider/instances", body = new { alias = "acme" } } }, tenant: "acct-a");

        await DrainAsync(Sink());

        var token = _http.Requests.Where(r => r.Url.EndsWith("/token", StringComparison.Ordinal)).Should().ContainSingle().Subject;
        token.Body.Should().Contain("client_id=five-admin").And.Contain("grant_type=client_credentials");
        _http.Single("https://auth.example/admin/realms/five/organizations").Authorization.Should().Be("Bearer kc-token");
        _http.Single("https://auth.example/admin/realms/five/identity-provider/instances").Authorization.Should().Be("Bearer kc-token");
        var results = await ResultsAsync();
        results.Should().OnlyContain(r => r.Status == 201 && r.Tenant == "acct-a",
            "the result function runs with bifrost.tenant set from the row");
        AssertNoSecretLogged();
    }

    // ---- OAuth refresh ---------------------------------------------------------------------

    [Fact]
    public async Task AnExpiredOAuthToken_IsRefreshedOnce_AndWrittenBackEncrypted()
    {
        Assert.SkipWhen(_database is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        _time.Now = DateTimeOffset.Parse("2026-12-10T14:00:00Z"); // past the stored expiry
        _http.Respond("POST", "https://auth.qb.example/token", 200,
            """{"access_token":"new-access","refresh_token":"new-refresh","expires_in":3600}""");
        _http.Default(200, "{}");
        await QueueAsync("http.quickbooks.get", new { request_id = "refresh", connection_id = OAuthConnection,
            request = new { method = "GET", path = "company/1" } });

        await DrainAsync(Sink());

        var token = _http.Requests.Should().ContainSingle(r => r.Url == "https://auth.qb.example/token").Subject;
        token.Body.Should().Contain("grant_type=refresh_token").And.Contain("refresh_token=stored-refresh");
        _http.Single("https://qb.example/v3/company/1").Authorization.Should().Be("Bearer new-access");

        var stored = (string)(await ScalarAsync($"SELECT access_token FROM integration_connections WHERE id = '{OAuthConnection}'"))!;
        stored.Should().NotContain("new-access", "the refreshed token is stored as ciphertext");
        (await DecryptAsync("access_token", stored)).Should().Be("new-access");
        var storedRefresh = (string)(await ScalarAsync($"SELECT refresh_token FROM integration_connections WHERE id = '{OAuthConnection}'"))!;
        (await DecryptAsync("refresh_token", storedRefresh)).Should().Be("new-refresh");
        (await ScalarAsync($"SELECT token_expires_at > '2026-12-10T14:30:00Z'::timestamptz FROM integration_connections WHERE id = '{OAuthConnection}'"))
            .Should().Be(true);
        AssertNoSecretLogged();
    }

    [Fact]
    public async Task A401AfterTheRefresh_IsFinal()
    {
        Assert.SkipWhen(_database is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        _http.Respond("POST", "https://auth.qb.example/token", 200, """{"access_token":"new-access","expires_in":3600}""");
        _http.Default(401, """{"fault":"AuthenticationFailed"}""");
        await QueueAsync("http.quickbooks.get", new { request_id = "revoked", connection_id = OAuthConnection,
            request = new { method = "GET", path = "company/1" } });

        await DrainAsync(Sink());

        _http.Requests.Count(r => r.Url == "https://qb.example/v3/company/1").Should().Be(2, "one retry after one refresh");
        _http.Requests.Count(r => r.Url == "https://auth.qb.example/token").Should().Be(1);
        var result = (await ResultsAsync()).Should().ContainSingle().Subject;
        result.Status.Should().Be(401);
        (await ScalarAsync("SELECT dispatched_at IS NOT NULL AND NOT dead FROM __outbox")).Should().Be(true,
            "a final failure the result function handled is consumed, not dead-lettered");
    }

    [Fact]
    public async Task ARefreshThatRacesADisconnect_StoresNothing_AndSendsNothing()
    {
        Assert.SkipWhen(_database is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        _time.Now = DateTimeOffset.Parse("2026-12-10T14:00:00Z"); // past the stored expiry
        _http.Respond("POST", "https://auth.qb.example/token", 200,
            """{"access_token":"new-access","refresh_token":"new-refresh","expires_in":3600}""");
        _http.Default(200, "{}");
        // The person disconnects while the provider answers the refresh: every secret is cleared.
        _http.While["https://auth.qb.example/token"] = () => ExecAsync(
            $"UPDATE integration_connections SET access_token = NULL, refresh_token = NULL, token_expires_at = NULL WHERE id = '{OAuthConnection}'");
        await QueueAsync("http.quickbooks.get", new { request_id = "raced", connection_id = OAuthConnection,
            request = new { method = "GET", path = "company/1" } });

        await DrainAsync(Sink());

        (await ScalarAsync($"SELECT access_token IS NULL AND refresh_token IS NULL FROM integration_connections WHERE id = '{OAuthConnection}'"))
            .Should().Be(true, "a refresh that lost to a disconnect never puts a live token on the disconnected row");
        _http.Requests.Should().NotContain(r => r.Url == "https://qb.example/v3/company/1", "nothing is sent for a disconnected connection");
        (await ResultsAsync()).Should().ContainSingle().Which.Status.Should().Be(401);
        AssertNoSecretLogged();
    }

    [Fact]
    public async Task ARefreshThatRacesAReconnect_KeepsTheNewConnectionsTokens_AndSendsWithThem()
    {
        Assert.SkipWhen(_database is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        _time.Now = DateTimeOffset.Parse("2026-12-10T14:00:00Z");
        _http.Respond("POST", "https://auth.qb.example/token", 200,
            """{"access_token":"new-access","refresh_token":"new-refresh","expires_in":3600}""");
        _http.Default(200, "{}");
        var reconnectedAccess = await EncryptAsync("access_token", "reconnected-access");
        var reconnectedRefresh = await EncryptAsync("refresh_token", "reconnected-refresh");
        _http.While["https://auth.qb.example/token"] = () => ExecAsync(
            $"UPDATE integration_connections SET access_token = '{reconnectedAccess}', refresh_token = '{reconnectedRefresh}', " +
            $"token_expires_at = '2026-12-10T15:00:00Z' WHERE id = '{OAuthConnection}'");
        await QueueAsync("http.quickbooks.get", new { request_id = "reconnected", connection_id = OAuthConnection,
            request = new { method = "GET", path = "company/1" } });

        await DrainAsync(Sink());

        var stored = (string)(await ScalarAsync($"SELECT refresh_token FROM integration_connections WHERE id = '{OAuthConnection}'"))!;
        (await DecryptAsync("refresh_token", stored)).Should().Be("reconnected-refresh", "the stale refresh never overwrites the new connection");
        _http.Single("https://qb.example/v3/company/1").Authorization.Should().Be("Bearer reconnected-access");
    }

    [Fact]
    public async Task AClientCredentialsToken_IsNotServedFromTheCache_OnceADisconnectClearedTheCredentials()
    {
        Assert.SkipWhen(_database is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        _http.Respond("POST", "https://paypal.example/v1/oauth2/token", 200, """{"access_token":"cc-token","expires_in":3600}""");
        _http.Default(201, "{}");
        var sink = Sink();
        await QueueAsync("http.paypal.post", new { request_id = "before", connection_id = ClientCredentialsConnection,
            request = new { method = "POST", path = "v2/checkout/orders", body = new { intent = "CAPTURE" } } });
        await DrainAsync(sink);

        await ExecAsync($"UPDATE integration_connections SET api_key = NULL, api_secret = NULL WHERE id = '{ClientCredentialsConnection}'");
        await QueueAsync("http.paypal.post", new { request_id = "after", connection_id = ClientCredentialsConnection,
            request = new { method = "POST", path = "v2/checkout/orders", body = new { intent = "CAPTURE" } } });
        await DrainAsync(sink);

        _http.Requests.Count(r => r.Url == "https://paypal.example/v2/checkout/orders").Should().Be(1,
            "the cached token is not used for a connection whose credentials are gone");
        (await ResultsAsync()).Select(r => (r.RequestId, r.Status)).Should().BeEquivalentTo(new[] { ("before", 201), ("after", 401) });
        AssertNoSecretLogged();
    }

    // ---- retries and the result function ---------------------------------------------------

    [Fact]
    public async Task A503Then200_CallsTheResultFunctionOnce_With200()
    {
        Assert.SkipWhen(_database is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        _http.Sequence("https://dns.example/dns-query", (503, "busy", TimeSpan.FromSeconds(7)), (200, """{"Answer":[]}""", null));
        await QueueAsync("http.dns.lookup", new { request_id = "retry", provider = "dns",
            request = new { method = "GET", path = "dns-query" } });
        var sink = Sink();

        var first = await DrainAsync(sink);

        first.NextRetry.Should().Be(TimeSpan.FromSeconds(7), "the 503's Retry-After reaches the dispatcher");
        (await ResultsAsync()).Should().BeEmpty("a transient failure with attempts left is not final");

        await DrainAsync(sink);

        var result = (await ResultsAsync()).Should().ContainSingle().Subject;
        result.Status.Should().Be(200);
        result.Body.Should().Be("""{"Answer":[]}""");
        (await ScalarAsync("SELECT attempts FROM __outbox")).Should().Be(1);
    }

    [Fact]
    public async Task TransientFailuresUntilTheLastAttempt_DeadLetter_AndTheResultFunctionSeesTheLastStatus()
    {
        Assert.SkipWhen(_database is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        _http.Default(502, "bad gateway");
        await QueueAsync("http.dns.lookup", new { request_id = "gone", provider = "dns", request = new { path = "dns-query" } });
        var sink = Sink();

        await DrainAsync(sink, maxAttempts: 2);
        await DrainAsync(sink, maxAttempts: 2);

        (await ResultsAsync()).Should().ContainSingle().Which.Status.Should().Be(502);
        (await ScalarAsync("SELECT dead FROM __outbox")).Should().Be(true);
    }

    [Fact]
    public async Task AResultFunctionThatThrows_LeavesTheRowToRetry()
    {
        Assert.SkipWhen(_database is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        _http.Default(200, "{}");
        await QueueAsync("http.dns.lookup", new { request_id = "fragile", provider = "dns", request = new { path = "dns-query" } });
        var sink = Sink();

        var first = await DrainAsync(sink);

        first.NextRetry.Should().Be(TimeSpan.FromSeconds(0.5), "the row is retried as after any first failure");
        (await ScalarAsync("SELECT dispatched_at IS NULL AND attempts = 1 AND NOT dead FROM __outbox")).Should().Be(true);
        (await ResultsAsync()).Should().BeEmpty();
        _log.Collector.GetSnapshot().Should().NotContain(e => e.Message.Contains("result function failed"),
            "the function's message can quote the response; only its type is logged");

        await ExecAsync("INSERT INTO flags (name) VALUES ('healed')");
        await DrainAsync(sink);

        (await ResultsAsync()).Should().ContainSingle().Which.Status.Should().Be(200);
        (await ScalarAsync("SELECT dispatched_at IS NOT NULL FROM __outbox")).Should().Be(true);
    }

    // ---- signing and refusals --------------------------------------------------------------

    [Fact]
    public async Task ASignedRequest_VerifiesWithTheDocumentedAlgorithm()
    {
        Assert.SkipWhen(_database is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        _http.Default(204, "");
        await QueueAsync("http.webhook.deliver", new
        {
            request_id = "hook",
            request = new { method = "POST", url = "https://hooks.customer.example/five", body = new { type = "invoice.paid" } },
            sign = new { scheme = "hmac-sha256", header = "Five-Signature", secret = "hook-secret", timestamp = true },
        });

        await DrainAsync(Sink());

        var sent = _http.Single("https://hooks.customer.example/five");
        var header = sent.Headers["Five-Signature"];
        var t = header.Split(',')[0]["t=".Length..];
        t.Should().Be(_time.Now.ToUnixTimeSeconds().ToString());
        var expected = Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(
            Encoding.UTF8.GetBytes("hook-secret"), Encoding.UTF8.GetBytes(t + "." + sent.Body))).ToLowerInvariant();
        header.Should().Be($"t={t},v1={expected}");
        AssertNoSecretLogged();
    }

    [Fact]
    public async Task AnAbsoluteUrl_WithAConnection_IsRefused_AndNothingIsSent()
    {
        Assert.SkipWhen(_database is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        await QueueAsync("http.quickbooks.get", new { request_id = "escape", connection_id = OAuthConnection,
            request = new { method = "GET", url = "https://attacker.example/steal" } });
        await QueueAsync("http.quickbooks.get", new { request_id = "traverse", connection_id = OAuthConnection,
            request = new { method = "GET", path = "../../admin" } });

        await DrainAsync(Sink());

        _http.Requests.Should().BeEmpty("no request leaves for a refused payload, so no token goes with it");
        var results = await ResultsAsync();
        results.Should().HaveCount(2).And.OnlyContain(r => r.Status == 0 && r.Body.Contains("request_refused"));
    }

    [Fact]
    public async Task AnUrlOffTheAllowList_OrPlainHttp_IsRefused()
    {
        Assert.SkipWhen(_database is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        await QueueAsync("http.webhook.deliver", new { request_id = "off-list", request = new { url = "https://elsewhere.example/x" } });
        await QueueAsync("http.webhook.deliver", new { request_id = "plain", request = new { url = "http://hooks.customer.example/x" } });

        await DrainAsync(Sink(s => s["Cdc:Http:AllowedHosts"] = "*.customer.example"));

        _http.Requests.Should().BeEmpty();
        (await ResultsAsync()).Should().HaveCount(2).And.OnlyContain(r => r.Status == 0);
    }

    // ---- helpers ---------------------------------------------------------------------------

    private void AssertNoSecretLogged()
    {
        foreach (var entry in _log.Collector.GetSnapshot())
        {
            var text = entry.Message + " " + string.Join(" ", entry.StructuredState?.Select(kv => kv.Value) ?? Array.Empty<string?>())
                       + " " + entry.Exception;
            foreach (var secret in Secrets)
                text.Should().NotContain(secret, "no credential appears in a log line");
        }
    }

    private async Task QueueAsync(string aggregate, object payload, string? tenant = null)
    {
        await using var conn = new NpgsqlConnection(_database!.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO __outbox (aggregate, op, payload, tenant) VALUES (@a, 'insert', @p, @t)", conn);
        cmd.Parameters.AddWithValue("a", aggregate);
        cmd.Parameters.AddWithValue("p", JsonSerializer.Serialize(payload));
        cmd.Parameters.AddWithValue("t", (object?)tenant ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed record Result(string RequestId, int Status, string Body, string? Tenant);

    private async Task<List<Result>> ResultsAsync()
    {
        await using var conn = new NpgsqlConnection(_database!.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT request_id, status, body, tenant FROM results ORDER BY id", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        var list = new List<Result>();
        while (await reader.ReadAsync())
            list.Add(new Result(reader.GetString(0), reader.GetInt32(1), reader.GetString(2), reader.IsDBNull(3) || reader.GetString(3) == "" ? null : reader.GetString(3)));
        return list;
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(_database!.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        var value = await cmd.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }

    private async Task ExecAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(_database!.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<string> EncryptAsync(string column, string plaintext)
    {
        var version = await _keys.GetCurrentVersionAsync("config:connections");
        var dek = await _keys.GetDataKeyAsync("config:connections", version);
        return FieldCipher.Encrypt(dek, plaintext, CryptoAad.Build("public", "integration_connections", column), version);
    }

    private async Task<string> DecryptAsync(string column, string envelope)
    {
        var version = FieldCipher.PeekKeyVersion(envelope);
        var dek = version is int v ? await _keys.GetDataKeyAsync("config:connections", v) : await _keys.GetDataKeyAsync("config:connections");
        return FieldCipher.Decrypt(dek, envelope, CryptoAad.Build("public", "integration_connections", column));
    }

    private sealed class FakeTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>The in-process fake server: scripted answers by method and URL, and every request it saw.</summary>
    private sealed class FakeHttp : HttpMessageHandler
    {
        private readonly Dictionary<string, Queue<(int Status, string Body, TimeSpan? RetryAfter)>> _scripts = new();
        private (int Status, string Body)? _default;

        public List<Sent> Requests { get; } = new();

        /// <summary>Runs before a request to the URL is answered: a write that lands while the provider answers.</summary>
        public Dictionary<string, Func<Task>> While { get; } = new();

        public void Respond(string method, string url, int status, string body)
            => Script(url, (status, body, null));

        public void Sequence(string url, params (int Status, string Body, TimeSpan? RetryAfter)[] answers)
        {
            foreach (var answer in answers)
                Script(url, answer);
        }

        public void Default(int status, string body) => _default = (status, body);

        private void Script(string url, (int, string, TimeSpan?) answer)
        {
            if (!_scripts.TryGetValue(url, out var queue))
                _scripts[url] = queue = new Queue<(int, string, TimeSpan?)>();
            queue.Enqueue(answer);
        }

        public Sent Single(string url) => Requests.Should().ContainSingle(r => r.Url == url).Subject;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase);
            Requests.Add(new Sent(request.Method.Method, url, request.Headers.Authorization?.ToString(), headers,
                request.Content?.Headers.ContentType?.ToString(), body));

            if (While.Remove(url, out var meanwhile))
                await meanwhile();
            var key = _scripts.ContainsKey(url) ? url : url.Split('?')[0];
            (int Status, string Body, TimeSpan? RetryAfter) answer;
            if (_scripts.TryGetValue(key, out var queue) && queue.Count > 0)
                answer = queue.Count > 1 ? queue.Dequeue() : queue.Peek();
            else if (_default is { } fallback)
                answer = (fallback.Status, fallback.Body, null);
            else
                answer = (404, "", null);
            var response = new HttpResponseMessage((HttpStatusCode)answer.Status) { Content = new StringContent(answer.Body) };
            if (answer.RetryAfter is { } wait)
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(wait);
            return response;
        }
    }

    private sealed record Sent(string Method, string Url, string? Authorization, Dictionary<string, string> Headers,
        string? ContentType, string Body);
}
