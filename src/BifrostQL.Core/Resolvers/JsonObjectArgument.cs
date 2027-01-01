using System.Text.Json;

namespace BifrostQL.Core.Resolvers;

/// <summary>
/// Reads a <c>JSON</c> argument that must hold an object. The <c>JSON</c> scalar hands a resolver
/// the value as JSON text, whichever way the client sent it, so asking the field context for a
/// dictionary fails on every request. A dictionary (host code driving the resolver) passes through.
/// </summary>
internal static class JsonObjectArgument
{
    /// <summary>
    /// The members of argument <paramref name="name"/>, or null when it is absent or null. Text is
    /// a string, a whole number a <see cref="long"/>, any other number a <see cref="decimal"/>, or a
    /// <see cref="double"/> outside decimal's range. <paramref name="nested"/> reads an object
    /// or array inside it as a dictionary or list; otherwise that value stays JSON text.
    /// </summary>
    /// <param name="expected">What the object holds, for the message of a value that is not one.</param>
    public static Dictionary<string, object?>? Read(IBifrostFieldContext context, string name, string expected, bool nested = false)
    {
        var argument = context.HasArgument(name) ? context.GetArgument<object?>(name) : null;
        switch (argument)
        {
            case null:
                return null;
            case Dictionary<string, object?> dictionary:
                return dictionary;
            case IDictionary<string, object?> map:
                return new Dictionary<string, object?>(map);
            case string text:
                try
                {
                    using var document = JsonDocument.Parse(text);
                    if (document.RootElement.ValueKind == JsonValueKind.Object)
                        return Members(document.RootElement, name, nested);
                }
                catch (JsonException)
                {
                    // Not JSON at all: the refusal below.
                }
                break;
        }
        throw new BifrostExecutionError($"{name} must be a JSON object of {expected}.");
    }

    private static Dictionary<string, object?> Members(JsonElement element, string name, bool nested)
    {
        var members = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var member in element.EnumerateObject())
            members[member.Name] = Value(member.Value, name, nested);
        return members;
    }

    private static object? Value(JsonElement value, string name, bool nested) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => Number(value, name),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        JsonValueKind.Object when nested => Members(value, name, nested),
        JsonValueKind.Array when nested => value.EnumerateArray().Select(item => Value(item, name, nested)).ToList(),
        _ => value.GetRawText(),
    };

    private static object Number(JsonElement value, string name)
    {
        if (value.TryGetInt64(out var whole))
            return whole;
        var isDouble = value.TryGetDouble(out var wide) && double.IsFinite(wide);
        // A number too small for decimal reads as 0 rather than failing.
        if (value.TryGetDecimal(out var exact) && (exact != 0 || wide == 0))
            return exact;
        return isDouble ? wide : throw new BifrostExecutionError($"A number in {name} is out of range.");
    }
}
