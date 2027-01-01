using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace BifrostQL.Server.Connectors
{
    /// <summary>
    /// The root <c>Connectors</c> configuration section: the providers an account or a person can
    /// connect, and the table each connection is a row of. <see cref="FromConfiguration"/> is the one
    /// parser and validator. Keys other than the ones read here (the HTTP sink's <c>BaseUrl</c>,
    /// <c>Auth</c>, <c>PlatformKey</c>…) are left for the sink.
    /// </summary>
    internal sealed class ConnectorSettings
    {
        public const string SectionName = "Connectors";

        private static readonly Regex NamePattern = new("^[A-Za-z_][A-Za-z0-9_]*(\\.[A-Za-z_][A-Za-z0-9_]*)?$", RegexOptions.CultureInvariant);
        private static readonly Regex ProviderPattern = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant);
        private static readonly Regex ColumnPattern = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);

        private ConnectorSettings() { }

        /// <summary>The site's public origin, which the OAuth redirect URI is built on (never the request's Host header).</summary>
        public Uri? PublicBaseUrl { get; private init; }

        /// <summary>The path the endpoints are mounted under. Default <c>/connect</c>.</summary>
        public string PathPrefix { get; private init; } = "/connect";

        /// <summary>The connections table (<c>Connectors:ConnectionsTable</c>, else <c>Cdc:Http:ConnectionsTable</c>).</summary>
        public string ConnectionsTable { get; private init; } = null!;

        /// <summary>The grant an account-scoped connection needs, unless the provider names its own. Null: none may connect one.</summary>
        public string? ConnectRequires { get; private init; }

        /// <summary>The user-context key holding the caller's person id (a person-scoped connection's <c>person_id</c>).</summary>
        public string PersonContextKey { get; private init; } = "person_id";

        /// <summary>The function called with the connection id after a connect, unless the provider names its own.</summary>
        public string? OnConnectedFunction { get; private init; }

        /// <summary>The GraphQL endpoint whose database holds the table; null selects the single endpoint of the <c>AddBifrostQL</c> host that serves these endpoints.</summary>
        public string? Endpoint { get; private init; }

        /// <summary>The providers by name (case-sensitive, as they appear in paths and rows).</summary>
        public IReadOnlyDictionary<string, ProviderSettings> Providers { get; private init; } = new Dictionary<string, ProviderSettings>();

        /// <summary>The columns no API caller reads or writes and the endpoints clear on disconnect.</summary>
        public static readonly string[] SecretColumns = { "access_token", "refresh_token", "api_key", "api_secret", "webhook_secret" };

        /// <summary>
        /// Parses the root <c>Connectors</c> section, or returns null when it is absent or names no
        /// connections table. A section with providers but no table, or a value that cannot be
        /// served safely, throws.
        /// </summary>
        public static ConnectorSettings? FromConfiguration(IConfiguration? configuration)
        {
            var section = configuration?.GetSection(SectionName);
            if (section is null || !section.Exists())
                return null;

            var table = Value(section, "ConnectionsTable") ?? Value(configuration!.GetSection("Cdc:Http"), "ConnectionsTable");
            if (table is null)
            {
                // The HTTP sink alone may use Connectors:Providers (installation-level providers);
                // the connect flows need a table.
                return null;
            }
            if (!NamePattern.IsMatch(table))
                throw Invalid($"Connectors:ConnectionsTable '{table}' is not a table name (name or schema.name).");

            var prefix = Value(section, "PathPrefix") ?? "/connect";
            if (!prefix.StartsWith('/') || prefix.EndsWith('/'))
                throw Invalid($"Connectors:PathPrefix must start with '/' and not end with one, not '{prefix}'.");

            Uri? baseUrl = null;
            if (Value(section, "PublicBaseUrl") is { } rawBase)
            {
                baseUrl = Url(rawBase, "Connectors:PublicBaseUrl");
                if (!string.IsNullOrEmpty(baseUrl.Query) || !string.IsNullOrEmpty(baseUrl.Fragment))
                    throw Invalid("Connectors:PublicBaseUrl must be an origin (and path), with no query or fragment.");
            }

            var providers = new Dictionary<string, ProviderSettings>(StringComparer.Ordinal);
            foreach (var child in section.GetSection("Providers").GetChildren())
            {
                if (!ProviderPattern.IsMatch(child.Key))
                    throw Invalid($"Connectors:Providers:{child.Key}: a provider name is letters, digits, '_' and '-'.");
                providers[child.Key] = ProviderSettings.Parse(child);
            }

            var settings = new ConnectorSettings
            {
                PublicBaseUrl = baseUrl,
                PathPrefix = prefix,
                ConnectionsTable = table,
                ConnectRequires = Value(section, "ConnectRequires"),
                PersonContextKey = Value(section, "PersonContextKey") ?? "person_id",
                OnConnectedFunction = Function(Value(section, "OnConnectedFunction"), "Connectors:OnConnectedFunction"),
                Endpoint = Value(section, "Endpoint"),
                Providers = providers,
            };
            if (baseUrl is null && providers.Values.Any(p => p.OAuth is not null))
                throw Invalid("Connectors:PublicBaseUrl is required for an OAuth provider: the redirect URI is built on it, never on the request's Host header.");
            return settings;
        }

        // The settings only the connect endpoints read; the HTTP sink reads the section's others.
        private static readonly string[] ConnectKeys =
            { "Endpoint", "PublicBaseUrl", "PathPrefix", "ConnectRequires", "PersonContextKey", "OnConnectedFunction" };

        /// <summary>
        /// Stops a host built with <c>AddBifrostEndpoints</c> whose section asks for the connect
        /// endpoints. Such a host binds no root sections when it registers its services, so it has
        /// neither these endpoints nor the <c>Encryption</c> key their secrets are sealed with, and
        /// every connect address would answer 404 without a word. Providers alone pass: the HTTP
        /// connector sink reads those on any host.
        /// </summary>
        public static void RefuseOnEndpointsHost(IConfiguration? configuration)
        {
            var section = configuration?.GetSection(SectionName);
            if (section is null || !section.Exists())
                return;
            var asked = ConnectKeys.Select(section.GetSection)
                .Concat(section.GetSection("Providers").GetChildren()
                    .SelectMany(p => new[] { p.GetSection("OAuth:AuthorizeUrl"), p.GetSection("Credentials") }))
                .FirstOrDefault(s => s.Exists());
            if (asked is not null)
                throw Invalid($"{asked.Path} is set, but a host built with AddBifrostEndpoints does not serve the connect endpoints. " +
                              "Connect providers from a host built with AddBifrostQL and UseBifrostQL, or remove the connect settings here.");
        }

        /// <summary>The OAuth redirect URI of <paramref name="provider"/>.</summary>
        public string RedirectUri(string provider)
            => PublicBaseUrl!.ToString().TrimEnd('/') + PathPrefix + "/" + Uri.EscapeDataString(provider) + "/callback";

        internal static string? Value(IConfiguration section, string key)
            => string.IsNullOrWhiteSpace(section[key]) ? null : section[key]!.Trim();

        internal static string? Function(string? value, string name)
        {
            if (value is not null && !NamePattern.IsMatch(value))
                throw Invalid($"{name} '{value}' is not a function name (name or schema.name).");
            return value;
        }

        internal static string Column(string value, string name)
            => ColumnPattern.IsMatch(value) ? value : throw Invalid($"{name} '{value}' is not a column name.");

        /// <summary>An absolute https URL; http only for a loopback host (local fakes and tests).</summary>
        internal static Uri Url(string value, string name)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
                || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
                throw Invalid($"{name} must be an absolute https URL (http only for a loopback host), not '{value}'.");
            return uri;
        }

        internal static InvalidOperationException Invalid(string message) => new(message);
    }

    /// <summary>One provider's connect settings (<c>Connectors:Providers:&lt;name&gt;</c>).</summary>
    internal sealed class ProviderSettings
    {
        private ProviderSettings() { }

        public string Name { get; private init; } = null!;

        /// <summary>The OAuth2 authorization-code flow, or null for a provider connected by pasted credentials only.</summary>
        public OAuthSettings? OAuth { get; private init; }

        /// <summary>The columns <c>POST …/credentials</c> may write, each an encrypted, hidden column.</summary>
        public IReadOnlyList<string> Credentials { get; private init; } = Array.Empty<string>();

        /// <summary>The grant an account-scoped connection of this provider needs; null takes <see cref="ConnectorSettings.ConnectRequires"/>.</summary>
        public string? ConnectRequires { get; private init; }

        /// <summary>Which scopes may connect it: <c>account</c>, <c>person</c> or <c>any</c> (default).</summary>
        public string Scope { get; private init; } = "any";

        /// <summary>The function called after a connect; null takes <see cref="ConnectorSettings.OnConnectedFunction"/>.</summary>
        public string? OnConnectedFunction { get; private init; }

        /// <summary>Whether a connect flow can run: OAuth with every operator value, or a credentials list.</summary>
        public bool IsSetUp => OAuth is { IsSetUp: true } || Credentials.Count > 0;

        internal static ProviderSettings Parse(IConfigurationSection section)
        {
            var name = $"Connectors:Providers:{section.Key}";
            var scope = ConnectorSettings.Value(section, "Scope") ?? "any";
            if (scope is not ("account" or "person" or "any"))
                throw ConnectorSettings.Invalid($"{name}:Scope must be account, person or any, not '{scope}'.");
            var credentials = section.GetSection("Credentials").GetChildren()
                .Select(c => c.Value?.Trim())
                .Where(v => !string.IsNullOrEmpty(v))
                .Select(v => ConnectorSettings.Column(v!, $"{name}:Credentials"))
                .ToArray();
            foreach (var credential in credentials)
            {
                if (credential is "access_token" or "refresh_token" or "token_expires_at")
                    throw ConnectorSettings.Invalid($"{name}:Credentials may not name '{credential}': the OAuth flow writes it.");
            }
            var oauth = section.GetSection("OAuth");
            return new ProviderSettings
            {
                Name = section.Key,
                OAuth = oauth.Exists() ? OAuthSettings.Parse(oauth, section, $"{name}:OAuth") : null,
                Credentials = credentials,
                ConnectRequires = ConnectorSettings.Value(section, "ConnectRequires"),
                Scope = scope,
                OnConnectedFunction = ConnectorSettings.Function(ConnectorSettings.Value(section, "OnConnectedFunction"), $"{name}:OnConnectedFunction"),
            };
        }

        /// <summary>True when a connection of <paramref name="personScope"/> may be made.</summary>
        public bool Allows(bool personScope) => Scope == "any" || (Scope == "person") == personScope;
    }

    /// <summary>A provider's OAuth2 authorization-code settings.</summary>
    internal sealed class OAuthSettings
    {
        private OAuthSettings() { }

        public Uri? AuthorizeUrl { get; private init; }
        public Uri? TokenUrl { get; private init; }
        public string? ClientId { get; private init; }
        public string? ClientSecret { get; private init; }
        public string? Scopes { get; private init; }
        /// <summary>Dotted path of the account id in the token response (or the <see cref="AccountIdFrom"/> response).</summary>
        public string? AccountIdField { get; private init; }
        /// <summary>Dotted path of the account name.</summary>
        public string? AccountNameField { get; private init; }
        /// <summary>A callback query parameter carrying the account id (QuickBooks' <c>realmId</c>).</summary>
        public string? AccountIdParam { get; private init; }
        /// <summary>A URL read with the new access token to find the account (the first element when it answers an array).</summary>
        public Uri? AccountIdFrom { get; private init; }
        /// <summary>Extra authorize parameters (<c>access_type=offline</c>…).</summary>
        public IReadOnlyDictionary<string, string> Extra { get; private init; } = new Dictionary<string, string>();
        /// <summary>The RFC 7009 revocation endpoint, called on disconnect.</summary>
        public Uri? RevokeUrl { get; private init; }
        /// <summary>Send a PKCE S256 challenge with the authorize request.</summary>
        public bool Pkce { get; private init; }
        /// <summary>How the client authenticates at the token and revocation endpoints: <c>body</c> (default) or <c>basic</c>.</summary>
        public string ClientAuth { get; private init; } = "body";

        /// <summary>Every operator value is present, so the flow can run.</summary>
        public bool IsSetUp => AuthorizeUrl is not null && TokenUrl is not null
                               && !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);

        /// <summary>
        /// Parses <c>OAuth</c>. <c>TokenUrl</c>, <c>ClientId</c> and <c>ClientSecret</c> may sit on the
        /// provider itself instead, where the HTTP connector sink reads them to refresh a token, so one
        /// set of operator values serves both.
        /// </summary>
        internal static OAuthSettings Parse(IConfigurationSection section, IConfigurationSection provider, string name)
        {
            string? Value(string key) => ConnectorSettings.Value(section, key)
                ?? (key is "TokenUrl" or "ClientId" or "ClientSecret" ? ConnectorSettings.Value(provider, key) : null);
            Uri? Url(string key) => Value(key) is { } v ? ConnectorSettings.Url(v, $"{name}:{key}") : null;
            var clientAuth = ConnectorSettings.Value(section, "ClientAuth") ?? "body";
            if (clientAuth is not ("body" or "basic"))
                throw ConnectorSettings.Invalid($"{name}:ClientAuth must be body or basic, not '{clientAuth}'.");
            return new OAuthSettings
            {
                AuthorizeUrl = Url("AuthorizeUrl"),
                TokenUrl = Url("TokenUrl"),
                ClientId = Value("ClientId"),
                ClientSecret = Value("ClientSecret"),
                Scopes = ConnectorSettings.Value(section, "Scopes"),
                AccountIdField = ConnectorSettings.Value(section, "AccountIdField"),
                AccountNameField = ConnectorSettings.Value(section, "AccountNameField"),
                AccountIdParam = ConnectorSettings.Value(section, "AccountIdParam"),
                AccountIdFrom = Url("AccountIdFrom"),
                Extra = section.GetSection("Extra").GetChildren()
                    .Where(c => c.Value is not null)
                    .ToDictionary(c => c.Key, c => c.Value!, StringComparer.Ordinal),
                RevokeUrl = Url("RevokeUrl"),
                Pkce = section.GetValue("Pkce", false),
                ClientAuth = clientAuth,
            };
        }
    }
}
