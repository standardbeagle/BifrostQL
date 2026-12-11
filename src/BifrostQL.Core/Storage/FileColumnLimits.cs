namespace BifrostQL.Core.Storage
{
    /// <summary>
    /// What an upload to a file column is held to: the size cap and the accepted content types.
    /// <see cref="FileStorageService.GetEnforcedLimits"/> resolves it, the upload enforces it, and
    /// <c>_dbSchema</c> publishes it per column as <c>file { maxSize accept }</c>.
    /// </summary>
    public sealed record FileColumnLimits(long MaxSize, IReadOnlyList<string>? Accept)
    {
        /// <summary>
        /// The smaller of the bucket's and the column's size cap, and the accept list a picker
        /// should offer: the column's <c>accept</c> when it declares one, else the bucket's
        /// <c>allowedMimeTypes</c>, else null (any type). The upload checks both lists, so a
        /// column list wider than the bucket's still meets the bucket's refusal.
        /// </summary>
        public static FileColumnLimits From(StorageBucketConfig bucket, FileColumnConfig? column)
        {
            ArgumentNullException.ThrowIfNull(bucket);
            var maxSize = bucket.MaxFileSize;
            if (column?.MaxFileSize is { } columnMax && columnMax < maxSize)
                maxSize = columnMax;
            var accept = column?.AcceptMimeTypes is { Length: > 0 } columnAccept
                ? columnAccept
                : bucket.AllowedMimeTypes is { Length: > 0 } bucketAccept ? bucketAccept : null;
            return new FileColumnLimits(maxSize, accept);
        }
    }
}
