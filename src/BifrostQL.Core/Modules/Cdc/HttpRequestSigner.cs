using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace BifrostQL.Core.Modules.Cdc
{
    /// <summary>
    /// The HTTP connector sink's request signature (<c>sign: {scheme: hmac-sha256, header, secret,
    /// timestamp}</c>): HMAC-SHA256 keyed on the secret's UTF-8 bytes. With a timestamp the header
    /// is <c>t=&lt;unix seconds&gt;,v1=&lt;hex&gt;</c> over the bytes of <c>"&lt;t&gt;.&lt;body&gt;"</c> (the
    /// form inbound hooks verify as <c>timestamped-hmac-sha256</c>); without one it is the hex
    /// HMAC of the body alone. Lowercase hex.
    /// </summary>
    public static class HttpRequestSigner
    {
        /// <summary>The only scheme today.</summary>
        public const string SchemeHmacSha256 = "hmac-sha256";

        /// <summary>The header value for <paramref name="body"/> signed at <paramref name="unixSeconds"/> (null: no timestamp).</summary>
        public static string Sign(ReadOnlySpan<byte> body, string secret, long? unixSeconds)
        {
            ArgumentNullException.ThrowIfNull(secret);
            var key = Encoding.UTF8.GetBytes(secret);
            if (unixSeconds is not long t)
                return Convert.ToHexString(HMACSHA256.HashData(key, body)).ToLowerInvariant();
            var stamp = t.ToString(CultureInfo.InvariantCulture);
            var prefix = Encoding.UTF8.GetBytes(stamp + ".");
            var signed = new byte[prefix.Length + body.Length];
            prefix.CopyTo(signed, 0);
            body.CopyTo(signed.AsSpan(prefix.Length));
            return "t=" + stamp + ",v1=" + Convert.ToHexString(HMACSHA256.HashData(key, signed)).ToLowerInvariant();
        }
    }
}
