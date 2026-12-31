using System.Text.Json;

namespace BifrostQL.Mcp
{
    /// <summary>
    /// Holds a call's arguments to the tool's published input schema: every object the schema
    /// closes (<c>additionalProperties: false</c>) takes only the properties it declares. One check
    /// for built-in and declarative tools.
    /// </summary>
    internal static class ToolArguments
    {
        /// <summary>
        /// The refusal naming the first argument <paramref name="inputSchema"/> does not declare, or
        /// null. It repeats only the caller's own argument name and the schema the caller was listed.
        /// </summary>
        public static string? UnknownArgumentMessage(
            string toolName, JsonElement inputSchema, IDictionary<string, JsonElement>? arguments)
            => arguments is null
                ? null
                : Check(toolName, string.Empty, inputSchema, arguments.Select(argument => (argument.Key, argument.Value)));

        private static string? Check(
            string toolName, string path, JsonElement schema, IEnumerable<(string Name, JsonElement Value)> properties)
        {
            var declares = schema.TryGetProperty("properties", out var declared);
            var closed = schema.TryGetProperty("additionalProperties", out var additional)
                && additional.ValueKind == JsonValueKind.False;
            foreach (var (name, value) in properties)
            {
                if (declares && declared.TryGetProperty(name, out var property))
                {
                    if (CheckValue(toolName, $"{path}{name}", property, value) is { } nested)
                        return nested;
                }
                else if (closed)
                {
                    var takes = declares
                        ? string.Join(", ", declared.EnumerateObject().Select(item => path + item.Name))
                        : string.Empty;
                    return $"Tool '{toolName}' does not take the argument '{path}{name}'. "
                        + (takes.Length == 0 ? "It takes no arguments." : $"It takes: {takes}.")
                        + " Nothing was run.";
                }
            }
            return null;
        }

        private static string? CheckValue(string toolName, string path, JsonElement schema, JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Object)
                return Check(toolName, path + ".", schema, value.EnumerateObject().Select(p => (p.Name, p.Value)));
            if (value.ValueKind != JsonValueKind.Array || !schema.TryGetProperty("items", out var items))
                return null;
            return value.EnumerateArray()
                .Select(item => CheckValue(toolName, path, items, item))
                .FirstOrDefault(message => message is not null);
        }
    }
}
