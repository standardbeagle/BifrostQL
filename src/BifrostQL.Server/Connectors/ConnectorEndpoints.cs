using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server.Connectors
{
    /// <summary>
    /// The provider connect and disconnect endpoints under <see cref="ConnectorSettings.PathPrefix"/>
    /// (default <c>/connect</c>), every one for a signed-in session only (<see cref="SessionCaller"/>):
    /// <list type="bullet">
    ///   <item><c>GET /connect/providers</c>: the providers and whether each is set up.</item>
    ///   <item><c>GET /connect/&lt;provider&gt;/start?return=&lt;path&gt;[&amp;scope=person]</c>: makes or reuses the
    ///   connection row (<c>status = 'connecting'</c>) and redirects to the provider's consent page.</item>
    ///   <item><c>GET /connect/&lt;provider&gt;/callback</c>: checks <c>state</c>, exchanges the code, stores the
    ///   tokens sealed, and redirects to the return path with <c>?connected=</c> or <c>?error=</c>.</item>
    ///   <item><c>POST /connect/&lt;provider&gt;/credentials</c>: stores pasted credentials sealed.</item>
    ///   <item><c>POST /connect/&lt;connection id&gt;/disconnect</c>: revokes at the provider, clears every secret.</item>
    /// </list>
    /// No response and no log line carries a secret.
    /// </summary>
    internal static class ConnectorEndpoints
    {
        /// <summary>The cookie that binds a connect flow to the browser that started it.</summary>
        internal const string FlowCookie = "bifrost_connect";

        /// <summary>How long a started flow may take to come back.</summary>
        internal static readonly TimeSpan FlowLifetime = TimeSpan.FromMinutes(10);

        private const string StatePurpose = "BifrostQL.Connectors.State.v1";
        private const int MaxCredentialLength = 4096;
        private const int MaxBodyBytes = 16 * 1024;

        internal static void Map(IApplicationBuilder app, ConnectorSettings settings)
            => app.Map(settings.PathPrefix, branch => branch.Run(context => DispatchAsync(context, settings)));

        private static Task DispatchAsync(HttpContext context, ConnectorSettings settings)
        {
            context.Response.Headers.CacheControl = "no-store";
            var segments = (context.Request.Path.Value ?? "").Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            var get = HttpMethods.IsGet(context.Request.Method);
            var post = HttpMethods.IsPost(context.Request.Method);
            return segments switch
            {
                ["providers"] when get => ProvidersAsync(context, settings),
                [var provider, "start"] when get => StartAsync(context, settings, provider),
                [var provider, "callback"] when get => CallbackAsync(context, settings, provider),
                [var provider, "credentials"] when post => CredentialsAsync(context, settings, provider),
                [var id, "disconnect"] when post => DisconnectAsync(context, settings, id),
                [_, "start" or "callback"] or ["providers"] => Status(context, StatusCodes.Status405MethodNotAllowed),
                [_, "credentials" or "disconnect"] => Status(context, StatusCodes.Status405MethodNotAllowed),
                _ => Status(context, StatusCodes.Status404NotFound),
            };
        }

        private static Task Status(HttpContext context, int status)
        {
            context.Response.StatusCode = status;
            return Task.CompletedTask;
        }

        // ---- GET providers -----------------------------------------------------------------

        private static async Task ProvidersAsync(HttpContext context, ConnectorSettings settings)
        {
            if (await SessionCaller.RequireAsync(context, writes: false) is null)
                return;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(JsonSerializer.Serialize(settings.Providers.Values
                .OrderBy(p => p.Name, StringComparer.Ordinal)
                .Select(p => new Dictionary<string, object?>
                {
                    ["name"] = p.Name,
                    ["connect"] = p.OAuth is not null ? "oauth" : p.Credentials.Count > 0 ? "credentials" : "none",
                    ["credentials"] = p.Credentials,
                    ["scope"] = p.Scope,
                    ["set_up"] = p.IsSetUp,
                    ["message"] = p.IsSetUp ? null : NotSetUp,
                })), context.RequestAborted);
        }

        internal const string NotSetUp = "Not set up on this installation.";

        // ---- GET start ---------------------------------------------------------------------

        private static async Task StartAsync(HttpContext context, ConnectorSettings settings, string providerName)
        {
            // A cross-site page may not start a flow on the visitor's behalf.
            if (string.Equals(context.Request.Headers["Sec-Fetch-Site"].ToString(), "cross-site", StringComparison.OrdinalIgnoreCase))
            {
                await SessionCaller.WriteErrorAsync(context, StatusCodes.Status403Forbidden, "Start the connection from the app.", null);
                return;
            }
            var userContext = await SessionCaller.RequireAsync(context, writes: true);
            if (userContext is null)
                return;
            var returnPath = SafeReturn(context.Request.Query["return"].ToString());
            if (returnPath is null)
            {
                await SessionCaller.WriteErrorAsync(context, StatusCodes.Status400BadRequest,
                    "The return address must be a path in this app, such as /settings/integrations.", "VALIDATION_FAILED");
                return;
            }
            if (!settings.Providers.TryGetValue(providerName, out var provider) || provider.OAuth is null)
            {
                Redirect(context, returnPath, "error", "This provider cannot be connected here.");
                return;
            }
            if (!provider.OAuth.IsSetUp)
            {
                Redirect(context, returnPath, "error", NotSetUp);
                return;
            }
            var personScope = string.Equals(context.Request.Query["scope"].ToString(), "person", StringComparison.Ordinal);
            var refusal = Authorize(settings, provider, userContext, personScope, out var personId);
            if (refusal is not null)
            {
                Redirect(context, returnPath, "error", refusal);
                return;
            }

            var store = await StoreAsync(context, settings, provider.Name, s => s.TokenColumns());
            if (store is null)
            {
                Redirect(context, returnPath, "error", NotSetUp);
                return;
            }
            object id;
            try
            {
                id = await OpenRowAsync(store, userContext, provider.Name, personId, context.RequestAborted);
            }
            catch (AlreadyConnected)
            {
                Redirect(context, returnPath, "error", "This is already connected. Disconnect it first to connect another account.");
                return;
            }
            catch (BifrostExecutionError error)
            {
                Redirect(context, returnPath, "error", error.Message);
                return;
            }

            var nonce = Base64Url(RandomNumberGenerator.GetBytes(32));
            string? verifier = provider.OAuth.Pkce ? Base64Url(RandomNumberGenerator.GetBytes(32)) : null;
            var state = ProtectFlow(context, JsonSerializer.Serialize(new FlowState
            {
                Provider = provider.Name,
                Connection = Convert.ToString(id, CultureInfo.InvariantCulture)!,
                User = CallerId(userContext),
                Return = returnPath,
                Nonce = nonce,
                Verifier = verifier,
            }));
            context.Response.Cookies.Append(FlowCookie, nonce, new CookieOptions
            {
                HttpOnly = true,
                Secure = context.Request.IsHttps,
                SameSite = SameSiteMode.Lax,
                Path = FlowCookiePath(context, settings),
                MaxAge = FlowLifetime,
                IsEssential = true,
            });

            var query = new Dictionary<string, string?>
            {
                ["response_type"] = "code",
                ["client_id"] = provider.OAuth.ClientId,
                ["redirect_uri"] = settings.RedirectUri(provider.Name),
                ["state"] = state,
            };
            if (provider.OAuth.Scopes is not null)
                query["scope"] = provider.OAuth.Scopes;
            if (verifier is not null)
            {
                query["code_challenge"] = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
                query["code_challenge_method"] = "S256";
            }
            foreach (var (key, value) in provider.OAuth.Extra)
                query.TryAdd(key, value);
            context.Response.Redirect(Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(provider.OAuth.AuthorizeUrl!.ToString(), query));
        }

        private sealed class AlreadyConnected : Exception;

        // Inserts the caller's connection, or reuses it when it is not connected.
        private static async Task<object> OpenRowAsync(ConnectionStore store, IDictionary<string, object?> userContext,
            string provider, object? personId, CancellationToken ct)
        {
            var existing = await store.FindAsync(userContext, provider, personId, ct);
            if (existing is { Status: "connected" })
                throw new AlreadyConnected();
            if (existing is not null)
            {
                await store.UpdateAsync(userContext, existing.Id, new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["status"] = "connecting",
                    ["error"] = null,
                }, ct);
                return existing.Id;
            }
            var data = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["provider"] = provider,
                ["status"] = "connecting",
            };
            if (personId is not null)
                data["person_id"] = personId;
            return await store.InsertAsync(userContext, data, ct);
        }

        // ---- GET callback ------------------------------------------------------------------

        private static async Task CallbackAsync(HttpContext context, ConnectorSettings settings, string providerName)
        {
            var userContext = await SessionCaller.RequireAsync(context, writes: true);
            if (userContext is null)
                return;
            var logger = Logger(context);

            // The state is authenticated encryption with an expiry (Data Protection), bound to the
            // browser by the flow cookie and to the signed-in person. A forged, expired, replayed
            // (cookie already spent) or another person's state is refused before anything else.
            var cookie = context.Request.Cookies[FlowCookie];
            context.Response.Cookies.Delete(FlowCookie, new CookieOptions { Path = FlowCookiePath(context, settings) });
            FlowState? state = null;
            try
            {
                var raw = context.Request.Query["state"].ToString();
                if (raw.Length > 0)
                    state = JsonSerializer.Deserialize<FlowState>(UnprotectFlow(context, raw));
            }
            catch (CryptographicException)
            {
                state = null;
            }
            catch (JsonException)
            {
                state = null;
            }
            if (state is null || cookie is null
                || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(cookie), Encoding.ASCII.GetBytes(state.Nonce))
                || !string.Equals(state.User, CallerId(userContext), StringComparison.Ordinal)
                || !string.Equals(state.Provider, providerName, StringComparison.Ordinal)
                || SafeReturn(state.Return) is null
                || !settings.Providers.TryGetValue(providerName, out var provider) || provider.OAuth is not { IsSetUp: true })
            {
                logger?.LogInformation("Connect callback for provider {Provider} refused: the state did not verify.", LogSafe(providerName));
                await SessionCaller.WriteErrorAsync(context, StatusCodes.Status400BadRequest,
                    "This connection link has expired or was already used. Start the connection again.", null);
                return;
            }

            var store = await StoreAsync(context, settings, provider.Name);
            if (store is null)
            {
                Redirect(context, state.Return, "error", NotSetUp);
                return;
            }
            ConnectionRow? row;
            try
            {
                row = store.ParseId(state.Connection) is { } connectionId
                    ? await store.GetAsync(userContext, connectionId, context.RequestAborted)
                    : null;
            }
            catch (BifrostExecutionError error)
            {
                Redirect(context, state.Return, "error", error.Message);
                return;
            }
            var personScope = row?.PersonId is not null;
            if (row is null || !string.Equals(row.Provider, provider.Name, StringComparison.Ordinal) || row.Status != "connecting"
                || Authorize(settings, provider, userContext, personScope, out var personId) is not null
                || (personScope && !Auth.ApiTokens.ApiTokenAuthenticator.SamePerson(row.PersonId!, personId!)))
            {
                logger?.LogInformation("Connect callback for provider {Provider} refused: the connection is not the caller's or not connecting.", provider.Name);
                Redirect(context, state.Return, "error", "This connection was changed meanwhile. Start the connection again.");
                return;
            }

            var providerError = context.Request.Query["error"].ToString();
            var code = context.Request.Query["code"].ToString();
            if (providerError.Length > 0 || code.Length == 0)
            {
                var sentence = providerError == "access_denied"
                    ? "The connection was cancelled."
                    : "The provider did not complete the connection. Try again.";
                await FailAsync(store, userContext, row.Id, sentence, context.RequestAborted);
                Redirect(context, state.Return, "error", sentence);
                return;
            }

            var client = Client(context);
            var now = Clock(context).GetUtcNow();
            var (tokens, failure) = await client.ExchangeAsync(provider, code, settings.RedirectUri(provider.Name), state.Verifier, now, context.RequestAborted);
            if (tokens is null)
            {
                logger?.LogWarning("Connect callback for provider {Provider}: {Failure}.", provider.Name, failure);
                const string sentence = "The provider did not accept the connection. Try again.";
                await FailAsync(store, userContext, row.Id, sentence, context.RequestAborted);
                Redirect(context, state.Return, "error", sentence);
                return;
            }

            var oauth = provider.OAuth;
            var accountSource = oauth.AccountIdFrom is null
                ? tokens.Response
                : await client.ReadAccountAsync(oauth.AccountIdFrom, tokens.AccessToken, context.RequestAborted);
            var accountId = oauth.AccountIdParam is not null
                ? NullIfEmpty(context.Request.Query[oauth.AccountIdParam].ToString())
                : null;
            accountId ??= accountSource is { } a ? OAuthClient.Path(a, oauth.AccountIdField ?? "id") : null;
            var accountName = accountSource is { } n ? OAuthClient.Path(n, oauth.AccountNameField ?? "name") : null;

            var data = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["access_token"] = tokens.AccessToken,
                ["status"] = "connected",
                ["error"] = null,
                ["connected_at"] = now.UtcDateTime,
                ["external_account_id"] = accountId,
                ["external_account_name"] = accountName is { Length: > 200 } ? accountName[..200] : accountName,
            };
            if (store.Table.ColumnLookup.ContainsKey("refresh_token"))
                data["refresh_token"] = tokens.RefreshToken;
            if (store.Table.ColumnLookup.ContainsKey("token_expires_at"))
                data["token_expires_at"] = tokens.ExpiresAt?.UtcDateTime;
            // A disconnect may have landed while the exchange ran: then the new tokens are revoked,
            // never stored, and the row stays as the disconnect left it.
            ConnectionRow? current;
            try
            {
                current = await store.GetAsync(userContext, row.Id, context.RequestAborted);
            }
            catch (BifrostExecutionError error)
            {
                await RevokeNewAsync(context, client, provider, tokens);
                Redirect(context, state.Return, "error", error.Message);
                return;
            }
            if (current?.Status != "connecting")
            {
                await RevokeNewAsync(context, client, provider, tokens);
                Redirect(context, state.Return, "error", "This connection was changed meanwhile. Start the connection again.");
                return;
            }
            try
            {
                await store.UpdateAsync(userContext, row.Id, data, context.RequestAborted);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger?.LogWarning("Connect callback for provider {Provider}: the tokens could not be stored ({Reason}).", provider.Name, ReasonOf(error));
                // Nobody holds the new tokens, so they must not stay valid at the provider.
                await RevokeNewAsync(context, client, provider, tokens);
                const string sentence = "The connection could not be saved. Try again.";
                await FailAsync(store, userContext, row.Id, sentence, context.RequestAborted);
                Redirect(context, state.Return, "error", sentence);
                return;
            }

            var status = await OnConnectedAsync(context, store, settings, provider, userContext, row.Id);
            if (status.Error is not null)
                Redirect(context, state.Return, "error", status.Error);
            else
                Redirect(context, state.Return, "connected", provider.Name);
        }

        // Revokes tokens that were issued and will not be stored.
        private static async Task RevokeNewAsync(HttpContext context, OAuthClient client, ProviderSettings provider, OAuthTokens tokens)
        {
            if (provider.OAuth!.RevokeUrl is null)
                return;
            if (!await client.RevokeAsync(provider, tokens.RefreshToken ?? tokens.AccessToken,
                    tokens.RefreshToken is null ? "access_token" : "refresh_token", context.RequestAborted))
                Logger(context)?.LogWarning("Connect callback for provider {Provider}: the provider did not confirm the revocation of tokens that were not stored.", provider.Name);
        }

        // ---- POST credentials --------------------------------------------------------------

        private static async Task CredentialsAsync(HttpContext context, ConnectorSettings settings, string providerName)
        {
            var userContext = await SessionCaller.RequireAsync(context, writes: true);
            if (userContext is null)
                return;
            if (!settings.Providers.TryGetValue(providerName, out var provider) || provider.Credentials.Count == 0)
            {
                await SessionCaller.WriteErrorAsync(context, StatusCodes.Status404NotFound, "This provider does not take pasted credentials.", null);
                return;
            }

            var (fields, personScope, error) = await ReadCredentialsAsync(context, provider);
            if (error is not null)
            {
                await SessionCaller.WriteErrorAsync(context, StatusCodes.Status400BadRequest, error, "VALIDATION_FAILED");
                return;
            }
            var refusal = Authorize(settings, provider, userContext, personScope, out var personId);
            if (refusal is not null)
            {
                await SessionCaller.WriteErrorAsync(context, StatusCodes.Status403Forbidden, refusal, BifrostExecutionError.AccessDeniedCode);
                return;
            }

            var store = await StoreAsync(context, settings, provider.Name, _ => provider.Credentials);
            if (store is null)
            {
                await SessionCaller.WriteErrorAsync(context, StatusCodes.Status500InternalServerError, NotSetUp, null);
                return;
            }
            object id;
            try
            {
                id = await OpenRowAsync(store, userContext, provider.Name, personId, context.RequestAborted);
                var data = new Dictionary<string, object?>(fields!, StringComparer.OrdinalIgnoreCase)
                {
                    ["error"] = null,
                };
                var hasFunction = (provider.OnConnectedFunction ?? settings.OnConnectedFunction) is not null;
                if (!hasFunction)
                {
                    data["status"] = "connected";
                    data["connected_at"] = Clock(context).GetUtcNow().UtcDateTime;
                }
                await store.UpdateAsync(userContext, id, data, context.RequestAborted);
            }
            catch (AlreadyConnected)
            {
                await SessionCaller.WriteErrorAsync(context, StatusCodes.Status409Conflict,
                    "This is already connected. Disconnect it first to connect another account.", "CONFLICT");
                return;
            }
            catch (BifrostExecutionError failed)
            {
                await SessionCaller.WriteRefusalAsync(context, failed);
                return;
            }

            var status = await OnConnectedAsync(context, store, settings, provider, userContext, id);
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["id"] = Convert.ToString(id, CultureInfo.InvariantCulture),
                ["status"] = status.Status,
                ["error"] = status.Error,
            }), context.RequestAborted);
        }

        private static async Task<(Dictionary<string, object?>? Fields, bool PersonScope, string? Error)> ReadCredentialsAsync(
            HttpContext context, ProviderSettings provider)
        {
            JsonDocument document;
            try
            {
                var buffer = new byte[MaxBodyBytes + 1];
                var read = 0;
                int n;
                while (read < buffer.Length && (n = await context.Request.Body.ReadAsync(buffer.AsMemory(read), context.RequestAborted)) > 0)
                    read += n;
                if (read > MaxBodyBytes)
                    return (null, false, "The request is too large.");
                document = JsonDocument.Parse(buffer.AsMemory(0, read));
            }
            catch (JsonException)
            {
                return (null, false, "Send a JSON object with fields.");
            }
            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("fields", out var fields)
                    || fields.ValueKind != JsonValueKind.Object)
                    return (null, false, "Send a JSON object with fields.");
                var personScope = root.TryGetProperty("scope", out var scope) && scope.ValueKind == JsonValueKind.String
                                  && scope.GetString() == "person";
                var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var field in fields.EnumerateObject())
                {
                    // Only the provider's own credential columns: never a token column, a status,
                    // or any other column a caller could smuggle in through this door.
                    var column = provider.Credentials.FirstOrDefault(c => string.Equals(c, field.Name, StringComparison.Ordinal));
                    if (column is null)
                        return (null, false, $"'{field.Name}' is not a credential this provider takes.");
                    if (field.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(field.Value.GetString()))
                        return (null, false, $"Enter {field.Name}.");
                    var value = field.Value.GetString()!.Trim();
                    if (value.Length > MaxCredentialLength)
                        return (null, false, $"{field.Name} is too long.");
                    result[column] = value;
                }
                foreach (var column in provider.Credentials)
                {
                    if (!result.ContainsKey(column))
                        return (null, false, $"Enter {column}.");
                }
                return (result, personScope, null);
            }
        }

        // ---- POST disconnect ---------------------------------------------------------------

        private static async Task DisconnectAsync(HttpContext context, ConnectorSettings settings, string id)
        {
            var userContext = await SessionCaller.RequireAsync(context, writes: true);
            if (userContext is null)
                return;
            var store = await StoreAsync(context, settings, null);
            if (store is null)
            {
                await SessionCaller.WriteErrorAsync(context, StatusCodes.Status500InternalServerError, NotSetUp, null);
                return;
            }
            if (store.ParseId(id) is not { } typedId)
            {
                await SessionCaller.WriteErrorAsync(context, StatusCodes.Status404NotFound, "No such connection.", BifrostExecutionError.NotFoundCode);
                return;
            }

            ConnectionRow? row;
            try
            {
                row = await store.GetAsync(userContext, typedId, context.RequestAborted);
            }
            catch (BifrostExecutionError denied) when (denied.ErrorCode == BifrostExecutionError.AccessDeniedCode)
            {
                row = null;
            }
            catch (BifrostExecutionError fault)
            {
                // The table could not be read, whichever row was asked for, so this tells nothing of the row.
                await SessionCaller.WriteErrorAsync(context, StatusCodes.Status500InternalServerError, fault.Message, null);
                return;
            }
            var provider = row is null ? null : settings.Providers.GetValueOrDefault(row.Provider);
            var personScope = row?.PersonId is not null;
            object? personId = null;
            if (row is null || provider is null
                || Authorize(settings, provider, userContext, personScope, out personId) is not null
                || (personScope && !Auth.ApiTokens.ApiTokenAuthenticator.SamePerson(row.PersonId!, personId!)))
            {
                // One answer for "not there", "another tenant's" and "not yours": no oracle.
                await SessionCaller.WriteErrorAsync(context, StatusCodes.Status404NotFound, "No such connection.", BifrostExecutionError.NotFoundCode);
                return;
            }

            if (provider.OAuth is { RevokeUrl: not null, IsSetUp: true })
            {
                var client = Client(context);
                string? refresh, access;
                try
                {
                    refresh = await store.ReadSecretAsync(row.Id, "refresh_token", context.RequestAborted);
                    access = refresh is null ? await store.ReadSecretAsync(row.Id, "access_token", context.RequestAborted) : null;
                }
                catch (BifrostExecutionError fault)
                {
                    // Clearing the token would lose the only way to revoke it at the provider.
                    await SessionCaller.WriteErrorAsync(context, StatusCodes.Status500InternalServerError, fault.Message, null);
                    return;
                }
                if ((refresh ?? access) is { } token
                    && !await client.RevokeAsync(provider, token, refresh is null ? "access_token" : "refresh_token", context.RequestAborted))
                    Logger(context)?.LogWarning("Disconnect of provider {Provider}: the provider did not confirm the revocation; the secrets are cleared anyway.", provider.Name);
            }

            var clear = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["status"] = "disconnected",
                ["error"] = null,
            };
            foreach (var column in store.SecretColumnsPresent())
                clear[column] = null;
            if (store.Table.ColumnLookup.ContainsKey("token_expires_at"))
                clear["token_expires_at"] = null;
            try
            {
                await store.UpdateAsync(userContext, row.Id, clear, context.RequestAborted);
            }
            catch (BifrostExecutionError failed)
            {
                await SessionCaller.WriteErrorAsync(context, StatusCodes.Status400BadRequest, failed.Message, failed.ErrorCode);
                return;
            }
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["id"] = Convert.ToString(row.Id, CultureInfo.InvariantCulture),
                ["status"] = "disconnected",
            }), context.RequestAborted);
        }

        // ---- shared --------------------------------------------------------------------------

        /// <summary>
        /// The connections table, when it is usable and a secret written to <paramref name="secrets"/>
        /// can be sealed. Null when not: the log names the fault, the caller is told the provider is
        /// not set up, and nothing has been written or asked of the provider.
        /// </summary>
        private static async Task<ConnectionStore?> StoreAsync(HttpContext context, ConnectorSettings settings, string? provider,
            Func<ConnectionStore, IEnumerable<string>>? secrets = null)
        {
            try
            {
                var store = await ConnectionStore.ResolveAsync(context.RequestServices, settings);
                if (secrets is not null)
                    store.RequireCanSeal(secrets(store));
                return store;
            }
            catch (ConnectionFault fault)
            {
                Logger(context)?.LogError("Provider connections are not set up ({Provider}): {Detail}", provider ?? "disconnect", fault.Detail);
                return null;
            }
        }

        // Why a write failed, for the log: a code, or the fault's own text. A database's message can
        // quote the row, so only its SQLSTATE is named.
        private static string ReasonOf(Exception error)
        {
            if (error is ConnectionFault fault)
                return fault.Detail;
            if ((error as DbException ?? error.InnerException as DbException)?.SqlState is { Length: > 0 } state)
                return "SQLSTATE " + state;
            return (error as BifrostExecutionError)?.ErrorCode ?? error.GetType().Name;
        }

        /// <summary>
        /// Null when the caller may hold a connection of this scope, else the refusal sentence. A
        /// person-scoped connection is the caller's own (<paramref name="personId"/>); an
        /// account-scoped one needs the provider's (or the section's) <c>ConnectRequires</c> grant,
        /// and without one configured nobody may make one.
        /// </summary>
        private static string? Authorize(ConnectorSettings settings, ProviderSettings provider,
            IDictionary<string, object?> userContext, bool personScope, out object? personId)
        {
            personId = null;
            if (!provider.Allows(personScope))
                return personScope ? "This provider connects for the whole account, not one person." : "This provider connects for one person; connect it from your profile.";
            if (personScope)
            {
                if (!userContext.TryGetValue(settings.PersonContextKey, out personId) || personId is null)
                    return "Your sign-in is not linked to a person, so it cannot connect this.";
                return null;
            }
            var grant = provider.ConnectRequires ?? settings.ConnectRequires;
            if (grant is null)
                return "Connecting this for the account is not allowed on this installation.";
            var identity = PolicyIdentity.FromUserContext(userContext, null);
            return identity.Grants.Contains(grant) ? null : "You don't have permission to connect this for the account.";
        }

        private static async Task<(string? Status, string? Error)> OnConnectedAsync(HttpContext context, ConnectionStore store,
            ConnectorSettings settings, ProviderSettings provider, IDictionary<string, object?> userContext, object id)
        {
            var function = provider.OnConnectedFunction ?? settings.OnConnectedFunction;
            if (function is not null)
            {
                try
                {
                    await OnConnectedFunction.CallAsync(context.RequestServices, store, function, id, context.RequestAborted);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger(context)?.LogWarning("Connect of provider {Provider}: the on-connected function failed ({Error}).", provider.Name, ex.GetType().Name);
                    const string sentence = "The connection could not be checked. Try again.";
                    await FailAsync(store, userContext, id, sentence, context.RequestAborted);
                    return ("error", sentence);
                }
            }
            var row = await store.GetAsync(userContext, id, context.RequestAborted);
            return (row?.Status, row?.Status == "error" ? row.Error ?? "The provider did not accept these credentials." : null);
        }

        private static async Task FailAsync(ConnectionStore store, IDictionary<string, object?> userContext, object id, string sentence, CancellationToken ct)
        {
            try
            {
                await store.UpdateAsync(userContext, id, new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["status"] = "error",
                    ["error"] = sentence,
                }, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The redirect still says what went wrong; the row keeps its last state.
            }
        }

        /// <summary>
        /// A return path this app may redirect to: a rooted path in this origin. A scheme, a host
        /// (<c>//evil</c>, <c>/\evil</c>), a control character or an overlong value is refused, so
        /// the flow can never be turned into an open redirect.
        /// </summary>
        internal static string? SafeReturn(string? value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 2048 || value[0] != '/')
                return null;
            if (value.Length > 1 && (value[1] == '/' || value[1] == '\\'))
                return null;
            foreach (var c in value)
            {
                if (char.IsControl(c) || c == '\\')
                    return null;
            }
            return value;
        }

        // The return path is an SPA path relative to the host root, checked by SafeReturn.
        private static void Redirect(HttpContext context, string returnPath, string key, string value)
            => context.Response.Redirect(Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(returnPath, key, value));

        // The connector mount (app.Map moved it into PathBase), so the cookie goes only to /connect/….
        private static string FlowCookiePath(HttpContext context, ConnectorSettings settings)
            => context.Request.PathBase.HasValue ? context.Request.PathBase.Value! : settings.PathPrefix;

        private static string CallerId(IDictionary<string, object?> userContext)
            => PolicyIdentity.FromUserContext(userContext, null).Id;

        private static IDataProtector Protector(HttpContext context)
            => context.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector(StatePurpose);

        private static ITimeLimitedDataProtector TimeLimited(IDataProtector protector) => protector.ToTimeLimitedDataProtector();

        private static string ProtectFlow(HttpContext context, string payload)
            => TimeLimited(Protector(context)).Protect(payload, FlowLifetime);

        private static string UnprotectFlow(HttpContext context, string payload)
            => TimeLimited(Protector(context)).Unprotect(payload);

        private static OAuthClient Client(HttpContext context)
            => new(context.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient(OAuthClient.HttpClientName));

        private static TimeProvider Clock(HttpContext context) => context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;

        private static ILogger? Logger(HttpContext context)
            => context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("BifrostQL.Server.Connectors");

        private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

        private static string LogSafe(string text) => BifrostQL.Server.Logging.LogText.Escape(text);

        private static string Base64Url(byte[] bytes)
            => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private sealed class FlowState
        {
            public string Provider { get; set; } = "";
            public string Connection { get; set; } = "";
            public string User { get; set; } = "";
            public string Return { get; set; } = "";
            public string Nonce { get; set; } = "";
            public string? Verifier { get; set; }
        }
    }
}
