using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace BifrostQL.Core.Utils
{
    /// <summary>
    /// The wire words for a JSON body the serializer could not read into a type. Its own message
    /// names .NET types ("JSON deserialization for type 'BifrostQL.Core...'"), so it belongs in the
    /// log; the caller is told which property is missing or wrong and what it should be.
    /// </summary>
    internal static class JsonShapeRefusal
    {
        /// <summary>
        /// The first property of <paramref name="value"/> that cannot be read as
        /// <paramref name="type"/>, in plain words. <paramref name="subject"/> starts the sentence
        /// ("Saved object "), and <paramref name="path"/> is the value's own place in the body.
        /// </summary>
        public static string Describe(JsonElement value, Type type, string subject = "", string path = "")
            => Find(value, type, subject, path)
               ?? $"{subject}{(path.Length == 0 ? "The request body" : $"'{path}'")} does not have the expected shape.";

        private static string? Find(JsonElement value, Type type, string subject, string path)
        {
            var nullable = Nullable.GetUnderlyingType(type);
            var target = nullable ?? type;
            if (target == typeof(object) || target == typeof(JsonElement))
                return null;
            if (value.ValueKind == JsonValueKind.Null && (nullable != null || !target.IsValueType))
                return null;

            string Refuse(string expected) => path.Length == 0
                ? "The request body must be a JSON object."
                : $"{subject}'{path}' must be {expected}.";

            if (target.IsEnum)
            {
                var names = Enum.GetNames(target);
                return value.ValueKind == JsonValueKind.String && names.Contains(value.GetString(), StringComparer.OrdinalIgnoreCase)
                    ? null
                    : Refuse($"one of: {string.Join(", ", names.Select(JsonNamingPolicy.CamelCase.ConvertName))}");
            }
            if (target == typeof(string))
                return value.ValueKind == JsonValueKind.String ? null : Refuse("a string");
            if (target == typeof(bool))
                return value.ValueKind is JsonValueKind.True or JsonValueKind.False ? null : Refuse("true or false");
            if (target == typeof(int))
                return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _) ? null : Refuse("a whole number");
            if (typeof(IEnumerable).IsAssignableFrom(target))
            {
                if (value.ValueKind != JsonValueKind.Array)
                    return Refuse("a list");
                var itemType = target.IsArray ? target.GetElementType()! : target.GetGenericArguments()[0];
                return value.EnumerateArray()
                    .Select((item, index) => Find(item, itemType, subject, $"{path}[{index}]"))
                    .FirstOrDefault(found => found != null);
            }
            if (value.ValueKind != JsonValueKind.Object)
                return Refuse("an object");

            foreach (var property in target.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                var name = JsonNamingPolicy.CamelCase.ConvertName(property.Name);
                var propertyPath = path.Length == 0 ? name : $"{path}.{name}";
                // The last of two spellings wins, as it does for the serializer.
                var given = value.EnumerateObject()
                    .Where(candidate => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase))
                    .Select(candidate => (JsonElement?)candidate.Value)
                    .LastOrDefault();
                if (given is null)
                {
                    if (property.IsDefined(typeof(RequiredMemberAttribute)))
                        return $"{subject}'{propertyPath}' is required.";
                    continue;
                }
                if (Find(given.Value, property.PropertyType, subject, propertyPath) is { } found)
                    return found;
            }
            return null;
        }
    }
}
