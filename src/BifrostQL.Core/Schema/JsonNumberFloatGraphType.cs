using System.Globalization;
using System.Text.Json;
using BifrostQL.Core.Utils;
using GraphQL.Types;
using GraphQLParser.AST;

namespace BifrostQL.Core.Schema;

/// <summary>
/// The built-in <c>Float</c>, also accepting a JSON number token that
/// <see cref="ExactNumberInputsJsonConverter"/> kept as a <see cref="JsonElement"/>
/// because neither a decimal nor a double holds it exactly. A <c>Float</c> rounds
/// such a number to the nearest double, as it did when the stock converter handed it
/// over as a rounded decimal. Registered from <c>DbSchemaBuilder.PreConfigure</c>,
/// like <see cref="ExactNumericScalars"/>.
/// <para>A NaN or infinity, which JSON has no number for, travels as the string
/// <c>"NaN"</c>, <c>"Infinity"</c> or <c>"-Infinity"</c> (<see cref="WireJson"/>): a read writes
/// it so, and a write accepts it so, as a variable or a literal. Any other string is refused,
/// and a number too large for a double is still refused rather than read as an infinity.</para>
/// </summary>
public sealed class JsonNumberFloatGraphType : FloatGraphType
{
    public JsonNumberFloatGraphType()
    {
        // Explicit: a derived scalar's default name comes from its class name.
        Name = "Float";
    }

    /// <inheritdoc />
    public override object? ParseValue(object? value)
    {
        if (value is string text)
            return WireJson.TryParseNonFinite(text, out var special) ? special : ThrowValueConversionError(value);
        if (value is not JsonElement { ValueKind: JsonValueKind.Number } element)
            return base.ParseValue(value);
        // Past double's range the parse yields infinity, which no Float carries.
        var parsed = double.Parse(element.GetRawText(), NumberStyles.Float, CultureInfo.InvariantCulture);
        return double.IsFinite(parsed) ? parsed : ThrowValueConversionError(value);
    }

    /// <inheritdoc />
    public override bool CanParseValue(object? value)
        => value is JsonElement { ValueKind: JsonValueKind.Number }
           || (value is string text && WireJson.TryParseNonFinite(text, out _))
           || base.CanParseValue(value);

    /// <inheritdoc />
    public override object? ParseLiteral(GraphQLValue value)
        => value is GraphQLStringValue s
            ? WireJson.TryParseNonFinite(s.Value.ToString(), out var special) ? special : ThrowLiteralConversionError(value)
            : base.ParseLiteral(value);

    /// <inheritdoc />
    public override bool CanParseLiteral(GraphQLValue value)
        => value is GraphQLStringValue s
            ? WireJson.TryParseNonFinite(s.Value.ToString(), out _)
            : base.CanParseLiteral(value);
}
