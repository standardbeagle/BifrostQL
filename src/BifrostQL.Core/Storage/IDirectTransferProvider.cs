namespace BifrostQL.Core.Storage
{
    /// <summary>What a store holds under one key.</summary>
    /// <param name="Size">The object's length in bytes, as the store reports it.</param>
    /// <param name="ETag">
    /// The store's entity tag, without quotes, or null when it keeps none. Passed back to
    /// <see cref="IDirectTransferProvider.CopyAsync"/> it pins the copy to the object that was measured.
    /// </param>
    public sealed record StoredObject(long Size, string? ETag);

    /// <summary>
    /// A storage provider that can take a file the server never holds (<c>upload:direct</c> columns).
    /// A client's upload lands under a staging key; the write that uses it copies it to the key its
    /// row names. A provider also implements <see cref="IPresignedTransferProvider"/> (the store
    /// itself accepts signed requests) or <see cref="IHostedTransferProvider"/> (BifrostQL's own
    /// routes carry the bytes). The folder listing is what finds a copy a crash left behind.
    /// </summary>
    public interface IDirectTransferProvider : IStorageProvider, IStorageFolderProvider
    {
        /// <summary>The object under <paramref name="fileKey"/>, or null when there is none.</summary>
        Task<StoredObject?> StatAsync(
            StorageBucketConfig bucketConfig, string fileKey, CancellationToken cancellationToken = default);

        /// <summary>
        /// Copies <paramref name="source"/> to <paramref name="destinationKey"/> inside the store and
        /// returns the copy. Fails, leaving no copy behind it knows of, when the object under
        /// <paramref name="sourceKey"/> is no longer the one <paramref name="source"/> describes.
        /// The copy carries <paramref name="contentType"/> and none of the uploader's own metadata.
        /// </summary>
        Task<StoredObject> CopyAsync(
            StorageBucketConfig bucketConfig, string sourceKey, StoredObject source, string destinationKey,
            string contentType, CancellationToken cancellationToken = default);
    }

    /// <summary>A provider whose store accepts signed requests straight from a client.</summary>
    public interface IPresignedTransferProvider : IDirectTransferProvider
    {
        /// <summary>
        /// A URL that accepts one <c>PUT</c> of exactly <paramref name="size"/> bytes of
        /// <paramref name="contentType"/> to <paramref name="fileKey"/>: both headers are signed, so
        /// the store refuses a request that differs in either.
        /// </summary>
        Task<string> CreateUploadUrlAsync(
            StorageBucketConfig bucketConfig, string fileKey, string contentType, long size, TimeSpan lifetime,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// A URL that answers a <c>GET</c> of <paramref name="fileKey"/> with the given
        /// <c>Content-Disposition</c> and <c>Content-Type</c>, both covered by the signature.
        /// </summary>
        Task<string> CreateDownloadUrlAsync(
            StorageBucketConfig bucketConfig, string fileKey, string contentDisposition, string contentType, TimeSpan lifetime,
            CancellationToken cancellationToken = default);
    }

    /// <summary>A provider with no address of its own: BifrostQL's upload route streams into it.</summary>
    public interface IHostedTransferProvider : IDirectTransferProvider
    {
        /// <summary>
        /// Stores exactly <paramref name="size"/> bytes of <paramref name="content"/> under
        /// <paramref name="fileKey"/>, replacing what an earlier attempt left there. Stops reading at the
        /// first buffer past <paramref name="size"/>. Returns false, and stores nothing, when the content
        /// is shorter or longer. The object appears whole or not at all.
        /// </summary>
        Task<bool> ReceiveAsync(
            StorageBucketConfig bucketConfig, string fileKey, Stream content, long size, CancellationToken cancellationToken = default);

        /// <summary>Removes what an interrupted <see cref="ReceiveAsync"/> to <paramref name="fileKey"/> left.</summary>
        Task DiscardPartialAsync(
            StorageBucketConfig bucketConfig, string fileKey, CancellationToken cancellationToken = default);
    }
}
