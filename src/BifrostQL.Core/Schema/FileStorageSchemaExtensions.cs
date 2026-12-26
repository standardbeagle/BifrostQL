namespace BifrostQL.Core.Schema
{
    /// <summary>
    /// GraphQL schema extensions for file storage operations.
    /// Adds file upload/download queries and mutations to the schema.
    /// </summary>
    public static class FileStorageSchemaExtensions
    {
        /// <summary>The input type an <c>insertWithFiles</c> takes for each file column.</summary>
        internal const string FileContentInputName = "FileContentInput";

        /// <summary>
        /// Gets the GraphQL type definitions for file storage operations
        /// </summary>
        public static string GetFileStorageTypeDefinitions()
        {
            return @"
# File upload result type. Carries no accessUrl: an access URL is a
# short-lived capability minted on read by _fileDownload, never persisted
# or returned from the write (finding M25).
type FileUploadResult {
    success: Boolean!
    fileKey: String
    originalName: String
    contentType: String
    size: Int
    uploadedAt: DateTime
}

# File download result type. uploadedAt and expiresAt are DateTime (UTC): the
# resolvers hold DateTime values, which the String scalar refused to serialize,
# so selecting either field answered null with INVALID_OPERATION.
type FileDownloadResult {
    fileKey: String
    originalName: String
    contentType: String
    size: Int
    accessUrl: String
    uploadedAt: DateTime
    expiresAt: DateTime
}

# File metadata stored in database columns
type FileMetadata {
    fileKey: String!
    originalName: String
    contentType: String
    size: Int!
    bucketName: String
    providerType: String
    uploadedAt: DateTime!
}

# Storage bucket configuration
type StorageBucketConfig {
    bucketName: String!
    providerType: String!
    pathPrefix: String
    region: String
    endpointUrl: String
    maxFileSize: Int
    allowedMimeTypes: [String]
}

# Input for file upload mutation
input FileUploadInput {
    table: String!
    column: String!
    recordId: String!
    file: Upload
    uploadToken: String
    filename: String
    contentType: String
    concurrencyToken: String
}

# A file column's value in <table>(insertWithFiles:): the bytes and what they are called, or the
# uploadToken of a file already sent to the address _fileUploadTarget answered, which carries its
# own name and type. The server makes the storage key; there is no field for one.
input FileContentInput {
    content: Upload
    uploadToken: String
    filename: String
    contentType: String
}

# Where to send one file's bytes. Send them as the body of a request with this method and these
# headers, then name uploadToken in the write; the token works once, for this caller and column.
type FileUploadTarget {
    uploadUrl: String!
    method: String!
    headers: JSON!
    uploadToken: String!
    expiresAt: DateTime!
}

# How a browser gets a downloaded file. INLINE shows it in place, for the types that cannot run
# script (PNG, JPEG, GIF, WebP and PDF); any other type is answered as ATTACHMENT, saved under its
# original name.
enum FileDisposition {
    INLINE
    ATTACHMENT
}

# Input for file download query
input FileDownloadInput {
    table: String!
    column: String!
    recordId: String!
    expirationMinutes: Int
}
";
        }

        /// <summary>
        /// Gets the file storage query field definitions
        /// </summary>
        public static string GetFileStorageQueryFields()
        {
            return @"
    # Get file download URL and metadata. recordId names the row by primary key; on a link-read
    # object, link (the link value) names it instead, with id when the value alone names several rows.
    # With disposition, accessUrl opens in a browser with no session and says how the file is shown.
    _fileDownload(table: String!, column: String!, recordId: String, link: String, id: String, expirationMinutes: Int, disposition: FileDisposition): FileDownloadResult
";
        }

        /// <summary>
        /// Gets the file storage mutation field definitions
        /// </summary>
        public static string GetFileStorageMutationFields()
        {
            return @"
    # Upload a file and update the database record.
    # concurrencyToken carries the optimistic-concurrency token the row was read at,
    # required on (and only accepted by) a table declaring `concurrency-token`. A table
    # mutation carries it as the token column inside its fieldset; these fields have no
    # fieldset, so it is a named argument instead.
    # Send file, or the uploadToken of a file already sent to an upload target.
    # On a table with `operation-id`, a write with an uploadToken takes the id from the
    # Idempotency-Key header.
    _fileUpload(table: String!, column: String!, recordId: String!, file: Upload, uploadToken: String, filename: String, contentType: String, concurrencyToken: String): FileUploadResult

    # Ask where to send a file for an `upload:direct` column: straight to its store. With recordId
    # it is for that row, without for a row to be created. The size (bytes) and content type are
    # checked here and again on what arrived.
    _fileUploadTarget(table: String!, column: String!, filename: String, contentType: String, size: Int!, recordId: String): FileUploadTarget!

    # Delete a file from storage and clear the database record
    _fileDelete(table: String!, column: String!, recordId: String!, concurrencyToken: String): Boolean
";
        }

        /// <summary>
        /// Checks if file storage is enabled for the database model
        /// </summary>
        public static bool IsFileStorageEnabled(Model.IDbModel model)
        {
            // File storage is enabled if any table has storage metadata
            // or if database-level storage config exists
            var dbStorageConfig = model.GetMetadataValue(Model.MetadataKeys.Storage.Config);
            if (!string.IsNullOrWhiteSpace(dbStorageConfig))
                return true;

            // Check if any table or column has storage config
            foreach (var table in model.Tables)
            {
                if (!string.IsNullOrWhiteSpace(table.GetMetadataValue(Model.MetadataKeys.Storage.Config)))
                    return true;

                foreach (var column in table.Columns)
                {
                    if (!string.IsNullOrWhiteSpace(column.GetMetadataValue(Model.MetadataKeys.Storage.Config)) ||
                        !string.IsNullOrWhiteSpace(column.GetMetadataValue(Model.MetadataKeys.FileStorage.File)))
                        return true;
                }
            }

            return false;
        }
    }
}
