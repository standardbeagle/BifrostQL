using System.Security.Claims;
using BifrostQL.Core.Auth;
using BifrostQL.Server.Auth;
using BifrostQL.Server.Grpc;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server
{
    public static class UIAuthMiddleware
    {
        /// <summary>
        /// The login gate <c>UseBifrostQL</c> installs when auth is on. An unauthenticated API caller
        /// (bearer token or JSON request) gets 401; a browser is sent to the OIDC login, which returns
        /// it to <c>/</c>, or to the local path and query it asked for when
        /// <c>JwtSettings:RetainRequestUrl</c> is true. Authenticated requests continue.
        ///
        /// <para>A call on the gRPC front door's port is refused with the gRPC status
        /// <c>UNAUTHENTICATED</c> instead, for a missing or invalid credential and for an identity
        /// from an issuer the host does not map.</para>
        /// </summary>
        public static IApplicationBuilder UseUiAuth(this IApplicationBuilder app)
            => app.UseUiAuth(admitAnonymous: null);

        /// <summary>
        /// The login gate, with <paramref name="admitAnonymous"/> deciding which requests pass
        /// without sign-in (link reads and link pages, <see cref="LinkAdmission"/>). It answers true
        /// to let the request through, false to apply the gate, or null when it has written the
        /// response itself (a rate-limit refusal).
        /// </summary>
        internal static IApplicationBuilder UseUiAuth(this IApplicationBuilder app, Func<HttpContext, Task<bool?>>? admitAnonymous)
        {
            app.Use(async (context, next) =>
            {
                if ((context.User?.Identity?.IsAuthenticated ?? false) == false)
                {
                    if (admitAnonymous is not null)
                    {
                        var admitted = await admitAnonymous(context);
                        if (admitted is null)
                            return;
                        if (admitted == true)
                        {
                            await next.Invoke(context);
                            return;
                        }
                    }

                    // A gRPC client reads grpc-status, not the HTTP status, and can follow no login
                    // redirect. The call is refused here all the same: nothing behind this gate runs.
                    if (GrpcListenerIsolation.IsGrpcCall(context))
                    {
                        await GrpcListenerIsolation.RefuseUnauthenticatedAsync(context);
                        return;
                    }

                    // API/Bearer clients must get a 401, not an interactive OIDC 302 redirect
                    // to a login page they cannot follow. Only browser-style requests get the
                    // OIDC challenge. This keeps `Authorization: Bearer` and JSON API callers
                    // on a proper 401 while the interactive UI still redirects to login.
                    // A bearer-only host (JwtSettings:Bearer, no ClientId) registers no OIDC login,
                    // so a browser has nowhere to be sent: 401, not a 500 from challenging a scheme
                    // that does not exist.
                    if (IsApiClient(context.Request) || !await HasOidcLoginAsync(context))
                    {
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        return;
                    }

                    // After sign-in the provider returns the browser to "/", or, with
                    // JwtSettings:RetainRequestUrl, to the local path and query it asked for.
                    await context.ChallengeAsync(OidcSignOutEndpoint.OidcScheme, new AuthenticationProperties()
                    {
                        RedirectUri = LoginReturnUrl.For(context)
                    });
                }
                else
                {
                    if (await NormalizeOidcPrincipalAsync(context))
                        await next.Invoke(context);
                    else if (GrpcListenerIsolation.IsGrpcCall(context))
                        await GrpcListenerIsolation.RefuseUnauthenticatedAsync(context);
                }
            });
            return app;
        }

        /// <summary>
        /// Whether the request is a non-interactive API client (as opposed to a browser
        /// navigation) that should receive a 401 rather than an OIDC login redirect. True when
        /// the request carries an <c>Authorization: Bearer</c> header or does not accept HTML.
        /// </summary>
        private static bool IsApiClient(HttpRequest request)
        {
            var authorization = request.Headers.Authorization.ToString();
            if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                return true;

            // A browser top-level navigation sends `Accept: text/html`. XHR/fetch/GraphQL API
            // callers typically send `application/json` (or `*/*`) and never text/html.
            var accept = request.Headers.Accept.ToString();
            if (!string.IsNullOrEmpty(accept)
                && !accept.Contains("text/html", StringComparison.OrdinalIgnoreCase))
                return true;

            return false;
        }

        /// <summary>Whether the host registered the OIDC login scheme (it does only when <c>JwtSettings:ClientId</c> is set).</summary>
        private static async Task<bool> HasOidcLoginAsync(HttpContext context)
            => await context.RequestServices.GetRequiredService<IAuthenticationSchemeProvider>()
                .GetSchemeAsync(OidcSignOutEndpoint.OidcScheme) is not null;

        /// <summary>
        /// When the authenticated principal came from an OIDC provider, projects its raw
        /// provider claims through the registered <see cref="IOidcClaimMapper"/> into the
        /// shared <see cref="Core.Auth.AppIdentity"/> contract and re-issues the cookie
        /// carrying the same normalized claim shape local auth emits. After this runs,
        /// <see cref="BifrostContext"/> reads OIDC and local logins through one identical
        /// path. A principal already in the local-auth shape (no issuer claim, or no
        /// mapper registered for its issuer) is left untouched.
        /// </summary>
        /// <returns>
        /// <c>true</c> when the request may proceed; <c>false</c> when it was rejected
        /// (the response status has been set and the caller must not continue).
        /// </returns>
        private static async Task<bool> NormalizeOidcPrincipalAsync(HttpContext context)
        {
            var registry = context.RequestServices.GetService<OidcClaimMapperRegistry>();
            if (registry == null)
                return true;

            var principal = context.User;
            var mapper = registry.ResolveFor(principal);
            if (mapper == null)
            {
                // No mapper resolved. A principal with no issuer claim is a local-auth
                // login and is read through the local claim path — fine. But a principal
                // that carries an `iss` from a provider this deployment has NOT mapped
                // must be rejected: falling through would read it through the local claim
                // shape, silently dropping its tenant/role claims and running security
                // checks against a stripped identity. Fail closed instead.
                var issuer = principal.FindFirstValue("iss");
                if (!string.IsNullOrWhiteSpace(issuer))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return false;
                }
                return true;
            }

            // Already normalized on a previous request in this cookie session.
            if (principal.FindFirstValue(LocalAuthClaims.Provider) == mapper.Provider)
                return true;

            AppIdentity identity;
            try
            {
                identity = mapper.Map(principal);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                // The mapper refuses a malformed provider principal (no subject claim).
                // Answer 403 here — the same status the HTTP mounts answer for the same
                // condition (protocol-adapter-security invariant 9) — instead of letting
                // the mapper's fault, which names the provider, escape to the host (M13).
                context.RequestServices.GetService<ILoggerFactory>()
                    ?.CreateLogger(typeof(UIAuthMiddleware))
                    .LogWarning(ex, "OIDC principal could not be normalized; refusing the request.");
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return false;
            }
            // A bearer token is read afresh on every request: BifrostContext maps it through the same
            // mapper. Re-issuing it as a session cookie would hand an API caller (or the browser a
            // script-held token runs in) a cookie that authenticates later requests on its own.
            if (JwtBearerSettings.HasBearerHeader(context.Request))
                return true;

            var normalized = LocalAuthEndpoint.BuildPrincipal(identity);
            // The user-context-function's claim: arguments (Keycloak's amr, identity_provider,
            // organization) describe this sign-in, and the normalized shape has no slot for them:
            // keep them on the session cookie so every later request passes them too.
            var carried = await UserContextFunctionStep.CarriedClaimTypesAsync(context.RequestServices).ConfigureAwait(false);
            if (carried.Count > 0 && normalized.Identity is ClaimsIdentity normalizedIdentity)
            {
                foreach (var claim in principal.Claims)
                {
                    // Never the issuer: on the normalized cookie it would route the principal
                    // back through the provider's mapper.
                    if (carried.Contains(claim.Type) && claim.Type != "iss"
                        && !normalizedIdentity.HasClaim(claim.Type, claim.Value))
                        normalizedIdentity.AddClaim(new Claim(claim.Type, claim.Value, claim.ValueType));
                }
            }

            await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, normalized)
                .ConfigureAwait(false);
            context.User = normalized;
            return true;
        }
    }
}
