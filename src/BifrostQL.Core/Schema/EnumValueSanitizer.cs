using System.Text.RegularExpressions;

namespace BifrostQL.Core.Schema;

/// <summary>
/// Sanitizes database values into valid GraphQL enum value names.
///
/// Rules applied:
///   1. Convert to uppercase
///   2. Replace spaces and hyphens with underscores
///   3. Remove characters that are not alphanumeric or underscore
///   4. Collapse consecutive underscores
///   5. Trim leading/trailing underscores
///   6. Prefix with underscore if the result starts with a digit
///   7. Return null for empty results (value cannot be represented)
/// </summary>
public static class EnumValueSanitizer
{
    private static readonly Regex InvalidCharsPattern = new(@"[^A-Z0-9_]", RegexOptions.Compiled);
    private static readonly Regex ConsecutiveUnderscores = new(@"_{2,}", RegexOptions.Compiled);

    /// <summary>
    /// Sanitizes a single database value into a valid GraphQL enum name.
    /// Returns null if the value cannot be represented as a valid enum name.
    /// </summary>
    public static string? Sanitize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var result = value.Trim().ToUpperInvariant();
        result = result.Replace(' ', '_').Replace('-', '_');
        result = InvalidCharsPattern.Replace(result, "");
        result = ConsecutiveUnderscores.Replace(result, "_");
        result = result.Trim('_');

        if (string.IsNullOrEmpty(result))
            return null;

        if (char.IsDigit(result[0]))
            result = $"_{result}";

        return result;
    }

    /// <summary>
    /// Sanitizes a collection of database values, filtering out any that cannot be converted.
    /// Values that sanitize to one name each keep a member: the first in ordinal order takes the
    /// name, whatever order the database returned them in, and the others take the first free
    /// <c>{NAME}_{n}</c> from n = 2. A suffix never takes a name another value sanitizes to.
    /// </summary>
    public static IReadOnlyList<EnumValueEntry> SanitizeAll(IEnumerable<string?> values)
    {
        var named = values
            .Select(value => (Name: Sanitize(value), Value: value))
            .Where(v => v.Name != null)
            .Distinct()
            .ToList();

        var taken = named.Select(v => v.Name!).ToHashSet(StringComparer.Ordinal);
        var nameOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var sharing in named.GroupBy(v => v.Name!, StringComparer.Ordinal))
        {
            var suffix = 2;
            var sorted = sharing.Select(v => v.Value!).Order(StringComparer.Ordinal).ToList();
            nameOf[sorted[0]] = sharing.Key;
            foreach (var value in sorted.Skip(1))
            {
                string unique;
                do unique = $"{sharing.Key}_{suffix++}"; while (!taken.Add(unique));
                nameOf[value] = unique;
            }
        }

        return named.Select(v => new EnumValueEntry(nameOf[v.Value!], v.Value!)).ToList();
    }
}

/// <summary>
/// Represents a sanitized enum value with its original database value.
/// </summary>
public sealed record EnumValueEntry(string GraphQlName, string DatabaseValue);
