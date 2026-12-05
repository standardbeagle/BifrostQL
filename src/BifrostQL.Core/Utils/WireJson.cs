using System.Text.Json;
using System.Text.Json.Serialization;

namespace BifrostQL.Core.Utils;

/// <summary>
/// The one JSON spelling every JSON front door (GraphQL, the binary WebSocket, OData, MCP, RESP)
/// gives a row value. A floating-point NaN or infinity, which JSON has no number for, is written
/// as the string <c>"NaN"</c>, <c>"Infinity"</c> or <c>"-Infinity"</c>, and a write accepts the
/// same three strings for a float column.
/// <para>Before this, a PostgreSQL or SQLite float column holding one of them broke the whole
/// response: System.Text.Json refuses to write a non-finite number, so GraphQL answered an empty
/// body and the other doors an internal error.</para>
/// </summary>
public static class WireJson
{
    /// <summary>The text of <see cref="double.NaN"/>.</summary>
    public const string NaN = "NaN";

    /// <summary>The text of <see cref="double.PositiveInfinity"/>.</summary>
    public const string PositiveInfinity = "Infinity";

    /// <summary>The text of <see cref="double.NegativeInfinity"/>.</summary>
    public const string NegativeInfinity = "-Infinity";

    /// <summary>
    /// <see cref="JsonSerializerDefaults.Web"/> plus
    /// <see cref="JsonNumberHandling.AllowNamedFloatingPointLiterals"/>: the options every door's
    /// row serialization uses.
    /// </summary>
    public static readonly JsonSerializerOptions Options = Configure(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    /// <summary>Adds the named floating-point literals to <paramref name="options"/> (the GraphQL serializer's own options).</summary>
    public static JsonSerializerOptions Configure(JsonSerializerOptions options)
    {
        options.NumberHandling |= JsonNumberHandling.AllowNamedFloatingPointLiterals;
        return options;
    }

    /// <summary>
    /// Reads one of the three non-finite spellings. Exact and case-sensitive, as
    /// System.Text.Json writes and reads them; any other text is not a non-finite value.
    /// </summary>
    public static bool TryParseNonFinite(string? text, out double value)
    {
        switch (text)
        {
            case NaN: value = double.NaN; return true;
            case PositiveInfinity: value = double.PositiveInfinity; return true;
            case NegativeInfinity: value = double.NegativeInfinity; return true;
            default: value = 0; return false;
        }
    }

    /// <summary>The spelling of a non-finite double, or null for a finite one.</summary>
    public static string? NonFiniteText(double value) =>
        double.IsNaN(value) ? NaN
        : double.IsPositiveInfinity(value) ? PositiveInfinity
        : double.IsNegativeInfinity(value) ? NegativeInfinity
        : null;
}
