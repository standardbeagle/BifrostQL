using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace BifrostQL.Server.Hooks
{
    /// <summary>Why a signature was refused; logged, never sent to the caller.</summary>
    internal enum HookSignatureFailure
    {
        None,
        MissingHeader,
        Malformed,
        Stale,
        Mismatch,
    }

    /// <summary>
    /// Verifies an inbound hook's request signature over the raw body bytes. Every comparison is
    /// constant-time (<see cref="CryptographicOperations.FixedTimeEquals"/>) and every configured
    /// secret is tried, so the time taken does not say which secret, or how much of a signature,
    /// matched. The secrets are UTF-8 keys exactly as configured (Stripe's <c>whsec_…</c> included).
    /// </summary>
    internal static class HookSignature
    {
        /// <summary>The header Slack's <c>v0</c> signature travels in.</summary>
        public const string SlackSignatureHeader = "X-Slack-Signature";

        /// <summary>The header Slack's signed timestamp travels in.</summary>
        public const string SlackTimestampHeader = "X-Slack-Request-Timestamp";

        // A header longer than this is not a signature; refusing it bounds the parse work.
        private const int MaxHeaderLength = 4096;

        // At most this many v1= entries are tried in one timestamped header.
        private const int MaxCandidates = 8;

        /// <summary>
        /// Checks <paramref name="body"/>'s signature in <paramref name="headers"/> against
        /// <paramref name="settings"/> at <paramref name="now"/>.
        /// </summary>
        public static HookSignatureFailure Verify(
            HookSignatureSettings settings, IHeaderDictionary headers, ReadOnlySpan<byte> body, DateTimeOffset now)
        {
            var header = headers[settings.Header].ToString();
            if (string.IsNullOrEmpty(header))
                return HookSignatureFailure.MissingHeader;
            if (header.Length > MaxHeaderLength)
                return HookSignatureFailure.Malformed;

            return settings.Scheme switch
            {
                HookSignatureScheme.HmacSha256 => VerifyPlain(settings, header, body),
                HookSignatureScheme.TimestampedHmacSha256 => VerifyTimestamped(settings, header, body, now),
                HookSignatureScheme.SlackV0 => VerifySlack(settings, header, headers[SlackTimestampHeader].ToString(), body, now),
                _ => HookSignatureFailure.Malformed,
            };
        }

        /// <summary>
        /// The timestamp a timestamped scheme signed, for the replay guard; null for
        /// <c>hmac-sha256</c> or a header that does not parse.
        /// </summary>
        public static string? SignedTimestamp(HookSignatureSettings settings, IHeaderDictionary headers)
            => settings.Scheme switch
            {
                HookSignatureScheme.TimestampedHmacSha256 => ParseTimestamped(headers[settings.Header].ToString()).Timestamp,
                HookSignatureScheme.SlackV0 => headers[SlackTimestampHeader].ToString() is { Length: > 0 } t ? t : null,
                _ => null,
            };

        private static HookSignatureFailure VerifyPlain(HookSignatureSettings settings, string header, ReadOnlySpan<byte> body)
        {
            var value = header.Trim();
            if (value.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase))
                value = value["sha256=".Length..];
            var given = DecodeDigest(value);
            if (given is null)
                return HookSignatureFailure.Malformed;
            return AnySecretMatches(settings.Secrets, body, prefix: null, new[] { given })
                ? HookSignatureFailure.None
                : HookSignatureFailure.Mismatch;
        }

        private static HookSignatureFailure VerifyTimestamped(
            HookSignatureSettings settings, string header, ReadOnlySpan<byte> body, DateTimeOffset now)
        {
            var (timestamp, candidates) = ParseTimestamped(header);
            if (timestamp is null || candidates.Count == 0)
                return HookSignatureFailure.Malformed;
            if (!IsFresh(timestamp, settings.ToleranceSeconds, now))
                return HookSignatureFailure.Stale;
            var digests = candidates.Select(DecodeHex).Where(d => d is not null).Select(d => d!).ToList();
            if (digests.Count == 0)
                return HookSignatureFailure.Malformed;
            return AnySecretMatches(settings.Secrets, body, timestamp + ".", digests)
                ? HookSignatureFailure.None
                : HookSignatureFailure.Mismatch;
        }

        private static HookSignatureFailure VerifySlack(
            HookSignatureSettings settings, string header, string timestamp, ReadOnlySpan<byte> body, DateTimeOffset now)
        {
            if (string.IsNullOrEmpty(timestamp))
                return HookSignatureFailure.MissingHeader;
            if (!header.StartsWith("v0=", StringComparison.Ordinal))
                return HookSignatureFailure.Malformed;
            var given = DecodeHex(header["v0=".Length..]);
            if (given is null || timestamp.Length > 20)
                return HookSignatureFailure.Malformed;
            if (!IsFresh(timestamp, settings.ToleranceSeconds, now))
                return HookSignatureFailure.Stale;
            return AnySecretMatches(settings.Secrets, body, "v0:" + timestamp + ":", new[] { given })
                ? HookSignatureFailure.None
                : HookSignatureFailure.Mismatch;
        }

        // t=<unix>,v1=<hex>[,v1=<hex>...]; other members (v0=, a scheme's extras) are ignored.
        private static (string? Timestamp, List<string> Candidates) ParseTimestamped(string header)
        {
            string? timestamp = null;
            var candidates = new List<string>();
            foreach (var part in header.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                if (eq <= 0)
                    continue;
                var key = part[..eq];
                var value = part[(eq + 1)..];
                if (key == "t")
                {
                    if (timestamp is not null)
                        return (null, candidates); // two timestamps: ambiguous, refuse
                    timestamp = value;
                }
                else if (key == "v1" && candidates.Count < MaxCandidates)
                {
                    candidates.Add(value);
                }
            }
            if (timestamp is not null && (timestamp.Length > 20 || !timestamp.All(char.IsAsciiDigit)))
                timestamp = null;
            return (timestamp, candidates);
        }

        private static bool IsFresh(string timestamp, int toleranceSeconds, DateTimeOffset now)
        {
            if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
                return false;
            var age = now.ToUnixTimeSeconds() - seconds;
            return age <= toleranceSeconds && age >= -toleranceSeconds;
        }

        private static bool AnySecretMatches(
            IReadOnlyList<string> secrets, ReadOnlySpan<byte> body, string? prefix, IReadOnlyList<byte[]> given)
        {
            var matched = false;
            Span<byte> mac = stackalloc byte[HMACSHA256.HashSizeInBytes];
            foreach (var secret in secrets)
            {
                using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secret));
                if (prefix is not null)
                    hmac.AppendData(Encoding.UTF8.GetBytes(prefix));
                hmac.AppendData(body);
                hmac.GetHashAndReset(mac);
                // Every secret and every candidate is compared: no early exit on a match.
                foreach (var candidate in given)
                    matched |= candidate.Length == mac.Length && CryptographicOperations.FixedTimeEquals(candidate, mac);
            }
            return matched;
        }

        // A 32-byte digest as 64 hex characters, or as base64.
        private static byte[]? DecodeDigest(string value)
        {
            if (value.Length == 64)
                return DecodeHex(value);
            var buffer = new byte[48];
            return Convert.TryFromBase64String(value, buffer, out var written) && written == HMACSHA256.HashSizeInBytes
                ? buffer[..written]
                : null;
        }

        private static byte[]? DecodeHex(string value)
        {
            if (value.Length != 64)
                return null;
            try
            {
                return Convert.FromHexString(value);
            }
            catch (FormatException)
            {
                return null;
            }
        }

        /// <summary>Signs <paramref name="body"/> as <c>t=&lt;unix&gt;,v1=&lt;hex&gt;</c> (tests and documentation).</summary>
        internal static string SignTimestamped(string secret, long unixSeconds, ReadOnlySpan<byte> body)
        {
            var t = unixSeconds.ToString(CultureInfo.InvariantCulture);
            return $"t={t},v1={Hex(secret, t + ".", body)}";
        }

        /// <summary>The lowercase hex HMAC-SHA256 of <paramref name="prefix"/> then <paramref name="body"/>.</summary>
        internal static string Hex(string secret, string? prefix, ReadOnlySpan<byte> body)
        {
            using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secret));
            if (prefix is not null)
                hmac.AppendData(Encoding.UTF8.GetBytes(prefix));
            hmac.AppendData(body);
            return Convert.ToHexStringLower(hmac.GetHashAndReset());
        }
    }
}
