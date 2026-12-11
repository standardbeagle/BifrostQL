using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace BifrostQL.Server.Auth
{
    /// <summary>
    /// <c>JwtSettings:RetainRequestUrl</c>: whether the login gate sends a browser back to the
    /// screen it asked for after the OIDC sign-in, rather than to <c>/</c>.
    /// <see cref="FromConfiguration"/> is the one parser and the validator.
    /// </summary>
    internal sealed class LoginReturnSettings
    {
        private LoginReturnSettings(bool retainRequestUrl) => RetainRequestUrl = retainRequestUrl;

        /// <summary>Whether the gate retains the request's local path and query. Default false.</summary>
        public bool RetainRequestUrl { get; }

        /// <summary>
        /// Parses <c>JwtSettings:RetainRequestUrl</c>. Throws <see cref="InvalidOperationException"/>
        /// naming the key when the value is not <c>true</c> or <c>false</c>.
        /// </summary>
        public static LoginReturnSettings FromConfiguration(IConfigurationSection? jwtConfig)
        {
            var raw = jwtConfig?["RetainRequestUrl"];
            var retain = false;
            if (!string.IsNullOrWhiteSpace(raw) && !bool.TryParse(raw.Trim(), out retain))
                throw new InvalidOperationException(
                    $"JwtSettings:RetainRequestUrl must be true or false, not '{raw}'.");
            return new LoginReturnSettings(retain);
        }
    }

    /// <summary>
    /// The address the login gate asks the OIDC handler to return a browser to after sign-in.
    /// </summary>
    internal static class LoginReturnUrl
    {
        internal const string Root = "/";

        /// <summary>
        /// <c>/</c>, unless <c>JwtSettings:RetainRequestUrl</c> is on and the request is a
        /// <c>GET</c> whose <c>PathBase + Path + QueryString</c> is a local path
        /// (<see cref="IsLocalPath"/>) that is not one of the sign-in routes themselves (the OIDC
        /// callback, the sign-out route, local auth's login, logout and session routes): then that
        /// value, so the person lands on the screen they asked for with its query.
        /// </summary>
        internal static string For(HttpContext context)
        {
            var services = context.RequestServices;
            if (services.GetService<LoginReturnSettings>() is not { RetainRequestUrl: true })
                return Root;
            var request = context.Request;
            if (!HttpMethods.IsGet(request.Method))
                return Root;
            if (IsSignInRoute(context))
                return Root;

            var requested = request.PathBase.ToUriComponent() + request.Path.ToUriComponent()
                + request.QueryString.ToUriComponent();
            return IsLocalPath(requested) ? requested : Root;
        }

        /// <summary>
        /// Whether <paramref name="value"/> is a path on this site: it starts with one <c>/</c>
        /// (never <c>//</c> or <c>/\</c>, which a browser reads as another host), has no scheme or
        /// host, and holds no control character.
        /// </summary>
        internal static bool IsLocalPath(string? value)
        {
            if (string.IsNullOrEmpty(value) || value[0] != '/')
                return false;
            if (value.Length > 1 && (value[1] == '/' || value[1] == '\\'))
                return false;
            foreach (var ch in value)
            {
                if (char.IsControl(ch) || ch == '\\')
                    return false;
            }
            return Uri.TryCreate(value, UriKind.Relative, out _);
        }

        private static bool IsSignInRoute(HttpContext context)
        {
            var path = context.Request.Path;
            var services = context.RequestServices;
            if (services.GetService<IOptionsMonitor<OpenIdConnectOptions>>()?.Get(OidcSignOutEndpoint.OidcScheme) is { } oidc
                && oidc.CallbackPath.HasValue && path.StartsWithSegments(oidc.CallbackPath, StringComparison.OrdinalIgnoreCase))
                return true;
            if (services.GetService<OidcSignOutSettings>() is { } signOut
                && path.StartsWithSegments(signOut.Path, StringComparison.OrdinalIgnoreCase))
                return true;
            if (services.GetService<LocalAuthOptions>() is { } local
                && new[] { local.LoginPath, local.LogoutPath, local.SessionPath }
                    .Any(route => !string.IsNullOrEmpty(route) && route.StartsWith('/')
                        && path.StartsWithSegments(new PathString(route), StringComparison.OrdinalIgnoreCase)))
                return true;
            return false;
        }
    }
}
