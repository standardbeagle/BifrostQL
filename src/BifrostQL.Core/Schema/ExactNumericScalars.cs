using BifrostQL.Core.Utils;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using GraphQL.Types;
using GraphQLParser.AST;

namespace BifrostQL.Core.Schema;

/// <summary>
/// The <c>BigInt</c> and <c>Decimal</c> scalars, replaced with versions that also
/// accept their value as a decimal STRING.
///
/// JSON — and so every GraphQL variable payload — has one numeric type, and in a
/// browser that type is an IEEE-754 double. <c>9007199254740993</c> cannot be
/// written as a JSON number without silently becoming <c>9007199254740992</c>, and
/// an exact decimal loses precision the same way. Web clients must therefore send
/// these values as text. With the built-in number-only scalars they cannot: a
/// bigint column is unfilterable AND its rows are unreachable, because the grid's
/// row links bind the primary key through the same scalar.
///
/// <para>
/// The replacement works by registering these instances from
/// <c>DbSchemaBuilder.PreConfigure</c> — that is, BEFORE the SDL's types are built,
/// which is what lets a registered instance win the scalar-name lookup. Registering
/// on an already-constructed schema is too late and silently loses to the built-in,
/// as does <c>ISchema.ReplaceScalar</c>, which additionally walks <c>AllTypes</c> and
/// so forces schema initialization — and initializing at build time breaks any model
/// whose SDL names a type registered later (file storage emits <c>Upload!</c>).
/// </para>
/// </summary>
public static class ExactNumericScalars
{
    /// <summary>
    /// The longest number text, in characters, the exact readers parse: a JSON number token in
    /// request variables (<see cref="ExactNumberInputsJsonConverter"/>) and a <c>BigInt</c>
    /// text (<see cref="ExactBigIntGraphType"/>). <see cref="BigInteger"/> parsing grows
    /// faster than linearly with the digit count, and the exact readers also copy and
    /// normalize the token text, so an unbounded token lets one request body burn CPU. The
    /// values these readers serve are far shorter: a <c>BigInt</c> column stores 19 digits,
    /// a <c>Decimal</c> scalar carries 28–29, and MySQL's widest DECIMAL is 65. 1024 leaves
    /// room for any of them, and for a JSON column number with many more digits and a long
    /// exponent, while keeping the worst-case parse cheap. A longer token is refused, not
    /// truncated.
    /// </summary>
    public const int MaxNumberTextLength = 1024;

    /// <summary>
    /// Registers the exact scalars. MUST be called from a schema builder's
    /// PreConfigure: registering later loses the name to the built-in scalar.
    /// </summary>
    public static void Register(GraphQL.Types.Schema schema)
    {
        schema.RegisterType(new ExactBigIntGraphType());
        schema.RegisterType(new ExactDecimalGraphType());
    }
}

/// <summary>
/// <c>BigInt</c>, accepting a JSON number or a decimal string, and always written to
/// the response as a decimal string.
///
/// Values inside <see cref="long"/> range are returned as <see cref="long"/>, never
/// <see cref="BigInteger"/>: ADO.NET providers have no mapping for BigInteger and
/// throw at parameter binding. A value too wide for a long cannot be stored in a
/// bigint column at all, so it stays a BigInteger and is dealt with at the bind
/// seam rather than being truncated into a different, valid-looking key here.
/// </summary>
public sealed class ExactBigIntGraphType : ScalarGraphType
{
    public ExactBigIntGraphType()
    {
        Name = "BigInt";
        Description = "A signed integer of arbitrary width, returned as a decimal string. Send it as a JSON number, or as a " +
                      "decimal string to carry a value a double cannot hold exactly.";
    }

    /// <inheritdoc />
    public override object? ParseValue(object? value) => value switch
    {
        null => null,
        BigInteger big => Narrow(big),
        string text => ParseText(text),
        sbyte or byte or short or ushort or int or uint or long => Convert.ToInt64(value, CultureInfo.InvariantCulture),
        ulong u => u <= long.MaxValue ? Convert.ToInt64(u) : (object)new BigInteger(u),
        _ => ThrowValueConversionError(value),
    };

    /// <summary>
    /// Output is ALWAYS a decimal string, whatever the magnitude. A JSON number is a
    /// double to every browser client, so 9007199254740993 written as a number reaches
    /// JSON.parse as ...992 and a key shown or sent back names a different row. Writing
    /// small values as numbers and large ones as strings would make the column's client
    /// type depend on its data; one representation keeps it fixed.
    /// </summary>
    public override object? Serialize(object? value) => ParseValue(value) switch
    {
        null => null,
        long l => l.ToString(CultureInfo.InvariantCulture),
        BigInteger big => big.ToString(CultureInfo.InvariantCulture),
        var other => ThrowSerializationError(other),
    };

    /// <inheritdoc />
    public override object? ParseLiteral(GraphQLValue value) => value switch
    {
        GraphQLNullValue => null,
        GraphQLIntValue i => ParseText(i.Value.ToString()),
        GraphQLStringValue s => ParseText(s.Value.ToString()),
        _ => ThrowLiteralConversionError(value),
    };

    /// <inheritdoc />
    public override bool CanParseLiteral(GraphQLValue value) => value switch
    {
        GraphQLNullValue => true,
        GraphQLIntValue i => CanParseText(i.Value.ToString()),
        GraphQLStringValue s => CanParseText(s.Value.ToString()),
        _ => false,
    };

    /// <inheritdoc />
    public override bool CanParseValue(object? value) => value switch
    {
        null => true,
        string text => CanParseText(text),
        BigInteger or sbyte or byte or short or ushort or int or uint or long or ulong => true,
        _ => false,
    };

    private static bool CanParseText(string text) => TryParseText(text, out _);

    private object ParseText(string text)
        => TryParseText(text, out var parsed)
            ? Narrow(parsed)
            : ThrowValueConversionError(text)!;

    // Length first: BigInteger parsing is superlinear in the digit count
    // (ExactNumericScalars.MaxNumberTextLength).
    private static bool TryParseText(string text, out BigInteger parsed)
    {
        parsed = default;
        return text.Length <= ExactNumericScalars.MaxNumberTextLength
            && BigInteger.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed);
    }

    // Both branches cast to object deliberately: `long` converts IMPLICITLY to
    // BigInteger, so a bare ternary types itself as BigInteger and boxes the
    // narrowed value straight back into the type this exists to avoid.
    private static object Narrow(BigInteger value)
        => value >= long.MinValue && value <= long.MaxValue ? (object)(long)value : (object)value;
}

/// <summary>
/// <c>Decimal</c>, accepting a JSON number or a decimal string — the string form
/// being the only way a browser can express an exact value a double rounds — and
/// always written to the response as a decimal string.
/// </summary>
public sealed class ExactDecimalGraphType : ScalarGraphType
{
    public ExactDecimalGraphType()
    {
        Name = "Decimal";
        Description = "An exact fixed-point number, returned as a decimal string. Send it as a JSON number, or as a " +
                      "decimal string to preserve precision a double would round away.";
    }

    /// <summary>
    /// Output is ALWAYS a decimal string, with the value's own scale (<c>12.50</c>
    /// stays <c>12.50</c>). A JSON number is a double to every browser client, so a
    /// decimal past 15–17 significant digits reaches JSON.parse rounded. As with
    /// BigInt, one representation for every value keeps the column's client type
    /// independent of its data.
    ///
    /// A cell no decimal holds (DecimalCell.NotADecimal: text that is not a number, a double
    /// past decimal's range) and a value of any other type are refused naming no data: the
    /// value is a database cell, and the stock conversion error embeds it.
    /// </summary>
    public override object? Serialize(object? value) => value switch
    {
        null => null,
        decimal or BigInteger or string or sbyte or byte or short or ushort or int or uint or long or ulong or float or double
            => DecimalCell.ToDecimal(value) switch
            {
                decimal d => d.ToString(CultureInfo.InvariantCulture),
                DecimalCell.WideDecimal wide => wide.Text,
                var notADecimal => ThrowSerializationError(notADecimal),
            },
        JsonElement { ValueKind: JsonValueKind.Number } element => Serialize(element.GetRawText()),
        _ => ThrowSerializationError($"a {value.GetType().Name} value"),
    };

    /// <inheritdoc />
    public override object? ParseValue(object? value) => value switch
    {
        null => null,
        decimal d => d,
        string text => ParseText(text),
        sbyte or byte or short or ushort or int or uint or long or ulong or float or double
            => DecimalConvert.ToDecimal(value),
        BigInteger big => (decimal)big,
        // A number token ExactNumberInputsJsonConverter kept as text because no decimal
        // or double holds it exactly: parsed to the nearest decimal, as before.
        JsonElement { ValueKind: JsonValueKind.Number } element => ParseText(element.GetRawText()),
        _ => ThrowValueConversionError(value),
    };

    /// <inheritdoc />
    public override object? ParseLiteral(GraphQLValue value) => value switch
    {
        GraphQLNullValue => null,
        GraphQLIntValue i => ParseText(i.Value.ToString()),
        GraphQLFloatValue f => ParseText(f.Value.ToString()),
        GraphQLStringValue s => ParseText(s.Value.ToString()),
        _ => ThrowLiteralConversionError(value),
    };

    /// <inheritdoc />
    public override bool CanParseLiteral(GraphQLValue value) => value switch
    {
        GraphQLNullValue => true,
        GraphQLIntValue i => CanParseText(i.Value.ToString()),
        GraphQLFloatValue f => CanParseText(f.Value.ToString()),
        GraphQLStringValue s => CanParseText(s.Value.ToString()),
        _ => false,
    };

    /// <inheritdoc />
    public override bool CanParseValue(object? value) => value switch
    {
        null => true,
        string text => CanParseText(text),
        decimal or BigInteger or sbyte or byte or short or ushort or int or uint or long or ulong or float or double => true,
        JsonElement { ValueKind: JsonValueKind.Number } element => CanParseText(element.GetRawText()),
        _ => false,
    };

    private static bool CanParseText(string text)
        => decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    private object ParseText(string text)
        => decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : ThrowValueConversionError(text)!;
}
