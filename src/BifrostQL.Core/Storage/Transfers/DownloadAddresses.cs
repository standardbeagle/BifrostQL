using BifrostQL.Core.Model;

namespace BifrostQL.Core.Storage.Transfers
{
    /// <summary>The address <c>_fileDownload</c> answers for a stored file.</summary>
    internal sealed class DownloadAddresses
    {
        private readonly FileStorageService _storage;

        public DownloadAddresses(FileStorageService storage)
        {
            _storage = storage;
        }

        /// <summary>
        /// An address that serves the file <paramref name="pointer"/> names until
        /// <paramref name="expiresAt"/>, <paramref name="expirationMinutes"/> from now. The caller has
        /// passed the row's read. With a <paramref name="disposition"/> (<c>INLINE</c>,
        /// <c>ATTACHMENT</c>) the address says how the file is shown and covers it with its signature, so
        /// whoever holds it can change neither.
        ///
        /// <para>Without one the provider answers its own address, on S3 a signed one, as it did before
        /// dispositions existed. An <c>upload:hosted</c> column never answers a store's address: it
        /// answers this host's, for a file to save.</para>
        /// </summary>
        public async Task<string> AddressAsync(
            ITransferRoutes? routes, string? endpoint, IDbTable table, ColumnDto column, IDbModel model,
            FileMetadata pointer, string? disposition, IDictionary<string, object?> userContext,
            int expirationMinutes, DateTimeOffset expiresAt, CancellationToken cancellationToken)
        {
            var transfers = FileTransfers.Of(_storage, table, column, model)
                ?? throw new InvalidOperationException($"No storage configuration found for {table.DbName}.{column.ColumnName}");
            if (disposition is null && transfers.Mode != FileUploadMode.Hosted)
                return await _storage.GetFileUrlAsync(table, column, model, pointer, expirationMinutes, expiresAt, cancellationToken);

            var inline = disposition == "INLINE";
            if (transfers.Presigned is { } presigned)
            {
                var (shown, contentType, _) = FilePresentation.For(pointer.ContentType, pointer.OriginalName, inline);
                return await presigned.CreateDownloadUrlAsync(
                    transfers.Bucket, pointer.FileKey, shown, contentType, expiresAt, cancellationToken);
            }
            if (transfers.Hosted is null || routes is null)
                throw FileStorageErrors.TransferUnavailable("This file's storage has no address a browser can open.");
            return routes.DownloadAddress(
                new SharedFile(endpoint, TokenUploads.NameOf(table), column.DbName, pointer.FileKey,
                    pointer.OriginalName, pointer.ContentType, inline, TokenUploads.OwnerOf(model, userContext)), expiresAt);
        }
    }
}
