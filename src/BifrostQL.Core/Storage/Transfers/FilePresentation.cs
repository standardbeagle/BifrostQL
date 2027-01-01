namespace BifrostQL.Core.Storage.Transfers
{
    /// <summary>
    /// How a stored file may be shown to a browser. Only types that cannot run script render in
    /// place; every other one, HTML and SVG above all, is saved to disk whatever the caller asked.
    /// </summary>
    internal static class FilePresentation
    {
        private const string Opaque = "application/octet-stream";

        private static readonly HashSet<string> InlineTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            "image/png", "image/jpeg", "image/gif", "image/webp", "application/pdf",
        };

        /// <summary>The type to store a file under: its own when a browser may show it, opaque bytes otherwise.</summary>
        public static string StoredType(string contentType)
            => InlineTypes.Contains(contentType) ? contentType.ToLowerInvariant() : Opaque;

        /// <summary>
        /// The <c>Content-Disposition</c> and <c>Content-Type</c> to serve a file with.
        /// <paramref name="inline"/> is honoured only for a type in the safe list. A caller that serves
        /// the returned type sends every other one as opaque bytes, and does not depend on the browser
        /// honouring the disposition; the S3 endpoint keeps the stored type and does.
        /// </summary>
        public static (string Disposition, string ContentType, bool Inline) For(string? contentType, string? name, bool inline)
        {
            var safe = contentType is not null && InlineTypes.Contains(contentType);
            var shown = inline && safe;
            var kind = shown ? "inline" : "attachment";
            return (string.IsNullOrEmpty(name) ? kind : $"{kind}; filename*=UTF-8''{Uri.EscapeDataString(FileName(name))}",
                safe ? contentType!.ToLowerInvariant() : Opaque, shown);
        }

        // The last segment of the name, without control characters: a name is never a path.
        private static string FileName(string name)
        {
            var last = name[(name.LastIndexOfAny(['/', '\\']) + 1)..];
            var cleaned = new string(last.Where(c => !char.IsControl(c)).ToArray()).Trim();
            return cleaned.Length == 0 ? "file" : cleaned;
        }
    }
}
