using System.Buffers;
using BifrostQL.Core.Model;

namespace BifrostQL.Core.Storage
{
    /// <summary>
    /// Service for managing file storage operations with database integration.
    /// Handles upload, download, and metadata management for file columns.
    /// </summary>
    public sealed class FileStorageService
    {
        private readonly StorageProviderFactory _providerFactory;
        private readonly StorageBucketConfig? _databaseDefaultConfig;

        /// <summary>
        /// How long an <c>insertWithFiles</c> may take to store its files before it is refused and
        /// what it stored is removed. The provider must honour its cancellation token.
        /// </summary>
        internal TimeSpan InsertUploadTimeout { get; init; } = TimeSpan.FromMinutes(5);

        public FileStorageService(StorageProviderFactory? providerFactory = null, StorageBucketConfig? databaseDefaultConfig = null)
        {
            _providerFactory = providerFactory ?? new StorageProviderFactory();
            _databaseDefaultConfig = databaseDefaultConfig;
        }

        /// <summary>
        /// Gets the storage bucket configuration for a specific column.
        /// Resolves in order: column metadata > table metadata > database metadata
        /// </summary>
        public StorageBucketConfig? GetBucketConfig(IDbTable table, ColumnDto column, IDbModel model)
        {
            // Check column-level storage config
            var columnConfig = column.GetMetadataValue(MetadataKeys.Storage.Config);
            if (!string.IsNullOrWhiteSpace(columnConfig))
            {
                var config = StorageBucketConfig.FromMetadata(columnConfig);
                if (config != null)
                    return config;
            }

            // Check table-level storage config
            var tableConfig = table.GetMetadataValue(MetadataKeys.Storage.Config);
            if (!string.IsNullOrWhiteSpace(tableConfig))
            {
                var config = StorageBucketConfig.FromMetadata(tableConfig);
                if (config != null)
                    return config;
            }

            // Then the model-wide default bucket (`:root { storage: ... }`), then the host's.
            return StorageBucketConfig.FromMetadata(model.GetMetadataValue(MetadataKeys.Storage.Config))
                ?? _databaseDefaultConfig;
        }

        /// <summary>
        /// Checks if a column is configured as a file storage column
        /// </summary>
        public bool IsFileStorageColumn(IDbTable table, ColumnDto column, IDbModel model) => IsFileColumn(column);

        /// <summary>
        /// Whether the column's own <c>file</c> tag or <c>storage</c> bucket makes it a file column.
        /// A table, model or host bucket only says where its file columns store: counting every
        /// column of the table would read text a caller may write as a reference to a stored file.
        /// </summary>
        internal static bool IsFileColumn(ColumnDto column)
            => !string.IsNullOrWhiteSpace(column.GetMetadataValue(MetadataKeys.FileStorage.File))
                || StorageBucketConfig.FromMetadata(column.GetMetadataValue(MetadataKeys.Storage.Config)) != null;

        /// <summary>
        /// Gets the file storage configuration for a column
        /// </summary>
        public FileColumnConfig? GetFileColumnConfig(ColumnDto column)
        {
            var fileTag = column.GetMetadataValue(MetadataKeys.FileStorage.File);
            if (string.IsNullOrWhiteSpace(fileTag))
                return null;

            return FileColumnConfig.FromMetadata(fileTag);
        }

        /// <summary>
        /// The limits an upload to <paramref name="column"/> is held to, or null when it is not a
        /// file column (or no bucket is configured for it): the smaller of the bucket's and the
        /// column's <c>maxSize</c>, and the content types the column's <c>accept</c> (else the
        /// bucket's <c>allowedMimeTypes</c>) lets through. <see cref="UploadFileAsync"/> enforces
        /// these, and <c>_dbSchema</c> publishes them as the column's <c>file</c>, so a client
        /// refuses what the server would before sending it.
        /// </summary>
        public FileColumnLimits? GetEnforcedLimits(IDbTable table, ColumnDto column, IDbModel model)
        {
            if (!IsFileStorageColumn(table, column, model))
                return null;
            var bucketConfig = GetBucketConfig(table, column, model);
            if (bucketConfig is null)
                return null;
            return FileColumnLimits.From(bucketConfig, GetFileColumnConfig(column));
        }

        /// <summary>
        /// Uploads a file and returns the file metadata to store in the database.
        /// </summary>
        /// <remarks>
        /// <para>Residual limitation: <paramref name="content"/> arrives as a fully
        /// materialized <c>byte[]</c> because the GraphQL argument binder
        /// deserializes the whole upload before this method is ever called, so a
        /// large payload is already buffered in memory by the time any size check
        /// here can run. This method rejects as early as possible (before any
        /// storage I/O) to avoid compounding that with a second full copy on top
        /// of an oversized buffer, but it cannot prevent the initial buffering.
        /// Closing that gap fully would require switching the resolver's "file"
        /// argument to a stream/Content-Length-gated upload path.</para>
        ///
        /// <para><b>The storage key is never caller-supplied</b> (invariant 8a,
        /// .claude/rules/protocol-adapter-security.md). It is always a fresh,
        /// non-deterministic <see cref="FileMetadata.GenerateFileKey"/>, and this
        /// method exposes no storage-key parameter — the rule is enforced by the
        /// signature, not by every call site remembering it. A caller that owns a
        /// deterministic address/row mapping (see <see cref="S3ObjectKeyMap"/>) must
        /// keep that address in the row's file pointer and let the bytes land on a
        /// fresh key. Writing at the address would make the upload an in-place
        /// overwrite of the row's current content, BEFORE the mutation pipeline (the
        /// actual write gate) has authorized anything, so a caller who can merely SEE
        /// the row could destroy its content with a write the pipeline then vetoes,
        /// and the compensating delete would finish the job by orphaning the pointer.
        /// A fresh key makes the compensating path incapable of touching a
        /// pre-existing blob — structural, not a matter of call ordering. See the
        /// "address is not a storage key" rule in Storage/README.md.</para>
        /// </remarks>
        /// <param name="customMetadata">Caller-supplied metadata persisted alongside the file pointer.</param>
        public async Task<FileMetadata> UploadFileAsync(
            IDbTable table,
            ColumnDto column,
            IDbModel model,
            string recordId,
            byte[] content,
            string? originalFileName = null,
            string? contentType = null,
            IReadOnlyDictionary<string, string>? customMetadata = null,
            CancellationToken cancellationToken = default)
        {
            var metadata = NewPointer(table, column, model,
                FileMetadata.GenerateFileKey(table.DbName, column.ColumnName, recordId, originalFileName),
                content.Length, ContentTag(content), originalFileName, contentType, customMetadata);
            await StoreAsync(table, column, model, metadata, content, cancellationToken);
            return metadata;
        }

        /// <summary>
        /// The pointer for the file of a row that does not exist yet (<see cref="Resolvers.FileInsert"/>),
        /// made before anything is stored so the insert's whole chain sees the value it writes;
        /// <see cref="StoreAsync"/> then stores the bytes. The key is a fresh GUID: the row has no
        /// key to name it by, and nothing the caller sent is in it, its file extension included.
        /// </summary>
        internal FileMetadata NewRowPointer(
            IDbTable table, ColumnDto column, IDbModel model, byte[] content, string? originalFileName, string? contentType)
            => NewPointer(table, column, model,
                FileMetadata.GenerateFileKey(table.DbName, column.ColumnName, Guid.NewGuid().ToString("N")),
                content.Length, ContentTag(content), originalFileName, contentType, customMetadata: null);

        /// <summary>
        /// The pointer for a file already in the column's bucket, measured there
        /// (<see cref="Transfers.TokenUploads"/>): its size and entity tag are the store's.
        /// </summary>
        internal FileMetadata NewTransferPointer(
            IDbTable table, ColumnDto column, IDbModel model, string fileKey, StoredObject stored, string? originalFileName, string contentType)
            => NewPointer(table, column, model, fileKey, stored.Size, stored.ETag, originalFileName, contentType, customMetadata: null);

        // Computed once at upload, so every upload path (GraphQL resolver and protocol adapters
        // alike) persists the same ETag definition.
        private static string ContentTag(byte[] content)
            => System.Convert.ToHexString(System.Security.Cryptography.MD5.HashData(content)).ToLowerInvariant();

        // BucketName/ProviderType are recorded for informational/audit purposes only — they are
        // never read back as the storage target (see DownloadFileAsync/DeleteFileAsync/
        // GetFileUrlAsync, which always resolve the target bucket from the column's configuration,
        // not from this row-persisted value). No access URL is recorded either: it is a capability
        // that expires, and storing it in the column JSON would copy it into history/CDC/audit as a
        // dead-or-leaked credential (finding M25). Access URLs are computed on read by GetFileUrlAsync.
        private FileMetadata NewPointer(
            IDbTable table, ColumnDto column, IDbModel model, string fileKey, long size, string? etag,
            string? originalFileName, string? contentType, IReadOnlyDictionary<string, string>? customMetadata)
        {
            var bucketConfig = GetBucketConfig(table, column, model)
                ?? throw new InvalidOperationException($"No storage configuration found for {table.DbName}.{column.ColumnName}");
            return new FileMetadata
            {
                FileKey = fileKey,
                OriginalName = originalFileName,
                ContentType = contentType,
                Size = size,
                // The row's value is read by clients, whom a hosted column tells nothing of its store.
                BucketName = Transfers.FileTransfers.ModeOf(column) == FileUploadMode.Hosted ? null : bucketConfig.BucketName,
                ProviderType = bucketConfig.ProviderType,
                UploadedAt = DateTime.UtcNow,
                ETag = etag,
                CustomMetadata = customMetadata is { Count: > 0 }
                    ? new Dictionary<string, string>(customMetadata)
                    : null,
            };
        }

        /// <summary>
        /// Stores <paramref name="content"/> at <paramref name="pointer"/>'s key, after holding it to
        /// the column's limits. Internal, and its callers are handed a pointer this class made: a
        /// caller-chosen key would break the rule <see cref="UploadFileAsync"/> documents.
        /// </summary>
        internal async Task StoreAsync(
            IDbTable table, ColumnDto column, IDbModel model, FileMetadata pointer, byte[] content, CancellationToken cancellationToken)
        {
            // The one door bytes sent to the server pass on every surface, so a column of uploads by token takes none here.
            RefuseInlineContent(column);
            var bucketConfig = CheckLimits(table, column, model, content.Length, pointer.ContentType);

            // The provider's return value (an opaque storage reference) is not persisted: see NewPointer.
            await _providerFactory.GetProvider(bucketConfig)
                .UploadAsync(bucketConfig, pointer.FileKey, content, pointer.ContentType, cancellationToken);
        }

        /// <summary>Refuses bytes in the write of a column that takes an upload token (<c>upload</c>).</summary>
        internal static void RefuseInlineContent(ColumnDto column)
        {
            if (Transfers.FileTransfers.TakesTokens(column))
                throw FileStorageErrors.UploadTokenRequired();
        }

        /// <summary>The provider that holds <paramref name="bucketConfig"/>'s files.</summary>
        internal IStorageProvider ProviderFor(StorageBucketConfig bucketConfig) => _providerFactory.GetProvider(bucketConfig);

        /// <summary>
        /// Holds a file to the column's size and content-type limits, without storing it, and
        /// returns the bucket it would go to.
        /// </summary>
        internal StorageBucketConfig CheckLimits(IDbTable table, ColumnDto column, IDbModel model, long size, string? contentType)
        {
            var bucketConfig = GetBucketConfig(table, column, model)
                ?? throw new InvalidOperationException($"No storage configuration found for {table.DbName}.{column.ColumnName}");
            var columnConfig = GetFileColumnConfig(column);

            // Enforce the more restrictive of the bucket-level and column-level
            // max size, before any storage write (fix for size-cap-after-buffering
            // and for per-column limits never being enforced).
            var effectiveMaxSize = FileColumnLimits.From(bucketConfig, columnConfig).MaxSize;

            if (size > effectiveMaxSize)
            {
                throw FileStorageErrors.FileTooLarge(size, effectiveMaxSize);
            }

            // Validate MIME type against the bucket's allow-list. A configured
            // allow-list with no client-supplied content type is rejected
            // (fail-closed) rather than silently bypassed, since the client hint
            // is otherwise spoofable and omission must not be a bypass.
            ValidateMimeType(bucketConfig.AllowedMimeTypes, contentType, "storage bucket");

            // Enforce the per-column accept list (fix: per-column config was
            // parsed but never checked), same fail-closed semantics.
            ValidateMimeType(columnConfig?.AcceptMimeTypes, contentType, "column");
            return bucketConfig;
        }

        /// <summary>
        /// Validates <paramref name="contentType"/> against an allow-list. When
        /// <paramref name="allowedMimeTypes"/> is configured, a missing/empty
        /// content type is rejected rather than skipped, since an absent client
        /// hint must not bypass a configured allow-list.
        /// </summary>
        private static void ValidateMimeType(string[]? allowedMimeTypes, string? contentType, string scope)
        {
            if (allowedMimeTypes is not { Length: > 0 })
                return;

            if (string.IsNullOrEmpty(contentType))
            {
                throw FileStorageErrors.ContentTypeRequired(scope);
            }

            if (!allowedMimeTypes.Any(m =>
                m.Equals(contentType, StringComparison.OrdinalIgnoreCase) ||
                (m.EndsWith("/*") && contentType.StartsWith(m[..^1], StringComparison.OrdinalIgnoreCase))))
            {
                throw FileStorageErrors.ContentTypeNotAllowed(contentType, scope, allowedMimeTypes);
            }
        }

        /// <summary>
        /// Downloads a file by its metadata. The storage target (bucket/provider)
        /// is always resolved from the column's configuration via
        /// <see cref="GetBucketConfig"/> — never from <paramref name="metadata"/>'s
        /// row-persisted <c>BucketName</c>/<c>ProviderType</c>, which is an
        /// ordinary writable column value an attacker could set to point at an
        /// arbitrary bucket/provider. Only <see cref="FileMetadata.FileKey"/> (the
        /// object key within the configured bucket) is taken from the row, and it
        /// is still validated by the provider's normal key/traversal guards
        /// against that configured bucket.
        /// </summary>
        public async Task<byte[]> DownloadFileAsync(
            IDbTable table,
            ColumnDto column,
            IDbModel model,
            FileMetadata metadata,
            CancellationToken cancellationToken = default)
        {
            var bucketConfig = GetBucketConfig(table, column, model)
                ?? throw new InvalidOperationException($"No storage configuration found for {table.DbName}.{column.ColumnName}");

            var provider = _providerFactory.GetProvider(bucketConfig);
            return await provider.DownloadAsync(bucketConfig, metadata.FileKey, cancellationToken);
        }

        /// <summary>
        /// Streams <paramref name="count"/> bytes starting at <paramref name="offset"/>
        /// from the stored object into <paramref name="destination"/>, without
        /// materializing the whole object in memory. This is the range/partial read
        /// path the S3 front door serves GetObject through: a full read is just
        /// <c>offset=0, count=Size</c>, still streamed rather than buffered.
        ///
        /// <para>The storage target (bucket/provider) is resolved from the column's
        /// configuration exactly as <see cref="DownloadFileAsync"/> does — never from
        /// the row-persisted <c>BucketName</c>/<c>ProviderType</c>, which an attacker
        /// could repoint. The provider positions the read
        /// (<see cref="IStorageProvider.OpenReadRangeAsync"/>: S3 asks for the byte range,
        /// a seekable stream seeks), and the copy never reads past
        /// <paramref name="offset"/> + <paramref name="count"/>.</para>
        /// </summary>
        public async Task CopyRangeToAsync(
            IDbTable table,
            ColumnDto column,
            IDbModel model,
            FileMetadata metadata,
            Stream destination,
            long offset,
            long count,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(destination);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            ArgumentOutOfRangeException.ThrowIfNegative(count);

            var bucketConfig = GetBucketConfig(table, column, model)
                ?? throw new InvalidOperationException($"No storage configuration found for {table.DbName}.{column.ColumnName}");

            var provider = _providerFactory.GetProvider(bucketConfig);

            await using var source = await provider.OpenReadRangeAsync(
                bucketConfig, metadata.FileKey, offset, count, cancellationToken);
            await CopyExactAsync(source, destination, count, cancellationToken);
        }

        // Copies at most 'count' bytes and never one more, so a range read cannot
        // over-read into the rest of the object. Stops early if the source ends
        // (a truncated blob) rather than spinning.
        private static async Task CopyExactAsync(Stream source, Stream destination, long count, CancellationToken cancellationToken)
        {
            if (count == 0)
                return;

            var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                var remaining = count;
                while (remaining > 0)
                {
                    var toRead = (int)Math.Min(buffer.Length, remaining);
                    var read = await source.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken);
                    if (read == 0)
                        break; // source ended early; copy what exists, never over-read
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    remaining -= read;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        /// <summary>
        /// Deletes a file by its metadata. See <see cref="DownloadFileAsync"/> for
        /// why the storage target always comes from the column's configuration,
        /// never from row-persisted metadata.
        /// </summary>
        public async Task DeleteFileAsync(
            IDbTable table,
            ColumnDto column,
            IDbModel model,
            FileMetadata metadata,
            CancellationToken cancellationToken = default)
        {
            // Fail closed rather than silently skipping: a missing storage
            // configuration with a live file pointer would otherwise let the
            // caller clear the DB record while orphaning the underlying object.
            var bucketConfig = GetBucketConfig(table, column, model)
                ?? throw new InvalidOperationException($"No storage configuration found for {table.DbName}.{column.ColumnName}");

            var provider = _providerFactory.GetProvider(bucketConfig);
            await provider.DeleteAsync(bucketConfig, metadata.FileKey, cancellationToken);
        }

        /// <summary>
        /// Gets a presigned URL for temporary file access. See
        /// <see cref="DownloadFileAsync"/> for why the storage target always
        /// comes from the column's configuration, never from row-persisted
        /// metadata.
        /// </summary>
        public async Task<string> GetFileUrlAsync(
            IDbTable table,
            ColumnDto column,
            IDbModel model,
            FileMetadata metadata,
            int expirationMinutes = 15,
            CancellationToken cancellationToken = default)
        {
            RefuseStoreAddress(column);
            var bucketConfig = GetBucketConfig(table, column, model)
                ?? throw new InvalidOperationException($"No storage configuration found for {table.DbName}.{column.ColumnName}");

            var effectiveExpiration = ClampUrlExpirationMinutes(bucketConfig, expirationMinutes);
            var provider = _providerFactory.GetProvider(bucketConfig);
            return await provider.GetPresignedUrlAsync(bucketConfig, metadata.FileKey, effectiveExpiration, forUpload: false);
        }

        /// <summary>
        /// <see cref="GetFileUrlAsync(IDbTable, ColumnDto, IDbModel, FileMetadata, int, CancellationToken)"/>
        /// for a caller that reports <paramref name="expiresAt"/>, <paramref name="expirationMinutes"/>
        /// from now on the host's clock: a provider that signs an instant signs that one.
        /// </summary>
        internal Task<string> GetFileUrlAsync(
            IDbTable table, ColumnDto column, IDbModel model, FileMetadata metadata, int expirationMinutes,
            DateTimeOffset expiresAt, CancellationToken cancellationToken)
        {
            RefuseStoreAddress(column);
            return GetBucketConfig(table, column, model) is { } bucket && ProviderFor(bucket) is IPresignedTransferProvider presigned
                ? presigned.CreateDownloadUrlAsync(
                    bucket, metadata.FileKey, contentDisposition: null, contentType: null, expiresAt, cancellationToken)
                : GetFileUrlAsync(table, column, model, metadata, expirationMinutes, cancellationToken);
        }

        // Every address a provider makes for a reader without a disposition is asked for above.
        private static void RefuseStoreAddress(ColumnDto column)
        {
            if (Transfers.FileTransfers.ModeOf(column) == FileUploadMode.Hosted)
                throw FileStorageErrors.TransferUnavailable("This column's files are served by this host only.");
        }

        /// <summary>
        /// Resolves the effective presigned-URL lifetime for a caller-supplied
        /// <paramref name="expirationMinutes"/>: clamped down to the bucket's
        /// configured <see cref="StorageBucketConfig.MaxPresignedUrlExpirationMinutes"/>
        /// ceiling (the client can only narrow). A non-positive value is
        /// rejected as a <see cref="Resolvers.BifrostExecutionError"/> rather
        /// than reaching the provider (where <c>int.MaxValue</c> previously
        /// surfaced as an unmapped <see cref="ArgumentOutOfRangeException"/>
        /// from <c>DateTime.AddMinutes</c> — finding M25).
        /// </summary>
        public int ClampUrlExpirationMinutes(IDbTable table, ColumnDto column, IDbModel model, int expirationMinutes)
        {
            var bucketConfig = GetBucketConfig(table, column, model)
                ?? throw new InvalidOperationException($"No storage configuration found for {table.DbName}.{column.ColumnName}");
            return ClampUrlExpirationMinutes(bucketConfig, expirationMinutes);
        }

        private static int ClampUrlExpirationMinutes(StorageBucketConfig bucketConfig, int expirationMinutes)
        {
            if (expirationMinutes <= 0)
                throw new Resolvers.BifrostExecutionError(
                    $"expirationMinutes must be a positive number of minutes; got {expirationMinutes}.");
            return Math.Min(Math.Min(expirationMinutes, bucketConfig.MaxPresignedUrlExpirationMinutes), LongestUrlMinutes);
        }

        // Seven days, the most an S3 signature allows; BifrostQL's own addresses keep to it too.
        private const int LongestUrlMinutes = 7 * 24 * 60;
    }
}
