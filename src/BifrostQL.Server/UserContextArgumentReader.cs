using System.Security.Claims;
using System.Text.Json;
using BifrostQL.Core.Auth;
using BifrostQL.Server.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server
{
    /// <summary>
    /// Reads the values of <c>:root { user-context-function-args }</c> for one identity projection:
    /// a cookie or header of the request, or a claim of the principal. The one reader, so every
    /// front door passes the function the same text for the same request.
    /// <para>Values are untrusted: a cookie or header is whatever the client sent, and the function
    /// must treat it as a request (an account the person asks for), never as a fact. Cookies and
    /// headers are read only on HTTP front doors. A front door that projects from a synthetic
    /// carrier (MCP, pgwire, RESP, LDAP) has none; gRPC, whose metadata travels as HTTP/2 headers,
    /// marks its context with <see cref="SuppressRequestSelectors"/>, so both pass NULL.</para>
    /// </summary>
    internal static class UserContextArgumentReader
    {
        private static readonly object SuppressedKey = new();

        /// <summary>
        /// Marks <paramref name="context"/> as a front door whose cookies and headers are not request
        /// selectors (gRPC): every <c>cookie:</c> and <c>header:</c> argument is NULL for it.
        /// </summary>
        internal static void SuppressRequestSelectors(HttpContext context)
            => context.Items[SuppressedKey] = true;

        /// <summary>True when <see cref="SuppressRequestSelectors"/> marked <paramref name="context"/>.</summary>
        internal static bool AreRequestSelectorsSuppressed(HttpContext context)
            => context.Items.TryGetValue(SuppressedKey, out var value) && value is true;

        /// <summary>
        /// The value of each of <paramref name="arguments"/>, in order: NULL when missing, when the
        /// front door has no request selectors, or when longer than
        /// <see cref="UserContextArgument.MaxValueLength"/> (logged by source and name, never value).
        /// </summary>
        internal static IReadOnlyList<string?> Read(
            IReadOnlyList<UserContextArgument> arguments, HttpContext context, ClaimsPrincipal? principal, ILogger? logger)
        {
            if (arguments.Count == 0)
                return Array.Empty<string?>();
            var selectors = !AreRequestSelectorsSuppressed(context);
            var values = new string?[arguments.Count];
            for (var i = 0; i < values.Length; i++)
            {
                var argument = arguments[i];
                var value = argument.Source switch
                {
                    UserContextArgumentSource.Cookie => selectors ? Cookie(context, argument.Name) : null,
                    UserContextArgumentSource.Header => selectors ? Header(context, argument.Name) : null,
                    _ => Claim(principal, argument.Name),
                };
                if (value is not null && value.Length > UserContextArgument.MaxValueLength)
                {
                    logger?.LogWarning(
                        "user-context-function argument {Position} ({Argument}) is {Length} characters, over the {Max} allowed; it is passed as NULL.",
                        argument.Position, argument.ToString(), value.Length, UserContextArgument.MaxValueLength);
                    value = null;
                }
                values[i] = value;
            }
            return values;
        }

        /// <summary>
        /// The claim types a re-issued session cookie must keep so the function still receives them
        /// on later requests: each <c>claim:</c> argument's type, and the name the JWT and OpenID
        /// Connect handlers map it to inbound (<c>amr</c> arrives under a URI unless inbound mapping is off).
        /// </summary>
        internal static IReadOnlySet<string> ClaimTypes(IReadOnlyList<UserContextArgument> arguments)
        {
            var types = new HashSet<string>(StringComparer.Ordinal);
            foreach (var argument in arguments)
            {
                if (argument.Source != UserContextArgumentSource.Claim)
                    continue;
                foreach (var type in WithInboundAlias(argument.Name))
                    types.Add(type);
            }
            return types;
        }

        /// <summary>
        /// Prefix of a carried claim that must not act as the session's identity: the mapper decided
        /// the subject, provider, tenant and household, and a raw copy beside them would be a second
        /// value (<see cref="SingleValueClaim"/>).
        /// </summary>
        private const string CarriedPrefix = "bifrost:carried:";

        private static readonly IReadOnlySet<string> IdentityClaimTypes =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "sub", System.Security.Claims.ClaimTypes.NameIdentifier,
                LocalAuthClaims.Provider, LocalAuthClaims.Tenant, LocalAuthClaims.Household,
            };

        /// <summary>
        /// Copies the claims of <paramref name="types"/> from the provider's principal onto the
        /// re-issued session identity, for <see cref="Claim"/> to read on later requests. Never the
        /// issuer, which would route the session back through the provider's mapper.
        /// </summary>
        internal static void CarryClaims(ClaimsPrincipal from, ClaimsIdentity session, IReadOnlySet<string> types)
        {
            foreach (var claim in from.Claims)
            {
                if (!types.Contains(claim.Type) || claim.Type == "iss")
                    continue;
                var isMappedSubject = claim.Type is "sub" or System.Security.Claims.ClaimTypes.NameIdentifier
                    && session.HasClaim(System.Security.Claims.ClaimTypes.NameIdentifier, claim.Value);
                var type = IdentityClaimTypes.Contains(claim.Type) && !isMappedSubject
                    ? CarriedPrefix + claim.Type
                    : claim.Type;
                if (!session.HasClaim(type, claim.Value))
                    session.AddClaim(new Claim(type, claim.Value, claim.ValueType));
            }
        }

        private static string? Cookie(HttpContext context, string name)
            => context.Request.Cookies.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value) ? value : null;

        private static string? Header(HttpContext context, string name)
        {
            if (!context.Request.Headers.TryGetValue(name, out var values) || values.Count == 0)
                return null;
            var text = values.Count == 1 ? values[0] : string.Join(", ", values.ToArray());
            return string.IsNullOrEmpty(text) ? null : text;
        }

        /// <summary>
        /// A claim's value as one text: several claims of the type (a JSON array arrives that way
        /// from the token handlers) or a JSON array value joined with single spaces, a JSON object
        /// value as its keys joined with spaces (Keycloak's <c>organization</c> claim), anything
        /// else as it is. Read under the raw type and its inbound alias. On a session cookie the
        /// copy <see cref="CarryClaims"/> set aside comes first; a principal with an issuer is a
        /// provider's own, where that name means nothing.
        /// </summary>
        internal static string? Claim(ClaimsPrincipal? principal, string type)
        {
            if (principal is null)
                return null;
            var parts = new List<string>();
            var names = WithInboundAlias(type);
            var isSession = !principal.HasClaim(c => string.Equals(c.Type, "iss", StringComparison.OrdinalIgnoreCase));
            foreach (var claimType in isSession ? names.Select(n => CarriedPrefix + n).Concat(names) : names)
            {
                foreach (var claim in principal.FindAll(claimType))
                    parts.AddRange(Expand(claim.Value));
                if (parts.Count > 0)
                    break;
            }
            return parts.Count == 0 ? null : string.Join(' ', parts);
        }

        private static IEnumerable<string> Expand(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                yield break;
            var trimmed = value.Trim();
            if (trimmed[0] is '{' or '[')
            {
                List<string>? items = null;
                try
                {
                    using var document = JsonDocument.Parse(trimmed);
                    var root = document.RootElement;
                    if (root.ValueKind == JsonValueKind.Object)
                        items = root.EnumerateObject().Select(p => p.Name).ToList();
                    else if (root.ValueKind == JsonValueKind.Array)
                        items = root.EnumerateArray()
                            .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText())
                            .Where(s => !string.IsNullOrWhiteSpace(s))
                            .Select(s => s!)
                            .ToList();
                }
                catch (JsonException)
                {
                    // Not JSON after all: the value as it is.
                }
                if (items is not null)
                {
                    foreach (var item in items)
                        yield return item;
                    yield break;
                }
            }
            yield return value;
        }

        private static string[] WithInboundAlias(string claimType)
            => Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler.DefaultInboundClaimTypeMap
                   .TryGetValue(claimType, out var mapped)
               && !string.IsNullOrEmpty(mapped) && !string.Equals(mapped, claimType, StringComparison.Ordinal)
                ? new[] { claimType, mapped }
                : new[] { claimType };
    }
}
