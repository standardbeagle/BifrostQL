using Microsoft.AspNetCore.Authentication;

namespace BifrostQL.Server.Auth
{
    /// <summary>
    /// What the package BifrostQL.Oidc does for the <c>JwtSettings</c> section: the parts of provider
    /// sign-in and bearer tokens that need ASP.NET Core's OpenID Connect and JWT packages. Settings,
    /// their validation, claim mapping, the cookie and the login gate stay in this assembly, so
    /// none of them can go missing with the package.
    ///
    /// <para>Internal on purpose. <see cref="BifrostServiceRegistrar"/> takes a set hook as proof that
    /// tokens and logins are validated; nothing but the package may give that proof.</para>
    /// </summary>
    internal interface ISignInPackage
    {
        /// <summary>Registers <paramref name="scheme"/>, which validates bearer tokens as <paramref name="settings"/> say.</summary>
        void AddBearer(AuthenticationBuilder authentication, string scheme, JwtBearerSettings settings);

        /// <summary>
        /// Registers <paramref name="scheme"/>, the provider login <paramref name="jwtConfig"/>
        /// describes. Called only when it names a <c>ClientId</c>.
        /// </summary>
        void AddLogin(AuthenticationBuilder authentication, string scheme, IConfigurationSection jwtConfig);

        /// <summary>The path the provider returns the browser to after the login at <paramref name="scheme"/>.</summary>
        PathString LoginCallbackPath(IServiceProvider services, string scheme);

        /// <summary>
        /// The address that ends the session at the provider and returns the browser to <c>/</c>, or
        /// null when the provider has none. May set response headers; the caller owns the answer.
        /// </summary>
        Task<string?> ProviderSignOutUrlAsync(HttpContext context, string scheme);
    }
}
