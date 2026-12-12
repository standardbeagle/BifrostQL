using System.Buffers.Binary;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Text;
using Npgsql;

namespace BifrostQL.Ngsql;

/// <summary>
/// Reads a PostgreSQL <c>numeric</c> cell exactly, as decimal text, from its binary wire form.
/// Npgsql converts <c>numeric</c> to <see cref="decimal"/> in <c>GetValue</c>, which throws for a
/// value past 28–29 significant digits ("Numeric value does not fit in a System.Decimal") and for
/// <c>NaN</c> or an infinity; Npgsql has no exact type for a fractional numeric. The cell's raw
/// bytes are exact, so this decodes them (<c>numeric_send</c>: digit count, weight, sign, display
/// scale, then base-10000 digits), giving the number with the column's scale. Registered with
/// <see cref="Core.Resolvers.DbCell"/> when this assembly loads, so every reader of an
/// <see cref="NpgsqlDataReader"/> has it, whether or not it came from <see cref="PostgresDbConnFactory"/>.
/// </summary>
internal static class PostgresNumericText
{
#pragma warning disable CA2255 // A library registering its provider's reader with Core is what the initializer is for.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Register() => Core.Resolvers.DbCell.RegisterExactNumberReader(typeof(NpgsqlDataReader), Read);

    private const ushort Positive = 0x0000;
    private const ushort Negative = 0x4000;
    private const ushort NotANumber = 0xC000;
    private const ushort PositiveInfinity = 0xD000;
    private const ushort NegativeInfinity = 0xF000;

    /// <summary>The cell's exact text, or null when it is not a <c>numeric</c>.</summary>
    public static string? Read(DbDataReader reader, int ordinal)
    {
        // A column with a typmod names it: "numeric(40,2)".
        var type = reader.GetDataTypeName(ordinal);
        if (!type.Equals("numeric", StringComparison.Ordinal) && !type.StartsWith("numeric(", StringComparison.Ordinal))
            return null;
        using var stream = reader.GetStream(ordinal);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return Decode(buffer.ToArray());
    }

    /// <summary>Decodes <c>numeric_send</c> bytes to plain decimal text (or NaN / ±Infinity).</summary>
    public static string Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 8)
            throw new FormatException("A numeric value is shorter than its header.");
        var digitCount = BinaryPrimitives.ReadInt16BigEndian(bytes);
        var weight = BinaryPrimitives.ReadInt16BigEndian(bytes[2..]);
        var sign = BinaryPrimitives.ReadUInt16BigEndian(bytes[4..]);
        var scale = BinaryPrimitives.ReadInt16BigEndian(bytes[6..]);
        switch (sign)
        {
            case NotANumber: return "NaN";
            case PositiveInfinity: return "Infinity";
            case NegativeInfinity: return "-Infinity";
            case Positive or Negative: break;
            default: throw new FormatException("A numeric value has an unknown sign.");
        }
        if (digitCount < 0 || scale < 0 || bytes.Length != 8 + digitCount * 2)
            throw new FormatException("A numeric value's length does not match its digit count.");

        var digits = new short[digitCount];
        for (var i = 0; i < digitCount; i++)
        {
            digits[i] = BinaryPrimitives.ReadInt16BigEndian(bytes[(8 + i * 2)..]);
            if (digits[i] is < 0 or > 9999)
                throw new FormatException("A numeric value has a digit out of range.");
        }

        // Digit group k (0-based) is worth 10000^(weight - k).
        var text = new StringBuilder();
        if (sign == Negative)
            text.Append('-');
        if (weight < 0)
        {
            text.Append('0');
        }
        else
        {
            for (var k = 0; k <= weight; k++)
            {
                var group = k < digitCount ? digits[k] : (short)0;
                text.Append(k == 0 ? group.ToString(System.Globalization.CultureInfo.InvariantCulture) : group.ToString("D4", System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        if (scale > 0)
        {
            text.Append('.');
            var fraction = new StringBuilder();
            for (var k = weight + 1; fraction.Length < scale; k++)
            {
                var group = k >= 0 && k < digitCount ? digits[k] : (short)0;
                fraction.Append(group.ToString("D4", System.Globalization.CultureInfo.InvariantCulture));
            }
            text.Append(fraction.ToString(0, scale));
        }
        // "-0" / "-0.00" carry no sign in PostgreSQL's own text.
        if (sign == Negative && text.ToString(1, text.Length - 1).All(c => c is '0' or '.'))
            text.Remove(0, 1);
        return text.ToString();
    }
}
