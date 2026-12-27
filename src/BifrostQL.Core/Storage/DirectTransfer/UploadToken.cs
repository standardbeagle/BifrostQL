using System.Security.Cryptography;
using System.Text;

namespace BifrostQL.Core.Storage.DirectTransfer
{
    /// <summary>
    /// The three forms of one upload token, each derived from the one before and none leading back:
    /// the <b>token</b> the client keeps and names in its write, the <b>route secret</b> in the
    /// address of BifrostQL's own upload route, and the <b>hash</b> the store keeps.
    /// <para>The address is separate from the token because addresses reach access logs, proxies and
    /// browser histories: whoever reads one there can at most send bytes to it, which the write then
    /// measures, and cannot use the upload.</para>
    /// </summary>
    internal static class UploadToken
    {
        private const int Bytes = 32;

        /// <summary>Length of a token and of a route secret: 32 bytes as unpadded base64url.</summary>
        public const int Length = 43;

        private static readonly byte[] RoutePurpose = Encoding.ASCII.GetBytes("bifrostql:upload-route:");

        public static string New() => Encode(RandomNumberGenerator.GetBytes(Bytes));

        /// <summary>The secret in the upload route's address for <paramref name="token"/>.</summary>
        public static string RouteSecretOf(string token)
            => Encode(SHA256.HashData([.. RoutePurpose, .. Encoding.ASCII.GetBytes(token)]));

        /// <summary>What the store keeps for <paramref name="token"/>.</summary>
        public static string HashOf(string token) => HashOfRouteSecret(RouteSecretOf(token));

        /// <summary>What the store keeps for the token whose address carries <paramref name="routeSecret"/>.</summary>
        public static string HashOfRouteSecret(string routeSecret)
            => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(routeSecret))).ToLowerInvariant();

        /// <summary>Whether <paramref name="value"/> has the form of a token or route secret, checked before any lookup.</summary>
        public static bool IsWellFormed(string? value)
        {
            if (value is not { Length: Length })
                return false;
            foreach (var c in value)
            {
                if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
                    return false;
            }
            return true;
        }

        /// <summary>A fresh name for a stored object, 128 random bits in hex.</summary>
        public static string NewObjectName() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        /// <summary>Whether <paramref name="name"/> has the form <see cref="NewObjectName"/> makes.</summary>
        public static bool IsObjectName(string name)
            => name.Length == 32 && name.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

        // Convert, not Base64Url: the library also builds for frameworks without it.
        private static string Encode(byte[] bytes)
            => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
