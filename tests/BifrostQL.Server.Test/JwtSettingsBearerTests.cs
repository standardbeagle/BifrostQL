using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using BifrostQL.Core.Model;
using BifrostQL.Server.Auth;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// <c>JwtSettings:Bearer</c> registers bearer-token validation and a bearer-or-cookie selector
/// inside <c>AddBifrostQL</c>, so a configuration-only host accepts <c>Authorization: Bearer</c>.
/// Before, only the cookie and OIDC schemes came from <c>JwtSettings</c>: a valid token got 401
/// unless the host wrote its own <c>AddJwtBearer</c> and policy scheme.
/// </summary>
public sealed class JwtSettingsBearerTests
{
    private const string Audience = "bifrost-api";
    private const string ApiIssuer = "https://api-issuer.test";
    private const string SigningKey = "jwt-settings-bearer-tests-key-0123456789abcdef";

    private static Dictionary<string, string?> Bearer(string issuer = ApiIssuer, string? mapper = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["Bearer:Issuer"] = issuer,
            ["Bearer:Audience"] = Audience,
            ["Bearer:SigningKey"] = SigningKey,
        };
        if (mapper is not null)
            values["Bearer:Mapper"] = mapper;
        // The test host names JwtSettings:Mapper google for the OIDC authority. Keep it only when the
        // bearer issuer is that authority; otherwise the issuer table would refuse the bearer issuer.
        if (issuer != OidcTestProvider.Issuer)
            values["Mapper"] = null;
        return values;
    }

    private static string Token(string issuer = ApiIssuer, string audience = Audience, string key = SigningKey,
        bool? emailVerified = null)
    {
        var claims = new Dictionary<string, object> { ["sub"] = "api-sub-1", ["email"] = "api@example.com" };
        if (emailVerified is { } verified)
            claims["email_verified"] = verified;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Claims = claims,
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), SecurityAlgorithms.HmacSha256),
        });
    }

    private static HttpRequestMessage GraphQl(string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/graphql")
        {
            Content = JsonContent.Create(new { query = "{ notes { data { body } } }" }),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private sealed record Who(string? Provider, string? UserId, string? Email, string? FunctionEmail);

    private static void MapWho(WebApplication app)
        => app.Map("/who", branch => branch.Run(async context =>
        {
            var userContext = new BifrostContext(context);
            var identity = userContext.Identity!;
            await context.Response.WriteAsJsonAsync(new Who(identity.Provider, userContext["user_id"] as string,
                identity.Email, UserContextFunctionStep.VerifiedEmail(identity, context.User)));
        }));

    private static HttpRequestMessage WhoRequest(string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/who");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    [Fact]
    public async Task ConfigOnlyHost_AcceptsAValidBearerToken_OnGraphQl()
    {
        await using var host = await OidcTestHost.StartAsync(new OidcTestProvider(), Bearer());
        var browser = host.Browser();

        var response = await browser.SendAsync(GraphQl(Token()));

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadAsStringAsync()).Should().Contain("n1");
    }

    [Fact]
    public async Task WithLocalAuth_ACookieDefault_StillAcceptsABearerToken()
    {
        // AddBifrostLocalAuth sets the cookie as the default scheme; the bearer section must still
        // route a bearer header to the token, or local auth plus bearer answers every token with 401.
        await using var host = await OidcTestHost.StartAsync(new OidcTestProvider(), Bearer(),
            services: (s, cs) => s.AddBifrostLocalAuth(cs, o => o.RequireMfa = false));
        var browser = host.Browser();

        var response = await browser.SendAsync(GraphQl(Token()));

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await browser.SendAsync(GraphQl(token: null))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("audience")]
    [InlineData("issuer")]
    [InlineData("signature")]
    public async Task ConfigOnlyHost_RefusesABadToken_With401(string fault)
    {
        await using var host = await OidcTestHost.StartAsync(new OidcTestProvider(), Bearer());
        var browser = host.Browser();
        var token = fault switch
        {
            "none" => null,
            "audience" => Token(audience: "another-api"),
            "issuer" => Token(issuer: "https://someone-else.test"),
            _ => Token(key: "a-different-key-that-is-long-enough-0123456789"),
        };

        var response = await browser.SendAsync(GraphQl(token));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("n1");
    }

    [Fact]
    public async Task BearerAndCookie_OnOneHost_EachAuthenticateTheirOwnWay()
    {
        // The bearer issuer is the OIDC authority, so JwtSettings:Mapper maps both.
        var provider = new OidcTestProvider();
        await using var host = await OidcTestHost.StartAsync(provider, Bearer(OidcTestProvider.Issuer), MapWho);
        var browser = host.Browser();

        // A bearer request is mapped by the same mapper, and is not handed a session cookie.
        var bearer = await browser.SendAsync(WhoRequest(Token(OidcTestProvider.Issuer)));
        bearer.StatusCode.Should().Be(HttpStatusCode.OK, await bearer.Content.ReadAsStringAsync());
        (await bearer.Content.ReadFromJsonAsync<Who>())!.Should().Be(
            new Who(GoogleClaimMapper.ProviderName, "api-sub-1", "api@example.com", "api@example.com"));
        bearer.Headers.Contains("Set-Cookie").Should().BeFalse("a bearer caller is never issued a session cookie");
        browser.Jar.Count.Should().Be(0);

        // The interactive login still signs in through the cookie (the selector's other arm).
        await browser.SignInAsync(provider);
        var cookie = await browser.GetAsync("/who", "application/json");
        cookie.StatusCode.Should().Be(HttpStatusCode.OK);
        (await cookie.Content.ReadFromJsonAsync<Who>())!.Provider.Should().Be(GoogleClaimMapper.ProviderName);
    }

    [Fact]
    public async Task BearerMapper_MapsTheBearerIssuer_AndHoldsTheVerifiedEmailRule()
    {
        await using var host = await OidcTestHost.StartAsync(new OidcTestProvider(), Bearer(mapper: "microsoft365"), MapWho);
        var browser = host.Browser();

        var verified = await browser.SendAsync(WhoRequest(Token()));
        (await verified.Content.ReadFromJsonAsync<Who>())!.Should().Be(
            new Who(Microsoft365ClaimMapper.ProviderName, "api-sub-1", "api@example.com", "api@example.com"));

        var unverified = await browser.SendAsync(WhoRequest(Token(emailVerified: false)));
        (await unverified.Content.ReadFromJsonAsync<Who>())!.Should().Be(
            new Who(Microsoft365ClaimMapper.ProviderName, "api-sub-1", null, null));
    }

    [Fact]
    public async Task BearerMapper_Microsoft365_MapsTheTokensTenantAndGroups()
    {
        // An Entra access token carries its tenant in `tid` and directory groups in `groups`. The
        // microsoft365 mapper reads those raw claim types, so the bearer scheme must hand them over
        // under those names, as the mapper's own facts and the OIDC login do.
        await using var host = await OidcTestHost.StartAsync(new OidcTestProvider(), Bearer(mapper: "microsoft365"),
            app => app.Map("/tenant", branch => branch.Run(async context =>
            {
                var userContext = new BifrostContext(context);
                await context.Response.WriteAsJsonAsync(new
                {
                    tenant = userContext.TryGetValue("tenant_id", out var tenant) ? tenant as string : null,
                    orgs = userContext.Identity!.OrgIds,
                });
            })));
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = ApiIssuer,
            Audience = Audience,
            Claims = new Dictionary<string, object>
            {
                ["sub"] = "api-sub-1",
                ["tid"] = "tenant-a",
                ["groups"] = new[] { "group-1", "group-2" },
            },
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)), SecurityAlgorithms.HmacSha256),
        });
        var request = new HttpRequestMessage(HttpMethod.Get, "/tenant");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await host.Browser().SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        body.GetProperty("tenant").GetString().Should().Be("tenant-a");
        body.GetProperty("orgs").EnumerateArray().Select(e => e.GetString())
            .Should().Equal("group-1", "group-2");
    }

    [Fact]
    public async Task BearerFromAnUnmappedIssuer_IsRefused_WhenMappersAreRegistered()
    {
        // JwtSettings:Mapper maps only the OIDC authority; a valid token from the bearer issuer has
        // no mapper and is refused rather than read through the local claim shape (fail closed).
        var settings = Bearer();
        settings["Mapper"] = "google";
        await using var host = await OidcTestHost.StartAsync(new OidcTestProvider(), settings);
        var response = await host.Browser().SendAsync(GraphQl(Token()));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task NoBearerSection_LeavesTheCookieDefault_AndAValidTokenIsNotAccepted()
    {
        // Control: the same host without JwtSettings:Bearer keeps the cookie default (unchanged).
        await using var host = await OidcTestHost.StartAsync(new OidcTestProvider(),
            new Dictionary<string, string?> { ["Mapper"] = null });
        var response = await host.Browser().SendAsync(GraphQl(Token()));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var schemes = host.App.Services.GetRequiredService<IAuthenticationSchemeProvider>();
        (await schemes.GetSchemeAsync(JwtBearerSettings.Scheme)).Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SameIssuer_InMapperAndBearerMapper_StopsStartup(bool disableAuth)
    {
        var act = () => Build(new()
        {
            ["Authority"] = OidcTestProvider.Issuer,
            ["Mapper"] = "google",
            ["Bearer:Issuer"] = OidcTestProvider.Issuer,
            ["Bearer:Audience"] = Audience,
            ["Bearer:SigningKey"] = SigningKey,
            ["Bearer:Mapper"] = "google",
        }, disableAuth);

        if (disableAuth)
            act.Should().NotThrow("no mapper is registered with auth off");
        else
            act.Should().Throw<ArgumentException>().WithMessage($"*already registered for issuer '{OidcTestProvider.Issuer}'*");
    }

    public static TheoryData<Dictionary<string, string?>, string> InvalidSections => new()
    {
        { new() { ["Bearer:Issuer"] = ApiIssuer, ["Bearer:SigningKey"] = SigningKey },
            "JwtSettings:Bearer:Audience is required*" },
        { new() { ["Bearer:Issuer"] = ApiIssuer, ["Bearer:Audience"] = Audience },
            "JwtSettings:Bearer needs Authority*" },
        { new() { ["Bearer:Authority"] = "https://idp.test", ["Bearer:Audience"] = Audience, ["Bearer:SigningKey"] = SigningKey },
            "JwtSettings:Bearer sets both Authority and SigningKey*" },
        { new() { ["Bearer:Authority"] = "http://idp.test", ["Bearer:Audience"] = Audience },
            "JwtSettings:Bearer:Authority must be an absolute https URL, not 'http://idp.test'." },
        { new() { ["Bearer:Issuer"] = ApiIssuer, ["Bearer:Audience"] = Audience, ["Bearer:SigningKey"] = "short" },
            "JwtSettings:Bearer:SigningKey must be at least 32 bytes (HS256)." },
        { new() { ["Bearer:Audience"] = Audience, ["Bearer:SigningKey"] = SigningKey },
            "JwtSettings:Bearer:SigningKey needs JwtSettings:Bearer:Issuer*" },
        { new() { ["Bearer:Authority"] = "https://idp.test", ["Bearer:Audience"] = Audience, ["Bearer:Mapper"] = "gogle" },
            "JwtSettings:Bearer:Mapper: 'gogle' is not a known OIDC claim mapper. Use one of: google, microsoft365." },
    };

    [Theory]
    [MemberData(nameof(InvalidSections))]
    public void InvalidBearerSection_StopsStartup_WithAuthOnOrOff(Dictionary<string, string?> section, string message)
    {
        foreach (var disableAuth in new[] { false, true })
            FluentActions.Invoking(() => Build(section, disableAuth))
                .Should().Throw<InvalidOperationException>($"disableAuth={disableAuth}").WithMessage(message);
    }

    [Fact]
    public async Task ValidAuthoritySection_Registers_TheBearerAndSelectorSchemes()
    {
        // Control for the facts above: a well-formed section builds (Authority form, no key).
        var app = Build(new() { ["Bearer:Authority"] = "https://idp.test/", ["Bearer:Audience"] = Audience }, false);
        var schemes = app.Services.GetRequiredService<IAuthenticationSchemeProvider>();

        (await schemes.GetSchemeAsync(JwtBearerSettings.Scheme)).Should().NotBeNull();
        (await schemes.GetDefaultAuthenticateSchemeAsync())!.Name.Should().Be(JwtBearerSettings.SelectorScheme);
    }

    /// <summary>
    /// A bearer-only section: <c>JwtSettings:Bearer</c> with no OIDC login (no Authority, ClientId,
    /// ClientSecret or Mapper). Before, AddBifrostQL registered the OIDC scheme anyway, and
    /// AuthenticationMiddleware validates every remote scheme's options on each request, so the
    /// missing ClientId answered every request, bearer or not, with 500.
    /// </summary>
    private static Dictionary<string, string?> BearerOnly(Dictionary<string, string?>? extra = null)
    {
        var values = Bearer();
        values["Authority"] = null;
        values["ClientId"] = null;
        values["ClientSecret"] = null;
        values["Mapper"] = null;
        foreach (var (key, value) in extra ?? new())
            values[key] = value;
        return values;
    }

    [Fact]
    public async Task BearerOnlyHost_AcceptsAValidBearerToken()
    {
        await using var host = await OidcTestHost.StartAsync(new OidcTestProvider(), BearerOnly());
        var browser = host.Browser();

        var response = await browser.SendAsync(GraphQl(Token()));

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadAsStringAsync()).Should().Contain("n1");
    }

    [Fact]
    public async Task BearerOnlyHost_RegistersNoOidcScheme_AndAnswersABrowserWith401()
    {
        await using var host = await OidcTestHost.StartAsync(new OidcTestProvider(), BearerOnly());
        var schemes = host.App.Services.GetRequiredService<IAuthenticationSchemeProvider>();
        (await schemes.GetSchemeAsync("oauth2")).Should().BeNull();

        // A browser navigation has no login to be sent to: it gets 401, not a 500 from challenging
        // a scheme that does not exist.
        var request = new HttpRequestMessage(HttpMethod.Get, "/graphiql");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
        var response = await host.Browser().SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task OidcHost_StillSendsABrowserToTheLogin()
    {
        // Control for the fact above: with an OIDC login configured the scheme is registered and an
        // anonymous browser navigation is challenged (a redirect to the provider), not refused.
        await using var host = await OidcTestHost.StartAsync(new OidcTestProvider(), Bearer());
        var schemes = host.App.Services.GetRequiredService<IAuthenticationSchemeProvider>();
        (await schemes.GetSchemeAsync("oauth2")).Should().NotBeNull();

        var request = new HttpRequestMessage(HttpMethod.Get, "/graphiql");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
        var response = await host.Browser().SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().Should().StartWith(OidcTestProvider.Issuer);
    }

    [Fact]
    public async Task BearerOnlyHost_WithSignOutOfProvider_FailsStartup()
    {
        var start = async () =>
        {
            await using var host = await OidcTestHost.StartAsync(new OidcTestProvider(),
                BearerOnly(new() { ["SignOutOfProvider"] = "true" }));
        };

        await start.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("JwtSettings:SignOutOfProvider is true, but no OIDC login is configured*");
    }

    private static WebApplication Build(Dictionary<string, string?> jwt, bool disableAuth)
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        var builder = WebApplication.CreateBuilder();
        builder.Environment.EnvironmentName = Environments.Production;
        var values = new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = disableAuth ? "true" : "false",
            ["Bifrost:Path"] = "/graphql",
            ["JwtSettings:ClientId"] = "jwt-bearer-tests",
        };
        foreach (var (key, value) in jwt)
            values["JwtSettings:" + key] = value;
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        builder.Services.AddBifrostQL(o => o
            .BindConfiguration(config.GetSection("Bifrost"))
            .AddOidc()
            .BindJwtSettings(config.GetSection("JwtSettings"))
            .BindConnectionString("Data Source=:memory:")
            .BindProvider("sqlite"));
        return builder.Build();
    }
}
