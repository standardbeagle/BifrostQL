using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Ngsql;
using BifrostQL.Server;
using BifrostQL.TestDb;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BifrostQL.Server.Test.ApiTokens;

/// <summary>
/// A PostgreSQL scratch database behind <c>AddBifrostQL</c> configured the way a configuration-only
/// host is: auth on (<c>JwtSettings:Bearer</c> with a test key), a <c>user-context-function</c>, and
/// the root <c>ApiTokens</c>, <c>OData</c>, <c>Connectors</c> and <c>Encryption</c> sections. A
/// signed-in browser session is stamped from <c>X-Test-User</c> on requests that carry no
/// <c>Authorization</c> header, as the login cookie would be. Every log line is kept in
/// <see cref="Logs"/>, and every outbound provider call lands on <see cref="Provider"/>.
/// </summary>
internal sealed class ApiTokenHost : IAsyncDisposable
{
    public const string Ann = "11111111-1111-1111-1111-111111111111";   // acct-a, integrations.manage
    public const string Bob = "22222222-2222-2222-2222-222222222222";   // acct-a, no grants
    public const string Cat = "33333333-3333-3333-3333-333333333333";   // acct-b
    public const string Dan = "44444444-4444-4444-4444-444444444444";   // acct-a, archived by a test
    public const string Rita = "55555555-5555-5555-5555-555555555555";  // acct-a, read_only person
    public const string Prefix = "acme_pat_";
    public const string ClientSecret = "csecret-6b1d0f";
    public const string AccessToken = "at-SECRET-7c41e";
    public const string RefreshToken = "rt-SECRET-90ab2";

    private const string Ddl =
        """
        CREATE TABLE people (
            id uuid PRIMARY KEY, account_id text NOT NULL, email text NOT NULL, auth_subject text,
            status text NOT NULL DEFAULT 'active', grants text[] NOT NULL DEFAULT '{}', read_only boolean NOT NULL DEFAULT false);
        CREATE TABLE notes (id serial PRIMARY KEY, account_id text NOT NULL, body text NOT NULL);
        CREATE TABLE api_tokens (
            id uuid PRIMARY KEY DEFAULT gen_random_uuid(), account_id text NOT NULL,
            person_id uuid NOT NULL REFERENCES people (id) ON DELETE CASCADE,
            name text NOT NULL, token_prefix text NOT NULL, token_hash bytea NOT NULL UNIQUE,
            read_only boolean NOT NULL DEFAULT false,
            expires_at timestamptz, revoked_at timestamptz, last_used_at timestamptz);
        CREATE TABLE integration_connections (
            id uuid PRIMARY KEY DEFAULT gen_random_uuid(), account_id text NOT NULL,
            provider text NOT NULL, person_id uuid REFERENCES people (id) ON DELETE CASCADE,
            status text NOT NULL DEFAULT 'connecting', external_account_id text, external_account_name text,
            error text, connected_at timestamptz,
            access_token text, refresh_token text, token_expires_at timestamptz,
            api_key text, api_secret text, webhook_secret text);
        INSERT INTO people (id, account_id, email, auth_subject, grants, read_only) VALUES
          ('11111111-1111-1111-1111-111111111111', 'acct-a', 'ann@example.com', 'google|ann', '{integrations.manage}', false),
          ('22222222-2222-2222-2222-222222222222', 'acct-a', 'bob@example.com', 'google|bob', '{}', false),
          ('33333333-3333-3333-3333-333333333333', 'acct-b', 'cat@example.com', 'google|cat', '{}', false),
          ('44444444-4444-4444-4444-444444444444', 'acct-a', 'dan@example.com', 'google|dan', '{}', false),
          ('55555555-5555-5555-5555-555555555555', 'acct-a', 'rita@example.com', 'google|rita', '{}', true);
        CREATE TABLE reject_keys (reason text NOT NULL);   -- a row makes the next credentials check fail
        INSERT INTO notes (account_id, body) VALUES ('acct-a', 'a-note'), ('acct-b', 'b-note');
        CREATE FUNCTION public.sign_in_context(p_subject text, p_email text)
        RETURNS TABLE (tenant_id text, person_id uuid, roles text[], read_only boolean)
        LANGUAGE sql STABLE AS $fn$
          SELECT p.account_id, p.id, p.grants, p.read_only FROM people p
           WHERE p.auth_subject = p_subject AND p.status <> 'archived';
        $fn$;
        CREATE FUNCTION public.connection_connected(p_connection uuid) RETURNS void
        LANGUAGE plpgsql AS $fn$
        BEGIN
          UPDATE integration_connections
             SET status = CASE WHEN api_key IS NULL OR EXISTS (SELECT 1 FROM reject_keys) THEN 'error' ELSE 'connected' END,
                 error = CASE WHEN api_key IS NULL OR EXISTS (SELECT 1 FROM reject_keys) THEN (SELECT min(reason) FROM reject_keys) END,
                 connected_at = now()
           WHERE id = p_connection;
        END $fn$;
        """;

    private static readonly string[] Metadata =
    {
        ":root { user-context-function: public.sign_in_context }",
        "public.notes { tenant-filter: account_id }",
        "public.api_tokens { tenant-filter: account_id; policy-actions: read, update, delete; policy-row-scope: person_id = {person_id}; policy-write-deny: person_id,token_prefix,read_only,expires_at,last_used_at,name }",
        "public.api_tokens.token_hash { visibility: hidden }",
        "public.integration_connections { tenant-filter: account_id; policy-actions: read[integrations.manage], update[integrations.manage]; policy-write-deny: provider,person_id,status,error,connected_at,external_account_id,external_account_name }",
        "public.integration_connections.access_token, public.integration_connections.refresh_token, public.integration_connections.api_key, public.integration_connections.api_secret, public.integration_connections.webhook_secret { visibility: hidden; encrypt: aes-256-gcm; key-ref: config:connectors }",
    };

    private readonly IHost _host;
    private readonly TestDatabase _database;
    private readonly string _keyDirectory;

    private ApiTokenHost(IHost host, TestDatabase database, string keyDirectory, FakeProvider provider, LogSink logs)
    {
        _host = host;
        _database = database;
        _keyDirectory = keyDirectory;
        Provider = provider;
        Logs = logs;
        Client = host.GetTestClient();
        Client.BaseAddress = new Uri("https://localhost/");
    }

    public HttpClient Client { get; }
    public FakeProvider Provider { get; }
    public LogSink Logs { get; }
    public IServiceProvider Services => _host.Services;
    public TestDatabase Database => _database;

    /// <summary>
    /// Starts the host. <paramref name="extraDdl"/> runs after the shared schema (to replace the
    /// user-context function, say), and <paramref name="rootMetadata"/> replaces the
    /// <c>:root</c> rule. Each key of <paramref name="replaceInMetadata"/> is replaced by its value
    /// in the other rules. <paramref name="configure"/> changes the settings last (null removes a key).
    /// </summary>
    public static async Task<ApiTokenHost> StartAsync(string? extraDdl = null, string? rootMetadata = null,
        IReadOnlyDictionary<string, string>? replaceInMetadata = null, Action<Dictionary<string, string?>>? configure = null)
    {
        var database = await TestDatabases.CreateAsync(TestEngine.Postgres, "api_tokens_x93");
        await ExecAsync(database.ConnectionString, Ddl);
        if (extraDdl is not null)
            await ExecAsync(database.ConnectionString, extraDdl);
        DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, c => new PostgresDbConnFactory(c));
        var keyDirectory = Directory.CreateTempSubdirectory("bifrost-x92-keys").FullName;

        var settings = new Dictionary<string, string?>
        {
            ["BifrostQL:Path"] = "/graphql",
            ["JwtSettings:Bearer:Issuer"] = "https://issuer.test",
            ["JwtSettings:Bearer:Audience"] = "bifrost-test",
            ["JwtSettings:Bearer:SigningKey"] = "test-signing-key-test-signing-key-0123456789",
            ["ApiTokens:Table"] = "public.api_tokens",
            ["ApiTokens:Prefix"] = Prefix,
            ["OData:Enabled"] = "true",
            ["OData:BasicFromApiTokens"] = "true",
            ["Encryption:RootKey"] = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray()),
            ["Encryption:KeyDirectory"] = keyDirectory,
            ["Connectors:PublicBaseUrl"] = "https://app.test",
            ["Connectors:ConnectionsTable"] = "public.integration_connections",
            ["Connectors:ConnectRequires"] = "integrations.manage",
            // The sink's keys sit beside the connect flow's: BaseUrl and Auth, and the token URL and
            // client on the provider itself, which the OAuth flow falls back to.
            ["Connectors:Providers:fake:BaseUrl"] = "https://api.idp.test",
            ["Connectors:Providers:fake:Auth"] = "oauth2",
            ["Connectors:Providers:fake:TokenUrl"] = "https://idp.test/token",
            ["Connectors:Providers:fake:ClientId"] = "cid-fake",
            ["Connectors:Providers:fake:ClientSecret"] = ClientSecret,
            ["Connectors:Providers:fake:OAuth:AuthorizeUrl"] = "https://idp.test/authorize",
            ["Connectors:Providers:fake:OAuth:RevokeUrl"] = "https://idp.test/revoke",
            ["Connectors:Providers:fake:OAuth:Scopes"] = "read write",
            ["Connectors:Providers:fake:OAuth:Pkce"] = "true",
            ["Connectors:Providers:fake:OAuth:AccountIdField"] = "team.id",
            ["Connectors:Providers:fake:OAuth:AccountNameField"] = "team.name",
            ["Connectors:Providers:paypal:BaseUrl"] = "https://api.paypal.test",
            ["Connectors:Providers:paypal:Auth"] = "credentials",
            ["Connectors:Providers:paypal:Credentials:0"] = "api_key",
            ["Connectors:Providers:paypal:Credentials:1"] = "api_secret",
            ["Connectors:Providers:paypal:OnConnectedFunction"] = "public.connection_connected",
            ["Connectors:Providers:unset:BaseUrl"] = "https://api.unset.test",
            ["Connectors:Providers:unset:OAuth:AuthorizeUrl"] = "https://idp.test/authorize",
            ["Connectors:Providers:unset:OAuth:TokenUrl"] = "https://idp.test/token",
        };
        for (var i = 0; i < Metadata.Length; i++)
            settings[$"BifrostQL:Metadata:{i}"] = i == 0 && rootMetadata is not null
                ? rootMetadata
                : (replaceInMetadata ?? new Dictionary<string, string>()).Aggregate(Metadata[i], (rule, r) => rule.Replace(r.Key, r.Value));
        configure?.Invoke(settings);
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var provider = new FakeProvider();
        var logs = new LogSink();

        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureLogging(l => l.ClearProviders().AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddBifrostQL(options => options
                    .BindConfiguration(config.GetSection("BifrostQL"))
                    .BindJwtSettings(config.GetSection("JwtSettings"))
                    .BindConnectionString(database.ConnectionString)
                    .BindProvider("postgres")
                    .BindRootSections(config));
                services.AddHttpClient(BifrostQL.Server.Connectors.OAuthClient.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => provider);
            });
            web.Configure(app =>
            {
                // The login cookie, as a test header: only on requests without an Authorization header.
                app.Use((context, next) =>
                {
                    if (context.Request.Headers.TryGetValue("X-Test-User", out var user)
                        && !context.Request.Headers.ContainsKey("Authorization"))
                    {
                        context.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                        {
                            new Claim(ClaimTypes.NameIdentifier, user.ToString()),
                            new Claim(ClaimTypes.Email, context.Request.Headers["X-Test-Email"].ToString()),
                        }, "TestCookie"));
                    }
                    return next(context);
                });
                app.UseBifrostQL();
            });
        }).StartAsync();
        return new ApiTokenHost(host, database, keyDirectory, provider, logs);
    }

    /// <summary>Signs a request in as the person with <paramref name="subject"/>, by session.</summary>
    public static void AsSession(HttpRequestMessage request, string subject, string email)
    {
        request.Headers.Add("X-Test-User", subject);
        request.Headers.Add("X-Test-Email", email);
    }

    public async Task<(HttpStatusCode Status, JsonDocument Body)> MintAsync(string subject, string email, string json)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/auth/api-tokens")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        AsSession(request, subject, email);
        return await SendAsync(request);
    }

    public async Task<string> MintTokenAsync(string subject, string email, bool readOnly = false, string? expiresAt = null)
    {
        var json = expiresAt is null
            ? $$"""{"name":"test","read_only":{{(readOnly ? "true" : "false")}}}"""
            : $$"""{"name":"test","read_only":{{(readOnly ? "true" : "false")}},"expires_at":"{{expiresAt}}"}""";
        var (status, body) = await MintAsync(subject, email, json);
        if (status != HttpStatusCode.Created)
            throw new Xunit.Sdk.XunitException($"Mint answered {status}: {body.RootElement.GetRawText()}");
        return body.RootElement.GetProperty("token").GetString()!;
    }

    public async Task<(HttpStatusCode Status, JsonDocument Body)> GraphQlAsync(string query, string? bearer = null,
        (string Subject, string Email)? session = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { query }), Encoding.UTF8, "application/json"),
        };
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (session is { } s)
            AsSession(request, s.Subject, s.Email);
        return await SendAsync(request);
    }

    public async Task<(HttpStatusCode Status, JsonDocument Body)> SendAsync(HttpRequestMessage request)
    {
        using var response = await Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Responses.Add(text);
        foreach (var header in response.Headers)
            Responses.Add(header.Key + ": " + string.Join(",", header.Value));
        JsonDocument body;
        try
        {
            body = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text);
        }
        catch (JsonException)
        {
            body = JsonDocument.Parse(JsonSerializer.Serialize(new { raw = text }));
        }
        return (response.StatusCode, body);
    }

    /// <summary>Every response body and header the host sent, for the no-secret checks.</summary>
    public ConcurrentBag<string> Responses { get; } = new();

    public async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        var value = await command.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }

    public Task ExecAsync(string sql) => ExecAsync(_database.ConnectionString, sql);

    private static async Task ExecAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _host.StopAsync();
        _host.Dispose();
        await _database.DisposeAsync();
        try { Directory.Delete(_keyDirectory, recursive: true); } catch (IOException) { }
    }

    /// <summary>The fake OAuth provider every outbound connector call reaches.</summary>
    internal sealed class FakeProvider : HttpMessageHandler
    {
        public ConcurrentQueue<(string Method, Uri Uri, string Body, string? Authorization)> Requests { get; } = new();
        public string TokenResponse { get; set; } =
            "{\"access_token\":\"" + AccessToken + "\",\"refresh_token\":\"" + RefreshToken +
            "\",\"expires_in\":3600,\"team\":{\"id\":\"T-42\",\"name\":\"Acme Team\"}}";
        public HttpStatusCode TokenStatus { get; set; } = HttpStatusCode.OK;

        /// <summary>Runs before the token endpoint answers: what happens while an exchange is under way.</summary>
        public Func<Task>? BeforeToken { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Enqueue((request.Method.Method, request.RequestUri!, body, request.Headers.Authorization?.ToString()));
            if (BeforeToken is not null && request.RequestUri!.AbsolutePath == "/token")
                await BeforeToken();
            return request.RequestUri!.AbsolutePath switch
            {
                "/token" => new HttpResponseMessage(TokenStatus) { Content = new StringContent(TokenResponse, Encoding.UTF8, "application/json") },
                "/revoke" => new HttpResponseMessage(HttpStatusCode.OK),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        }
    }

    /// <summary>Keeps every formatted log line, with its exception text.</summary>
    internal sealed class LogSink : ILoggerProvider
    {
        public ConcurrentBag<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
        public void Dispose() { }

        private sealed class Logger(LogSink sink, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
                => sink.Lines.Add($"{category}: {formatter(state, exception)} {exception}");
        }
    }
}
