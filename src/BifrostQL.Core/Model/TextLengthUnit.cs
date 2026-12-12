using System.Text;

namespace BifrostQL.Core.Model;

/// <summary>
/// What a text column's declared length counts, as its engine enforces it. VARCHAR(10)
/// holds ten characters on MySQL and PostgreSQL, ten UTF-16 code units in a SQL Server
/// <c>nvarchar(10)</c>, and ten bytes in a SQL Server <c>varchar(10)</c> under a UTF-8
/// collation. Length validation counts in the column's own unit, so a value the column
/// stores is never refused (and one it cannot store is refused before the write).
/// </summary>
public enum TextLengthUnit
{
    /// <summary>Unicode code points (characters): MySQL, PostgreSQL and SQLite.</summary>
    CodePoints,

    /// <summary>UTF-16 code units: a character outside the Basic Multilingual Plane counts two (SQL Server <c>nchar</c>/<c>nvarchar</c>, and <c>char</c>/<c>varchar</c> on a single-byte code page).</summary>
    Utf16CodeUnits,

    /// <summary>UTF-8 bytes (SQL Server <c>char</c>/<c>varchar</c> under a <c>_UTF8</c> collation).</summary>
    Utf8Bytes,
}

/// <summary>
/// Measures text in a <see cref="TextLengthUnit"/>, and names the unit on the wire
/// (<c>_dbSchema</c>'s <c>lengthUnit</c>). The one measure server validation and
/// server-rendered forms use; <c>@bifrostql/react</c>'s <c>validateRow</c> counts the same way.
/// </summary>
public static class TextLength
{
    /// <summary>The unit's <c>_dbSchema</c> spelling: <c>codePoints</c>, <c>utf16CodeUnits</c> or <c>utf8Bytes</c>.</summary>
    public static string WireName(TextLengthUnit unit) => unit switch
    {
        TextLengthUnit.Utf16CodeUnits => "utf16CodeUnits",
        TextLengthUnit.Utf8Bytes => "utf8Bytes",
        _ => "codePoints",
    };

    /// <summary>
    /// Reads a schema reader's <c>TEXT_LENGTH_UNIT</c> value (<c>utf16</c>, <c>utf8</c>);
    /// anything else, null included, is <see cref="TextLengthUnit.CodePoints"/>.
    /// </summary>
    public static TextLengthUnit Parse(string? raw) => Utils.StringNormalizer.Normalize(raw) switch
    {
        "utf16" => TextLengthUnit.Utf16CodeUnits,
        "utf8" => TextLengthUnit.Utf8Bytes,
        _ => TextLengthUnit.CodePoints,
    };

    /// <summary>
    /// The length of <paramref name="text"/> in <paramref name="unit"/>. A lone surrogate
    /// counts as one code point (and three UTF-8 bytes, as its replacement character).
    /// </summary>
    public static int Measure(string text, TextLengthUnit unit)
    {
        switch (unit)
        {
            case TextLengthUnit.Utf16CodeUnits:
                return text.Length;
            case TextLengthUnit.Utf8Bytes:
                return Encoding.UTF8.GetByteCount(text);
            default:
                var count = 0;
                foreach (var _ in text.EnumerateRunes())
                    count++;
                return count;
        }
    }
}
