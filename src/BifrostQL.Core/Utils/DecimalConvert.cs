using System.Globalization;

namespace BifrostQL.Core.Utils;

/// <summary>
/// Converts a numeric cell or argument to <see cref="decimal"/> with the same result on every
/// target framework.
/// <para>
/// Up to .NET 10 the explicit <c>double</c> → <c>decimal</c> conversion (and
/// <see cref="Convert.ToDecimal(double)"/>) rounds to 15 significant digits, and <c>float</c> →
/// <c>decimal</c> to 7. .NET 11 converts the exact binary value instead, so a SQLite REAL holding
/// <c>19.99</c> came back as <c>19.989999999999998436805981328</c>. Every place a double or float
/// can reach a decimal conversion goes through here, so the wire value does not depend on the
/// runtime the host runs on.
/// </para>
/// </summary>
internal static class DecimalConvert
{
    /// <summary>
    /// <see cref="Convert.ToDecimal(object, IFormatProvider)"/>, except that a <c>double</c>
    /// keeps 15 significant digits and a <c>float</c> 7, as the conversion did before .NET 11.
    /// Throws <see cref="OverflowException"/> for a value outside decimal's range or not finite.
    /// </summary>
    public static decimal ToDecimal(object value) => value switch
    {
        double d => FromDouble(d),
        float f => Round(f, "G7"),
        _ => Convert.ToDecimal(value, CultureInfo.InvariantCulture),
    };

    /// <summary>
    /// The decimal nearest <paramref name="value"/> at 15 significant digits. Throws
    /// <see cref="OverflowException"/> for a value outside decimal's range or not finite.
    /// </summary>
    public static decimal FromDouble(double value) => Round(value, "G15");

    private static decimal Round(double value, string format)
    {
        if (double.IsFinite(value)
            && decimal.TryParse(value.ToString(format, CultureInfo.InvariantCulture),
                NumberStyles.Float, CultureInfo.InvariantCulture, out var result))
            return result;
        throw new OverflowException("Value was either too large or too small for a Decimal.");
    }
}
