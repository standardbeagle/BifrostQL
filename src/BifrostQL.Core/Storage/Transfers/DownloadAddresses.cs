using BifrostQL.Core.Model;

namespace BifrostQL.Core.Storage.Transfers
{
    /// <summary>Addresses that hand a stored file to a browser without the host in between, or through its own route.</summary>
    internal sealed class DownloadAddresses
    {
        private readonly FileStorageService _storage;

        public DownloadAddresses(FileStorageService storage)
        {
            _storage = storage;
        }

        /// <summary>
        /// An address that serves the file <paramref name="pointer"/> names until
        /// <paramref name="expiresAt"/>. The caller has passed the row's read; the address says how the
        /// file is shown and covers it with its signature, so whoever holds it can change neither.
        /// </summary>
        public async Task<string> AddressAsync(
            ITransferRoutes? routes, string? endpoint, IDbTable table, ColumnDto column, IDbModel model,
            FileMetadata pointer, bool inline, IDictionary<string, object?> userContext, DateTimeOffset expiresAt, CancellationToken cancellationToken)
        {
            var bucket = _storage.GetBucketConfig(table, column, model)
                ?? throw new InvalidOperationException($"No storage configuration found for {table.DbName}.{column.ColumnName}");
            switch (_storage.ProviderFor(bucket))
            {
                case IPresignedTransferProvider presigned:
                    var (disposition, contentType, _) = FilePresentation.For(pointer.ContentType, pointer.OriginalName, inline);
                    return await presigned.CreateDownloadUrlAsync(
                        bucket, pointer.FileKey, disposition, contentType, expiresAt, cancellationToken);
                case IHostedTransferProvider when routes is not null:
                    return routes.DownloadAddress(
                        new SharedFile(endpoint, TokenUploads.NameOf(table), column.DbName, pointer.FileKey,
                            pointer.OriginalName, pointer.ContentType, inline, TokenUploads.OwnerOf(model, userContext)), expiresAt);
                default:
                    throw FileStorageErrors.TransferUnavailable("This file's storage has no address a browser can open.");
            }
        }
    }
}
