using System.Security.Cryptography;
using System.Text.Json;
using BifrostQL.Core.Storage.DirectTransfer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;

namespace BifrostQL.Server.Transfers
{
    /// <summary>
    /// Makes and reads the addresses of BifrostQL's own transfer routes. A download address carries
    /// everything it serves sealed with the host's Data Protection key: a changed byte fails its
    /// authentication (compared in constant time) and the expiry is inside the seal. Hosts behind one
    /// address must share those keys and one application name.
    /// </summary>
    internal sealed class DirectTransferRoutes : IDirectTransferRoutes
    {
        public const string UploadPath = "/_upload";
        public const string DownloadPath = "/_blob";
        public const string SealParameter = "s";

        /// <summary>Where <see cref="DirectTransferMiddleware"/> leaves the path base its routes are mounted under.</summary>
        internal const string PathBaseItemKey = "bifrost.direct-transfer-base";

        // Longer than any seal of a file key, a name of 255 characters and the names of a table and column.
        private const int MaxSealLength = 8 * 1024;
        private const string Purpose = "BifrostQL.DirectTransfer.Download.v1";

        private readonly IDataProtectionProvider _protection;
        private readonly TimeProvider _time;
        private readonly IHttpContextAccessor? _request;

        public DirectTransferRoutes(IDataProtectionProvider protection, TimeProvider time, IHttpContextAccessor? request)
        {
            _protection = protection;
            _time = time;
            _request = request;
        }

        private sealed record Sealed(SharedFile File, long ExpiresAt);

        public string UploadAddress(string routeSecret) => $"{PathBase}{UploadPath}/{routeSecret}";

        public string DownloadAddress(SharedFile file, DateTimeOffset expiresAt)
        {
            var payload = JsonSerializer.Serialize(new Sealed(file, expiresAt.ToUnixTimeMilliseconds()));
            return $"{PathBase}{DownloadPath}?{SealParameter}={_protection.CreateProtector(Purpose).Protect(payload)}";
        }

        /// <summary>The file <paramref name="seal"/> serves now, or null: changed, expired or not one of this host's.</summary>
        public SharedFile? Open(string? seal)
        {
            if (string.IsNullOrEmpty(seal) || seal.Length > MaxSealLength)
                return null;
            Sealed? opened;
            try
            {
                opened = JsonSerializer.Deserialize<Sealed>(_protection.CreateProtector(Purpose).Unprotect(seal));
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
            {
                return null;
            }
            return opened is not null && _time.GetUtcNow().ToUnixTimeMilliseconds() < opened.ExpiresAt ? opened.File : null;
        }

        private string PathBase => _request?.HttpContext?.Items[PathBaseItemKey] as string ?? "";
    }
}
