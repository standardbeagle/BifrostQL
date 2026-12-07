using System.Text;

namespace BifrostQL.Server.Logging
{
    /// <summary>
    /// Makes client-supplied text safe to put in a log message: control characters (CR, LF, ESC,
    /// ...) and the Unicode line and paragraph separators come out as <c>\uXXXX</c>, text past
    /// <see cref="MaxLength"/> characters is cut with a marker saying how much was dropped, and
    /// null reads <c>(null)</c>. Pass every value that came from a request (a header, a name in a
    /// body, a protocol token, an exception message that quotes the caller's bytes) through it, so
    /// a caller cannot end the log line and start a forged one.
    /// </summary>
    /// <remarks>
    /// <para>The one helper for this; it replaced per-site answers. The S3 front door logs the
    /// request path in its URI-escaped form instead (<c>PathString.ToUriComponent</c>), and the
    /// profile resolver logs a fixed placeholder for a profile name outside its safe charset;
    /// both are already log-safe.</para>
    /// </remarks>
    public static class LogText
    {
        /// <summary>The most characters of the original text kept in the result.</summary>
        public const int MaxLength = 200;

        /// <summary>What a null value logs as.</summary>
        public const string Null = "(null)";

        /// <summary>
        /// The log-safe form of <paramref name="value"/>: control characters and U+2028/U+2029
        /// escaped as <c>\uXXXX</c>, cut to <see cref="MaxLength"/> characters (never inside a
        /// surrogate pair) with a <c>…(+N chars)</c> marker, and <c>(null)</c> for null.
        /// </summary>
        public static string Escape(string? value)
        {
            if (value is null)
                return Null;

            var keep = value.Length <= MaxLength ? value.Length : MaxLength;
            if (keep < value.Length && char.IsHighSurrogate(value[keep - 1]))
                keep--;

            StringBuilder? sb = null;
            for (var i = 0; i < keep; i++)
            {
                var c = value[i];
                if (NeedsEscape(c))
                {
                    sb ??= new StringBuilder(keep + 16).Append(value, 0, i);
                    sb.Append("\\u").Append(((int)c).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
                }
                else
                {
                    sb?.Append(c);
                }
            }

            var head = sb?.ToString() ?? (keep == value.Length ? value : value[..keep]);
            return keep == value.Length ? head : $"{head}…(+{value.Length - keep} chars)";
        }

        private static bool NeedsEscape(char c) => char.IsControl(c) || c is '\u2028' or '\u2029';
    }
}
