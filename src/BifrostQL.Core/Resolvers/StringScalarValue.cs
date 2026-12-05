using System.Globalization;
using BifrostQL.Core.Utils;
using GraphQL.Types;

namespace BifrostQL.Core.Resolvers;

/// <summary>
/// The text a GraphQL <c>String</c> column field returns when the provider handed back another
/// CLR type. Several engine types map to <c>String</c> but are read as their native value:
/// SQL Server <c>date</c> (a <see cref="DateTime"/>) and <c>uniqueidentifier</c> (a
/// <see cref="Guid"/>), MySQL <c>date</c>, <c>year</c> and <c>char(36)</c>. GraphQL's String
/// scalar refuses any non-string value, so those columns failed every read with
/// "Error trying to resolve field". The text is invariant and round-trippable: a <c>date</c>
/// column as <c>yyyy-MM-dd</c>, other date-times in ISO 8601 with up to seven fraction digits,
/// a uuid in lower-case <c>D</c> form.
/// </summary>
internal static class StringScalarValue
{
    /// <summary>
    /// <paramref name="value"/> as text when <paramref name="fieldType"/> is (non-null) String
    /// and the value is not already a string; otherwise the value unchanged.
    /// </summary>
    public static object? ForField(IGraphType? fieldType, object? value, Func<string?> dataType)
    {
        if (value is null or string)
            return value;
        var type = fieldType is NonNullGraphType nonNull ? nonNull.ResolvedType : fieldType;
        return type is StringGraphType ? Text(value, dataType()) : value;
    }

    internal static string Text(object value, string? dataType) => value switch
    {
        Guid g => g.ToString("D"),
        DateTime dt when StringNormalizer.NormalizeType(dataType ?? "") == "date"
            => dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime dt => dt.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
        DateTimeOffset dto => dto.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };
}
