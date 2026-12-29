using BifrostQL.Core.Utils;

namespace BifrostQL.Core.Storage
{
    /// <summary>How a file column takes its bytes: the <c>upload</c> setting of its <c>file</c> value.</summary>
    public enum FileUploadMode
    {
        /// <summary>No setting: the write itself carries them.</summary>
        InWrite,

        /// <summary><c>upload:hosted</c>: sent to the BifrostQL host first; the write names an upload token.</summary>
        Hosted,

        /// <summary><c>upload:presigned</c>: sent to a signed address of the store first; the write names an upload token.</summary>
        Presigned,
    }

    /// <summary>
    /// Configuration for a file storage column, parsed from the "file" metadata tag.
    /// Format: "type:image;maxSize:5242880;accept:image/*,image/png"
    /// </summary>
    public sealed class FileColumnConfig
    {
        /// <summary>
        /// File type category (image, document, video, audio, etc.)
        /// </summary>
        public string? FileType { get; set; }

        /// <summary>
        /// Maximum file size in bytes
        /// </summary>
        public long? MaxFileSize { get; set; }

        /// <summary>
        /// Accepted MIME types (comma-separated in metadata)
        /// </summary>
        public string[]? AcceptMimeTypes { get; set; }

        /// <summary>
        /// Whether to generate thumbnails for images
        /// </summary>
        public bool GenerateThumbnails { get; set; }

        /// <summary>
        /// Thumbnail sizes to generate (e.g., "100x100,300x300")
        /// </summary>
        public string[]? ThumbnailSizes { get; set; }

        /// <summary>
        /// Whether the file is publicly accessible without authentication
        /// </summary>
        public bool PublicAccess { get; set; }

        /// <summary>
        /// Custom storage path override (relative to bucket)
        /// </summary>
        public string? CustomPath { get; set; }

        /// <summary>
        /// How the column takes its bytes, and whose addresses serve them.
        /// </summary>
        public FileUploadMode Upload { get; set; }

        /// <summary>
        /// Parses file column configuration from metadata value
        /// </summary>
        public static FileColumnConfig? FromMetadata(string? metadataValue)
        {
            if (string.IsNullOrWhiteSpace(metadataValue))
                return null;

            var config = new FileColumnConfig();
            var parts = metadataValue.Split(';', StringSplitOptions.RemoveEmptyEntries);

            foreach (var part in parts)
            {
                var kv = part.Split(':', 2);
                if (kv.Length != 2)
                    continue; // A bare token ('file: json') only marks the column as a file column.

                var key = StringNormalizer.Normalize(kv[0]);
                var value = kv[1].Trim();

                switch (key)
                {
                    case "type":
                    case "filetype":
                        config.FileType = value.ToLowerInvariant();
                        break;
                    case "maxsize":
                    case "maxfilesize":
                        // Present value must parse; a typo'd size must fail rather
                        // than silently leaving the limit at its default.
                        if (!string.IsNullOrWhiteSpace(value))
                            config.MaxFileSize = Utils.MetadataNumber.PositiveLong(value, 0, key);
                        break;
                    case "accept":
                    case "acceptmimetypes":
                        config.AcceptMimeTypes = value.Split(',', StringSplitOptions.RemoveEmptyEntries)
                            .Select(m => m.Trim())
                            .ToArray();
                        break;
                    case "thumbnails":
                    case "generatethumbnails":
                        config.GenerateThumbnails = Utils.MetadataSwitch.ParseStrict(value, config.GenerateThumbnails, key);
                        break;
                    case "sizes":
                    case "thumbnailsizes":
                        config.ThumbnailSizes = value.Split(',', StringSplitOptions.RemoveEmptyEntries)
                            .Select(s => s.Trim())
                            .ToArray();
                        break;
                    case "public":
                    case "publicaccess":
                        config.PublicAccess = Utils.MetadataSwitch.ParseStrict(value, config.PublicAccess, key);
                        break;
                    case "path":
                    case "custompath":
                        config.CustomPath = value;
                        break;
                    case "upload":
                        config.Upload = value.ToLowerInvariant() switch
                        {
                            Model.MetadataKeys.FileStorage.UploadHosted => FileUploadMode.Hosted,
                            Model.MetadataKeys.FileStorage.UploadPresigned => FileUploadMode.Presigned,
                            _ => throw new InvalidOperationException(
                                $"'upload' must be '{Model.MetadataKeys.FileStorage.UploadHosted}' or " +
                                $"'{Model.MetadataKeys.FileStorage.UploadPresigned}'; got '{value}'."),
                        };
                        break;
                    default:
                        // Same fail-open hazard as the storage parser: a misspelled
                        // 'maxsise' would silently keep the bucket's larger cap.
                        throw new InvalidOperationException(
                            $"Unknown file config key '{key}' in '{part}'.");
                }
            }

            return config;
        }

        /// <summary>
        /// Gets the HTML accept attribute value for file inputs
        /// </summary>
        public string? GetAcceptAttribute()
        {
            if (AcceptMimeTypes?.Length > 0)
                return string.Join(",", AcceptMimeTypes);

            return FileType?.ToLowerInvariant() switch
            {
                "image" or "img" or "picture" => "image/*",
                "document" or "doc" => ".pdf,.doc,.docx,.txt,.rtf",
                "video" => "video/*",
                "audio" => "audio/*",
                "archive" or "zip" => ".zip,.rar,.7z,.tar,.gz",
                _ => null
            };
        }
    }
}
