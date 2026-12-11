using System.Security.Claims;
using System.Text.Encodings.Web;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Resolvers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BifrostQL.Server.Auth.ApiTokens
{
    /// <summary>Claims the API-token handler puts on the principal it authenticates.</summary>
    public static class ApiTokenClaims
    {
        /// <summary>The token row's id.</summary>
        public const string TokenId = "bifrost:api_token";

        /// <summary>The person the token belongs to (<c>person_id</c>).</summary>
        public const string PersonId = "bifrost:api_token_person";

        /// <summary><c>true</c> on a read-only token.</summary>
        public const string ReadOnly = "bifrost:read_only";

        /// <summary>The <c>bifrost:provider</c> value of a token caller.</summary>
        public const string Provider = "api-token";

        /// <summary>
        /// Marks <paramref name="userContext"/> read-only when <paramref name="principal"/> came from a
        /// read-only token. Called after the user-context function ran, so a function column cannot
        /// clear it.
        /// </summary>
        internal static void ApplyReadOnly(ClaimsPrincipal? principal, IDictionary<string, object?> userContext)
        {
            if (principal?.Identity?.AuthenticationType == ApiTokenSettings.Scheme
                && principal.HasClaim(ReadOnly, "true"))
                ReadOnlyCaller.Mark(userContext);
        }

        /// <summary>True when <paramref name="principal"/> was authenticated by an API token.</summary>
        internal static bool IsApiToken(ClaimsPrincipal? principal)
            => principal?.Identity?.AuthenticationType == ApiTokenSettings.Scheme;
    }

    /// <summary>The options of <see cref="ApiTokenAuthenticationHandler"/>; the settings come from DI.</summary>
    internal sealed class ApiTokenAuthenticationOptions : AuthenticationSchemeOptions
    {
    }

    /// <summary>
    /// Authenticates <c>Authorization: Bearer &lt;Prefix&gt;…</c> against the token table
    /// (<see cref="ApiTokenAuthenticator"/>). A request without such a header is not this
    /// scheme's (no result); a token that does not authenticate fails, and the login gate
    /// answers 401. Never challenges with a redirect.
    /// </summary>
    internal sealed class ApiTokenAuthenticationHandler : AuthenticationHandler<ApiTokenAuthenticationOptions>
    {
        /// <summary>The wire text of a token the server could not check (its table or connection is broken).</summary>
        internal const string WireMessage = "The API token could not be checked.";

        public ApiTokenAuthenticationHandler(
            IOptionsMonitor<ApiTokenAuthenticationOptions> options, ILoggerFactory logger, UrlEncoder encoder)
            : base(options, logger, encoder)
        {
        }

        protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var authenticator = Context.RequestServices.GetService<ApiTokenAuthenticator>();
            if (authenticator is null)
                return AuthenticateResult.NoResult();
            var header = Request.Headers.Authorization.ToString();
            if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                return AuthenticateResult.NoResult();
            var token = header["Bearer ".Length..].Trim();
            if (!authenticator.Settings.HasPrefix(token))
                return AuthenticateResult.NoResult();

            var principal = await authenticator.AuthenticateAsync(Context, token, email: null, Context.RequestAborted);
            return principal is null
                ? AuthenticateResult.Fail("The API token is not valid.")
                : AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
        }

        protected override Task HandleChallengeAsync(AuthenticationProperties properties)
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            Response.Headers.WWWAuthenticate = "Bearer error=\"invalid_token\"";
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// The one check of a presented API token, shared by the bearer scheme and OData's Basic
    /// credentials. A token authenticates when its row exists, is not revoked, is not expired, its
    /// person has a stored subject, and the <c>user-context-function</c> (when the model names one)
    /// still returns a row for that person's subject and email, naming the same person when it
    /// returns <c>PersonContextKey</c>. The principal it returns carries the person's subject and
    /// email in the local claim shape, so the projection that follows builds exactly the context a
    /// sign-in builds: grants, tenancy and audit are the person's.
    /// <para>Every failure returns null and logs only the reason; never the token, its digest or the
    /// person. Nothing is cached, so revoking, expiring or archiving takes effect on the next call.</para>
    /// </summary>
    internal sealed class ApiTokenAuthenticator
    {
        private readonly ILogger? _logger;
        private readonly TimeProvider _clock;

        public ApiTokenAuthenticator(ApiTokenSettings settings, ILogger<ApiTokenAuthenticator>? logger = null, TimeProvider? clock = null)
        {
            Settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _logger = logger;
            _clock = clock ?? TimeProvider.System;
        }

        public ApiTokenSettings Settings { get; }

        /// <summary>
        /// The principal <paramref name="token"/> authenticates, or null. With <paramref name="email"/>
        /// (OData Basic's username) the token's person must also have that email.
        /// <paramref name="context"/> is the request the token came on: the user-context function's
        /// <c>cookie:</c> and <c>header:</c> arguments are read from it, as the projection reads them.
        /// </summary>
        public async Task<ClaimsPrincipal?> AuthenticateAsync(
            HttpContext context, string token, string? email, CancellationToken cancellationToken)
        {
            var services = context.RequestServices;
            if (!ApiTokenSecret.IsWellFormed(token, Settings.Prefix))
                return Refuse("malformed");

            var store = await ApiTokenStore.ResolveAsync(services, Settings);
            var presented = ApiTokenSecret.Hash(token);
            var row = await store.FindAsync(presented, cancellationToken);
            if (row is null || !ApiTokenSecret.Matches(row.StoredHash, presented))
                return Refuse("unknown");
            if (row.RevokedAt is not null)
                return Refuse("revoked");
            var now = _clock.GetUtcNow();
            if (row.ExpiresAt is { } expires && expires <= now)
                return Refuse("expired");
            if (string.IsNullOrWhiteSpace(row.Subject))
                return Refuse("person has no subject");
            if (email is not null && !string.Equals(email.Trim(), row.Email?.Trim(), StringComparison.OrdinalIgnoreCase))
                return Refuse("email does not match");

            // The principal the call will run as, built before the probe: the function's claim:
            // arguments are read from it, exactly as the projection that follows reads them. A token
            // caller carries no sign-in, so a claim only a sign-in brings (amr, an IdP's scope) is
            // NULL; the token's own claims (bifrost:provider = api-token, bifrost:read_only, …) are
            // there for a function that answers token callers differently.
            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, row.Subject),
                new(LocalAuthClaims.Provider, ApiTokenClaims.Provider),
                new(ApiTokenClaims.TokenId, Convert.ToString(row.Id, System.Globalization.CultureInfo.InvariantCulture) ?? ""),
                new(ApiTokenClaims.PersonId, Convert.ToString(row.PersonId, System.Globalization.CultureInfo.InvariantCulture) ?? ""),
            };
            if (!string.IsNullOrWhiteSpace(row.Email))
                claims.Add(new Claim(ClaimTypes.Email, row.Email));
            if (row.ReadOnly)
                claims.Add(new Claim(ApiTokenClaims.ReadOnly, "true"));
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, ApiTokenSettings.Scheme));

            var (declared, contextRow) = await UserContextFunctionStep.ProbeAsync(
                context, principal, row.Subject, row.Email, cancellationToken);
            if (declared)
            {
                if (contextRow is null)
                    return Refuse("the user-context function no longer accepts the person");
                // The function must name the person it resolved, and it must be the token's: a
                // function that picks an account by subject alone could otherwise move a token
                // minted for one membership into another account.
                if (!contextRow.TryGetValue(Settings.PersonContextKey, out var person) || person is null)
                    return Refuse($"the user-context function returned no {Settings.PersonContextKey}");
                if (!SamePerson(person, row.PersonId))
                    return Refuse("the user-context function resolved another person");
            }

            try
            {
                await store.TouchAsync(row, now, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A bookkeeping stamp never refuses a valid token.
                _logger?.LogWarning("API token last_used_at could not be written ({Error}).", ex.GetType().Name);
            }

            return principal;
        }

        /// <summary>
        /// Whether the token <paramref name="principal"/> was authenticated with is still unrevoked
        /// and unexpired. True for a principal no API token authenticated. Long-lived connections
        /// ask before each message.
        /// </summary>
        public async Task<bool> StillLiveAsync(IServiceProvider services, ClaimsPrincipal? principal, CancellationToken cancellationToken)
        {
            if (!ApiTokenClaims.IsApiToken(principal))
                return true;
            var id = principal!.FindFirst(ApiTokenClaims.TokenId)?.Value;
            if (string.IsNullOrEmpty(id))
                return false;
            var store = await ApiTokenStore.ResolveAsync(services, Settings);
            if (await store.IsLiveAsync(id, _clock.GetUtcNow(), cancellationToken))
                return true;
            _logger?.LogInformation("API token refused on a live connection: revoked or expired.");
            return false;
        }

        private ClaimsPrincipal? Refuse(string reason)
        {
            _logger?.LogInformation("API token refused: {Reason}.", reason);
            return null;
        }

        internal static bool SamePerson(object a, object b)
        {
            var left = Convert.ToString(a, System.Globalization.CultureInfo.InvariantCulture);
            var right = Convert.ToString(b, System.Globalization.CultureInfo.InvariantCulture);
            if (Guid.TryParse(left, out var g1) && Guid.TryParse(right, out var g2))
                return g1 == g2;
            return string.Equals(left, right, StringComparison.Ordinal);
        }
    }
}
