using System.Net;
using BifrostQL.Server.Auth;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// <c>JwtSettings:RetainRequestUrl</c>: a person whose login cookie has ended opens a screen
/// directly, signs in again through the real OIDC handler, and lands on that screen with its query.
/// Off by default, so a host that does not set it keeps returning to <c>/</c>.
/// </summary>
public sealed class OidcLoginReturnTests
{
    private const string Screen = "/time/day/2026-12-01?review=return";

    private static readonly Dictionary<string, string?> Retain = new() { ["RetainRequestUrl"] = "true" };

    private static void MapScreens(WebApplication app)
        => app.Run(context => context.Response.WriteAsync("screen"));

    [Fact]
    public async Task A_direct_link_survives_the_sign_in_with_its_path_and_query()
    {
        var provider = new OidcTestProvider();
        await using var host = await OidcTestHost.StartAsync(provider, Retain, routes: MapScreens);
        var browser = host.Browser();

        var returned = await browser.SignInFromAsync(provider, Screen);

        returned.Should().Be(Screen);
        (await browser.GetAsync(returned)).StatusCode.Should().Be(HttpStatusCode.OK, "the cookie now opens the screen");
    }

    [Fact]
    public async Task A_sign_in_that_asked_for_no_screen_still_lands_on_the_root()
    {
        var provider = new OidcTestProvider();
        await using var host = await OidcTestHost.StartAsync(provider, Retain, routes: MapScreens);

        (await host.Browser().SignInFromAsync(provider, "/")).Should().Be("/");
    }

    [Fact]
    public async Task Off_by_default_every_sign_in_returns_to_the_root()
    {
        var provider = new OidcTestProvider();
        await using var host = await OidcTestHost.StartAsync(provider, routes: MapScreens);

        (await host.Browser().SignInFromAsync(provider, Screen)).Should().Be("/");
    }

    [Fact]
    public async Task An_invalid_setting_stops_startup()
    {
        var act = async () => await OidcTestHost.StartAsync(new OidcTestProvider(),
            new Dictionary<string, string?> { ["RetainRequestUrl"] = "yes" });

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("JwtSettings:RetainRequestUrl must be true or false, not 'yes'.");
    }

    [Theory]
    [InlineData("GET", "", "/time/day", "?a=1", "/time/day?a=1")]
    [InlineData("GET", "/app", "/time/day", "?a=1", "/app/time/day?a=1")]
    [InlineData("POST", "", "/time/day", "", "/")]
    [InlineData("GET", "", "/auth/logout", "", "/")]
    [InlineData("GET", "", "/auth/login", "?next=x", "/")]
    [InlineData("GET", "", "/signin-oidc", "", "/")]
    [InlineData("GET", "", "//evil.example/x", "", "/")]
    public void The_gate_retains_a_local_screen_and_never_a_sign_in_route(
        string method, string pathBase, string path, string query, string expected)
    {
        var jwt = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["JwtSettings:RetainRequestUrl"] = "true",
        }).Build().GetSection("JwtSettings");
        var services = new ServiceCollection();
        services.AddSingleton(LoginReturnSettings.FromConfiguration(jwt));
        services.AddSingleton(OidcSignOutSettings.FromConfiguration(jwt));
        services.AddSingleton(new LocalAuthOptions());
        services.AddOptions();
        var package = new OidcSignInPackage();
        services.AddSingleton<ISignInPackage>(package);
        package.AddLogin(services.AddAuthentication(), OidcSignOutEndpoint.OidcScheme,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JwtSettings:Authority"] = "https://idp.example",
                ["JwtSettings:ClientId"] = "client",
            }).Build().GetSection("JwtSettings"));
        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.Request.Method = method;
        context.Request.PathBase = pathBase;
        context.Request.Path = path;
        context.Request.QueryString = new QueryString(query);

        LoginReturnUrl.For(context).Should().Be(expected);
    }

    [Theory]
    [InlineData("/time/day/2026-12-01?review=return", true)]
    [InlineData("/", true)]
    [InlineData("//evil.example", false)]
    [InlineData("/\\evil.example", false)]
    [InlineData("https://evil.example/", false)]
    [InlineData("time/day", false)]
    [InlineData("/a\nb", false)]
    [InlineData("", false)]
    public void Only_a_local_path_is_retained(string value, bool local)
        => LoginReturnUrl.IsLocalPath(value).Should().Be(local);
}
