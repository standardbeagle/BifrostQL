using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BifrostQL.Core.Crypto;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Connectors;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Core.Modules.Cdc
{
    /// <summary>
    /// The HTTP connector sink (<c>Cdc:Http</c>): an outbox row whose aggregate starts with the
    /// configured prefix is an HTTP request, sent with a connection's or a provider's credentials,
    /// whose final outcome a SQL function applies. A SQL trigger or job asks a provider for
    /// something by inserting one row; no application code sits between the database and the
    /// provider.
    /// <para><b>The payload</b> is the request: <c>{request_id, connection_id?, provider?, request:
    /// {method, path | url, query?, headers?, body?, body_format: json|form|xml|none}, sign?:
    /// {scheme: hmac-sha256, header, secret, timestamp}}</c>.</para>
    /// <list type="bullet">
    ///   <item><description>With <c>connection_id</c>, the row of <c>Connectors:ConnectionsTable</c> names
    ///   the provider; the URL is its <c>BaseUrl</c> + <c>path</c> and the credentials are the row's
    ///   and the provider's, by <c>Auth</c>. An absolute <c>url</c> is refused.</description></item>
    ///   <item><description>With <c>provider</c> and no connection, an installation-level provider:
    ///   <c>BaseUrl</c> + <c>path</c>, credentials from configuration only.</description></item>
    ///   <item><description>With neither, an absolute <c>url</c>: https only (loopback http in
    ///   Development), on <c>AllowedHosts</c> when set, and never to a private or loopback address
    ///   unless <c>AllowPrivateNetworks</c> (the host enforces that at connect).</description></item>
    /// </list>
    /// <para><b>Outcome.</b> 2xx is delivered. 408, 429 and 5xx, a timeout and a network failure
    /// are transient: the dispatcher retries with back-off, honouring <c>Retry-After</c>. A 401 on
    /// an OAuth or client-credentials request refreshes the token once and retries; a 401 after
    /// that, and every other status, is final. Redirects are not followed. On the final outcome the
    /// dispatcher calls <c>ResultFunction(payload jsonb, status int, headers jsonb, body text)</c>
    /// (status 0 for a network failure, body capped at 1 MiB) in the transaction that stamps the row,
    /// as the system, with the transaction setting <c>bifrost.tenant</c> set to the row's tenant.</para>
    /// <para><b>Hygiene.</b> Log lines carry the event id, provider, operation (the aggregate after
    /// the prefix) and status; never a credential, a header value, a URL's query or a body.</para>
    /// </summary>
    public sealed class HttpConnectorSink : IOutcomeEventSink
    {
        /// <summary>The <c>IHttpClientFactory</c> client for configured providers (their own hosts).</summary>
        public const string ProviderClientName = "BifrostQL.Cdc.Http.Provider";

        /// <summary>The <c>IHttpClientFactory</c> client for absolute URLs; the host guards its connections.</summary>
        public const string UrlClientName = "BifrostQL.Cdc.Http.Url";

        /// <summary>The transaction setting the result function can read the row's tenant from.</summary>
        public const string TenantSetting = "bifrost.tenant";

        // Headers a request may not set: the transport owns them, and the sink owns authentication.
        private static readonly HashSet<string> TransportHeaders = new(StringComparer.OrdinalIgnoreCase)
        {
            "Host", "Content-Length", "Transfer-Encoding", "Connection", "Upgrade", "Keep-Alive", "TE", "Trailer",
            "Proxy-Authorization", "Proxy-Connection",
        };

        private static readonly TimeSpan TokenSkew = TimeSpan.FromSeconds(30);

        private readonly HttpClient _providerClient;
        private readonly HttpClient _urlClient;
        private readonly HttpSinkSettings _settings;
        private readonly ConnectorSettings? _connectors;
        private readonly Func<EnvelopeKeyManager?> _keys;
        private readonly TimeProvider _time;
        private readonly ILogger? _logger;
        private readonly ConcurrentDictionary<string, (string Token, DateTimeOffset ExpiresAt)> _tokenCache = new(StringComparer.Ordinal);

        /// <param name="providerClient">Sends to configured providers; must not follow redirects.</param>
        /// <param name="urlClient">Sends to absolute URLs; must not follow redirects, and should refuse
        /// private addresses at connect (<see cref="OutboundAddressGuard"/>).</param>
        /// <param name="settings">The parsed <c>Cdc:Http</c> section.</param>
        /// <param name="connectors">The parsed <c>Connectors</c> section, or null.</param>
        /// <param name="keys">The field-encryption key manager, for encrypted connection columns.</param>
        /// <param name="time">The clock token expiry is judged by.</param>
        /// <param name="logger">Optional logger.</param>
        public HttpConnectorSink(HttpClient providerClient, HttpClient urlClient, HttpSinkSettings settings,
            ConnectorSettings? connectors, Func<EnvelopeKeyManager?>? keys = null, TimeProvider? time = null, ILogger? logger = null)
        {
            _providerClient = providerClient ?? throw new ArgumentNullException(nameof(providerClient));
            _urlClient = urlClient ?? throw new ArgumentNullException(nameof(urlClient));
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _connectors = connectors;
            _keys = keys ?? (() => null);
            _time = time ?? TimeProvider.System;
            _logger = logger;
        }

        /// <inheritdoc />
        /// <remarks>This sink needs the endpoint's model and connection: the dispatcher calls the
        /// <see cref="IOutcomeEventSink"/> overload. Called directly, it reports a transient failure.</remarks>
        public ValueTask<EventDeliveryResult> DeliverAsync(JsonObject envelope, string idempotencyKey, CancellationToken cancellationToken)
        {
            _logger?.LogError("CDC HTTP sink event {Id} was delivered without the dispatcher's context; will retry.", idempotencyKey);
            return ValueTask.FromResult(EventDeliveryResult.TransientFailure);
        }

        /// <inheritdoc />
        public async ValueTask<EventDelivery> DeliverAsync(
            JsonObject envelope, string idempotencyKey, EventDeliveryContext context, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(envelope);
            ArgumentNullException.ThrowIfNull(context);
            var aggregate = envelope["source"]?.GetValue<string>() ?? "";
            var op = aggregate.StartsWith(_settings.AggregatePrefix, StringComparison.Ordinal)
                ? aggregate[_settings.AggregatePrefix.Length..]
                : aggregate;
            var payload = envelope["data"] as JsonObject;
            var tenant = envelope[CloudEventEnvelope.TenantExtensionAttribute]?.GetValue<string>();

            Outcome outcome;
            string providerName = "url";
            try
            {
                (outcome, providerName) = await SendAsync(payload, idempotencyKey, context, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (RequestRefused refused)
            {
                _logger?.LogWarning("CDC HTTP request {Id} ({Op}) refused before sending: {Reason}.", idempotencyKey, op, refused.Message);
                outcome = Outcome.Refused(refused.Message);
            }

            _logger?.LogInformation(
                "CDC HTTP request {Id}: provider={Provider} op={Op} status={Status} result={Result}.",
                idempotencyKey, providerName, op, outcome.Status, outcome.Result);

            var payloadText = payload?.ToJsonString() ?? "null";
            var settings = _settings;
            return new EventDelivery(outcome.Result)
            {
                RetryAfter = outcome.RetryAfter,
                Complete = (connection, transaction, ct) => CallResultFunctionAsync(
                    connection, transaction, context.ConnectionFactory.Dialect, settings, payloadText, outcome, tenant, ct),
            };
        }

        // ---- sending -------------------------------------------------------------------------

        private async Task<(Outcome Outcome, string Provider)> SendAsync(
            JsonObject? payload, string idempotencyKey, EventDeliveryContext context, CancellationToken ct)
        {
            if (payload is null)
                throw new RequestRefused("the payload is not a JSON object");
            if (payload["request"] is not JsonObject request)
                throw new RequestRefused("the payload has no 'request' object");

            var connectionId = Text(payload, "connection_id");
            var providerKey = Text(payload, "provider");
            var path = Text(request, "path");
            var url = Text(request, "url");

            ConnectorProvider? provider = null;
            ConnectionCredentials? connection = null;
            ConnectionStore? store = null;
            Uri target;
            if (connectionId is not null)
            {
                if (url is not null)
                    throw new RequestRefused("an absolute 'url' is refused on a request with a connection_id; use 'path'");
                var table = _connectors?.ConnectionsTable
                    ?? throw new RequestRefused("a connection_id needs Connectors:ConnectionsTable");
                store = ConnectionStore.For(context.Model, context.ConnectionFactory, table, _keys());
                connection = await store.ReadAsync(connectionId, ct)
                    ?? throw new RequestRefused("the connection_id names no connection row");
                provider = Provider(connection.Provider ?? providerKey);
                target = Under(provider, path);
            }
            else if (providerKey is not null)
            {
                if (url is not null)
                    throw new RequestRefused("an absolute 'url' is refused on a request to a configured provider; use 'path'");
                provider = Provider(providerKey);
                target = Under(provider, path);
            }
            else
            {
                if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var absolute))
                    throw new RequestRefused("a request with no connection_id or provider needs an absolute 'url'");
                var loopbackHttp = absolute.Scheme == Uri.UriSchemeHttp && absolute.IsLoopback && _settings.AllowLoopbackUrls;
                if (absolute.Scheme != Uri.UriSchemeHttps && !loopbackHttp)
                    throw new RequestRefused("an absolute 'url' must use https");
                if (!string.IsNullOrEmpty(absolute.UserInfo))
                    throw new RequestRefused("an absolute 'url' may not carry credentials");
                if (!_settings.IsHostAllowed(absolute.IdnHost))
                    throw new RequestRefused("the url's host is not on Cdc:Http:AllowedHosts");
                target = absolute;
            }
            target = WithQuery(target, request["query"]);

            var method = new HttpMethod((Text(request, "method") ?? "GET").ToUpperInvariant());
            var (bodyBytes, contentType) = Body(request);
            var signature = Signature(payload["sign"], bodyBytes);
            var client = provider is null ? _urlClient : _providerClient;
            var providerName = provider?.Name ?? "url";

            var auth = new AuthState();
            var retriedAuth = false;
            while (true)
            {
                string? bearer;
                try
                {
                    bearer = await BearerAsync(provider, connection, connectionId, store, auth, refresh: retriedAuth, ct);
                }
                catch (TokenFailure failure)
                {
                    return (failure.Outcome, providerName);
                }

                using var message = new HttpRequestMessage(method, target);
                ApplyHeaders(message, request["headers"], provider, connection, bearer is not null || provider?.Auth == ConnectorAuthMode.PlatformBearer);
                if (bearer is not null)
                    message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                if (bodyBytes is not null)
                {
                    message.Content = new ByteArrayContent(bodyBytes);
                    var explicitType = HeaderText(request["headers"], "Content-Type");
                    if (!MediaTypeHeaderValue.TryParse(explicitType ?? contentType, out var mediaType))
                        throw new RequestRefused("the request's Content-Type is not a media type");
                    message.Content.Headers.ContentType = mediaType;
                }
                if (signature is { } sign)
                    message.Headers.TryAddWithoutValidation(sign.Header, sign.Value);

                var outcome = await ExchangeAsync(client, message, ct);
                var refreshable = provider is not null && connectionId is not null && provider.Auth == ConnectorAuthMode.OAuth2
                                  || provider?.Auth == ConnectorAuthMode.ClientCredentials;
                // One refresh per delivery: a 401 after the token was refreshed (for expiry or for a
                // 401) is final.
                if (outcome.Status == 401 && refreshable && !retriedAuth && !auth.Refreshed)
                {
                    retriedAuth = true;
                    continue;
                }
                return (outcome, providerName);
            }
        }

        private async Task<Outcome> ExchangeAsync(HttpClient client, HttpRequestMessage message, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_settings.Timeout);
            try
            {
                using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                var status = (int)response.StatusCode;
                var headers = new JsonObject();
                foreach (var header in response.Headers.Concat(response.Content.Headers))
                    headers[header.Key.ToLowerInvariant()] = string.Join(", ", header.Value);
                var body = await ReadCappedAsync(response.Content, timeout.Token);
                var result = status is >= 200 and < 300
                    ? EventDeliveryResult.Delivered
                    : status is 408 or 429 or >= 500
                        ? EventDeliveryResult.TransientFailure
                        : EventDeliveryResult.PermanentFailure;
                return new Outcome(result, status, headers, body, RetryAfterOf(response));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
            {
                // A timeout or a network failure (a refused private address included): status 0.
                _logger?.LogWarning("CDC HTTP send failed ({Error}); will retry.", ex.GetType().Name);
                return new Outcome(EventDeliveryResult.TransientFailure, 0, new JsonObject(), "", null);
            }
        }

        // ---- credentials ---------------------------------------------------------------------

        private async Task<string?> BearerAsync(ConnectorProvider? provider, ConnectionCredentials? connection,
            string? connectionId, ConnectionStore? store, AuthState auth, bool refresh, CancellationToken ct)
        {
            if (provider is null)
                return null;
            switch (provider.Auth)
            {
                case ConnectorAuthMode.None:
                    return null;
                case ConnectorAuthMode.PlatformBearer:
                    return provider.ApiKey;
                case ConnectorAuthMode.Credentials:
                    if (connection?.ApiKey is null)
                        throw new TokenFailure(Outcome.Unauthorized("the connection holds no api_key"));
                    return connection.ApiKey;
                case ConnectorAuthMode.ClientCredentials:
                    return await ClientCredentialsTokenAsync(provider, connection, connectionId, refresh, ct);
                case ConnectorAuthMode.OAuth2:
                    if (connection is null || connectionId is null || store is null)
                        throw new TokenFailure(Outcome.Unauthorized("oauth2 needs a connection_id"));
                    var now = _time.GetUtcNow();
                    var expired = connection.TokenExpiresAt is { } at && at - TokenSkew <= now;
                    if (!refresh && !expired && connection.AccessToken is not null)
                        return connection.AccessToken;
                    auth.Refreshed = true;
                    return await RefreshAsync(provider, connection, connectionId, store, ct);
                default:
                    return null;
            }
        }

        private async Task<string> RefreshAsync(ConnectorProvider provider, ConnectionCredentials connection,
            string connectionId, ConnectionStore store, CancellationToken ct)
        {
            if (connection.RefreshToken is null)
                throw new TokenFailure(Outcome.Unauthorized("the connection holds no refresh token"));
            var token = await TokenRequestAsync(provider.TokenUrl!, new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = connection.RefreshToken,
            }, provider.ClientId!, provider.ClientSecret!, provider.ClientAuth, ct);
            if (await store.WriteTokensAsync(connectionId, connection, token.AccessToken, token.RefreshToken, token.ExpiresAt, ct))
            {
                _logger?.LogInformation("CDC HTTP sink refreshed the access token of a {Provider} connection.", provider.Name);
                return token.AccessToken;
            }
            // The row changed while the provider answered: disconnected (its secrets cleared),
            // connected again, or refreshed by another delivery. The token just issued is not stored
            // and not used; the request goes out with what the row holds now, or not at all.
            _logger?.LogInformation("CDC HTTP sink discarded a refreshed {Provider} token: the connection changed during the refresh.", provider.Name);
            var now = await store.ReadAsync(connectionId, ct);
            return now?.AccessToken
                ?? throw new TokenFailure(Outcome.Unauthorized("the connection was disconnected during the token refresh"));
        }

        private async Task<string> ClientCredentialsTokenAsync(ConnectorProvider provider, ConnectionCredentials? connection,
            string? connectionId, bool refresh, CancellationToken ct)
        {
            // The credentials are read before the cache, and the cache is keyed by them: a token
            // cached for a connection's credentials is never served once a disconnect cleared them
            // or a reconnect replaced them.
            var clientId = connection is null ? provider.ClientId : connection.ApiKey;
            var clientSecret = connection is null ? provider.ClientSecret : connection.ApiSecret;
            if (clientId is null || clientSecret is null)
                throw new TokenFailure(Outcome.Unauthorized("no client credentials are configured"));
            var key = (connectionId is null ? "provider:" + provider.Name : "connection:" + provider.Name + ":" + connectionId)
                      + ":" + CredentialsFingerprint(clientId, clientSecret);
            var now = _time.GetUtcNow();
            if (!refresh && _tokenCache.TryGetValue(key, out var cached) && cached.ExpiresAt > now)
                return cached.Token;
            _tokenCache.TryRemove(key, out _);
            var token = await TokenRequestAsync(provider.TokenEndpoint!, new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
            }, clientId, clientSecret, provider.ClientAuth, ct);
            var expiresAt = (token.ExpiresAt ?? now.AddMinutes(5)) - TokenSkew;
            _tokenCache[key] = (token.AccessToken, expiresAt);
            return token.AccessToken;
        }

        // A one-way digest of the client credentials, so the cache key holds no secret.
        private static string CredentialsFingerprint(string clientId, string clientSecret)
            => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(clientId + "\0" + clientSecret)));

        private async Task<TokenResponse> TokenRequestAsync(Uri endpoint, Dictionary<string, string> form,
            string clientId, string clientSecret, string clientAuth, CancellationToken ct)
        {
            if (clientAuth == "basic")
            {
                // RFC 6749 section 2.3.1: each part form-encoded before the base64.
                var pair = Uri.EscapeDataString(clientId) + ":" + Uri.EscapeDataString(clientSecret);
                using var basic = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new FormUrlEncodedContent(form) };
                basic.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(pair)));
                return await TokenSendAsync(basic, ct);
            }
            form["client_id"] = clientId;
            form["client_secret"] = clientSecret;
            using var message = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new FormUrlEncodedContent(form) };
            return await TokenSendAsync(message, ct);
        }

        private async Task<TokenResponse> TokenSendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_settings.Timeout);
            HttpResponseMessage response;
            try
            {
                response = await _providerClient.SendAsync(message, timeout.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
            {
                _logger?.LogWarning("CDC HTTP sink token request failed ({Error}); will retry.", ex.GetType().Name);
                throw new TokenFailure(new Outcome(EventDeliveryResult.TransientFailure, 0, new JsonObject(), "", null));
            }
            using (response)
            {
                var status = (int)response.StatusCode;
                if (status is 408 or 429 or >= 500)
                {
                    _logger?.LogWarning("CDC HTTP sink token endpoint answered {Status}; will retry.", status);
                    throw new TokenFailure(new Outcome(EventDeliveryResult.TransientFailure, 0, new JsonObject(), "", RetryAfterOf(response)));
                }
                if (status is < 200 or >= 300)
                {
                    // The provider refused the grant (revoked, expired refresh token, bad client):
                    // final, and the result function sees a 401. Its body is not read onto a log.
                    _logger?.LogWarning("CDC HTTP sink token endpoint refused the grant with {Status}.", status);
                    throw new TokenFailure(Outcome.Unauthorized("the token endpoint refused the grant"));
                }
                var text = await ReadCappedAsync(response.Content, timeout.Token);
                try
                {
                    using var document = JsonDocument.Parse(text);
                    var root = document.RootElement;
                    var access = root.TryGetProperty("access_token", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
                    if (string.IsNullOrEmpty(access))
                        throw new TokenFailure(Outcome.Unauthorized("the token response holds no access_token"));
                    var rotated = root.TryGetProperty("refresh_token", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
                    DateTimeOffset? expires = root.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var seconds)
                        ? _time.GetUtcNow().AddSeconds(seconds)
                        : null;
                    return new TokenResponse(access!, rotated, expires);
                }
                catch (JsonException)
                {
                    throw new TokenFailure(Outcome.Unauthorized("the token response is not JSON"));
                }
            }
        }

        // ---- request shaping -----------------------------------------------------------------

        private ConnectorProvider Provider(string? name)
        {
            if (name is null)
                throw new RequestRefused("the request names no provider");
            if (_connectors is null || !_connectors.Providers.TryGetValue(name, out var provider))
                throw new RequestRefused($"provider '{name}' is not configured under Connectors:Providers");
            return provider;
        }

        private static Uri Under(ConnectorProvider provider, string? path)
        {
            if (path is null)
                throw new RequestRefused("a request to a provider needs a 'path'");
            if (provider.BaseUrl is null)
                throw new RequestRefused($"provider '{provider.Name}' has no BaseUrl to send requests to");
            return ConnectorUrls.Resolve(provider.BaseUrl, path)
                   ?? throw new RequestRefused("the 'path' is not a relative path under the provider's BaseUrl");
        }

        private static Uri WithQuery(Uri target, JsonNode? query)
        {
            if (query is null)
                return target;
            if (query is not JsonObject values)
                throw new RequestRefused("'query' must be an object");
            var builder = new StringBuilder(target.Query.Length > 1 ? target.Query[1..] : "");
            foreach (var (name, value) in values)
            {
                if (value is null)
                    continue;
                foreach (var item in value is JsonArray array ? array.Where(i => i is not null).Select(i => i!) : new[] { value })
                {
                    if (builder.Length > 0)
                        builder.Append('&');
                    builder.Append(Uri.EscapeDataString(name)).Append('=').Append(Uri.EscapeDataString(Scalar(item)));
                }
            }
            return new UriBuilder(target) { Query = builder.ToString() }.Uri;
        }

        private static (byte[]? Body, string? ContentType) Body(JsonObject request)
        {
            var format = (Text(request, "body_format") ?? (request["body"] is null ? "none" : "json")).ToLowerInvariant();
            var body = request["body"];
            switch (format)
            {
                case "none":
                    return (null, null);
                case "json":
                    return (Encoding.UTF8.GetBytes(body?.ToJsonString() ?? "null"), "application/json");
                case "form":
                    if (body is not JsonObject fields)
                        throw new RequestRefused("a 'form' body must be an object");
                    var pairs = fields.Where(f => f.Value is not null)
                        .Select(f => Uri.EscapeDataString(f.Key) + "=" + Uri.EscapeDataString(Scalar(f.Value!)));
                    return (Encoding.UTF8.GetBytes(string.Join("&", pairs)), "application/x-www-form-urlencoded");
                case "xml":
                    if (body is not JsonValue xml || !xml.TryGetValue<string>(out var text))
                        throw new RequestRefused("an 'xml' body must be a string");
                    return (Encoding.UTF8.GetBytes(text), "application/xml");
                default:
                    throw new RequestRefused("'body_format' must be json, form, xml or none");
            }
        }

        private (string Header, string Value)? Signature(JsonNode? sign, byte[]? body)
        {
            if (sign is null)
                return null;
            if (sign is not JsonObject spec)
                throw new RequestRefused("'sign' must be an object");
            var scheme = Text(spec, "scheme") ?? HttpRequestSigner.SchemeHmacSha256;
            if (!string.Equals(scheme, HttpRequestSigner.SchemeHmacSha256, StringComparison.OrdinalIgnoreCase))
                throw new RequestRefused("'sign.scheme' must be hmac-sha256");
            var header = Text(spec, "header");
            var secret = Text(spec, "secret");
            if (header is null || secret is null || TransportHeaders.Contains(header) || IsAuthorization(header))
                throw new RequestRefused("'sign' needs a 'header' it may set and a 'secret'");
            var timestamp = spec["timestamp"] is not JsonValue t || !t.TryGetValue<bool>(out var flag) || flag;
            long? unix = timestamp ? _time.GetUtcNow().ToUnixTimeSeconds() : null;
            return (header, HttpRequestSigner.Sign(body ?? Array.Empty<byte>(), secret, unix));
        }

        private static void ApplyHeaders(HttpRequestMessage message, JsonNode? headers, ConnectorProvider? provider,
            ConnectionCredentials? connection, bool authenticated)
        {
            if (headers is not null)
            {
                if (headers is not JsonObject values)
                    throw new RequestRefused("'headers' must be an object");
                foreach (var (name, value) in values)
                {
                    if (value is null || string.Equals(name, "Content-Type", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (TransportHeaders.Contains(name))
                        throw new RequestRefused($"the request may not set the '{name}' header");
                    if (authenticated && IsAuthorization(name))
                        throw new RequestRefused("the request may not set 'Authorization' when the sink authenticates it");
                    if (provider is not null && (string.Equals(name, provider.AccountHeader, StringComparison.OrdinalIgnoreCase)
                                                 || string.Equals(name, provider.TenantHeader, StringComparison.OrdinalIgnoreCase)))
                        throw new RequestRefused($"the request may not set the provider's '{name}' header");
                    if (!message.Headers.TryAddWithoutValidation(name, Scalar(value)))
                        throw new RequestRefused($"'{name}' is not a request header");
                }
            }
            if (provider is null)
                return;
            var account = connection?.ExternalAccountId;
            if (provider.Auth == ConnectorAuthMode.PlatformBearer && provider.AccountHeader is not null && account is not null)
                message.Headers.TryAddWithoutValidation(provider.AccountHeader, account);
            if (provider.TenantHeader is not null && account is not null)
                message.Headers.TryAddWithoutValidation(provider.TenantHeader, account);
        }

        private static bool IsAuthorization(string name) => string.Equals(name, "Authorization", StringComparison.OrdinalIgnoreCase);

        private static string? HeaderText(JsonNode? headers, string name)
            => headers is JsonObject values
                ? values.FirstOrDefault(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase)).Value is { } v ? Scalar(v) : null
                : null;

        private static string? Text(JsonObject source, string name)
            => source[name] is JsonValue value
                ? value.TryGetValue<string>(out var text) ? (string.IsNullOrWhiteSpace(text) ? null : text) : value.ToJsonString()
                : null;

        private static string Scalar(JsonNode node)
            => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : node.ToJsonString();

        private static TimeSpan? RetryAfterOf(HttpResponseMessage response)
        {
            var retry = response.Headers.RetryAfter;
            if (retry?.Delta is { } delta)
                return delta;
            if (retry?.Date is { } date)
            {
                var wait = date - DateTimeOffset.UtcNow;
                return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
            }
            return null;
        }

        private static async Task<string> ReadCappedAsync(HttpContent content, CancellationToken ct)
        {
            await using var stream = await content.ReadAsStreamAsync(ct);
            using var copy = new MemoryStream();
            var buffer = new byte[16 * 1024];
            while (copy.Length < HttpSinkSettings.MaxResponseBytes)
            {
                var want = (int)Math.Min(buffer.Length, HttpSinkSettings.MaxResponseBytes - copy.Length);
                var read = await stream.ReadAsync(buffer.AsMemory(0, want), ct);
                if (read == 0)
                    break;
                copy.Write(buffer, 0, read);
            }
            // Cut at the cap; a split multi-byte character decodes as a replacement character.
            return Encoding.UTF8.GetString(copy.GetBuffer(), 0, (int)copy.Length);
        }

        // ---- the result function ------------------------------------------------------------

        internal static async Task CallResultFunctionAsync(DbConnection connection, DbTransaction transaction,
            BifrostQL.Core.QueryModel.ISqlDialect dialect, HttpSinkSettings settings, string payload, Outcome outcome,
            string? tenant, CancellationToken ct)
        {
            var prefix = dialect.ParameterPrefix;
            if (dialect.TransactionSettingStatement is { } setting)
            {
                await using var set = connection.CreateCommand();
                set.Transaction = transaction;
                set.CommandText = setting;
                Add(set, prefix + "setting_name", TenantSetting);
                Add(set, prefix + "setting_value", tenant ?? "");
                await set.ExecuteNonQueryAsync(ct);
            }
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                $"SELECT {dialect.TableReference(settings.ResultFunctionSchema, settings.ResultFunctionName)}(" +
                $"{dialect.CastParameterReference(prefix + "payload", "jsonb")}, {prefix}status, " +
                $"{dialect.CastParameterReference(prefix + "headers", "jsonb")}, {prefix}body)";
            Add(command, prefix + "payload", payload);
            var status = command.CreateParameter();
            status.ParameterName = prefix + "status";
            status.DbType = DbType.Int32;
            status.Value = outcome.Status;
            command.Parameters.Add(status);
            Add(command, prefix + "headers", outcome.Headers.ToJsonString());
            Add(command, prefix + "body", outcome.Body);
            await command.ExecuteNonQueryAsync(ct);
        }

        private static void Add(DbCommand command, string name, string value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.DbType = DbType.String;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        // ---- types ---------------------------------------------------------------------------

        internal sealed record Outcome(EventDeliveryResult Result, int Status, JsonObject Headers, string Body, TimeSpan? RetryAfter)
        {
            // A request the sink would not send: final, status 0, the reason as the body so the
            // result function can record it. The reason names no value from the payload.
            public static Outcome Refused(string reason)
                => new(EventDeliveryResult.PermanentFailure, 0, new JsonObject(),
                    new JsonObject { ["error"] = "request_refused", ["reason"] = reason }.ToJsonString(), null);

            // Credentials the sink could not obtain or that the provider refused: final 401.
            public static Outcome Unauthorized(string reason)
                => new(EventDeliveryResult.PermanentFailure, 401, new JsonObject(),
                    new JsonObject { ["error"] = "unauthorized", ["reason"] = reason }.ToJsonString(), null);
        }

        private sealed class AuthState
        {
            public bool Refreshed { get; set; }
        }

        private sealed record TokenResponse(string AccessToken, string? RefreshToken, DateTimeOffset? ExpiresAt);

        private sealed class RequestRefused(string message) : Exception(message);

        private sealed class TokenFailure(Outcome outcome) : Exception("token failure")
        {
            public Outcome Outcome { get; } = outcome;
        }
    }
}
