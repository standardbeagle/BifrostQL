using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

namespace BifrostQL.Server.Auth
{
    /// <summary>
    /// The <c>JwtSettings:Bearer</c> section: bearer-token validation registered by <c>AddBifrostQL</c>
    /// itself, so a configuration-only host accepts <c>Authorization: Bearer</c> tokens next to its
    /// cookie and OIDC login. <see cref="FromConfiguration"/> is the one parser and the validator: a
    /// section that cannot validate tokens safely stops startup.
    /// </summary>
    internal sealed class JwtBearerSettings
    {
        /// <summary>The policy scheme that sends a request with a bearer header to the JWT scheme, and any other to the cookie.</summary>
        internal const string SelectorScheme = "BifrostBearerOrCookie";

        /// <summary>The JWT bearer scheme the section registers (<see cref="JwtBearerDefaults.AuthenticationScheme"/>).</summary>
        internal const string Scheme = JwtBearerDefaults.AuthenticationScheme;

        /// <summary>The shortest test signing key accepted: HS256 needs a 256-bit key.</summary>
        internal const int MinSigningKeyBytes = 32;

        private JwtBearerSettings(string? authority, string? issuer, string audience, byte[]? signingKey,
            IOidcClaimMapper? mapper)
        {
            Authority = authority;
            Issuer = issuer;
            Audience = audience;
            SigningKey = signingKey;
            Mapper = mapper;
        }

        /// <summary>The OpenID provider whose discovery document supplies the signing keys and issuer.</summary>
        public string? Authority { get; }

        /// <summary>The <c>iss</c> a token must carry; null takes the issuer from the authority's discovery document.</summary>
        public string? Issuer { get; }

        /// <summary>The <c>aud</c> a token must carry.</summary>
        public string Audience { get; }

        /// <summary>A symmetric HS256 key, for tests and development only; null when the authority supplies the keys.</summary>
        public byte[]? SigningKey { get; }

        /// <summary>The built-in claim mapper <c>Bearer:Mapper</c> names, registered for <see cref="MapperIssuer"/>.</summary>
        public IOidcClaimMapper? Mapper { get; }

        /// <summary>The issuer the mapper is keyed by: <see cref="Issuer"/>, else the authority without a trailing slash.</summary>
        public string? MapperIssuer => Issuer ?? Authority?.TrimEnd('/');

        /// <summary>
        /// Parses <c>JwtSettings:Bearer</c>. Returns null when the section is absent. Throws
        /// <see cref="InvalidOperationException"/> naming the key when the section has no
        /// <c>Audience</c>; has neither or both of <c>Authority</c> and <c>SigningKey</c>; has an
        /// <c>Authority</c> that is not an absolute https URL; has a <c>SigningKey</c> shorter than
        /// 32 bytes or with no <c>Issuer</c>; or names an unknown <c>Mapper</c>.
        /// </summary>
        public static JwtBearerSettings? FromConfiguration(IConfigurationSection? jwtConfig)
        {
            var section = jwtConfig?.GetSection("Bearer");
            if (section is null || !section.Exists())
                return null;

            static string? Value(IConfigurationSection s, string key)
                => string.IsNullOrWhiteSpace(s[key]) ? null : s[key]!.Trim();

            var authority = Value(section, "Authority");
            var issuer = Value(section, "Issuer");
            var audience = Value(section, "Audience")
                ?? throw Invalid("JwtSettings:Bearer:Audience is required: a token must name this API in its 'aud' claim.");
            var key = Value(section, "SigningKey");

            if (authority is null && key is null)
                throw Invalid("JwtSettings:Bearer needs Authority (the OpenID provider that signs the tokens) or, for tests and development only, SigningKey.");
            if (authority is not null && key is not null)
                throw Invalid("JwtSettings:Bearer sets both Authority and SigningKey. Use Authority; SigningKey is for tests and development only.");
            if (authority is not null
                && !(Uri.TryCreate(authority, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps))
                throw Invalid($"JwtSettings:Bearer:Authority must be an absolute https URL, not '{authority}'.");

            byte[]? signingKey = null;
            if (key is not null)
            {
                signingKey = Encoding.UTF8.GetBytes(key);
                if (signingKey.Length < MinSigningKeyBytes)
                    throw Invalid($"JwtSettings:Bearer:SigningKey must be at least {MinSigningKeyBytes} bytes (HS256).");
                if (issuer is null)
                    throw Invalid("JwtSettings:Bearer:SigningKey needs JwtSettings:Bearer:Issuer: there is no authority to take the issuer from.");
            }

            IOidcClaimMapper? mapper = null;
            var mapperName = Value(section, "Mapper");
            if (mapperName is not null && !OidcClaimMapperBuilder.TryCreateNamed(mapperName, out mapper))
                throw Invalid("JwtSettings:Bearer:Mapper: " + OidcClaimMapperBuilder.UnknownMapperMessage(mapperName));

            return new JwtBearerSettings(authority, issuer, audience, signingKey, mapper);
        }

        private static InvalidOperationException Invalid(string message) => new(message);

        /// <summary>
        /// Registers the JWT bearer scheme and the bearer-or-cookie policy scheme, plus a startup
        /// warning when a test signing key is configured.
        /// </summary>
        internal void Register(IServiceCollection services)
        {
            services.AddAuthentication()
                .AddJwtBearer(Scheme, o =>
                {
                    o.Authority = Authority;
                    o.Audience = Audience;
                    o.MapInboundClaims = true;
                    o.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidateIssuer = true,
                        ValidIssuer = Issuer,
                        ValidateAudience = true,
                        ValidAudience = Audience,
                        ValidateLifetime = true,
                        RequireExpirationTime = true,
                        RequireSignedTokens = true,
                        ValidateIssuerSigningKey = true,
                        IssuerSigningKey = SigningKey is null ? null : new SymmetricSecurityKey(SigningKey),
                    };
                })
                .AddPolicyScheme(SelectorScheme, "BifrostQL bearer-or-cookie selector", o =>
                {
                    o.ForwardDefaultSelector = context => HasBearerHeader(context.Request)
                        ? Scheme
                        : CookieAuthenticationDefaults.AuthenticationScheme;
                });

            if (SigningKey is not null)
                services.AddSingleton<IStartupFilter>(new SigningKeyWarning());
        }

        /// <summary>True when the request carries an <c>Authorization: Bearer</c> header.</summary>
        internal static bool HasBearerHeader(Microsoft.AspNetCore.Http.HttpRequest request)
            => request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);

        private sealed class SigningKeyWarning : IStartupFilter
        {
            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
            {
                app.ApplicationServices.GetService<ILoggerFactory>()
                    ?.CreateLogger("BifrostQL.Server.Auth.JwtBearer")
                    .LogWarning("JwtSettings:Bearer:SigningKey is set: bearer tokens are validated with a shared " +
                        "symmetric key. Use it for tests and development only; production uses JwtSettings:Bearer:Authority.");
                next(app);
            };
        }
    }
}
