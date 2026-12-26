using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;

namespace BifrostQL.Core.Storage.DirectTransfer
{
    /// <summary>What BifrostQL's own upload route needs of an open upload, found by the secret in its address.</summary>
    internal sealed class HostedUpload
    {
        private readonly IHostedTransferProvider _provider;
        private readonly StorageBucketConfig _bucket;
        private readonly string _fileKey;

        private HostedUpload(IHostedTransferProvider provider, StorageBucketConfig bucket, UploadRecord record)
        {
            _provider = provider;
            _bucket = bucket;
            _fileKey = record.FileKey;
            Size = record.Size;
            ContentType = record.ContentType;
            Id = record.TokenHash;
            Owner = record.Owner;
        }

        /// <summary>One value per upload; not a secret.</summary>
        public string Id { get; }

        /// <summary>Who asked for the upload, which is not proof of who sends it.</summary>
        public UploadOwner Owner { get; }

        public long Size { get; }
        public string ContentType { get; }

        /// <summary>
        /// The upload <paramref name="routeSecret"/> opens in this database, or null: no such token,
        /// one used or expired, or one for a store that takes its uploads itself.
        /// </summary>
        public static async Task<HostedUpload?> FindAsync(
            IDbModel model, IDbConnFactory connFactory, FileStorageService storage, string routeSecret, DateTimeOffset now,
            CancellationToken cancellationToken)
        {
            if (UploadStore.Of(model, connFactory) is not { } store
                || await store.FindOpenAsync(UploadToken.HashOfRouteSecret(routeSecret), now, cancellationToken) is not { } record
                || DirectUploads.FindColumn(model, record.Table, record.Column) is not var (table, column)
                || DirectUploads.Locate(table, column, record.FileKey) is not { IsStaged: true }
                || !UploadStoreConfig.IsDirect(column)
                || storage.GetBucketConfig(table, column, model) is not { } bucket
                || storage.ProviderFor(bucket) is not IHostedTransferProvider provider)
                return null;
            return new HostedUpload(provider, bucket, record);
        }

        /// <summary>Stores the bytes when they are exactly <see cref="Size"/> many and none were stored before.</summary>
        public Task<ReceiveOutcome> ReceiveAsync(Stream content, CancellationToken cancellationToken)
            => _provider.ReceiveAsync(_bucket, _fileKey, content, Size, cancellationToken);
    }
}
