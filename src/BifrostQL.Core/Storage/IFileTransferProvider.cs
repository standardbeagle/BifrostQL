namespace BifrostQL.Core.Storage
{
    /// <summary>What a store holds under one key.</summary>
    /// <param name="Size">The object's length in bytes, as the store reports it.</param>
    /// <param name="ETag">
    /// The store's entity tag, without quotes, or null when it keeps none. Passed back to
    /// <see cref="IFileTransferProvider.CopyAsync"/> it pins the copy to the object that was measured.
    /// </param>
    public sealed record StoredObject(long Size, string? ETag);

    /// <summary>
    /// A storage provider that takes a file apart from the write that names it (<c>upload</c> columns).
    /// A client's upload lands under a staging key; the write that uses it copies it to the key its
    /// row names. A provider also implements <see cref="IHostedTransferProvider"/> (BifrostQL's own
    /// routes carry the bytes) and, where the store itself answers signed requests,
    /// <see cref="IPresignedTransferProvider"/>. Which one a column uses is its own setting. The folder listing is what finds a copy a crash left behind.
    /// </summary>
    public interface IFileTransferProvider : IStorageProvider, IStorageFolderProvider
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

    /// <summary>A request a client may make: a <c>PUT</c> to <paramref name="Url"/> with every one of <paramref name="Headers"/>.</summary>
    public sealed record PresignedUpload(string Url, IReadOnlyDictionary<string, string> Headers);

    /// <summary>What <see cref="IHostedTransferProvider.ReceiveAsync"/> did with a file.</summary>
    public enum ReceiveOutcome
    {
        /// <summary>The whole file is stored.</summary>
        Stored,

        /// <summary>The content was shorter or longer than declared; nothing was stored.</summary>
        WrongSize,

        /// <summary>A whole file was already stored under the key; it is untouched.</summary>
        AlreadyStored,
    }

    /// <summary>A provider whose store accepts signed requests straight from a client, for columns that opt in (<c>upload:presigned</c>).</summary>
    public interface IPresignedTransferProvider : IFileTransferProvider
    {
        /// <summary>
        /// A signed <c>PUT</c> of exactly <paramref name="size"/> bytes of <paramref name="contentType"/> to
        /// <paramref name="fileKey"/>. The signature covers the length and the headers to send, so the
        /// store refuses a request that differs in any. Where the store has conditional writes they
        /// include one that refuses to replace an object already there. The address works until
        /// <paramref name="expiresAt"/>, the instant its holder is told.
        /// </summary>
        Task<PresignedUpload> CreateUploadUrlAsync(
            StorageBucketConfig bucketConfig, string fileKey, string contentType, long size, DateTimeOffset expiresAt,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// A URL that answers a <c>GET</c> of <paramref name="fileKey"/> with the given
        /// <c>Content-Disposition</c> and <c>Content-Type</c>, both covered by the signature, until
        /// <paramref name="expiresAt"/>. Where one is null the store answers its own.
        /// </summary>
        Task<string> CreateDownloadUrlAsync(
            StorageBucketConfig bucketConfig, string fileKey, string? contentDisposition, string? contentType, DateTimeOffset expiresAt,
            CancellationToken cancellationToken = default);
    }

    /// <summary>A provider BifrostQL's own upload route streams into.</summary>
    public interface IHostedTransferProvider : IFileTransferProvider
    {
        /// <summary>
        /// Stores exactly <paramref name="size"/> bytes of <paramref name="content"/> under
        /// <paramref name="fileKey"/>, unless a file is there already: what a write measured must be what
        /// it copies, so a stored file never changes. Of two calls at once one stores its file. Stops
        /// reading at the first buffer past <paramref name="size"/>. Never holds the file in memory or in a
        /// file of its own outside the store, and reads <paramref name="content"/> once. The object is never seen in part, but a
        /// provider may show an empty one just before it is whole.
        /// </summary>
        Task<ReceiveOutcome> ReceiveAsync(
            StorageBucketConfig bucketConfig, string fileKey, Stream content, long size, CancellationToken cancellationToken = default);

        /// <summary>Removes what an interrupted <see cref="ReceiveAsync"/> to <paramref name="fileKey"/> left.</summary>
        Task DiscardPartialAsync(
            StorageBucketConfig bucketConfig, string fileKey, CancellationToken cancellationToken = default);
    }
}
