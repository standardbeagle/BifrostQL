using System.Globalization;
using System.Text.RegularExpressions;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Utils;

namespace BifrostQL.Core.Auth;

/// <summary>How a <see cref="RowConditionTerm"/> tests its column.</summary>
internal enum RowConditionOperator
{
    Equal,
    NotEqual,
    IsNull,
    IsNotNull,
}

/// <summary>
/// One term of a row condition resolved against a table: the column comes from the model and
/// <see cref="Value"/> (null for the two null tests) is already the column's CLR type.
/// </summary>
internal sealed record RowConditionTerm(ColumnDto Column, RowConditionOperator Operator, object? Value);

/// <summary>
/// The grammar of a condition metadata declares over one stored row
/// (<c>policy-write-when</c>, <c>fk-requires</c>): terms joined by <c>and</c>, each
/// <c>column = literal</c>, <c>column &lt;&gt; literal</c>, <c>column is null</c> or
/// <c>column is not null</c>. A literal is a number, <c>true</c>, <c>false</c> or text in single
/// quotes (<c>''</c> is one quote). The one parser: the model-load validator and the write path
/// both call <see cref="Resolve"/>.
/// <para>SQL's rule for NULL holds: a comparison with a NULL column is not true, so the row fails
/// the condition, <c>&lt;&gt;</c> included.</para>
/// </summary>
internal static class RowCondition
{
    // Config text, parsed at model load and per write: anchored, no ambiguous alternatives.
    private static readonly Regex Term = new(
        @"^\s*(?<col>[A-Za-z_][A-Za-z0-9_]*)" +
        @"(?:\s*(?<op>=|<>)\s*(?<lit>'(?:[^']|'')*'|true|false|-?[0-9]+(?:\.[0-9]+)?)" +
        @"|\s+is\s+(?<not>not\s+)?(?<null>null))" +
        @"(?:(?<and>\s+and\s+)|\s*$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, Regex.InfiniteMatchTimeout);

    /// <summary>
    /// Parses <paramref name="raw"/>, the value of <paramref name="key"/>, and resolves every
    /// column and literal against <paramref name="table"/>. Throws
    /// <see cref="InvalidOperationException"/> naming the bad term, the column the table does not
    /// have or the literal its type cannot hold.
    /// </summary>
    public static IReadOnlyList<RowConditionTerm> Resolve(ITypeMapper typeMapper, IDbTable table, string key, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException($"{key} must contain at least one term.");

        var terms = new List<RowConditionTerm>();
        var rest = raw;
        while (true)
        {
            var match = Term.Match(rest);
            if (!match.Success)
                throw new InvalidOperationException(
                    $"{key} term '{rest.Trim()}' must be 'column = literal', 'column <> literal', 'column is null' or " +
                    "'column is not null', joined by 'and'; a literal is a number, true, false or 'text'.");
            terms.Add(ResolveTerm(typeMapper, table, key, match));
            if (!match.Groups["and"].Success)
                return terms;
            rest = rest[match.Length..];
        }
    }

    private static RowConditionTerm ResolveTerm(ITypeMapper typeMapper, IDbTable table, string key, Match match)
    {
        var name = match.Groups["col"].Value;
        if (!table.ColumnLookup.TryGetValue(name, out var column))
            throw new InvalidOperationException($"{key} column '{name}' does not exist on '{table.TableSchema}.{table.DbName}'.");

        if (match.Groups["null"].Success)
            return new RowConditionTerm(column,
                match.Groups["not"].Success ? RowConditionOperator.IsNotNull : RowConditionOperator.IsNull, null);

        var text = match.Groups["lit"].Value;
        var quoted = text[0] == '\'';
        if (!quoted && ContextValueCoercer.GetClrType(typeMapper, column) == typeof(string))
            throw new InvalidOperationException(
                $"{key} compares '{name}' ({column.DataType}) with {text}; put the value in single quotes.");
        object literal = quoted ? text[1..^1].Replace("''", "'", StringComparison.Ordinal)
            : bool.TryParse(text, out var flag) ? flag
            : text;
        if (!ContextValueCoercer.IsCoercible(typeMapper, literal, column) || !IsDateIfTheColumnIs(column, literal))
            throw new InvalidOperationException($"{key} value {text} cannot be read as '{name}' ({column.DataType}).");
        return new RowConditionTerm(column,
            match.Groups["op"].Value == "=" ? RowConditionOperator.Equal : RowConditionOperator.NotEqual,
            ContextValueCoercer.ConvertToClrType(typeMapper, literal, column));
    }

    /// <summary>
    /// A date or timestamp column binds its value as text, which the database parses on each
    /// write: a value it cannot read would load and then fail every write with a database error.
    /// </summary>
    private static bool IsDateIfTheColumnIs(ColumnDto column, object literal)
    {
        var type = StringNormalizer.NormalizeType(column.EffectiveDataType);
        var name = type.Split('(', ' ')[0];
        return name is not ("date" or "datetime" or "datetime2" or "smalldatetime" or "datetimeoffset" or "timestamp" or "timestamptz")
            || DateTimeOffset.TryParse(literal.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _);
    }

    /// <summary>
    /// The condition as one boolean SQL expression over the stored row, its columns qualified by
    /// <paramref name="tableAlias"/> when the statement reads the table under one. Every value is
    /// a bound parameter; every identifier comes from the model through <paramref name="dialect"/>.
    /// </summary>
    public static string Render(
        IReadOnlyList<RowConditionTerm> terms, ISqlDialect dialect, SqlParameterCollection parameters, string? tableAlias = null)
    {
        var read = WriteScope.StoredRowOf(tableAlias);
        return string.Join(" AND ", terms.Select(term =>
        {
            var column = read(term.Column, dialect, parameters);
            switch (term.Operator)
            {
                case RowConditionOperator.IsNull:
                    return NoDate.IsNull(dialect, term.Column, column);
                case RowConditionOperator.IsNotNull:
                    return NoDate.IsNotNull(dialect, term.Column, column);
                default:
                    var parameter = parameters.AddParameter(term.Value);
                    var placeholder = DbParameterBinder.ComparisonPlaceholder(
                        dialect, parameter.Name, term.Column.ParameterDataType, term.Value);
                    // Both sides in one form: SQLite stores a timestamp as text in any spelling.
                    var compared = DbParameterBinder.ComparisonColumn(dialect, column, term.Column.ParameterDataType, term.Value);
                    return NoDate.Compared(dialect, term.Column, column,
                        $"{compared} {(term.Operator == RowConditionOperator.Equal ? "=" : "<>")} {placeholder}");
            }
        }));
    }
}
