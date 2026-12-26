using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace BifrostQL.Server.Auth;

/// <summary>Provider login and bearer validation on ASP.NET Core's OpenID Connect and JWT handlers.</summary>
internal sealed class OidcSignInPackage : ISignInPackage
{
    /// <inheritdoc />
    public void AddBearer(AuthenticationBuilder authentication, string scheme, JwtBearerSettings settings)
        => authentication.AddJwtBearer(scheme, o =>
        {
            o.Authority = settings.Authority;
            o.Audience = settings.Audience;
            o.MapInboundClaims = true;
            o.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = settings.Issuer,
                ValidateAudience = true,
                ValidAudience = settings.Audience,
                ValidateLifetime = true,
                RequireExpirationTime = true,
                RequireSignedTokens = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = settings.SigningKey is null ? null : new SymmetricSecurityKey(settings.SigningKey),
            };
        });

    /// <inheritdoc />
    public void AddLogin(AuthenticationBuilder authentication, string scheme, IConfigurationSection jwtConfig)
    {
        var scopes = new HashSet<string> { "openid" };
        foreach (var scope in (jwtConfig["Scopes"] ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            scopes.Add(scope);

        authentication.AddOpenIdConnect(scheme, options =>
        {
            options.Authority = jwtConfig["Authority"];
            options.ClientId = jwtConfig["ClientId"];
            options.ClientSecret = jwtConfig["ClientSecret"];
            options.ResponseType = OpenIdConnectResponseType.Code;
            options.Scope.Clear();
            foreach (var scope in scopes)
                options.Scope.Add(scope);
            if (!string.IsNullOrWhiteSpace(jwtConfig["Callback"]))
                options.CallbackPath = new PathString(jwtConfig["Callback"]);
            if (!string.IsNullOrWhiteSpace(jwtConfig["ClaimsIssuer"]))
                options.ClaimsIssuer = jwtConfig["ClaimsIssuer"];
            options.GetClaimsFromUserInfoEndpoint = true;
            // Keep the id_token's `iss` on the cookie principal. ASP.NET deletes it by default (a
            // DeleteClaimAction), but UseUiAuth and BifrostContext pick the claim mapper by it:
            // without it a JwtSettings:Mapper or AddBifrostOidcClaimMappers mapper never ran on
            // this login, and the principal was read through the local claim shape instead.
            options.ClaimActions.Remove("iss");
            options.TokenValidationParameters = new TokenValidationParameters
            {
                NameClaimType = ClaimTypes.NameIdentifier,
            };
        });
    }

    /// <inheritdoc />
    public PathString LoginCallbackPath(IServiceProvider services, string scheme) => Options(services, scheme).CallbackPath;

    /// <inheritdoc />
    public async Task<string?> ProviderSignOutUrlAsync(HttpContext context, string scheme)
    {
        // A provider without an end-session endpoint (Google publishes none) cannot be signed out
        // of; the cookie is already gone, so the caller answers as the cookie-only sign-out does.
        var oidc = Options(context.RequestServices, scheme);
        var configuration = oidc.ConfigurationManager is null
            ? oidc.Configuration
            : await oidc.ConfigurationManager.GetConfigurationAsync(context.RequestAborted).ConfigureAwait(false);
        if (string.IsNullOrEmpty(configuration?.EndSessionEndpoint))
        {
            context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(OidcSignOutEndpoint))
                .LogWarning("JwtSettings:SignOutOfProvider is true, but the OpenID provider publishes no " +
                    "end_session_endpoint; only the BifrostQL cookie was signed out.");
            return null;
        }

        // The handler answers with a redirect to the end-session endpoint: take the address from it.
        await context.SignOutAsync(scheme, new AuthenticationProperties { RedirectUri = "/" }).ConfigureAwait(false);
        var location = context.Response.Headers.Location.ToString();
        context.Response.Headers.Remove("Location");
        return string.IsNullOrEmpty(location) ? null : location;
    }

    private static OpenIdConnectOptions Options(IServiceProvider services, string scheme)
        => services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get(scheme);
}
