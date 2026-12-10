using System.Text.Json;
using Microsoft.Extensions.Logging;
using Photino.NET;

namespace BifrostQL.UI.NativeBridge
{
    /// <summary>
    /// <c>save-file</c>: the desktop shell's native download path. Shows the OS save
    /// dialog (Photino's ShowSaveFile self-marshals onto the window thread, so calling
    /// from the threadpool bridge pump is safe) and writes the payload text to the
    /// chosen path. A cancelled dialog is <c>{ saved: false }</c> — an outcome, not an
    /// error. Photino-only, like the vault handlers: the HTTP test mirror has no
    /// window, so this is deliberately not registered there.
    /// </summary>
    public sealed class FileBridgeHandlers
    {
        private readonly PhotinoWindow _window;
        private readonly ILogger? _logger;

        public FileBridgeHandlers(PhotinoWindow window, ILogger? logger)
        {
            _window = window;
            _logger = logger;
        }

        public void Register(IBridgeRegistry bridge) => bridge.Register("save-file", SaveFileAsync);

        private async Task<object?> SaveFileAsync(JsonElement payload, CancellationToken cancellationToken)
        {
            if (payload.ValueKind != JsonValueKind.Object
                || !payload.TryGetProperty("content", out var contentProp)
                || contentProp.ValueKind != JsonValueKind.String)
                throw new ArgumentException("save-file requires a 'content' string payload.");
            var content = contentProp.GetString()!;
            // `encoding: "base64"` carries a binary file (a chart's PNG): decoded
            // before the dialog opens, so malformed bytes are refused up front.
            var bytes = IsBase64(payload) ? DecodeBase64(content) : null;

            var suggestedName = payload.TryGetProperty("suggestedName", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
                ? nameProp.GetString()
                : null;
            var title = payload.TryGetProperty("title", out var titleProp) && titleProp.ValueKind == JsonValueKind.String
                ? titleProp.GetString()!
                : "Save file";

            // Seed the dialog with Documents/<suggestedName>; Photino's defaultPath is a
            // path, not a bare filename, and null falls back to Documents anyway.
            var defaultPath = suggestedName is null
                ? null
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), SanitizeFileName(suggestedName));

            var path = await _window.ShowSaveFileAsync(title, defaultPath);
            if (string.IsNullOrEmpty(path))
                return new { saved = false };

            if (bytes is not null)
            {
                await File.WriteAllBytesAsync(path, bytes, cancellationToken);
                _logger?.LogInformation("save-file wrote {Length} bytes to {Path}", bytes.Length, path);
            }
            else
            {
                await File.WriteAllTextAsync(path, content, cancellationToken);
                _logger?.LogInformation("save-file wrote {Length} characters to {Path}", content.Length, path);
            }
            return new { saved = true, path };
        }

        internal static bool IsBase64(JsonElement payload)
        {
            if (!payload.TryGetProperty("encoding", out var encoding) || encoding.ValueKind == JsonValueKind.Null)
                return false;
            if (encoding.ValueKind == JsonValueKind.String && encoding.GetString() == "base64")
                return true;
            throw new ArgumentException("save-file 'encoding' must be \"base64\" or absent.");
        }

        /// <summary>The bytes of a base64 payload; malformed text is refused before the dialog's path is written.</summary>
        internal static byte[] DecodeBase64(string content)
        {
            try { return Convert.FromBase64String(content); }
            catch (FormatException) { throw new ArgumentException("save-file content is not valid base64."); }
        }

        private static string SanitizeFileName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
            return string.IsNullOrWhiteSpace(cleaned) ? "export.txt" : cleaned;
        }
    }
}
