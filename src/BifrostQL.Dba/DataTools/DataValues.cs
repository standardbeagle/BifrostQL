using System.Globalization;

namespace BifrostQL.Dba.DataTools;

/// <summary>
/// Turns a database value into a wire cell (string, number, boolean or null) and into the text
/// a key or a group is shown and matched by. Binary values travel as their length, never their
/// bytes; long text is cut.
/// </summary>
public static class DataValues
{
    /// <summary>The longest text a cell carries.</summary>
    public const int MaxText = 200;

    public static object? ToWire(object? value) => value switch
    {
        null or DBNull => null,
        bool b => b,
        byte or sbyte or short or ushort or int or uint => Convert.ToInt64(value, CultureInfo.InvariantCulture),
        // Past 2^53 a JSON number loses digits: send the exact text (a bigint key the grid
        // filters on must survive the trip, .claude/rules/composite-pk-compliance.md).
        long l => l is >= -(1L << 53) and <= 1L << 53 ? l : l.ToString(CultureInfo.InvariantCulture),
        ulong u => u <= (1UL << 53) ? (long)u : u.ToString(CultureInfo.InvariantCulture),
        decimal d => d is > -9_007_199_254_740_992m and < 9_007_199_254_740_992m && decimal.Truncate(d) == d
            ? (long)d
            : d.ToString(CultureInfo.InvariantCulture),
        float f => float.IsFinite(f) ? (double)f : f.ToString(CultureInfo.InvariantCulture),
        double d => double.IsFinite(d) ? d : d.ToString(CultureInfo.InvariantCulture),
        System.Numerics.BigInteger big => big.ToString(CultureInfo.InvariantCulture),
        byte[] bytes => BinaryText(bytes.LongLength),
        _ => Text(value),
    };

    /// <summary>The value as text: ISO-8601 dates, invariant numbers, cut at <see cref="MaxText"/>.</summary>
    public static string Text(object? value)
    {
        var text = FullText(value);
        return text.Length > MaxText ? text[..MaxText] + "…" : text;
    }

    private static string FullText(object? value) => value switch
        {
            null or DBNull => "NULL",
            DateTime dt => dt.ToString(dt.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
            DateTimeOffset dto => dto.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture),
            DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            TimeOnly t => t.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
            byte[] bytes => BinaryText(bytes.LongLength),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? "",
        };

    private static bool IsNumber(object value) => value is byte or sbyte or short or ushort or int or uint or long or ulong or decimal or float or double;

    /// <summary>
    /// Whether two reads of one cell hold the same value, across the type differences of the two
    /// paths (a SQLite integer the API serves as a boolean, a decimal against a double, a date
    /// against its text). Compares whole values, never the display cut.
    /// </summary>
    public static bool SameValue(object? a, object? b)
    {
        if (a is null or DBNull || b is null or DBNull)
            return a is null or DBNull && b is null or DBNull;
        if (a is byte[] x && b is byte[] y)
            return x.AsSpan().SequenceEqual(y);
        if (a is bool || b is bool)
        {
            static bool? AsBool(object v) => v switch { bool bv => bv, _ when IsNumber(v) => Convert.ToDouble(v, CultureInfo.InvariantCulture) != 0, _ => null };
            return AsBool(a) is { } ba && AsBool(b) is { } bb ? ba == bb : string.Equals(FullText(a), FullText(b), StringComparison.Ordinal);
        }
        if (IsNumber(a) && IsNumber(b))
        {
            try { return Convert.ToDecimal(a, CultureInfo.InvariantCulture) == Convert.ToDecimal(b, CultureInfo.InvariantCulture); }
            catch (OverflowException) { return Convert.ToDouble(a, CultureInfo.InvariantCulture).Equals(Convert.ToDouble(b, CultureInfo.InvariantCulture)); }
        }
        return string.Equals(FullText(a), FullText(b), StringComparison.Ordinal);
    }

    public static string BinaryText(long length) => length == 1 ? "1 byte" : $"{length.ToString("N0", CultureInfo.InvariantCulture)} bytes";

    /// <summary>A row key as one string: each part's text, joined (composite keys keep every part).</summary>
    public static string KeyText(IEnumerable<object?> parts) => string.Join(", ", parts.Select(Text));

    public static double? ToDouble(object? value) => value switch
    {
        null or DBNull => null,
        _ => Convert.ToDouble(value, CultureInfo.InvariantCulture),
    };

    public static long ToLong(object? value) => value switch
    {
        null or DBNull => 0,
        _ => Convert.ToInt64(value, CultureInfo.InvariantCulture),
    };
}
