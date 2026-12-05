using BifrostQL.Core.Model;
using System.Globalization;
using BifrostQL.Core.Utils;

namespace BifrostQL.MySql;

/// <summary>
/// Maps MySQL/MariaDB data types to GraphQL types.
/// Handles MySQL-specific types like enum, set, mediumint, mediumtext, etc.
/// </summary>
public sealed class MySqlTypeMapper : ITypeMapper
{
    /// <summary>Shared singleton instance.</summary>
    public static readonly MySqlTypeMapper Instance = new();

    private static readonly HashSet<string> KnownTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "int", "integer", "smallint", "tinyint", "mediumint", "bigint",
        "decimal", "numeric", "float", "double", "real",
        "bit", "boolean", "bool",
        "datetime", "timestamp", "date", "time", "year",
        "char", "varchar", "tinytext", "text", "mediumtext", "longtext",
        "binary", "varbinary", "tinyblob", "blob", "mediumblob", "longblob",
        "enum", "set",
        "json",
        "geometry", "point", "linestring", "polygon",
        "multipoint", "multilinestring", "multipolygon", "geometrycollection",
    };

    /// <inheritdoc />
    /// <remarks>
    /// Type mapping: int/integer/mediumint->Int, smallint->Short, tinyint->Short,
    /// tinyint unsigned->Byte, tinyint(1)/bit/bit(1)/boolean/bool->Boolean,
    /// bit(n>1)->BigInt (Decimal for bit(64)), bigint->BigInt, decimal/numeric->Decimal,
    /// float/double/real->Float, datetime/timestamp->DateTime, json->JSON.
    /// All other types (varchar, text, enum, set, blob, etc.) map to String.
    /// <para>Only <c>TINYINT(1)</c> is a boolean, the way MySQL connectors decide it (MySqlConnector
    /// reads it as <see cref="bool"/> and every other TINYINT as <see cref="sbyte"/>/<see cref="byte"/>).
    /// The schema reader reports the width in <see cref="ColumnDto.NativeDataType"/>.</para>
    /// </remarks>
    public string GetGraphQlType(string dataType)
    {
        var normalized = StringNormalizer.NormalizeType(dataType);
        if (TryBitWidth(normalized, out var bits))
            return bits switch { 1 => "Boolean", < 64 => "BigInt", _ => "Decimal" };

        return normalized switch
        {
            "int" or "integer" or "mediumint" => "Int",
            "smallint" => "Short",
            "tinyint" => "Short",
            "tinyint unsigned" => "Byte",
            "tinyint(1)" or "boolean" or "bool" => "Boolean",
            "bigint" => "BigInt",
            "decimal" or "numeric" => "Decimal",
            "float" or "double" or "real" => "Float",
            "datetime" or "timestamp" => "DateTime",
            "json" => "JSON",
            _ => "String",
        };
    }

    /// <inheritdoc />
    public string GetGraphQlTypeName(string dataType, bool isNullable = false)
        => $"{GetGraphQlType(dataType)}{(isNullable ? "" : "!")}";

    /// <inheritdoc />
    /// <remarks>
    /// DateTime types (datetime, timestamp) are mapped to String for mutations
    /// to allow flexible date format input.
    /// </remarks>
    public string GetGraphQlInsertTypeName(string dataType, bool isNullable = false)
    {
        var normalized = StringNormalizer.NormalizeType(dataType);
        if (normalized is "datetime" or "timestamp")
            return $"String{(isNullable ? "" : "!")}";

        return $"{GetGraphQlType(dataType)}{(isNullable ? "" : "!")}";
    }

    /// <inheritdoc />
    public string GetFilterInputTypeName(string dataType)
        => $"FilterType{GetGraphQlType(dataType)}Input";

    /// <inheritdoc />
    public bool IsSupported(string dataType)
        => KnownTypes.Contains(BaseTypeName(StringNormalizer.NormalizeType(dataType)));

    /// <summary>
    /// The type name without a width and without MySQL's <c>unsigned</c> attribute
    /// (<c>tinyint(1)</c> → <c>tinyint</c>, <c>int unsigned</c> → <c>int</c>).
    /// </summary>
    private static string BaseTypeName(string normalized)
    {
        var paren = normalized.IndexOf('(');
        var name = paren < 0 ? normalized : normalized[..paren];
        return name.Replace(" unsigned", "", StringComparison.Ordinal).Trim();
    }

    /// <summary>The declared width of a <c>bit(n)</c> type; a bare <c>bit</c> is BIT(1).</summary>
    private static bool TryBitWidth(string normalized, out int bits)
    {
        bits = 0;
        if (normalized == "bit")
        {
            bits = 1;
            return true;
        }
        if (!normalized.StartsWith("bit(", StringComparison.Ordinal) || !normalized.EndsWith(')'))
            return false;
        return int.TryParse(normalized.AsSpan(4, normalized.Length - 5), NumberStyles.None,
            CultureInfo.InvariantCulture, out bits) && bits is >= 1 and <= 64;
    }

    /// <inheritdoc />
    /// <remarks>
    /// MySQL's TEXT and BLOB families are true LOB types (stored off-page, no
    /// default, restricted indexing), so all of them count as large values.
    /// </remarks>
    public bool IsLargeValue(string dataType)
        => StringNormalizer.NormalizeType(dataType)
            is "tinytext" or "text" or "mediumtext" or "longtext"
            or "tinyblob" or "blob" or "mediumblob" or "longblob";

    /// <inheritdoc />
    /// <remarks>
    /// information_schema reports "int" for both signed INT and INT UNSIGNED — the
    /// signedness is not captured in the model — so each range is the UNION of the
    /// signed and unsigned ranges: nothing valid is refused, and everything outside
    /// the union would fail in the engine whichever signedness applies. The schema reader
    /// reports an UNSIGNED column's signedness in <see cref="ColumnDto.NativeDataType"/>
    /// (<c>tinyint unsigned</c>), which gets the exact unsigned range. <c>tinyint(1)</c> is a
    /// boolean and is not bounded here.
    /// </remarks>
    public NumericValueRange? GetIntegerRange(string dataType)
        => StringNormalizer.NormalizeType(dataType) switch
        {
            "tinyint" => new NumericValueRange(sbyte.MinValue, byte.MaxValue),
            "tinyint unsigned" => new NumericValueRange(byte.MinValue, byte.MaxValue),
            "int" or "integer" => new NumericValueRange(int.MinValue, uint.MaxValue),
            "smallint" => new NumericValueRange(short.MinValue, ushort.MaxValue),
            "mediumint" => new NumericValueRange(-8388608m, 16777215m),
            "bigint" => new NumericValueRange(long.MinValue, ulong.MaxValue),
            _ => null,
        };

    /// <inheritdoc />
    /// <remarks>
    /// DATETIME/DATE are bounded below at 1000-01-01 and above by the last microsecond of
    /// 9999-12-31 (DATETIME(6) stores it). TIMESTAMP is 1970-01-01 00:00:01 ..
    /// 2038-01-19 03:14:07.999999 UTC, read in the session time zone, so the window is
    /// widened by the furthest zones (UTC-12 .. UTC+14): refuse only what is out of range
    /// in EVERY time zone and let the engine arbitrate the sliver.
    /// </remarks>
    public TemporalValueRange? GetTemporalRange(string dataType)
        => StringNormalizer.NormalizeType(dataType) switch
        {
            "datetime" or "date" => new TemporalValueRange(
                new DateTime(1000, 1, 1), new DateTime(9999, 12, 31, 23, 59, 59).AddTicks(9_999_990)),
            "timestamp" => new TemporalValueRange(
                new DateTime(1969, 12, 31, 12, 0, 1), new DateTime(2038, 1, 19, 17, 14, 7).AddTicks(9_999_990)),
            _ => null,
        };
}
