namespace BifrostQL.Core.QueryModel;

/// <summary>
/// How a text filter compares a column with client text so that characters the column's
/// collation gives no weight still count (<see cref="ISqlDialect.PlanTextComparison"/>).
/// </summary>
/// <param name="Collation">
/// The collation to compare under instead of the column's own, or null to keep the column's.
/// Always a name from the dialect's fixed allow-list, never client text.
/// </param>
/// <param name="RequiredCharacters">
/// Characters of the client text that even <paramref name="Collation"/> (or the column's own
/// collation) gives no weight. Each must also occur in the value, compared code unit for
/// code unit (<see cref="ISqlDialect.TextContainsExactly"/>). Each entry is one character
/// (a surrogate pair counts as one).
/// </param>
public sealed record TextComparisonPlan(string? Collation, IReadOnlyList<string> RequiredCharacters)
{
    /// <summary>Compare under the column's own collation, with no extra condition.</summary>
    public static readonly TextComparisonPlan Unchanged = new(null, Array.Empty<string>());

    /// <summary>True when the plan changes nothing.</summary>
    public bool IsUnchanged => Collation is null && RequiredCharacters.Count == 0;

    /// <summary>
    /// <c>(predicate AND required…)</c>: <paramref name="predicate"/> with one
    /// <see cref="ISqlDialect.TextContainsExactly"/> test of <paramref name="textExpression"/> per
    /// character of <paramref name="characters"/>, each bound through <paramref name="bind"/>
    /// (which returns the parameter reference). The one rendering of required characters, shared
    /// by the filter (<see cref="TableFilter"/>) and the visual query builder.
    /// </summary>
    public static string Require(
        ISqlDialect dialect, string predicate, string textExpression, IEnumerable<string> characters, Func<string, string> bind)
    {
        var sql = new System.Text.StringBuilder("(").Append(predicate);
        foreach (var character in characters)
            sql.Append(" AND ").Append(dialect.TextContainsExactly(textExpression, bind(character)));
        return sql.Append(')').ToString();
    }

    /// <summary>The characters of <see cref="RequiredCharacters"/> that occur in <paramref name="text"/>.</summary>
    public IEnumerable<string> RequiredIn(string text)
        => RequiredCharacters.Where(c => text.Contains(c, StringComparison.Ordinal));
}
