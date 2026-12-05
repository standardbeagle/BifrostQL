using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Validation;
using BifrostQL.Core.Utils;

namespace BifrostQL.Core.Modules;

/// <summary>
/// A NaN or infinity travels as the string <c>"NaN"</c>, <c>"Infinity"</c> or <c>"-Infinity"</c>
/// (<see cref="WireJson"/>), the form every JSON door reads it as. A write bound for a
/// floating-point column takes that string as the double it names, so the value a door reads
/// back can be written back through any door. Runs once in
/// <see cref="MutationTransformersWrap.TransformAsync"/>, beside <see cref="BinaryInputDecoder"/>.
/// <para>Without it the text reached the engine: PostgreSQL happened to read it through its cast,
/// but SQLite stored the characters in its REAL column.</para>
/// </summary>
internal static class NonFiniteInputDecoder
{
    /// <summary>Replaces each non-finite spelling bound for a floating-point column with its double, in place.</summary>
    public static void Decode(IDbTable table, Dictionary<string, object?> data)
    {
        List<(string Key, double Value)>? decoded = null;
        foreach (var (key, value) in data)
        {
            if (value is string text
                && WireJson.TryParseNonFinite(text, out var special)
                && table.ColumnLookup.TryGetValue(key, out var column)
                && ValidationRules.IsFloatingPointType(column.DataType))
                (decoded ??= new()).Add((key, special));
        }
        if (decoded is null)
            return;
        foreach (var (key, special) in decoded)
            data[key] = special;
    }
}
