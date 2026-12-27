namespace BifrostQL.Core.Storage
{
    /// <summary>
    /// Metadata for a stored file, stored in the database column.
    /// The column stores the file reference/path while actual file content is in storage.
    /// </summary>
    public sealed class FileMetadata
    {
        /// <summary>
        /// Unique identifier for the file (stored in the database column)
        /// </summary>
        public string FileKey { get; set; } = null!;

        /// <summary>
        /// Original filename when uploaded
        /// </summary>
        public string? OriginalName { get; set; }

        /// <summary>
        /// MIME type of the file
        /// </summary>
        public string? ContentType { get; set; }

        /// <summary>
        /// File size in bytes
        /// </summary>
        public long Size { get; set; }

        /// <summary>
        /// Storage bucket name where the file is stored
        /// </summary>
        public string? BucketName { get; set; }

        /// <summary>
        /// Storage provider type used
        /// </summary>
        public string? ProviderType { get; set; }

        /// <summary>
        /// When the file was uploaded
        /// </summary>
        public DateTime UploadedAt { get; set; }

        /// <summary>
        /// Additional metadata as key-value pairs
        /// </summary>
        public Dictionary<string, string>? CustomMetadata { get; set; }

        /// <summary>
        /// Entity tag of the stored content: the lowercase hex MD5 of the bytes,
        /// computed once at upload and persisted here. MD5 is not used as a
        /// security primitive — it is the literal definition of an S3 ETag for a
        /// single-part object, and the S3 front door must be able to serve one.
        /// It is recorded at write time rather than recomputed per read so that
        /// serving an ETag never costs a download of the object.
        /// Null on rows written before this field existed.
        /// </summary>
        public string? ETag { get; set; }

        /// <summary>
        /// Serializes the file metadata to a JSON string for database storage
        /// </summary>
        public string ToJson()
        {
            return System.Text.Json.JsonSerializer.Serialize(this);
        }

        /// <summary>
        /// Deserializes file metadata from a JSON string. Returns null for an empty value or
        /// malformed JSON, which every caller treats as a corrupt pointer; any other failure
        /// propagates.
        /// </summary>
        public static FileMetadata? FromJson(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return null;

            try
            {
                return System.Text.Json.JsonSerializer.Deserialize<FileMetadata>(json);
            }
            catch (System.Text.Json.JsonException)
            {
                return null;
            }
        }

        /// <summary>
        /// Creates a simple file key from table, column, and record identifiers
        /// </summary>
        public static string GenerateFileKey(string tableName, string columnName, string recordId, string? originalFileName = null)
        {
            var timestamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
            var random = Guid.NewGuid().ToString("N")[..8];
            var extension = string.IsNullOrEmpty(originalFileName) 
                ? "" 
                : Path.GetExtension(originalFileName);
            
            var safeTable = TableSegment(tableName);
            var safeColumn = SanitizeForPath(columnName);
            var safeRecordId = SanitizeForPath(recordId);
            
            return $"{safeTable}/{safeColumn}/{safeRecordId}_{timestamp}_{random}{extension}";
        }

        /// <summary>
        /// The first segment of every key a stored row may name: the table's name, unless that is
        /// <see cref="StagingSegment"/> itself, so a bucket rule or a sweep over the staging folder
        /// can never meet a row's file. A trailing dot or space is ignored in the comparison because
        /// Windows drops it from a folder's name.
        /// </summary>
        internal static string TableSegment(string tableName)
        {
            var segment = SanitizeForPath(tableName);
            return segment.TrimEnd(' ', '.').Equals(StagingSegment, StringComparison.OrdinalIgnoreCase) ? "_" + segment : segment;
        }

        /// <summary>
        /// The folder uploads wait in until a write uses them. The guide has a bucket expire everything
        /// under it, so it is a name no table, folder or other application has by accident. It holds no
        /// LIKE wildcard: the upload store counts by it.
        /// </summary>
        internal const string StagingSegment = ".bifrost-staging";

        internal static string SanitizeForPath(string input)
        {
            if (string.IsNullOrEmpty(input))
                return "_";

            // Include common problematic characters that may not be in InvalidFileNameChars on all platforms
            var invalid = Path.GetInvalidFileNameChars()
                .Concat(new[] { '/', '\\', ':', '<', '>', '|', '"', '*', '?' })
                .ToArray();
            var result = new System.Text.StringBuilder(input.Length);
            foreach (var c in input)
            {
                if (invalid.Contains(c))
                    result.Append('_');
                else
                    result.Append(c);
            }
            return result.ToString();
        }
    }
}
