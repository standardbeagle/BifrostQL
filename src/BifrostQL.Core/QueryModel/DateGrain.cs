using BifrostQL.Core.Utils;

namespace BifrostQL.Core.QueryModel;

/// <summary>
/// The period a date or date-time group key is bucketed into by
/// <c>&lt;table&gt;Aggregate(groupByGrain:)</c>. Each group reads back as the first
/// instant of its period: <see cref="Quarter"/> of 2025-05-14 is 2025-04-01,
/// <see cref="Week"/> starts on the ISO Monday. Values are bucketed as stored, never
/// shifted through the session's time zone; a column that carries an offset
/// (SQL Server <c>datetimeoffset</c>, PostgreSQL <c>timestamptz</c>) is bucketed on
/// its UTC instant.
/// </summary>
public enum DateGrain
{
    Year,
    Quarter,
    Month,
    Week,
    Day,
    Hour,
}

/// <summary>The GraphQL spelling of <see cref="DateGrain"/> and the shape of a bucketed value.</summary>
public static class DateGrains
{
    /// <summary>The global GraphQL enum every table's <c>groupByGrain</c> input names.</summary>
    public const string EnumName = "DateGrain";

    /// <summary>The GraphQL enum value of a grain (<c>quarter</c>).</summary>
    public static string GraphQlName(DateGrain grain) => grain.ToString().ToLowerInvariant();

    /// <summary>The grain a GraphQL enum value names, or null for anything else.</summary>
    public static DateGrain? FromGraphQlName(string? name)
    {
        foreach (var grain in Enum.GetValues<DateGrain>())
            if (string.Equals(GraphQlName(grain), name, StringComparison.Ordinal))
                return grain;
        return null;
    }

    /// <summary>The SDL of the shared <c>DateGrain</c> enum.</summary>
    public static string EnumDefinition() =>
        $"enum {EnumName} {{ {string.Join(" ", Enum.GetValues<DateGrain>().Select(GraphQlName))} }}";

    /// <summary>
    /// True when <paramref name="dataType"/> holds a calendar date with no time of day
    /// (<c>date</c> on every supported engine): its bucket reads back as <c>yyyy-MM-dd</c>
    /// on a string-typed field, where a date-time column's reads back with its time.
    /// </summary>
    public static bool IsDateOnly(string dataType) => StringNormalizer.NormalizeType(dataType) == "date";
}
