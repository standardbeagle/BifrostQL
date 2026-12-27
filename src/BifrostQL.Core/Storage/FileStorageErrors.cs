using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Storage
{
    /// <summary>
    /// The refusals file storage answers when the caller can fix the request: a file over the
    /// size cap, a missing or disallowed content type, or a stored file key that would leave
    /// the bucket; and the one it answers when the storage provider fails. On GraphQL each one reaches the client as its message with the code below in
    /// <c>extensions.code</c>.
    /// <para>They used to be <see cref="InvalidOperationException"/>s, which GraphQL.NET does not
    /// forward, so the client saw only "Error trying to resolve field '_fileUpload'." with code
    /// <c>INVALID_OPERATION</c>. Every message here is built from the server's storage
    /// configuration or the caller's own arguments, never from driver or file-system text.</para>
    /// </summary>
    public static class FileStorageErrors
    {
        /// <summary>The file is larger than the bucket's or the column's <c>maxsize</c>.</summary>
        public const string FileTooLargeCode = "FILE_TOO_LARGE";

        /// <summary>The bucket or column sets an allowed-type list and the upload named no content type.</summary>
        public const string ContentTypeRequiredCode = "CONTENT_TYPE_REQUIRED";

        /// <summary>The upload's content type is not in the bucket's <c>mimetypes</c> or the column's <c>accept</c> list.</summary>
        public const string ContentTypeNotAllowedCode = "CONTENT_TYPE_NOT_ALLOWED";

        /// <summary>A file key is absolute or contains a <c>..</c> segment, so it would resolve outside the bucket.</summary>
        public const string InvalidStorageKeyCode = "INVALID_STORAGE_KEY";

        /// <summary>The storage provider failed to store the file, so nothing was written.</summary>
        public const string StorageFailedCode = "FILE_STORAGE_FAILED";

        /// <summary>A write set a file column to a reference the caller chose, not the one its row already holds.</summary>
        public const string FileReferenceNotAllowedCode = "FILE_REFERENCE_NOT_ALLOWED";

        /// <summary>
        /// A write carried the bytes of a file column that declares <c>upload</c>; they go to the
        /// address <c>_fileUploadTarget</c> answers, and the write names the upload's token.
        /// </summary>
        public const string UploadTokenRequiredCode = "FILE_UPLOAD_TOKEN_REQUIRED";

        /// <summary>
        /// The upload token cannot be used in this write: unknown, used, expired, or made for another
        /// caller, tenant, table or column. One answer for all, so a token says nothing about itself.
        /// </summary>
        public const string UploadTokenInvalidCode = "FILE_UPLOAD_TOKEN_INVALID";

        /// <summary>The upload's file is not in storage yet, or is not the size that was declared.</summary>
        public const string UploadIncompleteCode = "FILE_UPLOAD_INCOMPLETE";

        /// <summary>An upload target was asked for by a caller without a user id, whom a token could not be bound to.</summary>
        public const string UploadAnonymousCode = "FILE_UPLOAD_ANONYMOUS";

        /// <summary>The caller holds as many unused upload targets as one caller may.</summary>
        public const string UploadLimitCode = "FILE_UPLOAD_LIMIT";

        /// <summary>The column, its storage provider or this host cannot make the address that was asked for.</summary>
        public const string TransferUnavailableCode = "FILE_TRANSFER_UNAVAILABLE";

        internal static BifrostExecutionError UploadTokenRequired()
            => new("This file is sent before the write: ask for an upload target first.") { ErrorCode = UploadTokenRequiredCode };

        internal static BifrostExecutionError UploadTokenInvalid()
            => new("This upload can no longer be used. Send the file again.") { ErrorCode = UploadTokenInvalidCode };

        internal static BifrostExecutionError UploadIncomplete()
            => new("The file was not received in full. Send it again, then save.") { ErrorCode = UploadIncompleteCode };

        internal static BifrostExecutionError UploadAnonymous()
            => new("Asking for an upload target needs a caller with a user id.") { ErrorCode = UploadAnonymousCode };

        internal static BifrostExecutionError UploadLimit(int limit)
            => new($"You have {limit} uploads that no save has used. Save them, or try again in two hours, when the unused ones are gone.") { ErrorCode = UploadLimitCode };

        internal static BifrostExecutionError TransferUnavailable(string message)
            => new(message) { ErrorCode = TransferUnavailableCode };

        /// <summary>The provider's own failure goes to the server's log; the client learns only that the file was not stored.</summary>
        internal static BifrostExecutionError StorageFailed(string detail, Exception cause)
            => new(BifrostErrorSink.ServerFault("The file could not be stored, so nothing was written.", detail, nameof(FileStorageService), cause).Message)
            {
                ErrorCode = StorageFailedCode,
            };

        internal static BifrostExecutionError FileTooLarge(long size, long maxSize)
            => new($"File size ({size} bytes) exceeds maximum allowed ({maxSize} bytes)")
            {
                ErrorCode = FileTooLargeCode,
            };

        internal static BifrostExecutionError ContentTypeRequired(string scope)
            => new($"Content type is required by the {scope} configuration but was not provided.")
            {
                ErrorCode = ContentTypeRequiredCode,
            };

        internal static BifrostExecutionError ContentTypeNotAllowed(string contentType, string scope, IEnumerable<string> allowed)
            => new($"MIME type '{contentType}' is not allowed by the {scope} configuration. Allowed types: {string.Join(", ", allowed)}")
            {
                ErrorCode = ContentTypeNotAllowedCode,
            };

        /// <summary>
        /// A refusal for a file or folder key that would resolve outside its bucket. Storage
        /// providers call it from their key guards; <paramref name="message"/> must be fixed text
        /// that names no server path.
        /// </summary>
        public static BifrostExecutionError InvalidStorageKey(string message)
            => new(message) { ErrorCode = InvalidStorageKeyCode };
    }
}
