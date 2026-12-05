using System.Globalization;
using BifrostQL.Core.Utils;

namespace BifrostQL.Core.QueryModel;

/// <summary>
/// A GraphQL float literal in a filter (<c>_eq: 99999999999999.9999</c>), read by
/// <see cref="SqlVisitor"/>. The visitor runs before the column is known, so it keeps a literal a
/// <see cref="decimal"/> holds exactly as that decimal, and <see cref="TableFilter"/> turns it
/// back into the <see cref="double"/> it always was once the column turns out to be a binary
/// floating-point type. A DECIMAL column therefore compares with the literal's own digits, a float
/// column with the same double as before, and an integer column exactly (a double past 2^53, such
/// as MySQL BIGINT UNSIGNED's 18446744073709551615 bound by OData as Edm.Decimal, names a
/// different integer).
/// </summary>
internal static class FloatLiteral
{
    /// <summary>
    /// Parses <paramref name="text"/> as a decimal only when the decimal carries every significant
    /// digit and the magnitude the text names (no rounding, no underflow to zero, no overflow).
    /// </summary>
    public static bool TryParseExactDecimal(string text, out decimal value)
    {
        if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            return false;
        if (!TrySignificand(text, out var textDigits, out var textExponent))
            return false;
        TrySignificand(value.ToString(CultureInfo.InvariantCulture), out var digits, out var exponent);
        return textDigits == digits && (digits.Length == 0 || textExponent == exponent);
    }

    /// <summary>
    /// The value a filter binds for a column of type <paramref name="columnType"/>: on a binary
    /// floating-point column (<c>float</c>, <c>real</c>, <c>double</c>), a decimal becomes the
    /// double it reads as; on any other column it stays exact. Lists (<c>_in</c>, <c>_between</c>)
    /// convert item by item.
    /// </summary>
    public static object? ForColumn(object? value, string? columnType)
    {
        if (columnType is null || !IsBinaryFloatingPoint(columnType))
            return value;
        return value switch
        {
            decimal d => ToDouble(d),
            List<object?> list when list.Exists(i => i is decimal) => list.Select(i => i is decimal d ? ToDouble(d) : i).ToList(),
            _ => value,
        };
    }

    private static bool IsBinaryFloatingPoint(string columnType)
    {
        var normalized = StringNormalizer.NormalizeType(columnType);
        var paren = normalized.IndexOf('(');
        if (paren >= 0)
            normalized = normalized[..paren].TrimEnd();
        return normalized is "float" or "real" or "double" or "double precision" or "float4" or "float8";
    }

    private static object ToDouble(decimal d)
        => double.Parse(d.ToString(CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture);

    /// <summary>
    /// The significant digits of a number's text (no leading or trailing zeros) and the power of
    /// ten of the position just before the first of them, so <c>1.50</c>, <c>15e-1</c> and
    /// <c>0.15e1</c> all give ("15", 1).
    /// </summary>
    private static bool TrySignificand(string text, out string digits, out int exponent)
    {
        digits = "";
        exponent = 0;
        var s = text.Trim().TrimStart('+', '-');
        var e = s.IndexOfAny(['e', 'E']);
        var power = 0;
        if (e >= 0)
        {
            if (!int.TryParse(s.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out power)
                || power is > 1000 or < -1000)
                return false;
            s = s[..e];
        }
        var dot = s.IndexOf('.');
        var integerPart = dot < 0 ? s : s[..dot];
        var all = dot < 0 ? s : integerPart + s[(dot + 1)..];
        exponent = power + integerPart.Length;
        var lead = 0;
        while (lead < all.Length && all[lead] == '0')
            lead++;
        exponent -= lead;
        digits = all[lead..].TrimEnd('0');
        return true;
    }
}
