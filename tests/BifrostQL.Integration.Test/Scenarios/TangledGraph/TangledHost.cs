using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Server;
using BifrostQL.Server.Auth;
using BifrostQL.Server.Feeds;
using BifrostQL.Server.Pgwire;
using BifrostQL.Sqlite;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BifrostQL.Integration.Test.Scenarios.TangledGraph;

/// <summary>
/// The scenario's production host: <c>AddBifrostQL</c> / <c>UseBifrostQL</c> on a test server over a
/// seeded <see cref="TangledDb"/>, with the syndication feed mounted after it. Identity arrives the way
/// an authentication handler leaves it: <c>X-Test-User</c> and <c>X-Test-Tenant</c> become a
/// <see cref="ClaimsPrincipal"/> with the local-auth tenant claim.
/// </summary>
public sealed class TangledHost : IAsyncDisposable
{
    public const string GraphQlPath = "/graphql";
    public const string FeedPrefix = "/feeds";

    private readonly IHost _host;
    private readonly HttpClient _client;

    private TangledHost(TangledDb db, TangledSeed seed, IHost host, HttpClient client, int? pgwirePort)
    {
        Db = db;
        Seed = seed;
        _host = host;
        _client = client;
        PgwirePort = pgwirePort;
    }

    /// <summary>The pgwire listener's port when the host was started with one.</summary>
    public int? PgwirePort { get; }

    public TangledDb Db { get; }

    public TangledSeed Seed { get; }

    public IServiceProvider Services => _host.Services;

    public static void RegisterProviders()
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
    }

    public static string Provider(ScenarioEngine engine) => engine switch
    {
        ScenarioEngine.SqlServer => "sqlserver",
        ScenarioEngine.Postgres => "postgres",
        ScenarioEngine.MySql => "mysql",
        _ => "sqlite",
    };

    /// <summary>Creates a database, loads the schema and seed, and starts the host over it.</summary>
    /// <param name="pgwire">Also run the pgwire front door: the host then runs on real Kestrel
    /// listeners (HTTP on an OS-picked loopback port, pgwire on a probed one).</param>
    public static async Task<TangledHost> StartAsync(ScenarioEngine engine, string purpose, Action<IServiceCollection>? pgwire = null)
    {
        var db = await TangledDb.CreateAsync(engine, purpose);
        try
        {
            var seed = TangledSeed.Build();
            await TangledSchema.CreateAndSeedAsync(db, seed);
            return pgwire is null
                ? await StartOverAsync(db, seed, null, null)
                : await BifrostQL.Tests.Shared.LoopbackPort.StartWithRetryAsync(() =>
                {
                    var port = BifrostQL.Tests.Shared.LoopbackPort.Probe();
                    return StartOverAsync(db, seed, port, services =>
                    {
                        pgwire(services);
                        services.AddBifrostPgwire(o =>
                        {
                            o.Port = port;
                            o.Endpoint = GraphQlPath;
                            o.ServerCertificate = SelfSignedCertificate.Value;
                        });
                    });
                });
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    private static readonly Lazy<System.Security.Cryptography.X509Certificates.X509Certificate2> SelfSignedCertificate = new(() =>
    {
        using var key = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=localhost", key, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(cert.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx), null);
    });

    private static async Task<TangledHost> StartOverAsync(TangledDb db, TangledSeed seed, int? pgwirePort, Action<IServiceCollection>? extra)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = GraphQlPath,
        };
        var metadata = TangledSchema.Metadata(db);
        for (var i = 0; i < metadata.Count; i++)
            settings[$"Bifrost:Metadata:{i}"] = metadata[i];
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        RegisterProviders();

        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            if (pgwirePort is null)
                web.UseTestServer();
            else
                web.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                extra?.Invoke(services);
                services.AddBifrostQL(options => options
                    .BindConfiguration(config.GetSection("Bifrost"))
                    .BindConnectionString(db.ConnectionString)
                    .BindProvider(Provider(db.Engine)));
                services.AddBifrostFeeds(new FeedOptions
                {
                    MaxItems = 50,
                    DefaultItems = 50,
                    Title = "Tangled ✨ feed",
                    Link = "https://tangled.example.test/",
                    Author = "Tangled",
                    Description = "Posts with hostile text",
                }, o =>
                {
                    o.Endpoint = GraphQlPath;
                    o.RoutePrefix = FeedPrefix;
                });
            });
            web.Configure(app =>
            {
                app.Use((context, next) =>
                {
                    if (context.Request.Headers.TryGetValue("X-Test-User", out var user))
                    {
                        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user.ToString()) };
                        if (context.Request.Headers.TryGetValue("X-Test-Tenant", out var tenant))
                            claims.Add(new Claim(LocalAuthClaims.Tenant, tenant.ToString()));
                        context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
                    }
                    return next(context);
                });
                app.UseBifrostQL();
                app.UseBifrostFeeds();
            });
        }).StartAsync();
        HttpClient client;
        if (pgwirePort is null)
        {
            client = host.GetTestClient();
        }
        else
        {
            var addresses = host.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
                .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses;
            client = new HttpClient { BaseAddress = new Uri(addresses.First()) };
        }
        return new TangledHost(db, seed, host, client, pgwirePort);
    }

    /// <summary>Posts a GraphQL document as a user of <paramref name="tenant"/>.</summary>
    public async Task<JsonElement> GqlAsync(string query, string tenant, object? variables = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, GraphQlPath)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { query, variables }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Test-User", "u-" + tenant);
        request.Headers.Add("X-Test-Tenant", tenant);
        using var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        try
        {
            return JsonDocument.Parse(text).RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new Xunit.Sdk.XunitException($"HTTP {(int)response.StatusCode} non-JSON body: {text}");
        }
    }

    /// <summary>Posts a query that must succeed, and returns its <c>data</c>.</summary>
    public async Task<JsonElement> DataAsync(string query, string tenant, object? variables = null)
    {
        var reply = await GqlAsync(query, tenant, variables);
        if (reply.TryGetProperty("errors", out var errors))
            throw new Xunit.Sdk.XunitException($"[{Db.Engine}] expected no errors: {errors.GetRawText()}\nquery: {query}");
        return reply.GetProperty("data");
    }

    public async Task<(HttpStatusCode Status, string Body, string? ContentType)> FeedAsync(string route, string tenant)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, FeedPrefix + route);
        request.Headers.Add("X-Test-User", "u-" + tenant);
        request.Headers.Add("X-Test-Tenant", tenant);
        using var response = await _client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(), response.Content.Headers.ContentType?.MediaType);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _host.StopAsync();
        _host.Dispose();
        await Db.DisposeAsync();
    }
}
