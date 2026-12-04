using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BifrostQL.Server.Auth;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// <c>UseBifrostQL</c> maps <c>POST {JwtSettings:SignOutPath}</c> (default <c>/auth/logout</c>) for
/// the configuration-only OIDC login. Before, only local auth had a sign-out route, so a host that
/// signed people in with <c>JwtSettings</c> alone had no way to end the session.
/// </summary>
public sealed class OidcSignOutTests
{
    private static void MapPing(WebApplication app)
        => app.Map("/ping", branch => branch.Run(context => context.Response.WriteAsync("pong")));

    private static Task<HttpResponseMessage> Ping(OidcTestBrowser browser) => browser.GetAsync("/ping", "application/json");

    private static HttpRequestMessage SignOut(string path = "/auth/logout", string? contentType = "application/json",
        HttpMethod? method = null)
    {
        var request = new HttpRequestMessage(method ?? HttpMethod.Post, path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (contentType is not null)
        {
            request.Content = new StringContent("{}");
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        }
        return request;
    }

    private static async Task<OidcTestBrowser> SignedInAsync(OidcTestHost host, OidcTestProvider provider)
    {
        var browser = host.Browser();
        await browser.SignInAsync(provider);
        (await Ping(browser)).StatusCode.Should().Be(HttpStatusCode.OK, "signed in before the sign-out (control)");
        return browser;
    }

    [Fact]
    public async Task PostJson_EndsTheCookieSession_With204()
    {
        var provider = new OidcTestProvider();
        await using var host = await OidcTestHost.StartAsync(provider, routes: MapPing);
        var browser = await SignedInAsync(host, provider);

        var response = await browser.SendAsync(SignOut());

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Ping(browser)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the login cookie is gone");
    }

    [Fact]
    public async Task Get_Is405_AndLeavesTheSessionAlone()
    {
        var provider = new OidcTestProvider();
        await using var host = await OidcTestHost.StartAsync(provider, routes: MapPing);
        var browser = await SignedInAsync(host, provider);

        (await browser.SendAsync(SignOut(contentType: null, method: HttpMethod.Get))).StatusCode
            .Should().Be(HttpStatusCode.MethodNotAllowed);
        (await Ping(browser)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("application/x-www-form-urlencoded")]
    [InlineData("text/plain")]
    [InlineData(null)]
    public async Task PostWithoutJson_Is415_AndLeavesTheSessionAlone(string? contentType)
    {
        // What a cross-site form can send without a CORS preflight: refused before anything is signed out.
        var provider = new OidcTestProvider();
        await using var host = await OidcTestHost.StartAsync(provider, routes: MapPing);
        var browser = await SignedInAsync(host, provider);

        (await browser.SendAsync(SignOut(contentType: contentType))).StatusCode
            .Should().Be(HttpStatusCode.UnsupportedMediaType);
        (await Ping(browser)).StatusCode.Should().Be(HttpStatusCode.OK, "a forged sign-out leaves the session alone");
    }

    [Fact]
    public async Task SignOutOfProvider_HandsBackTheEndSessionUrl_AndEndsTheCookie()
    {
        var provider = new OidcTestProvider();
        await using var host = await OidcTestHost.StartAsync(provider,
            new Dictionary<string, string?> { ["SignOutOfProvider"] = "true" }, MapPing);
        var browser = await SignedInAsync(host, provider);

        var response = await browser.SendAsync(SignOut());

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        response.Headers.Location.Should().BeNull("the URL is in the body, for the page to navigate to");
        var redirect = new Uri((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("redirect").GetString()!);
        redirect.GetLeftPart(UriPartial.Path).Should().Be(OidcTestProvider.EndSessionEndpoint);
        QueryHelpers.ParseQuery(redirect.Query)["post_logout_redirect_uri"].ToString()
            .Should().Be("https://localhost/signout-callback-oidc", "the provider returns the browser to the app");
        (await Ping(browser)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task SignOutOfProvider_WithNoEndSessionEndpoint_EndsTheCookie_With204()
    {
        var provider = new OidcTestProvider { PublishesEndSession = false };
        await using var host = await OidcTestHost.StartAsync(provider,
            new Dictionary<string, string?> { ["SignOutOfProvider"] = "true" }, MapPing);
        var browser = await SignedInAsync(host, provider);

        (await browser.SendAsync(SignOut())).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Ping(browser)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task SignOutPath_MovesTheRoute()
    {
        var provider = new OidcTestProvider();
        await using var host = await OidcTestHost.StartAsync(provider,
            new Dictionary<string, string?> { ["SignOutPath"] = "/account/signout" }, MapPing);
        var browser = await SignedInAsync(host, provider);

        (await browser.SendAsync(SignOut("/auth/logout"))).StatusCode
            .Should().Be(HttpStatusCode.NotFound, "the default path is not mapped when another is configured");
        (await Ping(browser)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await browser.SendAsync(SignOut("/account/signout"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Ping(browser)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("SignOutPath", "auth/logout", "JwtSettings:SignOutPath must be an absolute path such as '/auth/logout', not 'auth/logout'.")]
    [InlineData("SignOutOfProvider", "yes", "JwtSettings:SignOutOfProvider must be true or false, not 'yes'.")]
    public async Task InvalidSignOutSetting_StopsStartup(string key, string value, string message)
    {
        var act = async () => await OidcTestHost.StartAsync(new OidcTestProvider(),
            new Dictionary<string, string?> { [key] = value });

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage(message);
    }

    [Fact]
    public async Task LocalAuthOnTheSamePath_WithSignOutOfProvider_StopsStartup()
    {
        var act = async () => await OidcTestHost.StartAsync(new OidcTestProvider(),
            new Dictionary<string, string?> { ["SignOutOfProvider"] = "true" },
            services: (s, cs) => s.AddBifrostLocalAuth(cs, o => o.RequireMfa = false));

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*SignOutOfProvider is true but JwtSettings:SignOutPath '/auth/logout' is also local auth's LogoutPath*");
    }

    [Fact]
    public async Task LocalAuthOnTheSamePath_LeavesTheRouteToLocalAuth()
    {
        // Local auth's logout ends the same cookie and also revokes the server-side session, so
        // BifrostQL does not map a second handler over it.
        await using var host = await OidcTestHost.StartAsync(new OidcTestProvider(),
            services: (s, cs) => s.AddBifrostLocalAuth(cs, o => o.RequireMfa = false));

        host.App.Services.GetRequiredService<OidcSignOutSettings>().Path.Value.Should().Be("/auth/logout");
        var response = await host.Browser().SendAsync(SignOut());
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "with local auth not mounted in this host the path is not BifrostQL's, so the login gate answers");
    }
}
