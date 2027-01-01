using System.Buffers;
using System.Net;
using System.Text;
using System.Text.Json;
using BifrostQL.Server.Logging;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server.Hooks
{
    /// <summary>
    /// Serves <c>{Hooks:Path}/&lt;name&gt;[/&lt;key&gt;]</c> (X-72, inbound hooks): a call from a
    /// caller the GraphQL door does not admit (a provider's signed webhook, a person holding a link,
    /// a chat command, the signed-in SPA asking SQL for something) becomes an inbox row or a SQL
    /// function's answer, with no host code between the caller and the database.
    /// <para>Order, so a refusal costs as little as possible and leaks nothing: route (404), method
    /// (405), rate limit (429), declared length (413), credentials or session (401/403), body read
    /// under its cap (413), signature (401), then the handler. A refused call stores nothing and
    /// calls nothing. Every refusal is logged with the route and the reason, never the body, a
    /// header value or a secret.</para>
    /// </summary>
    internal sealed class HooksMiddleware
    {
        // Headers never handed to SQL: they carry the caller's own credentials.
        private static readonly HashSet<string> WithheldHeaders = new(StringComparer.OrdinalIgnoreCase)
            { "Authorization", "Cookie", "Proxy-Authorization" };

        // Headers a function may not set: framing and hop-by-hop, which the server owns.
        private static readonly HashSet<string> ReservedResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
        {
            "Content-Type", "Content-Length", "Transfer-Encoding", "Connection", "Keep-Alive", "Upgrade",
            "Trailer", "TE", "Proxy-Authenticate", "Proxy-Connection", "Host", "Date", "Server",
        };

        // How long an awaited call waits for the await channel's LISTEN before answering 503.
        private static readonly TimeSpan ListenTimeout = TimeSpan.FromSeconds(5);

        private readonly RequestDelegate _next;
        private readonly HookSettings _settings;
        private readonly HookDatabase _database;
        private readonly HookAwaitHub _hub;
        private readonly TimeProvider _time;
        private readonly ILogger _logger;
        private readonly Dictionary<string, HookRateLimiter> _limiters;

        public HooksMiddleware(
            RequestDelegate next, HookSettings settings, HookDatabase database, HookAwaitHub hub,
            TimeProvider time, ILogger logger)
        {
            _next = next;
            _settings = settings;
            _database = database;
            _hub = hub;
            _time = time;
            _logger = logger;
            _limiters = settings.Routes
                .Where(r => r.RateLimitPerMinute > 0)
                .ToDictionary(r => r.Name, r => new HookRateLimiter(r.RateLimitPerMinute, time.GetUtcNow),
                    StringComparer.OrdinalIgnoreCase);
        }

        public async Task InvokeAsync(HttpContext context)
        {
            var response = context.Response;
            response.Headers.CacheControl = "no-store";
            response.Headers.XContentTypeOptions = "nosniff";

            // Mounted with Map(Hooks:Path): PathBase is the mount, Path is "/<name>[/<key>]".
            var segments = (context.Request.Path.Value ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries);
            var route = segments.Length is 1 or 2 ? _settings.Find(segments[0]) : null;
            if (route is null)
            {
                response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            var key = segments.Length == 2 ? segments[1] : null;
            if (key is { Length: > HookSettings.MaxKeyLength })
            {
                Refuse(context, route, StatusCodes.Status404NotFound, "key too long");
                return;
            }

            if (!route.Methods.Contains(context.Request.Method))
            {
                response.Headers.Allow = string.Join(", ", route.Methods);
                Refuse(context, route, StatusCodes.Status405MethodNotAllowed, "method not allowed");
                return;
            }

            var source = SourceKey(context.Connection.RemoteIpAddress);
            var limiter = _limiters.GetValueOrDefault(route.Name);
            // A route proved only by its signature is never throttled while the signature verifies:
            // only failed signatures count, after the check, so nobody can fill the provider's window
            // with junk and lock its real deliveries out. Every other limited route (an open route, a
            // session, Basic credentials, which a person may have chosen weakly) is counted before
            // anything else runs; Basic gives the slot back once its credentials match.
            var signatureOnly = route.Signature is not null && route.Auth != HookAuth.Basic;
            HookRateLimiter.Admission admission = default;
            if (limiter is not null && !signatureOnly && !limiter.TryAttempt(source, out admission))
            {
                RefuseRateLimited(context, route);
                return;
            }

            if (context.Request.ContentLength > route.MaxBodyBytes)
            {
                Refuse(context, route, StatusCodes.Status413PayloadTooLarge, "body over MaxBodyBytes");
                return;
            }

            string? callerJson = null;
            var callerKey = "ip:" + source;
            switch (route.Auth)
            {
                case HookAuth.Basic when !BasicCredentialsMatch(context.Request, route):
                    response.Headers.WWWAuthenticate = "Basic realm=\"hooks\", charset=\"UTF-8\"";
                    Refuse(context, route, StatusCodes.Status401Unauthorized, "basic credentials missing or wrong");
                    return;
                case HookAuth.Session:
                    if (CrossSiteRefusal(context.Request) is { } why)
                    {
                        Refuse(context, route, StatusCodes.Status403Forbidden, why);
                        return;
                    }
                    var projection = await BifrostIdentityGate.ProjectAsync(context).ConfigureAwait(false);
                    if (projection.Outcome == BifrostIdentityOutcome.Unavailable)
                    {
                        BifrostIdentityGate.WriteUnavailableHeaders(context);
                        Refuse(context, route, StatusCodes.Status503ServiceUnavailable, "identity unavailable");
                        return;
                    }
                    if (projection.Outcome == BifrostIdentityOutcome.Unprojectable)
                    {
                        Refuse(context, route, StatusCodes.Status403Forbidden, "identity refused");
                        return;
                    }
                    if (projection.Outcome != BifrostIdentityOutcome.Projected)
                    {
                        Refuse(context, route, StatusCodes.Status401Unauthorized, "no session");
                        return;
                    }
                    callerJson = SerializeCaller(projection.UserContext);
                    callerKey = "user:" + (context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                        ?? context.User.FindFirst("sub")?.Value ?? source);
                    break;
            }

            var body = await ReadBodyAsync(context, route.MaxBodyBytes).ConfigureAwait(false);
            if (body is null)
            {
                Refuse(context, route, StatusCodes.Status413PayloadTooLarge, "body over MaxBodyBytes");
                return;
            }

            if (route.Signature is { } signature)
            {
                var failure = HookSignature.Verify(signature, context.Request.Headers, body, _time.GetUtcNow());
                if (failure != HookSignatureFailure.None)
                {
                    if (limiter is not null && signatureOnly && !limiter.TryAttempt(source, out _))
                    {
                        RefuseRateLimited(context, route);
                        return;
                    }
                    Refuse(context, route, StatusCodes.Status401Unauthorized, "signature " + failure.ToString().ToLowerInvariant());
                    return;
                }
            }

            if (limiter is not null && route.Auth == HookAuth.Basic)
                limiter.Forgive(admission);

            try
            {
                if (route.Handler == HookHandlerKind.Inbox)
                    await HandleInboxAsync(context, route, body).ConfigureAwait(false);
                else
                    await HandleFunctionAsync(context, route, key, body, callerJson, callerKey).ConfigureAwait(false);
            }
            catch (HookUnavailableException ex)
            {
                _logger.LogError(ex.InnerException, "Inbound hook '{Route}' unavailable: {Reason}", route.Name, ex.Message);
                await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "hook_unavailable").ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                // The caller went away; nothing to answer.
            }
            catch (Exception ex)
            {
                // The wire gets a constant. The log gets the fault, escaped: a function's message can
                // quote what the caller sent (an invalid uuid, say), so it is client text there.
                _logger.LogError("Inbound hook '{Route}' failed: {Fault} {SqlState} {Message}",
                    route.Name, ex.GetType().Name, (ex as System.Data.Common.DbException)?.SqlState,
                    LogText.Escape(ex.Message));
                if (!response.HasStarted)
                    await WriteErrorAsync(context, StatusCodes.Status500InternalServerError, "hook_failed").ConfigureAwait(false);
            }
        }

        private async Task HandleInboxAsync(HttpContext context, HookRoute route, byte[] body)
        {
            var (factory, report) = await _database.ResolveAsync(route, context.RequestAborted).ConfigureAwait(false);
            if (report.InboxProblem is not null)
                throw new HookUnavailableException("The inbox table cannot be used: " + report.InboxProblem);

            var text = Encoding.UTF8.GetString(body);
            if (text.Contains('\0'))
            {
                Refuse(context, route, StatusCodes.Status400BadRequest, "body holds a NUL character");
                return;
            }
            string? deliveryId = route.DeliveryIdHeader is { } header
                ? context.Request.Headers[header].ToString() is { Length: > 0 } h ? h : null
                : null;
            var isJson = false;
            if (body.Length > 0)
            {
                try
                {
                    using var json = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 64 });
                    // JSON .NET reads but jsonb refuses (a \u0000 or a lone surrogate escape) is stored
                    // as a JSON string, so a provider's retries do not fail for ever. Its delivery id
                    // is read all the same, or each of those retries would be a new row.
                    isJson = FitsJsonb(json.RootElement);
                    if (route.DeliveryIdPath is { } path)
                        deliveryId = ReadPath(json.RootElement, path);
                }
                catch (JsonException)
                {
                    isJson = false; // stored as a JSON string
                }
            }

            var stored = await _database.InsertInboxAsync(factory, report, route, deliveryId, text, isJson,
                report.InboxHasHeaders ? HeadersJson(context.Request) : null, context.RequestAborted).ConfigureAwait(false);
            if (!stored)
                _logger.LogInformation("Inbound hook '{Route}': delivery already received; answered 200.", route.Name);
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsync(stored ? "{\"received\":true}" : "{\"received\":true,\"duplicate\":true}",
                context.RequestAborted).ConfigureAwait(false);
        }

        private async Task HandleFunctionAsync(
            HttpContext context, HookRoute route, string? key, byte[] body, string? callerJson, string callerKey)
        {
            var (factory, report) = await _database.ResolveAsync(route, context.RequestAborted).ConfigureAwait(false);
            var (problem, functionSql, resumeSql) = report.Functions[route.Name];
            if (problem is not null)
                throw new HookUnavailableException("The route's function cannot run: " + problem);

            var text = Encoding.UTF8.GetString(body);
            if (text.Contains('\0'))
            {
                Refuse(context, route, StatusCodes.Status400BadRequest, "body holds a NUL character");
                return;
            }

            var ct = context.RequestAborted;
            var listener = factory.NotificationListener!;
            if (resumeSql is not null)
            {
                // A route that can wait has its LISTEN in place before its transaction opens, so a
                // reconnect never holds a transaction (and its locks and pooled connection) open.
                try
                {
                    await _hub.EnsureListeningAsync(listener, ListenTimeout, ct).ConfigureAwait(false);
                }
                catch (TimeoutException ex)
                {
                    throw new HookUnavailableException("The await channel is not listening.", ex);
                }
            }
            HookWait wait;
            string awaitKey;
            TimeSpan timeout;
            await using (var call = await _database.CallFunctionAsync(factory, functionSql!, route, key,
                             HeadersJson(context.Request), text, callerJson, ct).ConfigureAwait(false))
            {
                var outcome = HookFunctionResult.Parse(call.Result, route.MaxAwaitSeconds);
                if (outcome.Error is { } error)
                    throw new InvalidOperationException($"The function's result is not a hook answer: {error}");
                if (outcome.AwaitKey is null)
                {
                    await call.CommitAsync(ct).ConfigureAwait(false);
                    await WriteResultAsync(context, route, outcome).ConfigureAwait(false);
                    return;
                }

                if (resumeSql is null)
                {
                    report.ResumeMissed[route.Name] = true;
                    throw new InvalidOperationException(
                        $"The function asked to await, but its resume function {route.ResumeFunction} does not exist.");
                }
                // Registered before the commit: a NOTIFY the function's own transaction sends is
                // delivered at that commit, and must find the waiter already there. A refusal rolls
                // the function's work back.
                var registration = _hub.Register(listener, outcome.AwaitKey, callerKey);
                wait = registration.Wait ?? throw new HookUnavailableException("The call cannot wait: " + registration.Refusal + ".");
                awaitKey = outcome.AwaitKey;
                timeout = outcome.Timeout;
                try
                {
                    await call.CommitAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                    wait.Dispose();
                    throw;
                }
            }

            bool notified;
            using (wait)
                notified = await wait.WaitAsync(timeout, ct).ConfigureAwait(false);

            var contextJson = notified ? "{\"timed_out\":false}" : "{\"timed_out\":true}";
            var resumed = await _database.ResumeAsync(factory, resumeSql, route, awaitKey, contextJson, ct).ConfigureAwait(false);
            var answer = HookFunctionResult.Parse(resumed, route.MaxAwaitSeconds);
            if (answer.Error is { } resumeError)
                throw new InvalidOperationException($"The resume function's result is not a hook answer: {resumeError}");
            if (answer.AwaitKey is not null)
                throw new InvalidOperationException("The resume function asked to await again; it must answer.");
            await WriteResultAsync(context, route, answer).ConfigureAwait(false);
        }

        private async Task WriteResultAsync(HttpContext context, HookRoute route, HookFunctionResult result)
        {
            var response = context.Response;
            response.StatusCode = result.Status;
            foreach (var (name, value) in result.Headers)
            {
                if (ReservedResponseHeaders.Contains(name))
                {
                    _logger.LogWarning("Inbound hook '{Route}': the function's response header {Header} was dropped (the server sets it).",
                        route.Name, name);
                    continue;
                }
                response.Headers.Append(name, value);
            }
            if (result.Body is null)
                return;
            response.ContentType = result.ContentType;
            await response.Body.WriteAsync(result.Body, context.RequestAborted).ConfigureAwait(false);
        }

        private void RefuseRateLimited(HttpContext context, HookRoute route)
        {
            context.Response.Headers.RetryAfter = "60";
            Refuse(context, route, StatusCodes.Status429TooManyRequests, "rate limited");
        }

        /// <summary>
        /// The rate limiter's key for a client address: an IPv4 address as it is, an IPv6 address by
        /// its /64 (one host can hold a whole /64, so per-address keys would not limit it).
        /// </summary>
        internal static string SourceKey(IPAddress? address)
        {
            if (address is null)
                return "unknown";
            if (address.IsIPv4MappedToIPv6)
                address = address.MapToIPv4();
            if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
                return address.ToString();
            var bytes = address.GetAddressBytes();
            Array.Clear(bytes, 8, 8);
            return new IPAddress(bytes) + "/64";
        }

        // Whether jsonb accepts every string in the document: no NUL and no lone surrogate.
        internal static bool FitsJsonb(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                        if (ReadName(property) is not { } name || !FitsText(name) || !FitsJsonb(property.Value))
                            return false;
                    return true;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                        if (!FitsJsonb(item))
                            return false;
                    return true;
                case JsonValueKind.String:
                    return ReadText(element) is not null;
                default:
                    return true;
            }
        }

        // A JSON string PostgreSQL's text can hold, or null: one with a NUL or a lone surrogate.
        private static string? ReadText(JsonElement element)
        {
            try
            {
                var text = element.GetString()!;
                return FitsText(text) ? text : null;
            }
            catch (InvalidOperationException)
            {
                return null; // an escaped lone surrogate, which .NET does not unescape
            }
        }

        // A member's name, or null when it holds an escaped lone surrogate.
        private static string? ReadName(JsonProperty property)
        {
            try
            {
                return property.Name;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        private static bool FitsText(string text)
        {
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (c == '\0')
                    return false;
                if (char.IsHighSurrogate(c))
                {
                    if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1]))
                        return false;
                    i++;
                }
                else if (char.IsLowSurrogate(c))
                {
                    return false;
                }
            }
            return true;
        }

        private void Refuse(HttpContext context, HookRoute route, int status, string reason)
        {
            context.Response.StatusCode = status;
            _logger.LogInformation("Inbound hook '{Route}' refused {Status} from {Source}: {Reason}.",
                route.Name, status, context.Connection.RemoteIpAddress?.ToString() ?? "unknown", reason);
        }

        private static Task WriteErrorAsync(HttpContext context, int status, string code)
        {
            context.Response.StatusCode = status;
            context.Response.ContentType = "application/json; charset=utf-8";
            return context.Response.WriteAsync($"{{\"error\":\"{code}\"}}", context.RequestAborted);
        }

        /// <summary>Basic credentials compared in constant time: both sides hashed, so length does not leak.</summary>
        internal static bool BasicCredentialsMatch(HttpRequest request, HookRoute route)
        {
            var header = request.Headers.Authorization.ToString();
            const string prefix = "Basic ";
            if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || header.Length > 4096)
                return false;
            string decoded;
            try
            {
                decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header[prefix.Length..].Trim()));
            }
            catch (FormatException)
            {
                return false;
            }
            var colon = decoded.IndexOf(':');
            if (colon < 0)
                return false;
            // Both halves are always compared: no early exit on a wrong username.
            var userOk = FixedTimeEquals(decoded[..colon], route.Username!);
            var passwordOk = FixedTimeEquals(decoded[(colon + 1)..], route.Password!);
            return userOk & passwordOk;
        }

        private static bool FixedTimeEquals(string given, string expected)
        {
            Span<byte> a = stackalloc byte[32];
            Span<byte> b = stackalloc byte[32];
            System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(given), a);
            System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(expected), b);
            return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(a, b);
        }

        /// <summary>
        /// A session call that carries cookies must come from this site: a cross-site form or link
        /// carries the cookie but not the caller's intent. A call with no cookie (a bearer client)
        /// is not checked. Null when the call may proceed, else the reason.
        /// </summary>
        internal static string? CrossSiteRefusal(HttpRequest request)
        {
            // Decided by the cookie, not by an Authorization header: a browser sends the cookie on
            // its own, and a junk bearer header beside it must not switch the check off.
            if (request.Headers.Cookie.Count == 0)
                return null;
            var site = request.Headers["Sec-Fetch-Site"].ToString();
            if (site.Length > 0 && site is not ("same-origin" or "none"))
                return "cross-site request with a session cookie";
            var origin = request.Headers.Origin.ToString();
            if (origin.Length == 0)
                return null;
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var o)
                || !string.Equals(o.Scheme, request.Scheme, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(o.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase))
                return "Origin is not this site";
            return null;
        }

        private static async Task<byte[]?> ReadBodyAsync(HttpContext context, int max)
        {
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } sizeFeature)
                sizeFeature.MaxRequestBodySize = max + 1L;
            var buffer = new ArrayBufferWriter<byte>(Math.Min(max + 1, 16 * 1024));
            try
            {
                while (true)
                {
                    var memory = buffer.GetMemory(16 * 1024);
                    var read = await context.Request.Body.ReadAsync(memory, context.RequestAborted).ConfigureAwait(false);
                    if (read == 0)
                        break;
                    buffer.Advance(read);
                    if (buffer.WrittenCount > max)
                        return null;
                }
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                return null;
            }
            return buffer.WrittenSpan.ToArray();
        }

        // Every request header but the withheld ones, names lowercased, repeated values joined.
        private static string HeadersJson(HttpRequest request)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                foreach (var (name, values) in request.Headers)
                {
                    if (WithheldHeaders.Contains(name))
                        continue;
                    writer.WriteString(name.ToLowerInvariant(), values.ToString());
                }
                writer.WriteEndObject();
            }
            return Encoding.UTF8.GetString(stream.ToArray());
        }

        /// <summary>
        /// The caller's user context as a JSON object: string, number, boolean and null values, and
        /// arrays of them. Anything else (the raw principal the context keeps for host code) is left
        /// out, so the function sees the projected identity, never an object graph.
        /// </summary>
        internal static string SerializeCaller(IDictionary<string, object?> userContext)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                foreach (var (name, value) in userContext.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    if (IsScalar(value))
                    {
                        writer.WritePropertyName(name);
                        WriteScalar(writer, value);
                    }
                    else if (value is System.Collections.IEnumerable items)
                    {
                        var list = items.Cast<object?>().ToList();
                        if (!list.All(IsScalar))
                            continue;
                        writer.WriteStartArray(name);
                        foreach (var item in list)
                            WriteScalar(writer, item);
                        writer.WriteEndArray();
                    }
                }
                writer.WriteEndObject();
            }
            return Encoding.UTF8.GetString(stream.ToArray());
        }

        private static bool IsScalar(object? value)
            => value is null or string or bool or int or long or short or byte or uint or ulong or double or float or decimal
                or Guid or DateTime or DateTimeOffset;

        private static void WriteScalar(Utf8JsonWriter writer, object? value)
        {
            switch (value)
            {
                case null: writer.WriteNullValue(); break;
                case string s: writer.WriteStringValue(s); break;
                case bool b: writer.WriteBooleanValue(b); break;
                case Guid g: writer.WriteStringValue(g); break;
                case DateTime d: writer.WriteStringValue(d); break;
                case DateTimeOffset d: writer.WriteStringValue(d); break;
                case decimal m: writer.WriteNumberValue(m); break;
                case double d: writer.WriteNumberValue(d); break;
                case float f: writer.WriteNumberValue(f); break;
                case ulong u: writer.WriteNumberValue(u); break;
                default: writer.WriteNumberValue(Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture)); break;
            }
        }

        // A dotted member path ("data.object.id"); a string or number leaf is the id, unless it is
        // text the delivery_id column cannot hold.
        private static string? ReadPath(JsonElement element, string path)
        {
            foreach (var member in path.Split('.'))
            {
                if (element.ValueKind != JsonValueKind.Object)
                    return null;
                // Not TryGetProperty: it throws on a neighbour's name it cannot read. The last of
                // two members with one name wins, as in jsonb.
                JsonElement? found = null;
                foreach (var property in element.EnumerateObject())
                    if (ReadName(property) == member)
                        found = property.Value;
                if (found is not { } value)
                    return null;
                element = value;
            }
            return element.ValueKind switch
            {
                JsonValueKind.String => ReadText(element),
                JsonValueKind.Number => element.GetRawText(),
                _ => null,
            };
        }
    }
}
