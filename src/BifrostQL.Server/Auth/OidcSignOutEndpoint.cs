using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Server.Auth
{
    /// <summary>
    /// The sign-out settings of the OIDC login <c>AddBifrostQL</c> registers from <c>JwtSettings</c>:
    /// <c>SignOutPath</c> (default <c>/auth/logout</c>) and <c>SignOutOfProvider</c> (default false).
    /// <see cref="FromConfiguration"/> is the one parser and the validator.
    /// </summary>
    internal sealed class OidcSignOutSettings
    {
        /// <summary>The default sign-out path, the same path local auth's logout uses.</summary>
        internal const string DefaultPath = "/auth/logout";

        private OidcSignOutSettings(PathString path, bool signOutOfProvider)
        {
            Path = path;
            SignOutOfProvider = signOutOfProvider;
        }

        /// <summary>The path <c>UseBifrostQL</c> maps the sign-out route at.</summary>
        public PathString Path { get; }

        /// <summary>Whether sign-out also ends the session at the OpenID provider (its end-session endpoint).</summary>
        public bool SignOutOfProvider { get; }

        /// <summary>
        /// Parses <c>JwtSettings:SignOutPath</c> and <c>JwtSettings:SignOutOfProvider</c>. Throws
        /// <see cref="InvalidOperationException"/> naming the key when the path does not start with
        /// <c>/</c> or the flag is not <c>true</c> or <c>false</c>.
        /// </summary>
        public static OidcSignOutSettings FromConfiguration(IConfigurationSection? jwtConfig)
        {
            var rawPath = jwtConfig?["SignOutPath"];
            var path = string.IsNullOrWhiteSpace(rawPath) ? DefaultPath : rawPath.Trim();
            if (!path.StartsWith('/') || path.Length < 2)
                throw new InvalidOperationException(
                    $"JwtSettings:SignOutPath must be an absolute path such as '{DefaultPath}', not '{rawPath}'.");

            var rawFlag = jwtConfig?["SignOutOfProvider"];
            var signOutOfProvider = false;
            if (!string.IsNullOrWhiteSpace(rawFlag) && !bool.TryParse(rawFlag.Trim(), out signOutOfProvider))
                throw new InvalidOperationException(
                    $"JwtSettings:SignOutOfProvider must be true or false, not '{rawFlag}'.");

            return new OidcSignOutSettings(new PathString(path), signOutOfProvider);
        }
    }

    /// <summary>
    /// The sign-out route of the configuration-only OIDC login. <c>POST {JwtSettings:SignOutPath}</c>
    /// with <c>Content-Type: application/json</c> ends the login cookie and answers <c>204</c>; with
    /// <c>JwtSettings:SignOutOfProvider: true</c> it answers <c>200</c> with
    /// <c>{"redirect": "&lt;end-session URL&gt;"}</c> for the browser to navigate to, and the provider
    /// returns the browser to <c>/</c>.
    /// </summary>
    internal static class OidcSignOutEndpoint
    {
        /// <summary>The OIDC scheme <c>AddBifrostQL</c> registers.</summary>
        internal const string OidcScheme = "oauth2";

        /// <summary>
        /// Maps the route when <c>AddBifrostQL</c> registered the OIDC login. Skipped when local auth
        /// already owns the same path (its logout ends the same cookie and also revokes the server-side
        /// session); that collision with <c>SignOutOfProvider: true</c> stops startup, because local
        /// auth's logout would never reach the provider.
        /// </summary>
        internal static void MapIfConfigured(IApplicationBuilder app)
        {
            var settings = app.ApplicationServices.GetService<OidcSignOutSettings>();
            if (settings is null)
                return;

            var localAuth = app.ApplicationServices.GetService<LocalAuthOptions>();
            if (localAuth is not null
                && string.Equals(localAuth.LogoutPath.TrimEnd('/'), settings.Path.Value!.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            {
                if (settings.SignOutOfProvider)
                    throw new InvalidOperationException(
                        $"JwtSettings:SignOutOfProvider is true but JwtSettings:SignOutPath '{settings.Path}' is also local " +
                        "auth's LogoutPath, whose logout does not sign out of the provider. Set JwtSettings:SignOutPath to another path.");
                return;
            }

            app.Map(settings.Path, branch => branch.Run(context => HandleAsync(context, settings)));
        }

        private static async Task HandleAsync(HttpContext context, OidcSignOutSettings settings)
        {
            if (!HttpMethods.IsPost(context.Request.Method))
            {
                context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                return;
            }

            // CSRF guard, as every local-auth POST: a cross-site form can post, but it cannot send
            // application/json without a CORS preflight this host does not grant. No body is read.
            if (!context.Request.HasJsonContentType())
            {
                context.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
                return;
            }

            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme).ConfigureAwait(false);

            if (!settings.SignOutOfProvider)
            {
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }

            // SignOutOfProvider stops the start when there is no provider login, and the login does
            // when its package is missing, so the package is here.
            var location = await context.RequestServices.GetRequiredService<ISignInPackage>()
                .ProviderSignOutUrlAsync(context, OidcScheme).ConfigureAwait(false);
            if (location is null)
            {
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }

            // A fetch cannot follow a cross-origin redirect, and the JSON requirement above rules out
            // a plain form, so the URL is handed back for the page to navigate to.
            context.Response.StatusCode = StatusCodes.Status200OK;
            await context.Response.WriteAsJsonAsync(new { redirect = location }, context.RequestAborted).ConfigureAwait(false);
        }
    }
}
