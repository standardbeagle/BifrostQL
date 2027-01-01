using System.Globalization;
using System.Text.Json;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Resolvers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Server.Auth.ApiTokens
{
    /// <summary>
    /// <c>POST {ApiTokens:Path}</c> (default <c>/auth/api-tokens</c>): a signed-in person mints a
    /// token for themself. Body <c>{"name": "...", "read_only": true|false, "expires_at": "ISO 8601"?}</c>.
    /// The row is inserted through the write path as the caller, so tenancy, auto-filter, audit and
    /// history apply; BifrostQL alone writes <c>person_id</c> (the caller's own,
    /// <c>PersonContextKey</c>), <c>token_prefix</c> and <c>token_hash</c>, which the caller's grants
    /// need not allow. The answer (201) carries the plaintext token once; only its SHA-256 is stored.
    /// </summary>
    internal static class ApiTokenEndpoint
    {
        /// <summary>The longest token name accepted.</summary>
        internal const int MaxNameLength = 200;

        /// <summary>The largest request body read.</summary>
        internal const int MaxBodyBytes = 4096;

        internal static void Map(IApplicationBuilder app, ApiTokenSettings settings)
            => app.Map(settings.Path, branch => branch.Run(context => HandleAsync(context, settings)));

        private static async Task HandleAsync(HttpContext context, ApiTokenSettings settings)
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!HttpMethods.IsPost(context.Request.Method) || context.Request.Path.HasValue && context.Request.Path.Value != "/")
            {
                context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                return;
            }
            var userContext = await SessionCaller.RequireAsync(context, writes: true);
            if (userContext is null)
                return;

            if (!userContext.TryGetValue(settings.PersonContextKey, out var personId) || personId is null)
            {
                await SessionCaller.WriteErrorAsync(context, StatusCodes.Status403Forbidden,
                    "Your sign-in is not linked to a person, so it cannot have API tokens.", null);
                return;
            }

            var request = await ReadAsync(context);
            if (request.Error is not null)
            {
                await SessionCaller.WriteErrorAsync(context, StatusCodes.Status400BadRequest, request.Error, "VALIDATION_FAILED");
                return;
            }

            ApiTokenStore store;
            try
            {
                store = await ApiTokenStore.ResolveAsync(context.RequestServices, settings);
            }
            catch (BifrostExecutionError)
            {
                // A fault of the setup; the store logged which table, column or rule.
                await SessionCaller.WriteErrorAsync(context, StatusCodes.Status500InternalServerError,
                    Connectors.ConnectorEndpoints.NotSetUp, null);
                return;
            }
            var token = ApiTokenSecret.Mint(settings.Prefix);
            var display = ApiTokenSecret.Display(token, settings.Prefix);
            var data = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["person_id"] = personId,
                ["name"] = request.Name,
                ["read_only"] = request.ReadOnly,
                ["token_prefix"] = display,
                ["token_hash"] = store.HashValue(ApiTokenSecret.Hash(token)),
            };
            if (request.ExpiresAt is { } expires)
                data["expires_at"] = expires.UtcDateTime;

            var writeContext = new Dictionary<string, object?>(userContext, StringComparer.OrdinalIgnoreCase)
            {
                [PolicyIdentity.EngineContextKey] = PolicyIdentity.EngineMarker,
            };
            MutationIntentResult result;
            try
            {
                result = await context.RequestServices.GetRequiredService<IMutationIntentExecutor>().ExecuteAsync(new MutationIntent
                {
                    Table = MutationIntent.TableNameOf(store.Table),
                    Action = MutationIntentAction.Insert,
                    Data = data,
                    UserContext = writeContext,
                    Endpoint = store.Endpoint,
                    HiddenColumnWrite = HiddenColumnWrite.Granted,
                }, context.RequestAborted);
            }
            catch (BifrostExecutionError error)
            {
                await SessionCaller.WriteErrorAsync(context,
                    error.ErrorCode == BifrostExecutionError.AccessDeniedCode ? StatusCodes.Status403Forbidden : StatusCodes.Status400BadRequest,
                    error.Message, error.ErrorCode);
                return;
            }
            if (result.AffectedRows is 0)
            {
                await SessionCaller.WriteErrorAsync(context, StatusCodes.Status403Forbidden,
                    "The token could not be saved for you.", BifrostExecutionError.AccessDeniedCode);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status201Created;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["id"] = result.Value is null ? null : Convert.ToString(result.Value, CultureInfo.InvariantCulture),
                ["name"] = request.Name,
                ["token"] = token,
                ["token_prefix"] = display,
                ["read_only"] = request.ReadOnly,
                ["expires_at"] = request.ExpiresAt?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            }), context.RequestAborted);
        }

        private sealed record MintRequest(string? Name, bool ReadOnly, DateTimeOffset? ExpiresAt, string? Error);

        private static async Task<MintRequest> ReadAsync(HttpContext context)
        {
            static MintRequest Fail(string error) => new(null, false, null, error);
            JsonDocument document;
            try
            {
                var buffer = new byte[MaxBodyBytes + 1];
                var read = 0;
                int n;
                while (read < buffer.Length && (n = await context.Request.Body.ReadAsync(buffer.AsMemory(read), context.RequestAborted)) > 0)
                    read += n;
                if (read > MaxBodyBytes)
                    return Fail("The request is too large.");
                document = JsonDocument.Parse(buffer.AsMemory(0, read));
            }
            catch (JsonException)
            {
                return Fail("Send a JSON object with name and read_only.");
            }
            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return Fail("Send a JSON object with name and read_only.");
                foreach (var property in root.EnumerateObject())
                {
                    if (property.Name is not ("name" or "read_only" or "expires_at"))
                        return Fail($"Unknown field '{property.Name}'. Send name, read_only and expires_at only.");
                }
                if (!root.TryGetProperty("name", out var nameValue) || nameValue.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(nameValue.GetString()))
                    return Fail("Give the token a name.");
                var name = nameValue.GetString()!.Trim();
                if (name.Length > MaxNameLength)
                    return Fail($"A token name is at most {MaxNameLength} characters.");
                if (!root.TryGetProperty("read_only", out var readOnlyValue)
                    || readOnlyValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return Fail("Say whether the token is read only (read_only: true or false).");
                DateTimeOffset? expires = null;
                if (root.TryGetProperty("expires_at", out var expiresValue) && expiresValue.ValueKind != JsonValueKind.Null)
                {
                    if (expiresValue.ValueKind != JsonValueKind.String
                        || !DateTimeOffset.TryParse(expiresValue.GetString(), CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
                        return Fail("expires_at must be a date and time, such as 2027-06-30T00:00:00Z.");
                    var now = (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
                    if (parsed <= now)
                        return Fail("expires_at must be in the future.");
                    expires = parsed;
                }
                return new MintRequest(name, readOnlyValue.GetBoolean(), expires, null);
            }
        }
    }
}
