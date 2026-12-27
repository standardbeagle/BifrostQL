using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Resolvers;
using BifrostQL.Mcp;
using BifrostQL.Server;
using BifrostQL.Server.Auth;
using BifrostQL.Server.Grpc;
using BifrostQL.Server.Ldap;
using BifrostQL.Server.Pgwire;
using BifrostQL.Server.Resp;
using BifrostQL.Server.SchemaReload;
using BifrostQL.Tests.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;

namespace BifrostQL.Integration.Test.Scenarios.ReloadChaos;

/// <summary>
/// The live game server: one real Kestrel host built with the production registration
/// (<c>AddBifrostQL</c> / <c>UseBifrostQL</c>) that serves the game world through every front
/// door at once (GraphQL over HTTP, the reload trigger, the binary WebSocket, MCP over HTTP,
/// gRPC, pgwire, RESP and LDAP), each on its own loopback port, plus the game master's runtime
/// <see cref="GameMasterPolicy"/>.
/// </summary>
internal sealed class ChaosHost : IAsyncDisposable
{
    public const string Endpoint = "/graphql";
    public const string PlayerHeader = "x-player";
    public const string NotifyChannel = "chaos_reload";
    public const string LdapBase = "dc=game,dc=test";

    /// <summary>Who plays: user, world (tenant) and role. The game master holds the admin role.</summary>
    public sealed record Persona(string User, string World, string Role)
    {
        public string Password => "pw-" + User;
        public string Header => $"{User}|{World}|{Role}";
        public string LdapDn => $"uid={User},ou=players,{LdapBase}";

        public ClaimsPrincipal Principal() => new(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, User),
            new Claim(LocalAuthClaims.Tenant, World),
            new Claim(ClaimTypes.Role, Role),
        }, "chaos"));
    }

    public static readonly Persona Ash = new("ash", "w1", "player");
    public static readonly Persona Drift = new("drift", "w2", "player");
    public static readonly Persona GameMaster = new("gm", "w1", "gm");
    public static readonly Persona[] Personas = { Ash, Drift, GameMaster };

    private static readonly X509Certificate2 Certificate = CreateCertificate();

    private readonly WebApplication _app;
    private readonly HttpClient _http;
    private BifrostSetupOptions _setup = null!;

    private ChaosHost(ChaosDatabase database, GameMasterPolicy policy, WebApplication app, PortSet ports, FakeLogCollector logs)
    {
        Database = database;
        Policy = policy;
        _app = app;
        Ports = ports;
        Logs = logs;
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{ports.Http}"), Timeout = TimeSpan.FromSeconds(60) };
    }

    public ChaosDatabase Database { get; }
    public GameMasterPolicy Policy { get; }
    public PortSet Ports { get; }
    public FakeLogCollector Logs { get; }
    public IServiceProvider Services => _app.Services;
    public GrpcContract GrpcContract { get; private set; } = null!;
    public RequestGate Gate { get; private init; } = null!;
    public CountingReloader Reloads => Services.GetRequiredService<CountingReloader>();

    public sealed record PortSet(int Http, int Grpc, int Pg, int Resp, int Ldap);

    /// <summary>The static configuration every engine shares; Postgres also listens for NOTIFY.</summary>
    public static IReadOnlyList<string> StaticRules(ChaosEngine engine, bool withChannel)
    {
        var root = $":root {{ policy-admin-role: gm; ldap-base-dn: {LdapBase}"
                   + (withChannel ? $"; schema-reload-channel: {NotifyChannel}" : "") + " }";
        return new[]
        {
            root,
            "*.players { ldap-object-class: inetOrgPerson; ldap-dn-template: uid={handle},ou=players; "
            + "ldap-attributes: uid=handle,cn=display_name,description=secret_token }",
        };
    }

    public static async Task<ChaosHost> StartAsync(
        ChaosDatabase database, GameMasterPolicy? policy = null, IReadOnlyList<string>? rules = null, bool seed = true)
    {
        ChaosDatabase.RegisterProviders();
        if (seed)
        {
            await database.ExecuteAllAsync(GameWorld.CreateSchema);
            await database.ExecuteAllAsync(GameWorld.Seed());
        }
        policy ??= new GameMasterPolicy(database.Schema);
        rules ??= StaticRules(database.Engine, withChannel: database.Engine == ChaosEngine.Postgres);

        var host = await LoopbackPort.StartWithRetryAsync(async () =>
        {
            var ports = ProbePorts();
            var logs = new FakeLogCollector();
            var gate = new RequestGate();
            var app = Build(database, policy, gate, rules, ports, logs, out var setupRef);
            try
            {
                await app.StartAsync();
            }
            catch
            {
                await app.DisposeAsync();
                throw;
            }
            var started = new ChaosHost(database, policy, app, ports, logs) { _setup = setupRef(), Gate = gate };
            return started;
        });

        // A host with a reload channel reloads once when its listener first runs LISTEN, to catch
        // up on a NOTIFY it missed. That reload lands whenever the listener gets there (seconds,
        // under load), so a test that migrates the database and then reads through the model it
        // has not reloaded yet could have the catch-up publish the migrated model under it. It is
        // the first request the reloader sees; wait until it has finished.
        host.HasReloadChannel = rules.Any(r => r.Contains("schema-reload-channel:", StringComparison.Ordinal));
        if (host.HasReloadChannel)
            await host.Reloads.WaitForCompletedAsync(1).WaitAsync(TimeSpan.FromSeconds(60));

        var executor = host.Services.GetRequiredService<IQueryIntentExecutor>();
        var model = await executor.GetModelAsync(Endpoint);
        var visible = GrpcSchemaVisibility.ProjectAll(model);
        host.GrpcContract = GrpcSchemaGenerator.BuildContract(visible, GrpcFieldNumberManifest.Empty().Reconcile(visible), true);
        return host;
    }

    private static WebApplication Build(
        ChaosDatabase database, GameMasterPolicy policy, RequestGate gate, IReadOnlyList<string> rules, PortSet ports,
        FakeLogCollector logs, out Func<BifrostSetupOptions> setup)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = Endpoint,
        };
        for (var i = 0; i < rules.Count; i++)
            settings[$"Bifrost:Metadata:{i}"] = rules[i];
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, ports.Http));
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Information);
        // Session teardown reasons are logged at Debug; a test that loses a session names them.
        builder.Logging.AddFilter("BifrostQL.Server.Pgwire", LogLevel.Debug);
        builder.Logging.AddProvider(new FakeLoggerProvider(logs));
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = ShutdownTimeout);

        var services = builder.Services;
        services.AddSingleton(new BifrostSchemaReloadOptions
        {
            MinInterval = TimeSpan.Zero,
            ReconnectInitialDelay = TimeSpan.FromMilliseconds(100),
            ReconnectMaxDelay = TimeSpan.FromSeconds(1),
        });
        BifrostSetupOptions? captured = null;
        services.AddBifrostQL(o =>
        {
            captured = o;
            o.BindConfiguration(config.GetSection("Bifrost"))
                .BindConnectionString(database.ConnectionString)
                .BindProvider(database.Provider)
                .AddMetadataSources(new BifrostQL.Core.Model.IMetadataSource[] { policy })
                .AddQueryObservers(new BifrostQL.Core.Modules.IQueryObserver[] { gate });
        });
        setup = () => captured!;
        CountingReloader.Decorate(services);
        // The binary WebSocket transport runs on the engine seam.
        services.AddBifrostEngine();

        services.AddSingleton<IPgCredentialStore>(new PgStore());
        services.AddBifrostPgwire(o =>
        {
            o.Port = ports.Pg;
            o.ServerCertificate = Certificate;
            o.Endpoint = Endpoint;
            o.MaxConnections = 50;
        });
        services.AddSingleton<IRespCredentialStore>(new RespStore());
        services.AddBifrostResp(o =>
        {
            o.Port = ports.Resp;
            o.Endpoint = Endpoint;
            o.AllowCleartextAuth = true;
            o.ScanCursorSecret = "reload-chaos-scan-cursor-secret-0123456789";
            o.MaxConnections = 50;
        });
        services.AddSingleton<ILdapCredentialStore>(new LdapStore());
        services.AddSingleton<ILdapPasswordHasher>(new LdapHasher());
        services.AddBifrostLdap(o =>
        {
            o.Port = ports.Ldap;
            o.Endpoint = Endpoint;
            o.AllowInsecureSimpleBind = true;
            o.PagedResultsCookieSecret = "reload-chaos-ldap-cookie-secret-0123456789";
            o.MaxConnections = 50;
        });
        services.AddBifrostGrpc(o =>
        {
            o.Port = ports.Grpc;
            o.Endpoint = Endpoint;
            o.EnableWrites = true;
        });
        services.AddRouting();
        services.AddBifrostMcpHttp(new McpAuthOptions
        {
            Mode = McpAuthMode.Bearer,
            EnableWrites = false,
            ValidateBearerToken = token => Personas.FirstOrDefault(p => p.Password == token)?.Principal(),
        }, Endpoint);

        var app = builder.Build();
        // The test's identity provider: the x-player header becomes the signed-in principal on
        // every HTTP door (GraphQL, the reload trigger, the binary WebSocket, gRPC).
        app.Use((context, next) =>
        {
            var raw = context.Request.Headers[PlayerHeader].ToString();
            var persona = Personas.FirstOrDefault(p => p.Header == raw);
            if (persona is not null)
                context.User = persona.Principal();
            return next(context);
        });
        app.UseWebSockets();
        app.UseBifrostQL();
        app.UseBifrostSchemaReload();
        app.UseBifrostBinary(graphqlPath: Endpoint);
        app.UseRouting();
        app.MapBifrostMcp("/mcp");
        app.MapBifrostGrpcAsync().GetAwaiter().GetResult();
        return app;
    }

    public static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(15);

    // ---------------------------------------------------------------- triggers

    public sealed record ReloadAnswer(HttpStatusCode Status, string StatusText, string? SchemaHash, bool Changed, string Body);

    /// <summary>POST /_schema-reload as the game master.</summary>
    public async Task<ReloadAnswer> ReloadViaHttpAsync(CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/_schema-reload")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(PlayerHeader, GameMaster.Header);
        using var response = await _http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        return new ReloadAnswer(response.StatusCode,
            root.TryGetProperty("status", out var s) ? s.GetString() ?? "" : "",
            root.TryGetProperty("schemaHash", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() : null,
            root.TryGetProperty("changed", out var c) && c.ValueKind == JsonValueKind.True,
            body);
    }

    public Task<SchemaReloadResult> ReloadViaHostAsync()
        => Services.GetRequiredService<IBifrostSchemaReloader>().ReloadAsync(Endpoint);

    /// <summary><c>BifrostSetupOptions.ResetSchema</c>, as the desktop UI calls it on a connection switch.</summary>
    public void ResetSchema() => _setup.ResetSchema(Services);

    /// <summary>Whether this host listens on a schema-reload channel (Postgres NOTIFY).</summary>
    public bool HasReloadChannel { get; private set; }

    /// <summary>
    /// Forces the first load after <see cref="ResetSchema"/> and, on a host with a reload channel,
    /// waits for the reload that load sets off. The reset stops the channel listener; the forced
    /// load starts a new one, whose first LISTEN reloads once to catch up, whenever it connects.
    /// Unwaited, that catch-up publishes a fresh model under whatever the test does next: a request
    /// in flight then answers the retryable "schema was reloaded" (RESP TRYAGAIN), and a reload
    /// burst counts it as an extra load. It is the only reload request a reset makes.
    /// </summary>
    /// <param name="requestsBeforeReset"><see cref="Reloads"/>' request count read before the reset,
    /// after any reload the test itself has in flight has joined.</param>
    public async Task LoadAfterResetAsync(int requestsBeforeReset)
    {
        _ = await CurrentSchemaHashAsync();
        if (HasReloadChannel)
            await Reloads.WaitForCompletedAsync(requestsBeforeReset + 1).WaitAsync(TimeSpan.FromSeconds(60));
    }

    public async Task<string> CurrentSchemaHashAsync()
    {
        var model = await Services.GetRequiredService<IQueryIntentExecutor>().GetModelAsync(Endpoint);
        return BifrostQL.Core.Schema.SchemaIdentity.Of(model);
    }

    // ---------------------------------------------------------------- GraphQL over HTTP

    public async Task<JsonDocument> GraphQlAsync(Persona persona, string query, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { query }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(PlayerHeader, persona.Header);
        using var response = await _http.SendAsync(request, ct);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
    }

    public HttpClient Http => _http;

    // ---------------------------------------------------------------- resource accounting

    /// <summary>
    /// Admitted sessions per raw-wire front door, read from each door's connection limiter
    /// (internal types, so by reflection; a renamed limiter fails here loudly, not silently).
    /// </summary>
    public IReadOnlyDictionary<string, int> OpenSessions()
    {
        var result = new Dictionary<string, int>();
        var server = typeof(PgWireOptions).Assembly;
        foreach (var type in new[]
        {
            server.GetType("BifrostQL.Server.PgwireConnectionLimiter", throwOnError: true)!,
            server.GetType("BifrostQL.Server.RespConnectionLimiter", throwOnError: true)!,
            server.GetType("BifrostQL.Server.LdapConnectionLimiter", throwOnError: true)!,
            server.GetType("BifrostQL.Server.BinaryTransportConnectionLimiter", throwOnError: true)!,
            typeof(BifrostGrpcExtensions).Assembly.GetType("BifrostQL.Server.Grpc.GrpcConnectionLimiter", throwOnError: true)!,
        })
        {
            var instances = Services.GetServices(type).ToList();
            if (instances.Count == 0)
                continue;
            var count = (int)type.GetProperty("Count", BindingFlags.Public | BindingFlags.Instance)!.GetValue(instances[0])!;
            result[type.Name] = count;
        }
        return result;
    }

    /// <summary>Error-or-worse log lines not matching an allowed fragment, each with its exception chain.</summary>
    public IReadOnlyList<string> UnexpectedErrors(params string[] allowedMessageFragments)
        => Logs.GetSnapshot()
            .Where(r => r.Level >= LogLevel.Error)
            // The GraphQL logging module logs every GraphQL error at Error, including the
            // documented ACCESS_DENIED refusal of a query that names a denied column.
            .Where(r => !((r.Category ?? "").EndsWith("BifrostLoggingModule", StringComparison.Ordinal)
                          && r.Message.Contains("[code, ACCESS_DENIED]", StringComparison.Ordinal)))
            // BifrostErrorSink's logger is process-wide: the first host to attach one keeps it,
            // so its lines in this collector may come from another test's host. Faults the sink
            // logs are asserted through their results (a failed reload's answer), not here.
            .Where(r => (r.Category ?? "") != "BifrostErrorSink")
            .Where(r => !allowedMessageFragments.Any(f => (r.Message + " " + r.Exception).Contains(f, StringComparison.Ordinal)))
            .Select(r => $"[{r.Level}] {r.Category}: {r.Message} :: {Chain(r.Exception)}")
            .ToList();

    /// <summary>Every log line from one category prefix, for diagnosing a lost session.</summary>
    public string LogLines(string categoryPrefix)
        => string.Join(Environment.NewLine, Logs.GetSnapshot()
            .Where(r => (r.Category ?? "").StartsWith(categoryPrefix, StringComparison.Ordinal))
            .Select(r => $"[{r.Level}] {r.Category}: {r.Message} :: {Chain(r.Exception)}"));

    private static string Chain(Exception? ex)
    {
        var parts = new List<string>();
        for (var e = ex; e is not null; e = e.InnerException)
            parts.Add($"{e.GetType().Name}: {e.Message}");
        return string.Join(" -> ", parts);
    }

    public async Task StopAsync(CancellationToken ct) => await _app.StopAsync(ct);

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        try
        {
            using var cts = new CancellationTokenSource(ShutdownTimeout);
            await _app.StopAsync(cts.Token);
        }
        catch (ObjectDisposedException)
        {
        }
        await _app.DisposeAsync();
    }

    // ---------------------------------------------------------------- plumbing

    private static PortSet ProbePorts()
    {
        var listeners = Enumerable.Range(0, 5).Select(_ =>
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            return l;
        }).ToList();
        var ports = listeners.Select(l => ((IPEndPoint)l.LocalEndpoint).Port).ToArray();
        foreach (var l in listeners)
            l.Stop();
        return new PortSet(ports[0], ports[1], ports[2], ports[3], ports[4]);
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }

    private sealed class PgStore : IPgCredentialStore
    {
        private readonly Dictionary<string, PgLogin> _logins = Personas.ToDictionary(
            p => p.User, p => new PgLogin(PgScramVerifier.Derive(p.Password, iterations: 4096), p.Principal()));

        public Task<PgLogin?> FindAsync(string username, CancellationToken cancellationToken)
            => Task.FromResult(_logins.TryGetValue(username, out var l) ? l : null);
    }

    private sealed class RespStore : IRespCredentialStore
    {
        private static readonly PasswordHasher<string> Hasher = new();
        private readonly Dictionary<string, RespLogin> _logins = Personas.ToDictionary(
            p => p.User, p => new RespLogin(Hasher.HashPassword(p.User, p.Password), p.Principal()));

        public Task<RespLogin?> FindAsync(string username, CancellationToken cancellationToken)
            => Task.FromResult(_logins.TryGetValue(username, out var l) ? l : null);
    }

    private sealed class LdapStore : ILdapCredentialStore
    {
        public Task<LdapCredentialRecord?> FindAsync(string bindDn, CancellationToken cancellationToken)
        {
            var persona = Personas.FirstOrDefault(p => string.Equals(p.LdapDn, bindDn, StringComparison.OrdinalIgnoreCase));
            return Task.FromResult(persona is null
                ? null
                : new LdapCredentialRecord(LdapHasher.Hash(persona.Password), persona.Principal(), Enabled: true));
        }
    }

    /// <summary>A test-only verifier (SHA-256 of the password); production stores use bcrypt/Argon2id.</summary>
    private sealed class LdapHasher : ILdapPasswordHasher
    {
        public static string Hash(string password)
            => "$chaos$" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(password)));

        public bool Verify(ReadOnlySpan<byte> password, string passwordHash)
        {
            var candidate = Encoding.ASCII.GetBytes("$chaos$" + Convert.ToHexString(SHA256.HashData(password)));
            return CryptographicOperations.FixedTimeEquals(candidate, Encoding.ASCII.GetBytes(passwordHash));
        }

        public string DecoyHash => Hash("decoy");
    }
}
