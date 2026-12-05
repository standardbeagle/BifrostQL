using System.Globalization;
using System.Net;
using System.Security.Claims;
using BifrostQL.Mcp;
using BifrostQL.Server;
using BifrostQL.Server.Grpc;
using BifrostQL.Server.OData;
using BifrostQL.Server.Pgwire;
using BifrostQL.Server.Resp;
using BifrostQL.Tests.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Integration.Test.Scenarios.TypeMuseum;

/// <summary>
/// The museum's production host on real Kestrel: one GraphQL endpoint behind
/// <c>AddBifrostEndpoints</c>, and every read front door the scenario drives mounted beside it —
/// pgwire, RESP, gRPC (h2c on its own port), OData, MCP over Streamable HTTP and the binary
/// WebSocket. The curator is the only identity; each door projects it through its own seam.
/// <para>When <paramref name="culture"/> is set, every HTTP request and every raw-wire connection
/// runs under it (a Kestrel connection middleware applied to all listeners), so a value formatted
/// with the current culture anywhere on a front door's path shows up as a mismatch.</para>
/// </summary>
public sealed class MuseumHost : IAsyncDisposable
{
    public const string Endpoint = "/graphql";
    public const string User = "curator";
    public const string Password = "museum-pass";
    public const string McpToken = "museum-token";

    private readonly WebApplication _app;

    public int HttpPort { get; }
    public int GrpcPort { get; }
    public int PgPort { get; }
    public int RespPort { get; }
    public IServiceProvider Services => _app.Services;

    private MuseumHost(WebApplication app, int http, int grpc, int pg, int resp)
    {
        _app = app;
        HttpPort = http;
        GrpcPort = grpc;
        PgPort = pg;
        RespPort = resp;
    }

    /// <summary>A self-signed localhost certificate: pgwire refuses to start without TLS.</summary>
    private static readonly Lazy<System.Security.Cryptography.X509Certificates.X509Certificate2> Certificate = new(() =>
    {
        using var key = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=localhost", key, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        return System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(cert.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx), null);
    });

    public static ClaimsPrincipal Curator() =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, User), new Claim(ClaimTypes.Name, User)], "museum"));

    public static Task<MuseumHost> StartAsync(MuseumEngine engine, string connectionString, CultureInfo? culture = null)
        => LoopbackPort.StartWithRetryAsync(() => StartOnceAsync(engine, connectionString, culture));

    private static async Task<MuseumHost> StartOnceAsync(MuseumEngine engine, string connectionString, CultureInfo? culture)
    {
        var (grpcPort, pgPort) = LoopbackPort.ProbePair();
        var respPort = LoopbackPort.Probe();
        if (respPort == grpcPort || respPort == pgPort)
            throw new IOException("port probe collided", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.AddressAlreadyInUse));

        engine.RegisterFactory();
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        // Server-side faults behind a sanitized wire error land beside the test assembly, one
        // file per engine, so a failed run can be diagnosed without a debugger.
        builder.Logging.AddProvider(new MuseumErrorLog(Path.Combine(AppContext.BaseDirectory, $"type-museum-{engine.Name}.log")));
        builder.WebHost.UseSetting("urls", "http://127.0.0.1:0");
        if (culture is not null)
        {
            // Registered before the adapters configure their listeners, so the default reaches them.
            builder.WebHost.ConfigureKestrel(k => k.ConfigureEndpointDefaults(listen => listen.Use(next => context =>
            {
                CultureInfo.CurrentCulture = culture;
                CultureInfo.CurrentUICulture = culture;
                return next(context);
            })));
        }

        builder.Services.AddBifrostEndpoints(o =>
        {
            o.AddEndpoint(e =>
            {
                e.ConnectionString = connectionString;
                e.Provider = engine.Provider;
                e.Path = Endpoint;
                e.Metadata = engine.Metadata();
                e.DisableAuth = true;
            });
            o.AddODataEndpoint(odata =>
            {
                odata.Endpoint = Endpoint;
                odata.MaxPageSize = 1000;
                odata.DefaultPageSize = 1000;
            });
        });
        builder.Services.AddBifrostEngine();
        builder.Services.AddSingleton<IPgCredentialStore>(new MuseumPgCredentials());
        builder.Services.AddBifrostPgwire(o =>
        {
            o.Port = pgPort;
            o.Endpoint = Endpoint;
            o.ServerCertificate = Certificate.Value;
        });
        builder.Services.AddSingleton<IRespCredentialStore>(new MuseumRespCredentials());
        builder.Services.AddBifrostResp(o =>
        {
            o.Port = respPort;
            o.Endpoint = Endpoint;
            o.AllowCleartextAuth = true;
        });
        builder.Services.AddBifrostGrpc(o =>
        {
            o.Port = grpcPort;
            o.Endpoint = Endpoint;
        });
        builder.Services.AddRouting();
        builder.Services.AddBifrostMcpHttp(new McpAuthOptions
        {
            Mode = McpAuthMode.Bearer,
            ValidateBearerToken = token => token == McpToken ? Curator() : null,
        }, Endpoint);

        var app = builder.Build();
        app.Use((context, next) =>
        {
            if (culture is not null)
            {
                CultureInfo.CurrentCulture = culture;
                CultureInfo.CurrentUICulture = culture;
            }
            // The curator is authenticated upstream, as a host's own authentication would leave it.
            context.User = Curator();
            return next(context);
        });
        app.UseBifrostEndpoints();
        app.UseBifrostOData();
        app.UseWebSockets();
        app.UseBifrostBinary(graphqlPath: Endpoint);
        app.UseRouting();
        await app.MapBifrostGrpcAsync();
        app.MapBifrostMcp("/mcp");
        try
        {
            await app.StartAsync();
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }

        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        var httpPort = addresses.Select(a => new Uri(a.Replace("*", "localhost")).Port).First(p => p != grpcPort && p != pgPort && p != respPort);
        return new MuseumHost(app, httpPort, grpcPort, pgPort, respPort);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private sealed class MuseumPgCredentials : IPgCredentialStore
    {
        private readonly PgLogin _login = new(PgScramVerifier.Derive(Password), Curator());

        public Task<PgLogin?> FindAsync(string username, CancellationToken cancellationToken)
            => Task.FromResult(username == User ? _login : null);
    }

    private sealed class MuseumRespCredentials : IRespCredentialStore
    {
        private readonly RespLogin _login = new(new PasswordHasher<string>().HashPassword(User, Password), Curator());

        public Task<RespLogin?> FindAsync(string username, CancellationToken cancellationToken)
            => Task.FromResult(username == User ? _login : null);
    }
}
