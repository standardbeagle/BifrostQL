using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BifrostQL.Server;

namespace BifrostQL.Mcp
{
    /// <summary>
    /// What a <c>bifrost_query</c> cursor is bound to and re-validated against on every continuation:
    /// the endpoint it was issued on and the caller's identity fingerprint. Neither is transmitted;
    /// both are re-derived from the live request and folded into the MAC, so a cursor replayed by
    /// another caller or on another endpoint fails exactly like a forged one.
    /// </summary>
    internal readonly record struct QueryCursorBinding(string Endpoint, string IdentityFingerprint)
    {
        public static QueryCursorBinding For(string? endpoint, IDictionary<string, object?> userContext)
            => new(endpoint ?? string.Empty, ProtocolIdentityFingerprint.Of(userContext));
    }

    /// <summary>
    /// Opaque continuation token for <c>bifrost_query</c>: a snapshot of the whole query (table,
    /// offset, limit, sort tokens, detail, field list, raw filter JSON) rather than a server-side page
    /// handle, so an agent can resume with the cursor alone, at the cost of offset-based paging
    /// semantics (concurrent writes can shift rows between pages).
    ///
    /// <para><b>Signed, like every other door's continuation token</b> (protocol-adapter-security:
    /// MAC continuation cookies; <c>GrpcPageCursor</c>, <c>ODataContinuationToken</c>). Wire form:
    /// <c>base64url(json) '.' base64url(HMAC-SHA256)</c>. The MAC covers the payload (the whole query
    /// and its issue time) plus a <see cref="QueryCursorBinding"/> re-derived from the live request,
    /// so another caller's cursor, a cursor carried to another endpoint, an edited cursor and an
    /// expired one all fail the same way, with <see cref="InvalidCursorMessage"/>, and run no read.
    /// The MAC is the replay and tamper guard, not the authorization boundary: every decoded value
    /// still goes back through the same validation as freshly supplied arguments, and the read runs
    /// under the caller's own scope.</para>
    ///
    /// <para>The key is per process (<see cref="ProcessKey"/>): a cursor does not survive a restart
    /// or resolve on another instance. MCP over HTTP is stateless, so behind a load balancer without
    /// client affinity the next page can reach an instance that refuses the cursor; the agent then
    /// starts the query again.</para>
    /// </summary>
    internal sealed record QueryCursor
    {
        /// <summary>
        /// Shared rejection text for any cursor that fails decoding, fails its MAC, has expired, or
        /// carries out-of-range field values: each means the token is not one the server issued to
        /// this caller, so each gets the same guidance.
        /// </summary>
        internal const string InvalidCursorMessage =
            "Invalid cursor. Pass the exact nextCursor value returned by a previous bifrost_query call, " +
            "or omit page.cursor to start a new query.";

        /// <summary>How long an issued cursor continues. An expired cursor is refused like a forged one.</summary>
        internal static readonly TimeSpan Ttl = TimeSpan.FromHours(1);

        // Bump when the signed layout changes so old cursors fail closed rather than being
        // reinterpreted under a new schema.
        private const string MacVersion = "mcpqc2";

        /// <summary>The process-stable HMAC key. A per-call key would make every cursor fail its own check.</summary>
        internal static readonly byte[] ProcessKey = RandomNumberGenerator.GetBytes(32);

        public int Version { get; init; } = 2;
        public required string Table { get; init; }
        public int Offset { get; init; }
        public int Limit { get; init; }
        public IReadOnlyList<string> Sort { get; init; } = Array.Empty<string>();
        public string Detail { get; init; } = "summary";
        public IReadOnlyList<string>? Fields { get; init; }
        /// <summary>Raw filter JSON exactly as the original call supplied it; re-parsed and re-validated on decode.</summary>
        public string? FilterJson { get; init; }
        /// <summary>Issue time, Unix seconds. Covered by the MAC and checked against <see cref="Ttl"/>.</summary>
        public long IssuedAt { get; init; }

        public string Encode(QueryCursorBinding binding, byte[] secret)
        {
            ArgumentNullException.ThrowIfNull(secret);
            var payload = JsonSerializer.SerializeToUtf8Bytes(this);
            return ProtocolBase64Url.Encode(payload) + "." + ProtocolBase64Url.Encode(ComputeMac(payload, binding, secret));
        }

        public static QueryCursor Decode(string cursor, QueryCursorBinding binding, byte[] secret, DateTimeOffset now)
        {
            ArgumentNullException.ThrowIfNull(secret);

            var dot = cursor.IndexOf('.');
            if (dot <= 0 || dot == cursor.Length - 1)
                throw Invalid();

            byte[] payload, presentedMac;
            try
            {
                payload = ProtocolBase64Url.Decode(cursor[..dot]);
                presentedMac = ProtocolBase64Url.Decode(cursor[(dot + 1)..]);
            }
            catch (Exception e) when (e is FormatException or ArgumentException)
            {
                throw Invalid();
            }

            // Constant-time compare over the recomputed MAC, before the payload is parsed at all
            // (invariant 2): nothing in an unauthenticated payload is ever interpreted.
            if (!CryptographicOperations.FixedTimeEquals(presentedMac, ComputeMac(payload, binding, secret)))
                throw Invalid();

            QueryCursor? decoded;
            try
            {
                decoded = JsonSerializer.Deserialize<QueryCursor>(payload);
            }
            catch (JsonException)
            {
                throw Invalid();
            }

            if (decoded is null || string.IsNullOrWhiteSpace(decoded.Table) || decoded.Version != 2)
                throw Invalid();

            var age = now - DateTimeOffset.FromUnixTimeSeconds(decoded.IssuedAt);
            if (age < TimeSpan.Zero || age > Ttl)
                throw Invalid();

            return decoded;
        }

        private static byte[] ComputeMac(byte[] payload, QueryCursorBinding binding, byte[] secret)
        {
            // Length-prefixed fields keep the canonical form injective: two different bindings never
            // render to the same bytes.
            var header = new StringBuilder()
                .Append(MacVersion).Append('\n')
                .Append(Prefixed(binding.Endpoint)).Append('\n')
                .Append(Prefixed(binding.IdentityFingerprint)).Append('\n')
                .Append(payload.Length.ToString(CultureInfo.InvariantCulture)).Append(':')
                .ToString();
            var headerBytes = Encoding.UTF8.GetBytes(header);
            var canonical = new byte[headerBytes.Length + payload.Length];
            headerBytes.CopyTo(canonical, 0);
            payload.CopyTo(canonical, headerBytes.Length);
            return HMACSHA256.HashData(secret, canonical);

            static string Prefixed(string v) => v.Length.ToString(CultureInfo.InvariantCulture) + ":" + v;
        }

        private static ToolPromptException Invalid() => new(InvalidCursorMessage);
    }
}
