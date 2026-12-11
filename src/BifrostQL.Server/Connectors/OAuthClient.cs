using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace BifrostQL.Server.Connectors
{
    /// <summary>What a token exchange returned.</summary>
    internal sealed record OAuthTokens(
        string AccessToken, string? RefreshToken, DateTimeOffset? ExpiresAt, JsonElement Response);

    /// <summary>
    /// The provider side of the connect flow: the authorization-code exchange, the account lookup
    /// and RFC 7009 revocation. Logs and errors carry the provider and the HTTP status only, never a
    /// code, a token, a client secret or a response body.
    /// </summary>
    internal sealed class OAuthClient
    {
        /// <summary>The <c>IHttpClientFactory</c> client name.</summary>
        public const string HttpClientName = "BifrostQL.Connectors";

        /// <summary>The largest provider response read.</summary>
        internal const int MaxResponseBytes = 1024 * 1024;

        private readonly HttpClient _http;

        public OAuthClient(HttpClient http) => _http = http;

        /// <summary>Exchanges <paramref name="code"/>; null with a log-safe reason when the provider refused.</summary>
        public async Task<(OAuthTokens? Tokens, string? Failure)> ExchangeAsync(
            ProviderSettings provider, string code, string redirectUri, string? verifier, DateTimeOffset now, CancellationToken ct)
        {
            var oauth = provider.OAuth!;
            var form = new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = redirectUri,
            };
            if (verifier is not null)
                form["code_verifier"] = verifier;
            using var request = new HttpRequestMessage(HttpMethod.Post, oauth.TokenUrl) { Content = Form(form, oauth) };
            Authenticate(request, oauth);
            using var response = await SendAsync(request, ct);
            if (response is null)
                return (null, "the token endpoint did not answer");
            if (!response.IsSuccessStatusCode)
                return (null, $"the token endpoint answered {(int)response.StatusCode}");
            var body = await ReadJsonAsync(response, ct);
            if (body is not { ValueKind: JsonValueKind.Object } json)
                return (null, "the token endpoint answered no JSON object");
            // Slack answers 200 with {"ok": false} on a refused exchange.
            if (json.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False)
                return (null, "the token endpoint refused the code");
            var access = Text(json, "access_token");
            if (string.IsNullOrEmpty(access))
                return (null, "the token response had no access_token");
            DateTimeOffset? expires = null;
            if (json.TryGetProperty("expires_in", out var expiresIn)
                && (expiresIn.ValueKind == JsonValueKind.Number ? expiresIn.TryGetInt64(out var seconds)
                    : long.TryParse(expiresIn.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out seconds))
                && seconds > 0)
                expires = now.AddSeconds(seconds);
            return (new OAuthTokens(access, Text(json, "refresh_token"), expires, json), null);
        }

        /// <summary>The JSON <paramref name="url"/> answers when read with <paramref name="accessToken"/>, or null.</summary>
        public async Task<JsonElement?> ReadAccountAsync(Uri url, string accessToken, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await SendAsync(request, ct);
            if (response is null || !response.IsSuccessStatusCode)
                return null;
            var json = await ReadJsonAsync(response, ct);
            if (json is { ValueKind: JsonValueKind.Array } array)
                return array.GetArrayLength() > 0 ? array[0] : null;
            return json;
        }

        /// <summary>Revokes <paramref name="token"/> at the provider's RevokeUrl; true when it answered 2xx.</summary>
        public async Task<bool> RevokeAsync(ProviderSettings provider, string token, string hint, CancellationToken ct)
        {
            var oauth = provider.OAuth!;
            using var request = new HttpRequestMessage(HttpMethod.Post, oauth.RevokeUrl)
            {
                Content = Form(new Dictionary<string, string> { ["token"] = token, ["token_type_hint"] = hint }, oauth),
            };
            Authenticate(request, oauth);
            using var response = await SendAsync(request, ct);
            return response is { IsSuccessStatusCode: true };
        }

        /// <summary>The text at a dotted <paramref name="path"/> of <paramref name="json"/> (a number reads as text), or null.</summary>
        internal static string? Path(JsonElement json, string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;
            var current = json;
            foreach (var segment in path.Split('.'))
            {
                if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
                    return null;
            }
            return current.ValueKind switch
            {
                JsonValueKind.String => current.GetString(),
                JsonValueKind.Number => current.GetRawText(),
                _ => null,
            };
        }

        private static string? Text(JsonElement json, string name)
            => json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        private static FormUrlEncodedContent Form(Dictionary<string, string> form, OAuthSettings oauth)
        {
            if (oauth.ClientAuth == "body")
            {
                form["client_id"] = oauth.ClientId!;
                form["client_secret"] = oauth.ClientSecret!;
            }
            return new FormUrlEncodedContent(form);
        }

        private static void Authenticate(HttpRequestMessage request, OAuthSettings oauth)
        {
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (oauth.ClientAuth == "basic")
            {
                // RFC 6749 §2.3.1: each part form-encoded before the base64.
                var pair = Uri.EscapeDataString(oauth.ClientId!) + ":" + Uri.EscapeDataString(oauth.ClientSecret!);
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(pair)));
            }
        }

        private async Task<HttpResponseMessage?> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            try
            {
                return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                return null;
            }
        }

        private static async Task<JsonElement?> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
        {
            if (response.Content.Headers.ContentLength is > MaxResponseBytes)
                return null;
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + read > MaxResponseBytes)
                    return null;
                buffer.Write(chunk, 0, read);
            }
            try
            {
                using var document = JsonDocument.Parse(buffer.ToArray());
                return document.RootElement.Clone();
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}
