using System.Security.Claims;
using BifrostQL.Core.Auth;

namespace BifrostQL.Server.Auth
{
    /// <summary>
    /// Projects an authenticated OIDC <see cref="ClaimsPrincipal"/> into the
    /// provider-agnostic <see cref="AppIdentity"/> contract from Auth 1/4. Each provider
    /// (Microsoft 365, Google) ships its own implementation that knows which raw claim
    /// types carry the subject, email, name, tenant, and group memberships, but every
    /// implementation produces the identical <see cref="AppIdentity"/> shape local auth
    /// produces — so the security modules downstream never see a provider difference.
    /// </summary>
    public interface IOidcClaimMapper
    {
        /// <summary>
        /// The provider name written into <see cref="AppIdentity.Provider"/>
        /// (e.g. <c>oidc:google</c>). Also the key used to select a mapper for an
        /// authenticated principal.
        /// </summary>
        string Provider { get; }

        /// <summary>
        /// Maps <paramref name="principal"/>'s claims into an <see cref="AppIdentity"/>.
        /// Throws <see cref="ArgumentNullException"/> when the principal is null and
        /// <see cref="ArgumentException"/> when no usable subject claim is present. The built-in
        /// mappers throw <see cref="InvalidOperationException"/> when the subject or the tenant claim
        /// carries two different values.
        /// </summary>
        AppIdentity Map(ClaimsPrincipal principal);
    }

    /// <summary>
    /// Per-provider configuration for which raw claim type supplies the tenant/org id.
    /// Microsoft 365 carries the tenant in <c>tid</c>; Google has no tenant claim by
    /// default, so a deployment can point the mapper at a custom claim (e.g. a hosted
    /// domain or an app-specific org claim) instead.
    /// </summary>
    public sealed record OidcClaimMapping
    {
        /// <summary>
        /// Raw claim type that carries the primary tenant/org identifier. When null the
        /// mapped identity has no tenant id.
        /// </summary>
        public string? TenantClaimType { get; init; }

        /// <summary>
        /// Raw claim type that carries group/org memberships, projected into
        /// <see cref="AppIdentity.OrgIds"/>. When null no org ids are mapped.
        /// </summary>
        public string? GroupsClaimType { get; init; }
    }

    /// <summary>
    /// Shared OIDC claim-mapping logic. Concrete providers supply their provider name and
    /// the default <see cref="OidcClaimMapping"/>; the base resolves subject/email/name in
    /// a provider-neutral way (standard OIDC claim types with ASP.NET-mapped fallbacks).
    /// </summary>
    public abstract class OidcClaimMapperBase : IOidcClaimMapper
    {
        private readonly OidcClaimMapping _mapping;

        /// <summary>
        /// Creates a mapper with an optional override of the provider's default claim
        /// mapping. A null <paramref name="mapping"/> falls back to <see cref="DefaultMapping"/>.
        /// </summary>
        protected OidcClaimMapperBase(OidcClaimMapping? mapping)
        {
            _mapping = mapping ?? DefaultMapping;
        }

        /// <inheritdoc />
        public abstract string Provider { get; }

        /// <summary>The provider's default tenant/groups claim mapping.</summary>
        protected abstract OidcClaimMapping DefaultMapping { get; }

        /// <inheritdoc />
        public AppIdentity Map(ClaimsPrincipal principal)
        {
            if (principal == null)
                throw new ArgumentNullException(nameof(principal));

            var id = SingleValueClaim.Read(principal, "sub", ClaimTypes.NameIdentifier);
            if (string.IsNullOrWhiteSpace(id))
                throw new ArgumentException(
                    $"OIDC principal for provider '{Provider}' has no subject claim.", nameof(principal));

            // An address the provider says it has not verified is not the person's: the identity
            // carries no email at all, so nothing downstream (the user-context-function, a grant
            // resolver, the session endpoint) can match on it. UseUiAuth's cookie re-issue drops
            // the raw email_verified claim, so the rule has to hold here, where it is still read.
            var email = EmailVerification.IsRefuted(principal)
                ? null
                : FindFirst(principal, "email", ClaimTypes.Email);
            var displayName = FindFirst(principal, "name", ClaimTypes.Name);

            // The tenant claim type is a raw OIDC name (`tid`). The JWT bearer and OpenID Connect
            // handlers map inbound claim types by default (MapInboundClaims), which renames `tid` to
            // the tenantid URI, so it is read under both names. (`groups` is not renamed.)
            string? tenantId = null;
            if (_mapping.TenantClaimType != null)
            {
                var rawTenant = SingleValueClaim.Read(principal, _mapping.TenantClaimType, InboundAlias(_mapping.TenantClaimType));
                tenantId = string.IsNullOrWhiteSpace(rawTenant) ? null : rawTenant;
            }

            IReadOnlyList<string> orgIds = Array.Empty<string>();
            if (_mapping.GroupsClaimType != null)
            {
                orgIds = principal.FindAll(_mapping.GroupsClaimType)
                    .Select(c => c.Value)
                    .Where(v => !string.IsNullOrWhiteSpace(v))
                    .ToArray();
            }

            var roles = principal.FindAll(ClaimTypes.Role)
                .Select(c => c.Value)
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .ToArray();

            return new AppIdentity(
                id: id,
                provider: Provider,
                email: string.IsNullOrWhiteSpace(email) ? null : email,
                displayName: string.IsNullOrWhiteSpace(displayName) ? null : displayName,
                tenantId: tenantId,
                orgIds: orgIds,
                roles: roles);
        }

        /// <summary>
        /// The type the JWT handlers' default inbound claim map renames <paramref name="claimType"/>
        /// to (<c>tid</c> becomes <c>http://schemas.microsoft.com/identity/claims/tenantid</c>), or
        /// none when it keeps its name.
        /// </summary>
        private static string[] InboundAlias(string claimType)
            => Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler.DefaultInboundClaimTypeMap
                   .TryGetValue(claimType, out var mapped)
               && !string.IsNullOrEmpty(mapped) && !string.Equals(mapped, claimType, StringComparison.Ordinal)
                ? new[] { mapped }
                : Array.Empty<string>();

        /// <summary>
        /// Returns the first non-empty value across the supplied claim types, in order.
        /// Lets a mapper read the raw OIDC claim type and still work when ASP.NET's inbound
        /// claim mapping has already rewritten it to a <see cref="ClaimTypes"/> URI.
        /// </summary>
        private static string? FindFirst(ClaimsPrincipal principal, params string[] claimTypes)
        {
            foreach (var claimType in claimTypes)
            {
                var value = principal.FindFirstValue(claimType);
                if (!string.IsNullOrWhiteSpace(value))
                    return value;
            }
            return null;
        }
    }

    /// <summary>
    /// The one reading of the OIDC <c>email_verified</c> claim. A principal that carries the claim
    /// with any value but <c>true</c> (on any copy) has an email that must not identify the person.
    /// A principal with no such claim (Microsoft Entra ID, local auth) is trusted as is.
    /// </summary>
    internal static class EmailVerification
    {
        /// <summary>The OIDC claim type that carries the provider's verification flag.</summary>
        internal const string ClaimType = "email_verified";

        /// <summary>
        /// True when <paramref name="principal"/> carries an <c>email_verified</c> claim whose value
        /// is not <c>true</c> on every copy.
        /// </summary>
        internal static bool IsRefuted(ClaimsPrincipal? principal)
        {
            var flags = principal?.FindAll(ClaimType).Select(c => c.Value).ToList();
            return flags is { Count: > 0 } && !flags.All(v => bool.TryParse(v, out var verified) && verified);
        }
    }

    /// <summary>
    /// Holds the OIDC claim mappers registered for a deployment and selects the one that
    /// applies to an authenticated principal. Selection is by the principal's issuer
    /// (<c>iss</c>) claim: each mapper is registered against the issuer URL of the OIDC
    /// provider it maps, so a deployment can wire Google and Microsoft 365 side by side.
    /// </summary>
    public sealed class OidcClaimMapperRegistry
    {
        private readonly IReadOnlyDictionary<string, IOidcClaimMapper> _byIssuer;

        /// <summary>
        /// Creates a registry from issuer-to-mapper pairs. Throws
        /// <see cref="ArgumentException"/> when an issuer is blank or registered twice.
        /// </summary>
        public OidcClaimMapperRegistry(IEnumerable<KeyValuePair<string, IOidcClaimMapper>> mappers)
        {
            if (mappers == null)
                throw new ArgumentNullException(nameof(mappers));

            var byIssuer = new Dictionary<string, IOidcClaimMapper>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in mappers)
            {
                if (string.IsNullOrWhiteSpace(pair.Key))
                    throw new ArgumentException("OIDC mapper issuer must not be blank.", nameof(mappers));
                if (pair.Value == null)
                    throw new ArgumentException($"OIDC mapper for issuer '{pair.Key}' is null.", nameof(mappers));
                if (byIssuer.ContainsKey(pair.Key))
                    throw new ArgumentException($"An OIDC mapper is already registered for issuer '{pair.Key}'.", nameof(mappers));
                byIssuer[pair.Key] = pair.Value;
            }
            _byIssuer = byIssuer;
        }

        /// <summary>
        /// Returns the mapper for <paramref name="principal"/>'s issuer, or <c>null</c> when
        /// the principal carries no issuer claim or no mapper is registered for it (e.g. a
        /// local-auth principal, which the caller maps through the local claim path instead).
        /// Throws <see cref="InvalidOperationException"/> when it carries two different issuers.
        /// </summary>
        public IOidcClaimMapper? ResolveFor(ClaimsPrincipal principal)
        {
            if (principal == null)
                throw new ArgumentNullException(nameof(principal));

            var issuer = SingleValueClaim.Read(principal, "iss");
            if (string.IsNullOrWhiteSpace(issuer))
                return null;

            return _byIssuer.TryGetValue(issuer, out var mapper) ? mapper : null;
        }
    }

    /// <summary>
    /// Fluent builder for the issuer-to-mapper pairs consumed by an
    /// <see cref="OidcClaimMapperRegistry"/>. Used by <c>AddBifrostOidcClaimMappers</c> so a
    /// deployment registers each OIDC provider it accepts alongside the issuer URL the
    /// provider stamps into the <c>iss</c> claim.
    /// </summary>
    public sealed class OidcClaimMapperBuilder
    {
        private readonly List<KeyValuePair<string, IOidcClaimMapper>> _mappers = new();

        /// <summary>
        /// Registers <paramref name="mapper"/> for principals whose <c>iss</c> claim equals
        /// <paramref name="issuer"/>. Throws <see cref="ArgumentException"/> on a blank issuer
        /// and <see cref="ArgumentNullException"/> on a null mapper.
        /// </summary>
        public OidcClaimMapperBuilder Add(string issuer, IOidcClaimMapper mapper)
        {
            if (string.IsNullOrWhiteSpace(issuer))
                throw new ArgumentException("Issuer must not be blank.", nameof(issuer));
            if (mapper == null)
                throw new ArgumentNullException(nameof(mapper));

            _mappers.Add(new KeyValuePair<string, IOidcClaimMapper>(issuer, mapper));
            return this;
        }

        /// <summary>
        /// Registers a <see cref="Microsoft365ClaimMapper"/> for the given Entra issuer URL.
        /// </summary>
        public OidcClaimMapperBuilder AddMicrosoft365(string issuer, OidcClaimMapping? mapping = null)
            => Add(issuer, new Microsoft365ClaimMapper(mapping));

        /// <summary>
        /// Registers a <see cref="GoogleClaimMapper"/> for the given Google issuer URL
        /// (typically <c>https://accounts.google.com</c>).
        /// </summary>
        public OidcClaimMapperBuilder AddGoogle(string issuer, OidcClaimMapping? mapping = null)
            => Add(issuer, new GoogleClaimMapper(mapping));

        /// <summary>
        /// Registers the built-in mapper named <paramref name="mapperName"/> (<c>google</c> or
        /// <c>microsoft365</c>, case-insensitive) for <paramref name="issuer"/>. This is how
        /// <c>JwtSettings:Mapper</c> registers a mapper for <c>JwtSettings:Authority</c>.
        /// Throws <see cref="ArgumentException"/> on an unknown name.
        /// </summary>
        public OidcClaimMapperBuilder AddNamed(string issuer, string mapperName)
            => Add(issuer, CreateNamed(mapperName));

        /// <summary>
        /// The built-in mapper names <see cref="CreateNamed"/> accepts, as written in
        /// <c>JwtSettings:Mapper</c>.
        /// </summary>
        public static IReadOnlyList<string> MapperNames { get; } = new[] { "google", "microsoft365" };

        /// <summary>
        /// Creates the built-in mapper named <paramref name="mapperName"/>: <c>google</c> gives a
        /// <see cref="GoogleClaimMapper"/>, <c>microsoft365</c> a <see cref="Microsoft365ClaimMapper"/>
        /// (case-insensitive, surrounding whitespace ignored). Returns false for any other value.
        /// </summary>
        public static bool TryCreateNamed(string? mapperName, out IOidcClaimMapper? mapper)
        {
            mapper = BifrostQL.Core.Utils.StringNormalizer.Normalize(mapperName) switch
            {
                "google" => new GoogleClaimMapper(),
                "microsoft365" => new Microsoft365ClaimMapper(),
                _ => null,
            };
            return mapper is not null;
        }

        /// <summary>
        /// <see cref="TryCreateNamed"/>, throwing <see cref="ArgumentException"/> naming the
        /// accepted values when <paramref name="mapperName"/> is not one of them.
        /// </summary>
        public static IOidcClaimMapper CreateNamed(string mapperName)
            => TryCreateNamed(mapperName, out var mapper)
                ? mapper!
                : throw new ArgumentException(UnknownMapperMessage(mapperName), nameof(mapperName));

        internal static string UnknownMapperMessage(string? mapperName)
            => $"'{mapperName}' is not a known OIDC claim mapper. Use one of: {string.Join(", ", MapperNames)}.";

        /// <summary>Returns the configured issuer-to-mapper pairs.</summary>
        public IReadOnlyList<KeyValuePair<string, IOidcClaimMapper>> Build() => _mappers;
    }

    /// <summary>
    /// One issuer-to-mapper pair in the service collection. <c>AddBifrostOidcClaimMappers</c>
    /// and <c>JwtSettings:Mapper</c> each add these; the one <see cref="OidcClaimMapperRegistry"/>
    /// is built from all of them, so code and configuration compose.
    /// </summary>
    internal sealed record OidcIssuerMapperEntry(string Issuer, IOidcClaimMapper Mapper);

    /// <summary>
    /// Maps Microsoft 365 / Entra ID OIDC claims into <see cref="AppIdentity"/>. The Entra
    /// tenant id arrives in the <c>tid</c> claim and directory group memberships in the
    /// <c>groups</c> claim; both are configurable through the constructor for deployments
    /// that present a custom claim shape.
    /// </summary>
    public sealed class Microsoft365ClaimMapper : OidcClaimMapperBase
    {
        /// <summary>Provider name written into <see cref="AppIdentity.Provider"/>.</summary>
        public const string ProviderName = "oidc:microsoft365";

        /// <summary>
        /// Creates a Microsoft 365 mapper. Pass a custom <paramref name="mapping"/> to point
        /// the tenant/groups projection at non-default claim types.
        /// </summary>
        public Microsoft365ClaimMapper(OidcClaimMapping? mapping = null)
            : base(mapping)
        {
        }

        /// <inheritdoc />
        public override string Provider => ProviderName;

        /// <inheritdoc />
        protected override OidcClaimMapping DefaultMapping => new()
        {
            TenantClaimType = "tid",
            GroupsClaimType = "groups",
        };
    }

    /// <summary>
    /// Maps Google OIDC claims into <see cref="AppIdentity"/>. Google issues no tenant
    /// claim by default, so the default mapping leaves the tenant unmapped; a deployment
    /// that wants Workspace-domain isolation can supply a mapping pointed at the Google
    /// hosted-domain claim (<c>hd</c>) or an app-specific org claim.
    /// </summary>
    public sealed class GoogleClaimMapper : OidcClaimMapperBase
    {
        /// <summary>Provider name written into <see cref="AppIdentity.Provider"/>.</summary>
        public const string ProviderName = "oidc:google";

        /// <summary>
        /// Creates a Google mapper. Pass a custom <paramref name="mapping"/> to map a
        /// tenant/org claim (Google supplies none by default).
        /// </summary>
        public GoogleClaimMapper(OidcClaimMapping? mapping = null)
            : base(mapping)
        {
        }

        /// <inheritdoc />
        public override string Provider => ProviderName;

        /// <inheritdoc />
        protected override OidcClaimMapping DefaultMapping => new()
        {
            TenantClaimType = null,
            GroupsClaimType = null,
        };
    }
}
