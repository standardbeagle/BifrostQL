using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BifrostQL.Server.Hooks
{
    /// <summary>
    /// A <c>function</c> hook's result, read from the <c>jsonb</c> it returned: either an answer,
    /// <c>{status, content_type?, body?, headers?}</c>, or a request to wait,
    /// <c>{await: &lt;key&gt;, timeout_seconds?}</c>. A string <c>body</c> is sent as it is
    /// (default <c>text/plain; charset=utf-8</c>); any other JSON body is sent as JSON (default
    /// <c>application/json; charset=utf-8</c>).
    /// </summary>
    internal sealed class HookFunctionResult
    {
        // Read per call (invariant 1): linear-time, no match timeout.
        private static readonly Regex HeaderToken = new("^[A-Za-z0-9!#$%&'*+.^_`|~-]{1,128}$",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, Regex.InfiniteMatchTimeout);

        private HookFunctionResult() { }

        // Visible ASCII and spaces/tabs only: anything else Kestrel refuses when the header is
        // written, which would be after the commit. Checked here, before it.
        private static bool IsHeaderValue(string value)
            => value.Length <= 8192 && value.All(c => c == '\t' || (c >= 0x20 && c <= 0x7e));

        /// <summary>Why the result is not a hook answer, or null.</summary>
        public string? Error { get; private init; }

        /// <summary>The key to wait on, or null for an answer.</summary>
        public string? AwaitKey { get; private init; }

        /// <summary>How long to wait, already capped by the route's <c>MaxAwaitSeconds</c>.</summary>
        public TimeSpan Timeout { get; private init; }

        public int Status { get; private init; } = 200;
        public string? ContentType { get; private init; }
        public byte[]? Body { get; private init; }
        public IReadOnlyList<(string Name, string Value)> Headers { get; private init; } = Array.Empty<(string, string)>();

        private static HookFunctionResult Fail(string error) => new() { Error = error };

        /// <summary>
        /// Reads <paramref name="json"/>; never throws. A result that could not be sent as it is
        /// (a header value outside visible ASCII, a status out of range) is an error here, before the
        /// function's transaction commits, so a refused answer never follows committed work.
        /// </summary>
        public static HookFunctionResult Parse(string? json, int maxAwaitSeconds)
        {
            if (json is null)
                return Fail("it returned null");
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(json);
            }
            catch (JsonException)
            {
                return Fail("it is not JSON");
            }
            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return Fail("it is not a JSON object");

                if (root.TryGetProperty("await", out var awaitKey))
                {
                    if (awaitKey.ValueKind != JsonValueKind.String || awaitKey.GetString() is not { Length: > 0 and <= 512 } key)
                        return Fail("await must be a non-empty string of at most 512 characters");
                    var seconds = (double)maxAwaitSeconds;
                    if (root.TryGetProperty("timeout_seconds", out var t))
                    {
                        if (t.ValueKind != JsonValueKind.Number || !t.TryGetDouble(out seconds) || seconds < 0)
                            return Fail("timeout_seconds must be a non-negative number");
                        seconds = Math.Min(seconds, maxAwaitSeconds);
                    }
                    return new HookFunctionResult { AwaitKey = key, Timeout = TimeSpan.FromSeconds(seconds) };
                }

                var status = 200;
                if (root.TryGetProperty("status", out var s))
                {
                    if (s.ValueKind != JsonValueKind.Number || !s.TryGetInt32(out status) || status < 200 || status > 599)
                        return Fail("status must be a whole number from 200 to 599");
                }

                string? contentType = null;
                if (root.TryGetProperty("content_type", out var ct) && ct.ValueKind != JsonValueKind.Null)
                {
                    if (ct.ValueKind != JsonValueKind.String || ct.GetString() is not { Length: > 0 and <= 256 } c
                        || !IsHeaderValue(c))
                        return Fail("content_type must be a media type");
                    contentType = c;
                }

                byte[]? body = null;
                if (root.TryGetProperty("body", out var b) && b.ValueKind != JsonValueKind.Null)
                {
                    if (b.ValueKind == JsonValueKind.String)
                    {
                        body = Encoding.UTF8.GetBytes(b.GetString()!);
                        contentType ??= "text/plain; charset=utf-8";
                    }
                    else
                    {
                        body = Encoding.UTF8.GetBytes(b.GetRawText());
                        contentType ??= "application/json; charset=utf-8";
                    }
                }

                var headers = new List<(string, string)>();
                if (root.TryGetProperty("headers", out var h) && h.ValueKind != JsonValueKind.Null)
                {
                    if (h.ValueKind != JsonValueKind.Object)
                        return Fail("headers must be an object of strings");
                    foreach (var header in h.EnumerateObject())
                    {
                        if (header.Value.ValueKind != JsonValueKind.String)
                            return Fail("headers must be an object of strings");
                        if (!HeaderToken.IsMatch(header.Name))
                            return Fail("a header name is not a token");
                        if (!IsHeaderValue(header.Value.GetString()!))
                            return Fail($"the {header.Name} header's value is not visible ASCII (percent-encode it)");
                        headers.Add((header.Name, header.Value.GetString()!));
                    }
                }

                return new HookFunctionResult { Status = status, ContentType = contentType, Body = body, Headers = headers };
            }
        }
    }
}
