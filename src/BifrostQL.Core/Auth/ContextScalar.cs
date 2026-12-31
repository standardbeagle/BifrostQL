using System.Collections;
using System.Globalization;
using System.Text.Json;

namespace BifrostQL.Core.Auth;

/// <summary>
/// The one reading of a user-context value that must name a single thing (a tenant, the value a
/// context filter compares with). A raw principal claim arrives as a <c>string[]</c>: one
/// element is that value, any other count is no single value and is never picked from.
/// </summary>
internal static class ContextScalar
{
    /// <summary>
    /// Reads <paramref name="value"/> as invariant text, null for a null value. False when it holds
    /// several values, none, or an opaque object, whose text would be its type name, the same for
    /// every caller.
    /// </summary>
    public static bool TryRead(object? value, out string? text)
    {
        text = null;
        switch (value)
        {
            case null:
                return true;
            case string plain:
                text = plain;
                return true;
            case JsonElement element:
                switch (element.ValueKind)
                {
                    case JsonValueKind.Null:
                        return true;
                    case JsonValueKind.String:
                        text = element.GetString();
                        return true;
                    case JsonValueKind.Number:
                        text = element.GetRawText();
                        return true;
                    case JsonValueKind.Array when element.GetArrayLength() == 1:
                        return TryRead(element[0], out text);
                    default:
                        return false;
                }
            case IEnumerable sequence:
            {
                var items = sequence.Cast<object?>().Take(2).ToList();
                return items.Count == 1 && items[0] is (string or not IEnumerable) && TryRead(items[0], out text);
            }
            case IFormattable formattable:
                text = formattable.ToString(null, CultureInfo.InvariantCulture);
                return true;
            case IConvertible convertible:
                text = convertible.ToString(CultureInfo.InvariantCulture);
                return true;
            default:
                return false;
        }
    }
}
