using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using BifrostQL.Core.Model;
using BifrostQL.Server.Auth;
using BifrostQL.Sqlite;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// <c>JwtSettings</c> with and without the package BifrostQL.Oidc, for both ways to register a
/// server. Without it, settings that ask for a provider login or bearer tokens stop the start.
/// Everything that decides who a caller is (claim mapping, tenant, roles) stays in the server, and
/// is proven here through GraphQL requests, with the package and with the app's own token handler.
/// </summary>
public sealed class OidcPackageTests : IAsyncLifetime
{
    public enum Registration { AddBifrostQL, AddBifrostEndpoints }

    private const string Audience = "oidc-package-api";
    private const string SigningKey = "oidc-package-tests-key-0123456789abcdef";
    private const string Rules =
        "main.notes { tenant-filter: org; policy-actions: read; policy-read-deny: salary; policy-read-deny-roles: member }";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"bifrost-oidc-package-{Guid.NewGuid():N}.db");

    public async ValueTask InitializeAsync()
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE notes (id INTEGER PRIMARY KEY, org TEXT NOT NULL, body TEXT NOT NULL, salary TEXT NOT NULL);
            INSERT INTO notes (org, body, salary) VALUES ('tenant-a', 'note-a', 'salary-a'), ('tenant-b', 'note-b', 'salary-b');
            """;
        await command.ExecuteNonQueryAsync();
    }

    public ValueTask DisposeAsync()
    {
        File.Delete(_dbPath);
        return ValueTask.CompletedTask;
    }

    private string ConnectionString => $"Data Source={_dbPath};Pooling=False";

    private static IConfigurationRoot Configuration(IEnumerable<KeyValuePair<string, string?>> jwtSettings) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(jwtSettings.Select(pair => KeyValuePair.Create("JwtSettings:" + pair.Key, pair.Value)))
            .Build();

    private void Register(IServiceCollection services, Registration registration, bool package,
        IConfiguration config, bool auth = true)
    {
        var jwt = config.GetSection("JwtSettings");
        if (registration == Registration.AddBifrostEndpoints)
        {
            services.AddBifrostEndpoints(options =>
            {
                if (package)
                    options.AddOidc();
                options.BindJwtSettings(jwt).AddEndpoint(endpoint =>
                {
                    endpoint.ConnectionString = ConnectionString;
                    endpoint.Provider = "sqlite";
                    endpoint.Path = "/graphql";
                    endpoint.PlaygroundPath = "/graphiql";
                    endpoint.Metadata = [Rules];
                    endpoint.DisableAuth = !auth;
                });
            });
            return;
        }

        var bifrost = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = auth ? "false" : "true",
            ["Bifrost:Path"] = "/graphql",
            ["Bifrost:Playground"] = "/graphiql",
            ["Bifrost:Metadata:0"] = Rules,
        }).Build();
        services.AddBifrostQL(options =>
        {
            if (package)
                options.AddOidc();
            options.BindConfiguration(bifrost.GetSection("Bifrost"))
                .BindJwtSettings(jwt)
                .BindConnectionString(ConnectionString)
                .BindProvider("sqlite");
        });
    }

    private async Task<WebApplication> StartAsync(Registration registration, bool package,
        Dictionary<string, string?> jwtSettings, Action<IServiceCollection>? services = null, bool auth = true)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Environment.EnvironmentName = Environments.Production;
        builder.WebHost.UseTestServer();
        Register(builder.Services, registration, package, Configuration(jwtSettings), auth);
        services?.Invoke(builder.Services);
        var app = builder.Build();
        try
        {
            if (registration == Registration.AddBifrostEndpoints)
                app.UseBifrostEndpoints();
            else
                app.UseBifrostQL();
            await app.StartAsync();
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private static Dictionary<string, string?> Login() => new()
    {
        ["Authority"] = OidcTestProvider.Issuer,
        ["ClientId"] = OidcTestProvider.ClientId,
        ["ClientSecret"] = "client-s3cret-41",
        ["Mapper"] = "microsoft365",
    };

    private static Dictionary<string, string?> Bearer() => new()
    {
        ["Bearer:Issuer"] = OidcTestProvider.Issuer,
        ["Bearer:Audience"] = Audience,
        ["Bearer:SigningKey"] = SigningKey,
        ["Bearer:Mapper"] = "microsoft365",
    };

    public static TheoryData<Registration, bool, bool, string> Asked()
    {
        var data = new TheoryData<Registration, bool, bool, string>();
        foreach (var registration in Enum.GetValues<Registration>())
        {
            data.Add(registration, true, false, "JwtSettings:ClientId");
            data.Add(registration, false, true, "JwtSettings:Bearer");
            data.Add(registration, true, true, "JwtSettings:Bearer");
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Asked))]
    public void LoginOrBearer_WithoutThePackage_StopsTheStart(
        Registration registration, bool login, bool bearer, string setting)
    {
        var settings = new Dictionary<string, string?>();
        foreach (var (key, value) in (login ? Login() : []).Concat(bearer ? Bearer() : []))
            settings[key] = value;
        if (login)
            settings.Remove("Bearer:Mapper"); // the login's mapper is for the same issuer

        // From the registration call itself, so an app that mounts only another front door
        // (binary, MCP, OData, S3, gRPC) and never calls UseBifrostQL is stopped too.
        var error = Assert.Throws<InvalidOperationException>(
            () => Register(new ServiceCollection(), registration, package: false, Configuration(settings)));

        // The whole text: it names the setting and the package, and no value from the settings.
        Assert.Equal($"'{setting}' is set, but the package BifrostQL.Oidc is not registered. "
            + "Add the package and call options.AddOidc().", error.Message);
    }

    [Theory]
    [InlineData(Registration.AddBifrostQL)]
    [InlineData(Registration.AddBifrostEndpoints)]
    public void SignOutOfProvider_WithoutThePackage_StopsTheStart(Registration registration)
    {
        var settings = Login();
        settings["SignOutOfProvider"] = "true";

        var error = Assert.Throws<InvalidOperationException>(
            () => Register(new ServiceCollection(), registration, package: false, Configuration(settings)));

        Assert.Contains("BifrostQL.Oidc", error.Message);
    }

    [Theory]
    [InlineData(Registration.AddBifrostQL)]
    [InlineData(Registration.AddBifrostEndpoints)]
    public async Task SettingsThatAskForNeither_StartWithoutThePackage_AndStayClosed(Registration registration)
    {
        await using var app = await StartAsync(registration, package: false,
            new() { ["Authority"] = OidcTestProvider.Issuer, ["Audience"] = Audience });

        var (status, body) = await QueryAsync(app, token: null);

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.DoesNotContain("note-", body);
    }

    [Theory]
    [InlineData(Registration.AddBifrostQL)]
    [InlineData(Registration.AddBifrostEndpoints)]
    public async Task AuthSwitchedOff_DoesNotAskForThePackage(Registration registration)
    {
        // Serving anonymously is stated in the app's own settings; the login settings are then unused.
        await using var app = await StartAsync(registration, package: false, Login(), auth: false);

        var (status, _) = await QueryAsync(app, token: null);
        Assert.NotEqual(HttpStatusCode.Unauthorized, status);
        var schemes = app.Services.GetService<IAuthenticationSchemeProvider>();
        Assert.True(schemes is null || await schemes.GetSchemeAsync("oauth2") is null);
    }

    // ---- who the caller is ----

    private static string Token(string tenant, string role) => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
        Issuer = OidcTestProvider.Issuer,
        Audience = Audience,
        Claims = new Dictionary<string, object> { ["sub"] = "person-1", ["tid"] = tenant, ["roles"] = new[] { role } },
        Expires = DateTime.UtcNow.AddMinutes(5),
        SigningCredentials = new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)), SecurityAlgorithms.HmacSha256),
    });

    private static HttpRequestMessage Query(string columns)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/graphql")
        {
            Content = JsonContent.Create(new { query = $"{{ notes {{ data {{ {columns} }} }} }}" }),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private static async Task<(HttpStatusCode Status, string Body)> QueryAsync(
        WebApplication app, string? token, string columns = "body")
    {
        using var client = app.GetTestClient();
        var request = Query(columns);
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task AssertTenantAndRoleRulesAsync(WebApplication app)
    {
        foreach (var (tenant, own, other) in new[] { ("tenant-a", "note-a", "note-b"), ("tenant-b", "note-b", "note-a") })
        {
            var (_, rows) = await QueryAsync(app, Token(tenant, "member"));
            Assert.Contains(own, rows);
            Assert.DoesNotContain(other, rows);
        }

        var (_, member) = await QueryAsync(app, Token("tenant-a", "member"), "body salary");
        Assert.DoesNotContain("salary-", member);
        // Control: the same query as another role, so the rule above is the role's doing.
        var (_, manager) = await QueryAsync(app, Token("tenant-a", "finance"), "body salary");
        Assert.Contains("salary-a", manager);
        Assert.DoesNotContain("salary-b", manager);

        var (status, anonymous) = await QueryAsync(app, token: null);
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.DoesNotContain("note-", anonymous);
    }

    [Theory]
    [InlineData(Registration.AddBifrostQL)]
    [InlineData(Registration.AddBifrostEndpoints)]
    public async Task BearerFromThePackage_HoldsTheTenantAndRoleRules(Registration registration)
    {
        await using var app = await StartAsync(registration, package: true, Bearer());

        await AssertTenantAndRoleRulesAsync(app);
    }

    [Theory]
    [InlineData(Registration.AddBifrostQL)]
    [InlineData(Registration.AddBifrostEndpoints)]
    public async Task TheAppsOwnBearerHandler_WithoutThePackage_HoldsTheTenantAndRoleRules(Registration registration)
    {
        // The handler renames `tid` and `roles` to their long types, which is the default. The server
        // has to know those names without the token library.
        await using var app = await StartAsync(registration, package: false,
            new() { ["Authority"] = OidcTestProvider.Issuer, ["Mapper"] = "microsoft365" },
            services => services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
                o.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = OidcTestProvider.Issuer,
                    ValidAudience = Audience,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)),
                }));

        await AssertTenantAndRoleRulesAsync(app);
    }

    [Theory]
    [InlineData(Registration.AddBifrostQL, "tenant-a", "note-a", "note-b")]
    [InlineData(Registration.AddBifrostQL, "tenant-b", "note-b", "note-a")]
    [InlineData(Registration.AddBifrostEndpoints, "tenant-a", "note-a", "note-b")]
    [InlineData(Registration.AddBifrostEndpoints, "tenant-b", "note-b", "note-a")]
    public async Task TheProviderLogin_HoldsTheTenantAndRoleRules(
        Registration registration, string tenant, string own, string other)
    {
        var provider = new OidcTestProvider { ExtraClaims = { ["tid"] = tenant, ["roles"] = new[] { "member" } } };
        await using var app = await StartAsync(registration, package: true, Login(), services => provider.Attach(services));
        var browser = new OidcTestBrowser(app.GetTestServer());

        await browser.SignInFromAsync(provider, "/graphql");

        // Twice: the gate issues its own cookie on the first request, and the second reads that one.
        for (var i = 0; i < 2; i++)
        {
            var rows = await (await browser.SendAsync(Query("body"))).Content.ReadAsStringAsync();
            Assert.Contains(own, rows);
            Assert.DoesNotContain(other, rows);
            Assert.DoesNotContain("salary-",
                await (await browser.SendAsync(Query("body salary"))).Content.ReadAsStringAsync());
        }
    }

    // ---- the parts that were copied or moved ----

    [Fact]
    public void LongClaimNames_AreTheTokenHandlersOwn() =>
        Assert.Equal(
            JsonWebTokenHandler.DefaultInboundClaimTypeMap.OrderBy(pair => pair.Key, StringComparer.Ordinal),
            InboundClaimNames.LongNames.OrderBy(pair => pair.Key, StringComparer.Ordinal));

    [Fact]
    public void TheBearerScheme_HasTheFrameworksName() =>
        Assert.Equal(JwtBearerDefaults.AuthenticationScheme, JwtBearerSettings.Scheme);

    [Fact]
    public async Task TheLogin_TakesItsOptionsFromTheSettings()
    {
        var settings = Login();
        settings["Scopes"] = "profile email";
        settings["Callback"] = "/back";
        settings["ClaimsIssuer"] = "claims-issuer";
        await using var app = await StartAsync(Registration.AddBifrostQL, package: true, settings);

        var options = app.Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get("oauth2");

        Assert.Equal(OidcTestProvider.Issuer, options.Authority);
        Assert.Equal(OidcTestProvider.ClientId, options.ClientId);
        Assert.Equal("client-s3cret-41", options.ClientSecret);
        Assert.Equal("code", options.ResponseType);
        Assert.True(options.UsePkce);
        Assert.Equal(["email", "openid", "profile"], options.Scope.Order());
        Assert.Equal("/back", options.CallbackPath);
        Assert.Equal("claims-issuer", options.ClaimsIssuer);
        Assert.True(options.GetClaimsFromUserInfoEndpoint);
        Assert.Equal(ClaimTypes.NameIdentifier, options.TokenValidationParameters.NameClaimType);
    }

    [Fact]
    public async Task TheBearerHandler_ChecksEverythingAboutAToken()
    {
        await using var app = await StartAsync(Registration.AddBifrostQL, package: true, Bearer());

        var checks = app.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
            .Get(JwtBearerSettings.Scheme).TokenValidationParameters;

        Assert.True(checks.ValidateIssuer);
        Assert.Equal(OidcTestProvider.Issuer, checks.ValidIssuer);
        Assert.True(checks.ValidateAudience);
        Assert.Equal(Audience, checks.ValidAudience);
        Assert.True(checks.ValidateLifetime);
        Assert.True(checks.RequireExpirationTime);
        Assert.True(checks.RequireSignedTokens);
        Assert.True(checks.ValidateIssuerSigningKey);
        Assert.IsType<SymmetricSecurityKey>(checks.IssuerSigningKey);
    }
}
