using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using BifrostQL.Server.Auth;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication.OAuth.Claims;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// BifrostQL's own OIDC login (registered from <c>JwtSettings</c>, no host auth code) runs the
/// configured claim mapper. The mapper is picked by the principal's <c>iss</c> claim, and ASP.NET's
/// OpenIdConnect handler deletes <c>iss</c> by default, so <c>JwtSettings:Mapper</c> never ran on a
/// real login: the earlier facts used synthetic principals that carried <c>iss</c>. These facts
/// drive the real handler (challenge, form-post callback, code redemption, userinfo) and then the
/// login gate's cookie re-issue, which used to drop <c>email_verified</c> and let an unverified
/// address reach the <c>user-context-function</c> call.
/// </summary>
public sealed class OidcLoginPipelineTests
{
    private sealed record WhoAmI(string? Provider, string? UserId, string? Email, string? FunctionEmail);

    /// <summary>
    /// What the request's identity projection sees: the provider claim the mapper stamps, the
    /// mapped user id and email, and the email the user-context-function step would be called
    /// with (the same expression <c>UserContextFunctionStep.ApplyAsync</c> evaluates).
    /// </summary>
    private static void MapWhoAmI(WebApplication app)
        => app.Map("/whoami", branch => branch.Run(async context =>
        {
            var userContext = new BifrostContext(context);
            var identity = userContext.Identity!;
            await context.Response.WriteAsJsonAsync(new WhoAmI(
                context.User.FindFirstValue(LocalAuthClaims.Provider),
                userContext["user_id"] as string,
                identity.Email,
                UserContextFunctionStep.VerifiedEmail(identity, context.User)));
        }));

    private static async Task<WhoAmI> WhoAmIAsync(OidcTestBrowser browser)
    {
        var response = await browser.GetAsync("/whoami", "application/json");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<WhoAmI>())!;
    }

    [Fact]
    public async Task JwtSettingsMapper_RunsOnTheRealOidcLogin()
    {
        var provider = new OidcTestProvider { EmailVerified = true };
        await using var host = await OidcTestHost.StartAsync(provider, routes: MapWhoAmI);
        var browser = host.Browser();

        await browser.SignInAsync(provider);
        var first = await WhoAmIAsync(browser);
        // The normalized cookie the gate re-issued is read on the next request without the mapper.
        var second = await WhoAmIAsync(browser);

        foreach (var who in new[] { first, second })
        {
            who.Provider.Should().Be(GoogleClaimMapper.ProviderName,
                "the Google mapper JwtSettings:Mapper names projected the provider principal");
            who.UserId.Should().Be("google-sub-1");
            who.Email.Should().Be("person@example.com");
            who.FunctionEmail.Should().Be("person@example.com", "a verified email reaches the function (control)");
        }
    }

    [Fact]
    public async Task UnverifiedEmail_NeverReachesTheUserContextFunction_AfterTheCookieReissue()
    {
        var provider = new OidcTestProvider { EmailVerified = false };
        await using var host = await OidcTestHost.StartAsync(provider, routes: MapWhoAmI);
        var browser = host.Browser();

        await browser.SignInAsync(provider);
        var first = await WhoAmIAsync(browser);
        var second = await WhoAmIAsync(browser);

        foreach (var who in new[] { first, second })
        {
            who.Provider.Should().Be(GoogleClaimMapper.ProviderName, "the mapper ran (else this fact proves nothing)");
            who.UserId.Should().Be("google-sub-1");
            who.FunctionEmail.Should().BeNull("the user-context-function is called with NULL for an unverified email");
            who.Email.Should().BeNull("the mapped identity carries no address the provider refuted");
        }
    }

    [Fact]
    public async Task RegisteredOidcOptions_KeepIss_AndStillDeleteTheOtherProtocolClaims()
    {
        await using var host = await OidcTestHost.StartAsync(new OidcTestProvider());

        var options = host.App.Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get("oauth2");
        var deleted = options.ClaimActions.OfType<DeleteClaimAction>().Select(a => a.ClaimType).ToList();

        deleted.Should().NotContain("iss");
        deleted.Should().Contain("nonce", "only the issuer is kept; the framework's other deletions stand (control)");
    }

    [Fact]
    public void Mapper_NullsAnEmailTheProviderRefuted_AndKeepsOneItConfirmedOrNeverFlagged()
    {
        static ClaimsPrincipal Principal(params string[] flags) => new(new ClaimsIdentity(
            new[] { new Claim("sub", "s"), new Claim("email", "a@example.com") }
                .Concat(flags.Select(f => new Claim("email_verified", f))), "oauth2"));

        var mapper = new GoogleClaimMapper();
        mapper.Map(Principal("false")).Email.Should().BeNull();
        mapper.Map(Principal("true", "false")).Email.Should().BeNull();
        mapper.Map(Principal("yes")).Email.Should().BeNull();
        mapper.Map(Principal("true")).Email.Should().Be("a@example.com");
        mapper.Map(Principal("True")).Email.Should().Be("a@example.com");
        new Microsoft365ClaimMapper().Map(Principal()).Email.Should().Be("a@example.com",
            "a provider that sends no flag is trusted as is");
    }
}
