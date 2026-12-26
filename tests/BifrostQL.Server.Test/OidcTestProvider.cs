using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace BifrostQL.Server.Test;

/// <summary>
/// A stand-in OpenID provider for driving ASP.NET's real <c>OpenIdConnectHandler</c> end to end:
/// the challenge redirect, the form-post callback, the code redemption and the userinfo call all
/// run through the handler BifrostQL registers from <c>JwtSettings</c>, with only the provider's
/// HTTP endpoints answered here (as the handler's backchannel). The id_token is signed with a
/// test-only symmetric key published in the provider's configuration.
/// </summary>
internal sealed class OidcTestProvider : HttpMessageHandler
{
    public const string Issuer = "https://accounts.google.com";
    public const string ClientId = "oidc-pipeline-tests";
    public const string AuthorizationEndpoint = Issuer + "/o/oauth2/v2/auth";
    public const string EndSessionEndpoint = Issuer + "/logout";
    private const string TokenEndpoint = "https://oauth2.provider.test/token";
    private const string UserInfoEndpoint = "https://oauth2.provider.test/userinfo";

    public static readonly SymmetricSecurityKey SigningKey =
        new(Encoding.UTF8.GetBytes("oidc-pipeline-tests-signing-key-0123456789abcdef"));

    public string Subject { get; set; } = "google-sub-1";
    public string Email { get; set; } = "person@example.com";

    /// <summary>The id_token's <c>email_verified</c> value; null leaves the claim out.</summary>
    public bool? EmailVerified { get; set; } = true;

    /// <summary>More claims for the id_token, such as a tenant or roles.</summary>
    public Dictionary<string, object> ExtraClaims { get; } = new();

    /// <summary>The nonce the handler put in the authorization request, echoed into the id_token.</summary>
    public string? Nonce { get; set; }

    /// <summary>Whether the discovery document names an end_session_endpoint (Google's does not).</summary>
    public bool PublishesEndSession { get; set; } = true;

    public OpenIdConnectConfiguration Configuration()
    {
        var configuration = new OpenIdConnectConfiguration
        {
            Issuer = Issuer,
            AuthorizationEndpoint = AuthorizationEndpoint,
            TokenEndpoint = TokenEndpoint,
            UserInfoEndpoint = UserInfoEndpoint,
            EndSessionEndpoint = PublishesEndSession ? EndSessionEndpoint : null,
        };
        configuration.SigningKeys.Add(SigningKey);
        return configuration;
    }

    /// <summary>
    /// Points the handler registered under <paramref name="scheme"/> at this provider. Runs after
    /// the framework's own post-configure, which is registered first by <c>AddOpenIdConnect</c>.
    /// </summary>
    public void Attach(IServiceCollection services, string scheme = "oauth2")
        => services.PostConfigure<OpenIdConnectOptions>(scheme, o =>
        {
            o.Configuration = Configuration();
            o.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(o.Configuration);
            o.Backchannel = new HttpClient(this);
        });

    public string IdToken()
    {
        var claims = new Dictionary<string, object>
        {
            ["sub"] = Subject,
            ["email"] = Email,
            ["name"] = "Person One",
            ["nonce"] = Nonce ?? throw new InvalidOperationException("No authorization request seen yet."),
        };
        if (EmailVerified is { } verified)
            claims["email_verified"] = verified;
        foreach (var (type, value) in ExtraClaims)
            claims[type] = value;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = ClientId,
            Claims = claims,
            IssuedAt = DateTime.UtcNow,
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256),
        });
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.GetLeftPart(UriPartial.Path);
        object body = url switch
        {
            TokenEndpoint => new
            {
                access_token = "access-token-1",
                token_type = "Bearer",
                expires_in = 300,
                id_token = IdToken(),
            },
            UserInfoEndpoint => new { sub = Subject, email = Email, name = "Person One" },
            _ => throw new InvalidOperationException($"Unexpected backchannel call to {url}."),
        };
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        });
    }
}

/// <summary>
/// A browser for the TestServer: an https base address (the handler's correlation and nonce
/// cookies are <c>Secure</c>) and a cookie jar carried across requests, no automatic redirects.
/// </summary>
internal sealed class OidcTestBrowser
{
    private readonly HttpClient _client;
    private readonly CookieContainer _jar = new();
    private static readonly Uri Base = new("https://localhost/");

    public OidcTestBrowser(TestServer server)
    {
        server.BaseAddress = Base;
        _client = server.CreateClient();
    }

    public CookieContainer Jar => _jar;

    public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
    {
        var uri = new Uri(Base, request.RequestUri!);
        request.RequestUri = uri;
        var cookies = _jar.GetCookieHeader(uri);
        if (!string.IsNullOrEmpty(cookies))
            request.Headers.Add("Cookie", cookies);
        var response = await _client.SendAsync(request);
        if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
            foreach (var setCookie in setCookies)
                _jar.SetCookies(uri, setCookie);
        return response;
    }

    public Task<HttpResponseMessage> GetAsync(string path, string accept = "text/html")
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
        return SendAsync(request);
    }

    /// <summary>
    /// Signs in through the real handler: a browser navigation is challenged to the provider, the
    /// provider "answers" with a code on the form-post callback, and the handler redeems it.
    /// </summary>
    public async Task SignInAsync(OidcTestProvider provider)
    {
        var returned = await SignInFromAsync(provider, "/");
        returned.Should().Be("/", "the handler signed in and returned to the app");
    }

    /// <summary>
    /// <see cref="SignInAsync"/> starting from a browser navigation to <paramref name="path"/>;
    /// answers the address the handler sent the browser back to after the callback.
    /// </summary>
    public async Task<string> SignInFromAsync(OidcTestProvider provider, string path)
    {
        var challenge = await GetAsync(path);
        challenge.StatusCode.Should().Be(HttpStatusCode.Redirect, "a browser navigation is sent to the provider");
        var location = challenge.Headers.Location!;
        location.GetLeftPart(UriPartial.Path).Should().Be(OidcTestProvider.AuthorizationEndpoint);
        var query = QueryHelpers.ParseQuery(location.Query);
        provider.Nonce = query["nonce"];

        var callback = new HttpRequestMessage(HttpMethod.Post, "/signin-oidc")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["code"] = "code-1",
                ["state"] = query["state"]!,
            }),
        };
        var signedIn = await SendAsync(callback);
        signedIn.StatusCode.Should().Be(HttpStatusCode.Redirect, await signedIn.Content.ReadAsStringAsync());
        return signedIn.Headers.Location!.OriginalString;
    }
}

/// <summary>A configuration-only BifrostQL host (no host auth code) with a SQLite endpoint.</summary>
internal sealed class OidcTestHost : IAsyncDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"bifrost-oidc-{Guid.NewGuid():N}.db");
    public WebApplication App { get; private set; } = null!;

    public static async Task<OidcTestHost> StartAsync(
        OidcTestProvider provider,
        IDictionary<string, string?>? jwtSettings = null,
        Action<WebApplication>? routes = null,
        Action<IServiceCollection, string>? services = null)
    {
        var host = new OidcTestHost();
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        await using (var conn = new SqliteConnection($"Data Source={host._dbPath}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT NOT NULL); INSERT INTO notes(body) VALUES ('n1');";
            await cmd.ExecuteNonQueryAsync();
        }

        var values = new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "false",
            ["Bifrost:Path"] = "/graphql",
            ["Bifrost:Playground"] = "/graphiql",
            ["JwtSettings:Authority"] = OidcTestProvider.Issuer,
            ["JwtSettings:ClientId"] = OidcTestProvider.ClientId,
            ["JwtSettings:ClientSecret"] = "client-secret",
            ["JwtSettings:Mapper"] = "google",
        };
        foreach (var (key, value) in jwtSettings ?? new Dictionary<string, string?>())
            values["JwtSettings:" + key] = value;
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var builder = WebApplication.CreateBuilder();
        builder.Environment.EnvironmentName = Environments.Production;
        builder.WebHost.UseTestServer();
        builder.Services.AddBifrostQL(o => o
            .BindConfiguration(config.GetSection("Bifrost"))
            .AddOidc()
            .BindJwtSettings(config.GetSection("JwtSettings"))
            .BindConnectionString($"Data Source={host._dbPath}")
            .BindProvider("sqlite"));
        provider.Attach(builder.Services);
        services?.Invoke(builder.Services, $"Data Source={host._dbPath}");
        host.App = builder.Build();
        try
        {
            host.App.UseBifrostQL();
            routes?.Invoke(host.App);
            await host.App.StartAsync();
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
        return host;
    }

    public OidcTestBrowser Browser() => new(App.GetTestServer());

    public async ValueTask DisposeAsync()
    {
        await App.DisposeAsync();
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath))
            File.Delete(_dbPath);
    }
}
