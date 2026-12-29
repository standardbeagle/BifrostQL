using BifrostQL.Core.Model;

namespace BifrostQL.Core.Storage.Transfers
{
    /// <summary>
    /// How one column's files travel, and the only place that decides it: by the column's <c>upload</c>
    /// setting, never by what its provider could do. A provider with signed addresses of its own is
    /// asked for one only when the column says <c>upload:presigned</c>; every other column's files go
    /// through this host.
    /// </summary>
    /// <remarks>
    /// Dropping presigned transfers takes <see cref="Presigned"/>, <see cref="FileUploadMode.Presigned"/>,
    /// <see cref="IPresignedTransferProvider"/> and the branches the compiler then points at.
    /// </remarks>
    internal sealed record FileTransfers(StorageBucketConfig Bucket, FileUploadMode Mode, IStorageProvider Provider)
    {
        /// <summary>The transfers of <paramref name="column"/>, or null when it has no storage.</summary>
        public static FileTransfers? Of(FileStorageService storage, IDbTable table, ColumnDto column, IDbModel model)
            => storage.GetBucketConfig(table, column, model) is { } bucket
                ? new FileTransfers(bucket, ModeOf(column), storage.ProviderFor(bucket))
                : null;

        public static FileUploadMode ModeOf(ColumnDto column)
            => FileColumnConfig.FromMetadata(column.GetMetadataValue(MetadataKeys.FileStorage.File))?.Upload ?? FileUploadMode.InWrite;

        /// <summary>Whether <paramref name="column"/> takes its bytes only by upload token.</summary>
        public static bool TakesTokens(ColumnDto column) => ModeOf(column) != FileUploadMode.InWrite;

        /// <summary>The provider whose own addresses this column hands to its callers; null when the column did not ask for that or the provider has none.</summary>
        public IPresignedTransferProvider? Presigned => Mode == FileUploadMode.Presigned ? Provider as IPresignedTransferProvider : null;

        /// <summary>The provider this host's transfer routes read and write for the column; null for a presigned one.</summary>
        public IHostedTransferProvider? Hosted => Mode == FileUploadMode.Presigned ? null : Provider as IHostedTransferProvider;
    }
}
