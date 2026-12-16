using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Core.Modules.Cdc
{
    /// <summary>
    /// An <see cref="IEventSink"/> that sends each outbox event as a Postmark template email
    /// (<c>POST /email/withTemplate</c>). The template alias is the event's aggregate after the
    /// configured prefix (<c>email.invitation</c> → <c>invitation</c>); the event payload carries
    /// <c>To</c> and, optionally, <c>TemplateModel</c>, <c>Cc</c>, <c>Bcc</c>, <c>ReplyTo</c>,
    /// <c>Tag</c>, <c>MessageStream</c> and <c>Attachments</c> (names matched case-insensitively).
    /// When the payload has no <c>TemplateModel</c>, the whole payload is the template model.
    ///
    /// <para><b>Attachments.</b> A payload <c>Attachments</c> array of
    /// <c>{Name, Content, ContentType, ContentID?}</c> objects (<c>Content</c> base64) is forwarded
    /// to Postmark as is. A payload whose attachments are not that shape, carry a <c>Content</c>
    /// that is not base64, or decode to more than <see cref="MaxAttachmentBytes"/> in total is a
    /// <see cref="EventDeliveryResult.PermanentFailure"/> and is never sent: no retry makes it
    /// sendable.</para>
    ///
    /// <para><b>Classification.</b> 2xx is delivered. A 422 whose Postmark <c>ErrorCode</c> says
    /// the message itself can never be sent (<see cref="PermanentErrorCodes"/>: invalid request or
    /// address, inactive recipient, template not found, bad template model) is a
    /// <see cref="EventDeliveryResult.PermanentFailure"/> and the dispatcher dead-letters the row.
    /// Everything else (401, other 422 codes such as an unconfirmed sender or a pending account,
    /// 429, 5xx, timeouts, network faults) is transient: the dispatcher's backoff and retry budget
    /// apply, because an operator can fix those without changing the row. A 429, a 5xx, a timeout
    /// or a network fault is the endpoint's (<see cref="ClassifyScope"/>): the host wraps the sink
    /// in a <see cref="GuardedEventSink"/>, which then backs the whole sink off rather than
    /// sending every queued email into the same refusal. A 401, a 403 or a 422 whose code says
    /// the token, the sender or the account is wrong (<see cref="ConfigurationErrorCodes"/>) pauses
    /// the sink instead, holding every email without spending its attempts until the
    /// configuration is fixed. A payload with no usable <c>To</c> is
    /// permanent and is never sent.</para>
    ///
    /// <para><b>No duplicates.</b> Postmark has no idempotency key, so every send carries the event
    /// id in its <c>Metadata</c> (<see cref="EventIdMetadataKey"/>). When a send's outcome is unknown
    /// (a timeout, a connection dropped after the request was written, a 5xx), the retry waits at
    /// least <see cref="UnknownOutcomeDelay"/> and first searches Postmark's outbound messages for
    /// that id; a match is delivered, not sent again. Any retry (attempt above 1) searches too, which
    /// covers a host restart. A failed search falls back to sending. The returned <c>MessageID</c>
    /// is logged with the event id.</para>
    ///
    /// <para><b>Hygiene.</b> The server token is sent only in the
    /// <see cref="ServerTokenHeader"/> header and never logged. Log lines carry the template
    /// alias, the HTTP status, the Postmark error code and the event id, never a recipient
    /// address, the payload, or Postmark's error message (which can quote the address).</para>
    /// </summary>
    public sealed class PostmarkEventSink : IOutcomeEventSink
    {
        /// <summary>The <c>IHttpClientFactory</c> client name the host registers for this sink.</summary>
        public const string HttpClientName = "BifrostQL.Cdc.Postmark";

        /// <summary>The Postmark API base address.</summary>
        public static readonly Uri DefaultBaseAddress = new("https://api.postmarkapp.com/");

        /// <summary>The per-request timeout the host sets on the sink's HTTP client.</summary>
        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

        /// <summary>The header carrying the Postmark server API token.</summary>
        public const string ServerTokenHeader = "X-Postmark-Server-Token";

        /// <summary>The template-send path, relative to the base address.</summary>
        public const string WithTemplatePath = "email/withTemplate";

        /// <summary>The outbound message search path, relative to the base address.</summary>
        public const string OutboundSearchPath = "messages/outbound";

        /// <summary>The message metadata key that carries the outbox event id on every send.</summary>
        public const string EventIdMetadataKey = "bifrost-event-id";

        /// <summary>
        /// The least wait before an email whose send had an unknown outcome (a timeout, a dropped
        /// connection, a 5xx) is tried again: Postmark's outbound search needs a moment to index the
        /// message, and the retry searches it first.
        /// </summary>
        public static readonly TimeSpan UnknownOutcomeDelay = TimeSpan.FromSeconds(30);

        // Event ids whose last send had an unknown outcome, bounded so a long outage cannot grow it
        // without limit (past the bound a retry still searches, because its attempt is above 1).
        private const int MaxUnknownOutcomes = 10_000;
        private readonly ConcurrentDictionary<string, byte> _unknownOutcomes = new(StringComparer.Ordinal);

        /// <summary>
        /// Postmark 422 error codes that no retry can fix, because the message itself is
        /// unsendable: 300 invalid email request (for example an invalid <c>To</c>), 402 invalid
        /// JSON, 403 invalid request field, 406 inactive recipient, 1101 template not found,
        /// 1109 no template data, 1122 invalid template model, 1123 conflicting template fields.
        /// </summary>
        public static readonly IReadOnlySet<int> PermanentErrorCodes =
            new HashSet<int> { 300, 402, 403, 406, 1101, 1109, 1122, 1123 };

        /// <summary>
        /// Postmark error codes that say the sink's configuration, not the message, is wrong, so
        /// every email would fail the same way until an operator fixes it: 10 bad or missing server
        /// token, 400 sender signature not found, 401 sender signature not confirmed, 405 the
        /// account may not send (for example out of credits), 412 the account is pending approval,
        /// 413 the account is not approved to send.
        /// </summary>
        public static readonly IReadOnlySet<int> ConfigurationErrorCodes =
            new HashSet<int> { 10, 400, 401, 405, 412, 413 };

        /// <summary>
        /// The most attachment bytes (decoded, summed over every attachment) one email may carry:
        /// Postmark's 10 MB message limit. A payload over it is dead-lettered without a call.
        /// </summary>
        public const long MaxAttachmentBytes = 10L * 1024 * 1024;

        private static readonly string[] AddressFields = { "Cc", "Bcc", "ReplyTo" };
        private static readonly string[] ReservedPayloadFields =
            { "To", "Cc", "Bcc", "ReplyTo", "Tag", "MessageStream", "TemplateModel", "Attachments" };

        private readonly HttpClient _http;
        private volatile PostmarkSinkSettings _settings;
        private readonly ILogger? _logger;

        /// <param name="http">The HTTP client. Its <see cref="HttpClient.BaseAddress"/> is used when
        /// set, otherwise <see cref="DefaultBaseAddress"/>. The host creates it from
        /// <c>IHttpClientFactory</c> with <see cref="DefaultTimeout"/>.</param>
        /// <param name="settings">The parsed <c>Cdc:Postmark</c> section.</param>
        /// <param name="logger">Optional logger.</param>
        public PostmarkEventSink(HttpClient http, PostmarkSinkSettings settings, ILogger? logger = null)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _logger = logger;
        }

        /// <inheritdoc />
        public async ValueTask<EventDeliveryResult> DeliverAsync(
            JsonObject envelope, string idempotencyKey, CancellationToken cancellationToken)
            => (await DeliverCoreAsync(envelope, idempotencyKey, 1, cancellationToken)).Result;

        /// <inheritdoc />
        /// <remarks>Also reports the fault's scope: a 429, a 5xx, a timeout or a network fault is
        /// the endpoint's (<see cref="EventFaultScope.Endpoint"/>), so a <see cref="GuardedEventSink"/>
        /// backs the whole sink off, and a 429's <c>Retry-After</c> is passed on. A null
        /// <paramref name="context"/> is accepted and read as a first attempt. A retry
        /// (<see cref="EventDeliveryContext.Attempt"/> above 1) searches Postmark for the event first.</remarks>
        public ValueTask<EventDelivery> DeliverAsync(
            JsonObject envelope, string idempotencyKey, EventDeliveryContext context, CancellationToken cancellationToken)
            => DeliverCoreAsync(envelope, idempotencyKey, context?.Attempt ?? 1, cancellationToken);

        private async ValueTask<EventDelivery> DeliverCoreAsync(
            JsonObject envelope, string idempotencyKey, int attempt, CancellationToken cancellationToken)
        {
            if (envelope is null) throw new ArgumentNullException(nameof(envelope));

            var settings = _settings; // one snapshot per send, so a reload never mixes two configurations
            var aggregate = envelope["source"]?.GetValue<string>() ?? "";
            var alias = TemplateAlias(aggregate, settings.AggregatePrefix);
            if (alias is null)
            {
                _logger?.LogWarning(
                    "CDC Postmark sink received event {Id} whose aggregate has no template alias after the prefix; dead-lettering.",
                    idempotencyKey);
                return new EventDelivery(EventDeliveryResult.PermanentFailure);
            }

            var body = BuildBody(envelope, alias, idempotencyKey, settings, out var refusal);
            if (body is null)
            {
                _logger?.LogWarning(
                    "CDC Postmark event {Id} (template {Template}) {Refusal}; dead-lettering.",
                    idempotencyKey, alias, refusal);
                return new EventDelivery(EventDeliveryResult.PermanentFailure);
            }

            // Postmark has no idempotency key. When an earlier send of this event may have been
            // accepted (its outcome was lost, or it is a retry after a restart), ask Postmark first:
            // a message carrying this event id means it was delivered, and sending again would
            // duplicate the email. A failed search falls back to sending, so mail is never held.
            if (attempt > 1 || _unknownOutcomes.ContainsKey(idempotencyKey))
            {
                var sent = await FindSentMessageAsync(settings, idempotencyKey, alias, cancellationToken);
                if (sent is not null)
                {
                    _unknownOutcomes.TryRemove(idempotencyKey, out _);
                    _logger?.LogInformation(
                        "CDC Postmark event {Id} (template {Template}) was already accepted as message {MessageId}; not sending it again.",
                        idempotencyKey, alias, sent);
                    return new EventDelivery(EventDeliveryResult.Delivered);
                }
            }

            using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body.ToJsonString()));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            var uri = new Uri(_http.BaseAddress ?? DefaultBaseAddress, WithTemplatePath);
            using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = content };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.TryAddWithoutValidation(ServerTokenHeader, settings.ServerToken);

            try
            {
                using var response = await _http.SendAsync(request, cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    _unknownOutcomes.TryRemove(idempotencyKey, out _);
                    var messageId = await ReadMessageIdAsync(response, cancellationToken);
                    _logger?.LogInformation(
                        "CDC Postmark event {Id} (template {Template}) accepted as message {MessageId}.",
                        idempotencyKey, alias, messageId ?? "(none returned)");
                    return new EventDelivery(EventDeliveryResult.Delivered);
                }

                int? errorCode = response.StatusCode is (HttpStatusCode)422 or HttpStatusCode.Unauthorized
                    ? await ReadErrorCodeAsync(response, cancellationToken)
                    : null;
                var result = Classify(response.StatusCode, errorCode);
                var scope = result == EventDeliveryResult.TransientFailure ? ClassifyScope(response.StatusCode, errorCode) : EventFaultScope.Event;
                // A 5xx may come after Postmark (or a proxy in front of it) processed the request.
                var unknown = (int)response.StatusCode >= 500;
                if (unknown)
                    RememberUnknownOutcome(idempotencyKey);
                else if (result == EventDeliveryResult.PermanentFailure)
                    _unknownOutcomes.TryRemove(idempotencyKey, out _);
                _logger?.LogWarning(
                    "CDC Postmark send for event {Id} (template {Template}) returned {Status} with error code {ErrorCode}; {Outcome}.",
                    idempotencyKey, alias, (int)response.StatusCode, errorCode,
                    result == EventDeliveryResult.PermanentFailure ? "dead-lettering" : "will retry");
                return new EventDelivery(result)
                {
                    Scope = scope,
                    RetryAfter = result != EventDeliveryResult.TransientFailure ? null
                        : unknown ? Longer(RetryAfterOf(response), UnknownOutcomeDelay)
                        : RetryAfterOf(response),
                    Reason = errorCode is int code
                        ? $"Postmark returned {(int)response.StatusCode} with error code {code}"
                        : $"Postmark returned {(int)response.StatusCode}",
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw; // Dispatcher shutdown.
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
            {
                // Network fault or the client timeout (a TaskCanceledException the caller did not
                // ask for): transient, and the endpoint's. Exception type only, never a message.
                // A refused or unresolved connection never reached Postmark; anything else (a
                // timeout, a connection dropped after the request was written) may have.
                var unknown = !NeverSent(ex);
                if (unknown)
                    RememberUnknownOutcome(idempotencyKey);
                _logger?.LogWarning(
                    "CDC Postmark send for event {Id} (template {Template}) failed ({Error}); will retry{Check}.",
                    idempotencyKey, alias, ex.GetType().Name, unknown ? ", checking Postmark first for a message already accepted" : "");
                return new EventDelivery(EventDeliveryResult.TransientFailure)
                {
                    Scope = EventFaultScope.Endpoint,
                    RetryAfter = unknown ? UnknownOutcomeDelay : null,
                    Reason = ex is OperationCanceledException ? "the request to Postmark timed out" : $"the request to Postmark failed ({ex.GetType().Name})",
                };
            }
        }

        /// <summary>The settings the sink sends with now.</summary>
        public PostmarkSinkSettings Settings => _settings;

        /// <summary>
        /// Swaps in reloaded settings (a rotated token, another sender); the next send uses them.
        /// The base address stays the HTTP client's.
        /// </summary>
        public void UpdateSettings(PostmarkSinkSettings settings)
            => _settings = settings ?? throw new ArgumentNullException(nameof(settings));

        /// <summary>
        /// Whose fault a transient Postmark answer is. A 401 or 403, or a 422 whose code is in
        /// <see cref="ConfigurationErrorCodes"/>, is the configuration's: the sink pauses until an
        /// operator fixes it. A 429 (rate limit) or a 5xx is the endpoint's, so the whole sink
        /// backs off. Anything else is the event's.
        /// </summary>
        public static EventFaultScope ClassifyScope(HttpStatusCode status, int? errorCode)
        {
            var code = (int)status;
            if (code is 401 or 403
                || (code == 422 && errorCode is int c && ConfigurationErrorCodes.Contains(c)))
                return EventFaultScope.Configuration;
            if (code == 429 || code >= 500)
                return EventFaultScope.Endpoint;
            return EventFaultScope.Event;
        }

        private void RememberUnknownOutcome(string id)
        {
            if (_unknownOutcomes.Count < MaxUnknownOutcomes)
                _unknownOutcomes.TryAdd(id, 0);
        }

        private static TimeSpan Longer(TimeSpan? a, TimeSpan b) => a is { } x && x > b ? x : b;

        // True when the request certainly never reached Postmark: the connection was refused, the
        // name did not resolve, or TLS failed before any byte of the request was sent.
        private static bool NeverSent(Exception ex)
            => ex is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError };

        // Searches Postmark's outbound messages for one carrying this event id
        // (GET /messages/outbound?count=1&offset=0&metadata_bifrost-event-id=<id>); returns its
        // MessageID, or null when none is found or the search itself fails.
        private async Task<string?> FindSentMessageAsync(
            PostmarkSinkSettings settings, string eventId, string alias, CancellationToken ct)
        {
            var query = $"{OutboundSearchPath}?count=1&offset=0&metadata_{EventIdMetadataKey}={Uri.EscapeDataString(eventId)}";
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_http.BaseAddress ?? DefaultBaseAddress, query));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.TryAddWithoutValidation(ServerTokenHeader, settings.ServerToken);
            try
            {
                using var response = await _http.SendAsync(request, ct);
                if (!response.IsSuccessStatusCode)
                {
                    _logger?.LogWarning(
                        "CDC Postmark search for event {Id} (template {Template}) returned {Status}; sending it.",
                        eventId, alias, (int)response.StatusCode);
                    return null;
                }
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("TotalCount", out var total) || !total.TryGetInt32(out var count) || count < 1)
                    return null;
                if (root.TryGetProperty("Messages", out var messages) && messages.ValueKind == JsonValueKind.Array
                    && messages.GetArrayLength() > 0 && messages[0].ValueKind == JsonValueKind.Object
                    && messages[0].TryGetProperty("MessageID", out var id) && id.ValueKind == JsonValueKind.String)
                    return id.GetString();
                return "(unknown id)";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or JsonException)
            {
                _logger?.LogWarning(
                    "CDC Postmark search for event {Id} (template {Template}) failed ({Error}); sending it.",
                    eventId, alias, ex.GetType().Name);
                return null;
            }
        }

        // The MessageID from a send's 200 body, or null when there is none to read.
        private static async Task<string?> ReadMessageIdAsync(HttpResponseMessage response, CancellationToken ct)
        {
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                return doc.RootElement.ValueKind == JsonValueKind.Object
                       && doc.RootElement.TryGetProperty("MessageID", out var id) && id.ValueKind == JsonValueKind.String
                    ? id.GetString()
                    : null;
            }
            catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException)
            {
                return null; // Accepted all the same: only the id is unreadable.
            }
        }

        // The wait a 429 or 503 asked for: Retry-After as seconds or as a date; null when absent.
        private static TimeSpan? RetryAfterOf(HttpResponseMessage response)
        {
            var header = response.Headers.RetryAfter;
            if (header?.Delta is { } delta && delta > TimeSpan.Zero)
                return delta;
            if (header?.Date is { } date)
            {
                var wait = date - DateTimeOffset.UtcNow;
                return wait > TimeSpan.Zero ? wait : null;
            }
            return null;
        }

        /// <summary>
        /// The template alias for <paramref name="aggregate"/>: the text after
        /// <paramref name="prefix"/>, or null when the aggregate does not start with the prefix
        /// (ordinal) or nothing follows it.
        /// </summary>
        public static string? TemplateAlias(string aggregate, string prefix)
        {
            if (aggregate is null || !aggregate.StartsWith(prefix, StringComparison.Ordinal))
                return null;
            var alias = aggregate[prefix.Length..].Trim();
            return alias.Length == 0 ? null : alias;
        }

        /// <summary>
        /// Maps a non-2xx Postmark response to a delivery result: a 422 with a code in
        /// <see cref="PermanentErrorCodes"/> is permanent; every other status or code is transient.
        /// </summary>
        public static EventDeliveryResult Classify(HttpStatusCode status, int? errorCode)
        {
            if ((int)status is >= 200 and < 300)
                return EventDeliveryResult.Delivered;
            if (status == (HttpStatusCode)422 && errorCode is int code && PermanentErrorCodes.Contains(code))
                return EventDeliveryResult.PermanentFailure;
            return EventDeliveryResult.TransientFailure;
        }

        // Builds the /email/withTemplate body, or null (with a log-safe reason) when the payload
        // has no usable To, an address field that is not text, or attachments it cannot send.
        internal static JsonObject? BuildBody(
            JsonObject envelope, string alias, string idempotencyKey, PostmarkSinkSettings settings,
            out string? refusal)
        {
            refusal = "has no usable 'To' or a non-text address field in its payload";
            if (envelope["data"] is not JsonObject payload)
                return null;

            var to = TextField(payload, "To", out var toValid);
            if (!toValid || string.IsNullOrWhiteSpace(to))
                return null;

            var body = new JsonObject
            {
                ["From"] = settings.From,
                ["To"] = to,
                ["TemplateAlias"] = alias,
            };

            foreach (var field in AddressFields)
            {
                var value = TextField(payload, field, out var valid);
                if (!valid)
                    return null;
                if (!string.IsNullOrWhiteSpace(value))
                    body[field] = value;
            }

            if (TryGet(payload, "Attachments", out var attachmentsNode) && attachmentsNode is not null)
            {
                var attachments = Attachments(attachmentsNode, out var attachmentRefusal);
                if (attachments is null)
                {
                    refusal = attachmentRefusal;
                    return null;
                }
                if (attachments.Count > 0)
                    body["Attachments"] = attachments;
            }

            var tag = TextField(payload, "Tag", out var tagValid);
            if (tagValid && !string.IsNullOrWhiteSpace(tag))
                body["Tag"] = tag;

            var stream = TextField(payload, "MessageStream", out var streamValid);
            if (streamValid && !string.IsNullOrWhiteSpace(stream))
                body["MessageStream"] = stream;
            else if (settings.MessageStream is not null)
                body["MessageStream"] = settings.MessageStream;

            body["TemplateModel"] = TryGet(payload, "TemplateModel", out var model) && model is JsonObject
                ? model.DeepClone()
                : ModelFromPayload(payload);

            // Postmark has no idempotency header; the event id rides in the message metadata, so a
            // retry after a lost answer finds the accepted message instead of sending it again.
            body["Metadata"] = new JsonObject { [EventIdMetadataKey] = idempotencyKey };
            refusal = null;
            return body;
        }

        // The Postmark Attachments array for a payload's Attachments, or null with a log-safe
        // reason (it never quotes a name or content). Each entry keeps the caller's Name,
        // Content, ContentType and ContentID exactly as given; nothing else is forwarded.
        private static JsonArray? Attachments(JsonNode node, out string? refusal)
        {
            refusal = null;
            if (node is not JsonArray items)
            {
                refusal = "has an 'Attachments' field that is not an array";
                return null;
            }

            var result = new JsonArray();
            long total = 0;
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i] is not JsonObject item)
                {
                    refusal = $"has attachment {i} that is not an object";
                    return null;
                }
                var name = TextField(item, "Name", out var nameValid);
                var content = TextField(item, "Content", out var contentValid);
                var contentType = TextField(item, "ContentType", out var typeValid);
                var contentId = TextField(item, "ContentID", out var idValid);
                if (!nameValid || string.IsNullOrWhiteSpace(name)
                    || !typeValid || string.IsNullOrWhiteSpace(contentType)
                    || !idValid || !contentValid || content is null)
                {
                    refusal = $"has attachment {i} without a text Name, Content and ContentType";
                    return null;
                }
                var bytes = DecodedLength(content);
                if (bytes < 0)
                {
                    refusal = $"has attachment {i} whose Content is not base64";
                    return null;
                }
                total += bytes;
                if (total > MaxAttachmentBytes)
                {
                    refusal = $"has attachments over {MaxAttachmentBytes} bytes in total";
                    return null;
                }

                var entry = new JsonObject
                {
                    ["Name"] = name,
                    ["Content"] = content,
                    ["ContentType"] = contentType,
                };
                if (!string.IsNullOrEmpty(contentId))
                    entry["ContentID"] = contentId;
                result.Add(entry);
            }
            return result;
        }

        // The decoded byte length of strict base64 text (padding required, no whitespace), or -1
        // when the text is not base64. Counts without allocating the decoded bytes.
        internal static long DecodedLength(string text)
        {
            if (text.Length % 4 != 0)
                return -1;
            var padding = 0;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                var isData = c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '+' or '/';
                if (isData)
                {
                    if (padding > 0)
                        return -1; // data after padding
                    continue;
                }
                if (c == '=' && i >= text.Length - 2)
                {
                    padding++;
                    continue;
                }
                return -1;
            }
            return text.Length / 4 * 3L - padding;
        }

        // The whole payload, minus the routing fields, when no explicit TemplateModel is given.
        private static JsonObject ModelFromPayload(JsonObject payload)
        {
            var model = new JsonObject();
            foreach (var (name, value) in payload)
            {
                if (Array.Exists(ReservedPayloadFields, f => string.Equals(f, name, StringComparison.OrdinalIgnoreCase)))
                    continue;
                model[name] = value?.DeepClone();
            }
            return model;
        }

        // A string field by case-insensitive name. valid is false when present but not a JSON string.
        private static string? TextField(JsonObject payload, string name, out bool valid)
        {
            valid = true;
            if (!TryGet(payload, name, out var node) || node is null)
                return null;
            if (node is JsonValue value && value.TryGetValue<string>(out var text))
                return text;
            valid = false;
            return null;
        }

        private static bool TryGet(JsonObject payload, string name, out JsonNode? node)
        {
            foreach (var (key, value) in payload)
            {
                if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                {
                    node = value;
                    return true;
                }
            }
            node = null;
            return false;
        }

        // Reads Postmark's ErrorCode from a 422 body. The body's Message is never read onto a log.
        private static async Task<int?> ReadErrorCodeAsync(HttpResponseMessage response, CancellationToken ct)
        {
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                return doc.RootElement.ValueKind == JsonValueKind.Object
                       && doc.RootElement.TryGetProperty("ErrorCode", out var code)
                       && code.TryGetInt32(out var value)
                    ? value
                    : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}
