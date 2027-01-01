using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace BifrostQL.Server.Feeds
{
    /// <summary>The wire representation a feed request resolved to. The suffix/Accept negotiation lands here.</summary>
    public enum FeedFormat
    {
        /// <summary>RSS 2.0 (the default when nothing selects Atom).</summary>
        Rss,

        /// <summary>Atom 1.0.</summary>
        Atom,
    }

    /// <summary>
    /// The conditional-GET facts for a rendered feed: a validator <see cref="ETag"/> and a
    /// <see cref="LastModified"/> instant derived ONLY from the authorized, transformer-filtered result
    /// set (<see cref="FeedDocument"/>) plus the request representation (format + caller identity
    /// partition), and whether the request's <c>If-None-Match</c> precondition means a 304 may be
    /// served.
    ///
    /// <para>Two security properties are structural here, not conventional
    /// (.claude/rules/protocol-adapter-security.md invariant 11 corollary i):</para>
    /// <list type="bullet">
    /// <item>The validator NEVER incorporates token/secret material — only the format, an identity
    /// PARTITION fingerprint (which is derived from the projected claims, never the raw feed token), and
    /// the rendered document. So two different tokens that map to the SAME principal and see the SAME
    /// filtered rows produce the SAME ETag, while two DIFFERENT principals never collide even on
    /// byte-identical content (the identity partition is folded in).</item>
    /// <item>An empty authorized result set uses a fixed deterministic <see cref="EmptyFeedLastModified"/>
    /// (Unix epoch — the same instant the Atom writer dates an empty feed from) and a stable ETag, so a
    /// caller polling an unchanged empty feed gets a deterministic 304 rather than a wall-clock value
    /// that defeats conditional GET.</item>
    /// </list>
    /// </summary>
    public sealed class FeedConditionalRequest
    {
        /// <summary>
        /// The deterministic <c>Last-Modified</c> for an empty feed. An empty result set has no item to
        /// date the feed from; a wall-clock fallback would make every poll differ and defeat caching, so
        /// the fallback is a fixed instant (mirrors <c>AtomFeedWriter.EmptyFeedUpdated</c>).
        /// </summary>
        public static readonly DateTime EmptyFeedLastModified = DateTime.UnixEpoch;

        private FeedConditionalRequest(string etag, DateTime lastModified, bool notModified)
        {
            ETag = etag;
            LastModified = lastModified;
            NotModified = notModified;
        }

        /// <summary>The strong entity tag, already quoted (e.g. <c>"a1b2…"</c>).</summary>
        public string ETag { get; }

        /// <summary>The UTC last-modified instant, truncated to whole seconds (HTTP-date resolution).</summary>
        public DateTime LastModified { get; }

        /// <summary>Whether the request's preconditions are satisfied and a 304 may be served.</summary>
        public bool NotModified { get; }

        /// <summary>
        /// Computes the validators for <paramref name="document"/> in <paramref name="format"/> for the
        /// caller identified by <paramref name="identityPartition"/>, and evaluates the request's
        /// conditional headers. Only <c>If-None-Match</c> can produce a 304.
        /// <paramref name="ifModifiedSince"/> is not consulted: <see cref="LastModified"/> is the newest
        /// item timestamp, which an edit to a title, body or link does not have to move, so a date cannot
        /// show that the caller's copy is current (RFC 9110 §13.1.3 already makes
        /// <c>If-None-Match</c> win when both are sent).
        /// </summary>
        public static FeedConditionalRequest Evaluate(
            FeedDocument document,
            FeedFormat format,
            string identityPartition,
            string? ifNoneMatch,
            string? ifModifiedSince)
        {
            ArgumentNullException.ThrowIfNull(document);
            ArgumentNullException.ThrowIfNull(identityPartition);

            var lastModified = TruncateToSeconds((document.Updated ?? EmptyFeedLastModified).ToUniversalTime());
            var etag = ComputeETag(document, format, identityPartition);
            var notModified = !string.IsNullOrWhiteSpace(ifNoneMatch) && IfNoneMatchSatisfied(ifNoneMatch, etag);

            return new FeedConditionalRequest(etag, lastModified, notModified);
        }

        /// <summary>
        /// A stable, token-free fingerprint of the caller's identity for cache/validator partitioning.
        /// Renders each identity-context entry (tenant id, subject, roles, …) into a canonical string
        /// and hashes it; opaque/complex entries such as the raw <see cref="System.Security.Claims.ClaimsPrincipal"/>
        /// stored under <c>"user"</c> are skipped, so nothing token-derived can enter the partition. The
        /// projected context is derived from principal claims only, so the same principal yields the same
        /// partition regardless of which token authenticated it.
        /// </summary>
        public static string IdentityPartition(IDictionary<string, object?> userContext)
        {
            ArgumentNullException.ThrowIfNull(userContext);
            return ProtocolIdentityFingerprint.Of(userContext);
        }

        // Hashes the bytes that would be served, so nothing a writer emits can change without moving
        // the strong validator. The identity partition is folded in so two DIFFERENT principals never
        // share an ETag even on byte-identical content; it carries no token material, so two tokens for
        // the SAME principal DO share one. The partition is a fixed-shape digest and the document starts
        // with "<", so the two cannot run into each other.
        private static string ComputeETag(FeedDocument document, FeedFormat format, string identityPartition)
        {
            var body = format == FeedFormat.Atom ? AtomFeedWriter.Write(document) : RssFeedWriter.Write(document);
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identityPartition + "\u001F" + body)));
            return "\"" + hash + "\"";
        }

        private static bool IfNoneMatchSatisfied(string ifNoneMatch, string etag)
        {
            // A wildcard matches any existing representation (RFC 9110 §13.1.2).
            if (ifNoneMatch.Trim() == "*")
                return true;

            foreach (var candidate in ifNoneMatch.Split(','))
            {
                var trimmed = candidate.Trim();
                // Weak validators compare equal to their strong form here; strip the W/ marker.
                if (trimmed.StartsWith("W/", StringComparison.Ordinal))
                    trimmed = trimmed[2..].Trim();
                if (string.Equals(trimmed, etag, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        private static DateTime TruncateToSeconds(DateTime value)
            => new(value.Ticks - (value.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);
    }
}
