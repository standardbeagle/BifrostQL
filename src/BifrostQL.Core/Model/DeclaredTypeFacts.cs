using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Utils;

namespace BifrostQL.Core.Model;

/// <summary>
/// Parses schema facts out of a declared type string ("NVARCHAR(50)",
/// "DECIMAL(10,2)", "varbinary(16)"). Used where INFORMATION_SCHEMA facts are
/// unavailable — SQLite's PRAGMA reports only the declared text, and models
/// built without a schema reader (tests, EAV synthesis) carry bare type
/// strings. Engines with INFORMATION_SCHEMA capture these facts directly in
/// <see cref="ColumnDto.FromReader"/>; this is the fallback derivation.
/// </summary>
public static class DeclaredTypeFacts
{
    private static readonly string[] CharacterTypePrefixes =
        { "varchar", "nvarchar", "char", "nchar", "character", "text", "clob" };

    private static readonly string[] BinaryTypePrefixes =
        { "varbinary", "binary", "blob" };

    /// <summary>
    /// Character (string) type names across every supported engine, as their schema
    /// readers report them: SQL Server (<c>nvarchar</c>, <c>sysname</c>), PostgreSQL
    /// (<c>character varying</c>, <c>character</c>, <c>bpchar</c>, <c>citext</c>), MySQL
    /// (<c>tinytext</c> to <c>longtext</c>) and SQLite's declared text types.
    /// <para>The one list every "is this a text column" decision reads, through
    /// <see cref="IsCharacterType"/>. A per-call-site copy is how PostgreSQL's
    /// <c>character varying</c> went missing from the label heuristic.</para>
    /// </summary>
    public static readonly IReadOnlySet<string> CharacterTypeNames =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "varchar", "nvarchar", "char", "nchar", "text", "ntext", "sysname",
            "character", "character varying", "bpchar", "citext",
            "national character", "national character varying", "national char",
            "national char varying", "nchar varying", "varying character", "native character",
            "tinytext", "mediumtext", "longtext",
            "clob", "nclob",
        };

    /// <summary>
    /// True when <paramref name="dataType"/> names a character type on any supported
    /// engine. Length arguments, case and spacing are ignored, so <c>VARCHAR(100)</c>
    /// (SQLite's declared text), <c>nvarchar(max)</c> and <c>character varying</c> all
    /// match; arrays (<c>text[]</c>) do not.
    /// </summary>
    public static bool IsCharacterType(string? dataType)
        => CharacterTypeNames.Contains(BaseTypeName(dataType));

    /// <summary>
    /// Whether trailing spaces in <paramref name="column"/> are padding: a fixed-length character column, except on
    /// SQLite, which takes the type name and stores the text as it comes.
    /// </summary>
    internal static bool PadsText(ISqlDialect dialect, ColumnDto column)
        => dialect.PadsFixedLengthText && BaseTypeName(column.DataType) is "char" or "nchar" or "character" or "bpchar";

    /// <summary>
    /// The type name without its length/precision arguments, lower-cased with inner
    /// whitespace collapsed: <c>"Character  Varying(255)"</c> becomes <c>"character varying"</c>.
    /// </summary>
    public static string BaseTypeName(string? dataType)
    {
        var normalized = StringNormalizer.NormalizeType(dataType);
        var paren = normalized.IndexOf('(');
        if (paren >= 0)
            normalized = normalized[..paren];
        return string.Join(' ', normalized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>
    /// The declared length of a character or binary type, or null when the type
    /// carries none (unbounded, MAX, or not a length-bearing type). DECIMAL(10,2)
    /// must not surface "10" as a length.
    /// </summary>
    public static int? CharacterMaxLength(string? dataType)
        => LengthOf(dataType, CharacterTypePrefixes) ?? LengthOf(dataType, BinaryTypePrefixes);

    /// <summary>
    /// The column's type as it would be declared, with the length and precision facts the
    /// schema reader captured: <c>varchar(80)</c>, <c>decimal(18,2)</c>, <c>nvarchar(max)</c>
    /// (<see cref="ColumnDto.DeclaredDataType"/>). A type whose declaration already carries
    /// parentheses (SQLite's declared text) is returned as it is. The one renderer for
    /// generated DDL and schema exports: a copy that dropped the MAX wrote <c>nvarchar</c>,
    /// which SQL Server reads as <c>nvarchar(1)</c>.
    /// </summary>
    public static string Render(ColumnDto column)
    {
        var type = column.DeclaredDataType;
        if (type.Contains('('))
            return type;
        if (column.CharacterMaxLength is { } length && IsLengthType(type))
            return $"{type}({length})";
        if (column.NumericPrecision is { } precision && BaseTypeName(type) is "decimal" or "numeric")
            return column.NumericScale is { } scale && scale > 0
                ? $"{type}({precision},{scale})"
                : $"{type}({precision})";
        return type;
    }

    private static bool IsLengthType(string type)
        => BaseTypeName(type) is "char" or "nchar" or "varchar" or "nvarchar" or "binary" or "varbinary"
            or "character" or "character varying" or "bit varying";

    /// <summary>Declared precision/scale of an exact numeric type, else (null, null).</summary>
    public static (int? Precision, int? Scale) PrecisionScale(string? dataType)
    {
        if (dataType is null || !ColumnDto.IsExactNumeric(dataType))
            return (null, null);
        var args = ParenArguments(dataType);
        if (args.Length == 0 || !int.TryParse(args[0], out var precision) || precision <= 0)
            return (null, null);
        // A bare DECIMAL(10) declares scale 0, matching every engine's default.
        var scale = 0;
        if (args.Length > 1 && (!int.TryParse(args[1], out scale) || scale < 0))
            return (precision, null);
        return (precision, scale);
    }

    private static int? LengthOf(string? dataType, string[] prefixes)
    {
        var normalized = StringNormalizer.NormalizeType(dataType);
        if (!prefixes.Any(normalized.StartsWith))
            return null;
        var args = ParenArguments(normalized);
        return args.Length == 1 && int.TryParse(args[0], out var length) && length > 0
            ? length
            : null;
    }

    private static string[] ParenArguments(string dataType)
    {
        var open = dataType.IndexOf('(');
        if (open < 0)
            return Array.Empty<string>();
        var close = dataType.IndexOf(')', open);
        if (close < 0)
            return Array.Empty<string>();
        return dataType.Substring(open + 1, close - open - 1)
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }
}
