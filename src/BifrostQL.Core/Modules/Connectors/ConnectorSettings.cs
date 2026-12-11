using System;
using System.Collections.Generic;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace BifrostQL.Core.Modules.Connectors
{
    /// <summary>How the HTTP connector sink authenticates a request to a provider (<c>Auth</c>).</summary>
    public enum ConnectorAuthMode
    {
        /// <summary>No credentials (a public API, a DNS-over-HTTPS lookup).</summary>
        None,

        /// <summary>The connection's OAuth access token as a bearer token, refreshed at the provider's <c>TokenUrl</c> when expired or on a <c>401</c>.</summary>
        OAuth2,

        /// <summary>The operator's own key (<c>ApiKey</c>) as a bearer token, and the connection's <c>external_account_id</c> in <c>AccountHeader</c>.</summary>
        PlatformBearer,

        /// <summary>A token from the OAuth client-credentials grant: the connection's <c>api_key</c>/<c>api_secret</c>, or the provider's own <c>ClientId</c>/<c>ClientSecret</c> without a connection. Cached until it expires.</summary>
        ClientCredentials,

        /// <summary>The connection's <c>api_key</c> as a bearer token.</summary>
        Credentials,
    }

    /// <summary>
    /// One <c>Connectors:Providers:&lt;name&gt;</c> entry: where a provider's API is and how to
    /// authenticate to it. A class, not a record, so no generated <c>ToString</c> prints a secret.
    /// Keys this reader does not know are ignored, so other features may add their own.
    /// </summary>
    public sealed class ConnectorProvider
    {
        internal ConnectorProvider(string name, Uri? baseUrl, ConnectorAuthMode auth)
        {
            Name = name;
            BaseUrl = baseUrl;
            Auth = auth;
        }

        /// <summary>The provider's name: the key under <c>Connectors:Providers</c>.</summary>
        public string Name { get; }

        /// <summary>
        /// The API's base address; a request's <c>path</c> is resolved under it and may not leave it.
        /// Null for a provider that is only connected (its OAuth or credentials flow) and never called
        /// through the HTTP connector sink; a request to it is refused.
        /// </summary>
        public Uri? BaseUrl { get; }

        /// <summary>How requests are authenticated.</summary>
        public ConnectorAuthMode Auth { get; }

        /// <summary>The OAuth token endpoint (refresh, client credentials).</summary>
        public Uri? TokenUrl { get; internal init; }

        /// <summary>The client-credentials token endpoint as a path under <see cref="BaseUrl"/>, when <see cref="TokenUrl"/> is not set.</summary>
        public string? TokenPath { get; internal init; }

        /// <summary>The operator's OAuth client id at the provider.</summary>
        public string? ClientId { get; internal init; }

        /// <summary>The operator's OAuth client secret at the provider. Never logged.</summary>
        public string? ClientSecret { get; internal init; }

        /// <summary>How the client authenticates at the token endpoint: <c>body</c> (default; <c>client_id</c> and <c>client_secret</c> in the form) or <c>basic</c> (HTTP Basic).</summary>
        public string ClientAuth { get; internal init; } = "body";

        /// <summary>The operator's API key (<c>ApiKey</c>, or <c>PlatformKey</c>), for <see cref="ConnectorAuthMode.PlatformBearer"/>. Never logged.</summary>
        public string? ApiKey { get; internal init; }

        /// <summary>The header that carries the connection's <c>external_account_id</c> under <see cref="ConnectorAuthMode.PlatformBearer"/> (e.g. <c>Stripe-Account</c>).</summary>
        public string? AccountHeader { get; internal init; }

        /// <summary>A header that carries the connection's <c>external_account_id</c> under any mode (e.g. <c>Xero-tenant-id</c>).</summary>
        public string? TenantHeader { get; internal init; }

        /// <summary>The token endpoint to call: <see cref="TokenUrl"/>, else <see cref="TokenPath"/> under <see cref="BaseUrl"/>.</summary>
        public Uri? TokenEndpoint => TokenUrl ?? (TokenPath is null || BaseUrl is null ? null : ConnectorUrls.Resolve(BaseUrl, TokenPath));

        /// <summary>The name only: the entry holds secrets.</summary>
        public override string ToString() => Name;
    }

    /// <summary>
    /// The <c>Connectors</c> configuration section: the providers BifrostQL may call
    /// (<c>Providers</c>) and the table whose rows hold each connection's credentials
    /// (<c>ConnectionsTable</c>). Parsed once by <see cref="FromConfiguration"/>, the one parser,
    /// which every consumer and validator calls.
    /// <para>This model holds what calling a provider needs: base address, auth mode, token endpoint
    /// and client, keys and headers. The OAuth client may sit on the provider or under its
    /// <c>OAuth</c> subsection (where the connect flow keeps it); either is read. Keys belonging to
    /// other features (the connect flow's <c>AuthorizeUrl</c>, <c>Scope</c>, <c>Credentials</c>…)
    /// are ignored here, so one <c>Connectors</c> section serves both.</para>
    /// </summary>
    public sealed class ConnectorSettings
    {
        /// <summary>The configuration section.</summary>
        public const string SectionKey = "Connectors";

        private static readonly Regex ProviderName = new("^[A-Za-z0-9_-]+$", RegexOptions.CultureInvariant);
        private static readonly Regex HeaderName = new("^[!#$%&'*+.^_`|~0-9A-Za-z-]+$", RegexOptions.CultureInvariant);
        private static readonly Regex QualifiedName = new("^[A-Za-z_][A-Za-z0-9_]*(\\.[A-Za-z_][A-Za-z0-9_]*)?$", RegexOptions.CultureInvariant);

        private ConnectorSettings(string? connectionsTable, IReadOnlyDictionary<string, ConnectorProvider> providers)
        {
            ConnectionsTable = connectionsTable;
            Providers = providers;
        }

        /// <summary>The table of connection rows (<c>id</c>, <c>provider</c> and the credential columns), <c>name</c> or <c>schema.name</c>; <c>Connectors:ConnectionsTable</c>, else <c>Cdc:Http:ConnectionsTable</c>. Null when neither is set.</summary>
        public string? ConnectionsTable { get; }

        /// <summary>The providers by name (case-sensitive, as configured).</summary>
        public IReadOnlyDictionary<string, ConnectorProvider> Providers { get; }

        /// <summary>
        /// Reads the section. Returns null when it is absent. Throws
        /// <see cref="InvalidOperationException"/> naming the key for a provider with no absolute
        /// <c>BaseUrl</c>, a plain-HTTP address that is not loopback, an unknown <c>Auth</c>, or a mode
        /// missing what it needs. Messages never contain a secret's value.
        /// </summary>
        public static ConnectorSettings? FromConfiguration(IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(configuration);
            var section = configuration.GetSection(SectionKey);
            if (!section.Exists())
                return null;

            var table = Blank(section["ConnectionsTable"]) ?? Blank(configuration["Cdc:Http:ConnectionsTable"]);
            if (table is not null && !QualifiedName.IsMatch(table))
                throw new InvalidOperationException(
                    $"'{SectionKey}:ConnectionsTable' must be a table name such as public.integration_connections.");

            var providers = new Dictionary<string, ConnectorProvider>(StringComparer.Ordinal);
            foreach (var entry in section.GetSection("Providers").GetChildren())
                providers[entry.Key] = ParseProvider(entry);
            return new ConnectorSettings(table, providers);
        }

        private static ConnectorProvider ParseProvider(IConfigurationSection entry)
        {
            var key = $"{SectionKey}:Providers:{entry.Key}";
            if (!ProviderName.IsMatch(entry.Key))
                throw new InvalidOperationException($"'{key}': a provider name is letters, digits, '_' and '-' only.");

            var baseUrl = ParseUrl(entry["BaseUrl"], key + ":BaseUrl", required: false);
            var oauth = entry.GetSection("OAuth");
            // The OAuth client: on the provider, else under OAuth (the connect flow's subsection).
            string? Client(string name) => Blank(entry[name]) ?? Blank(oauth[name]);
            var authText = entry["Auth"]?.Trim();
            var auth = authText?.ToLowerInvariant() switch
            {
                null or "" or "none" => ConnectorAuthMode.None,
                "oauth2" => ConnectorAuthMode.OAuth2,
                "platform-bearer" => ConnectorAuthMode.PlatformBearer,
                "client-credentials" => ConnectorAuthMode.ClientCredentials,
                "credentials" => ConnectorAuthMode.Credentials,
                _ => throw new InvalidOperationException(
                    $"'{key}:Auth' is '{authText}'; use oauth2, platform-bearer, client-credentials, credentials or none."),
            };

            var tokenPath = Blank(entry["TokenPath"]);
            if (tokenPath is not null && !ConnectorUrls.IsRelativePath(tokenPath))
                throw new InvalidOperationException($"'{key}:TokenPath' must be a path under BaseUrl, not an absolute address.");
            var clientAuth = Client("ClientAuth") ?? "body";
            if (clientAuth is not ("body" or "basic"))
                throw new InvalidOperationException($"'{key}:ClientAuth' must be body or basic.");
            var provider = new ConnectorProvider(entry.Key, baseUrl, auth)
            {
                TokenUrl = ParseUrl(Client("TokenUrl"), key + ":TokenUrl", required: false),
                TokenPath = tokenPath,
                ClientId = Client("ClientId"),
                ClientSecret = Client("ClientSecret"),
                ClientAuth = clientAuth,
                ApiKey = Blank(entry["ApiKey"]) ?? Blank(entry["PlatformKey"]),
                AccountHeader = Header(entry["AccountHeader"], key + ":AccountHeader"),
                TenantHeader = Header(entry["TenantHeader"], key + ":TenantHeader"),
            };

            if (auth != ConnectorAuthMode.None && baseUrl is null)
                throw new InvalidOperationException($"'{key}': Auth {authText} needs BaseUrl, the address requests are sent to.");
            switch (auth)
            {
                case ConnectorAuthMode.OAuth2:
                    if (provider.TokenUrl is null || provider.ClientId is null || provider.ClientSecret is null)
                        throw new InvalidOperationException(
                            $"'{key}': Auth oauth2 needs TokenUrl, ClientId and ClientSecret to refresh a connection's token.");
                    break;
                case ConnectorAuthMode.PlatformBearer:
                    if (provider.ApiKey is null)
                        throw new InvalidOperationException($"'{key}': Auth platform-bearer needs ApiKey (the operator's key).");
                    break;
                case ConnectorAuthMode.ClientCredentials:
                    if (provider.TokenEndpoint is null)
                        throw new InvalidOperationException($"'{key}': Auth client-credentials needs TokenUrl or TokenPath.");
                    break;
            }
            return provider;
        }

        private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        private static string? Header(string? value, string key)
        {
            var name = Blank(value);
            if (name is not null && !HeaderName.IsMatch(name))
                throw new InvalidOperationException($"'{key}' is not a valid header name.");
            return name;
        }

        private static Uri? ParseUrl(string? value, string key, bool required)
        {
            var text = Blank(value);
            if (text is null)
            {
                if (required)
                    throw new InvalidOperationException($"'{key}' is required: an absolute https address.");
                return null;
            }
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
                throw new InvalidOperationException($"'{key}' is not an absolute http(s) address.");
            if (uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
                throw new InvalidOperationException($"'{key}' must use https; plain http is allowed only for a loopback address.");
            if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
                throw new InvalidOperationException($"'{key}' may not carry credentials, a query or a fragment.");
            return uri;
        }
    }

    /// <summary>Joining a provider's base address and a request path without leaving the base.</summary>
    public static class ConnectorUrls
    {
        /// <summary>
        /// True when <paramref name="path"/> is a relative path: no scheme, no authority (<c>//</c>),
        /// no backslash, no <c>..</c> segment and no control character.
        /// </summary>
        public static bool IsRelativePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;
            if (path.Contains("://", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)
                || path.Contains('\\') || path.Contains('#'))
                return false;
            foreach (var ch in path)
                if (char.IsControl(ch) || char.IsWhiteSpace(ch))
                    return false;
            var colon = path.IndexOf(':');
            var slash = path.IndexOf('/');
            if (colon >= 0 && (slash < 0 || colon < slash))
                return false; // "mailto:x", "http:x": a scheme, not a path.
            foreach (var segment in path.Split('?')[0].Split('/'))
            {
                var decoded = WebUtility.UrlDecode(segment);
                if (decoded is ".." or ".")
                    return false;
            }
            return true;
        }

        /// <summary>
        /// <paramref name="path"/> under <paramref name="baseUrl"/>: the base's path, then the
        /// request's (a leading <c>/</c> does not reset it to the root). Returns null when the path
        /// is not relative (<see cref="IsRelativePath"/>) or the result would leave the base.
        /// </summary>
        public static Uri? Resolve(Uri baseUrl, string path)
        {
            if (!IsRelativePath(path))
                return null;
            var root = baseUrl.GetLeftPart(UriPartial.Path).TrimEnd('/');
            var candidate = new Uri(root + "/" + path.TrimStart('/'), UriKind.Absolute);
            var basePath = new Uri(root + "/", UriKind.Absolute);
            return basePath.IsBaseOf(candidate)
                   && string.Equals(candidate.Host, baseUrl.Host, StringComparison.OrdinalIgnoreCase)
                   && candidate.Port == baseUrl.Port && candidate.Scheme == baseUrl.Scheme
                ? candidate
                : null;
        }
    }
}
