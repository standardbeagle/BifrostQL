using System.Globalization;
using System.Text;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Dba.Contracts;

namespace BifrostQL.Dba.DataTools.Search;

/// <summary>How a searched column is compared with a term: LIKE on text, or equality when the term reads as that type.</summary>
internal enum ContentCompare { Text, Number, Date, Uuid }

/// <summary>A column the content statement reads and how its terms compare with it.</summary>
internal sealed record ContentColumn(ColumnDto Column, string Family, ContentCompare Compare);

/// <summary>
/// One table's content statement: the key columns and searched columns it reads (in that order),
/// its text and its parameters. Built from model names only, quoted by the dialect; every term is
/// a parameter.
/// </summary>
internal sealed record ContentPlan(
    IDbTable Table,
    IReadOnlyList<ColumnDto> Keys,
    IReadOnlyList<ContentColumn> Columns,
    string Sql,
    IReadOnlyList<KeyValuePair<string, object>> Parameters);

/// <summary>
/// Builds the per-table content statement of the whole-database search (pure, for the golden
/// tests). Each positive clause becomes one AND-ed condition: an OR over its text terms of an OR
/// over the searched columns. A <c>table:</c> term that names the table satisfies its clause; a
/// clause of only <c>column:</c> terms picks the columns searched; a negated term must be in none
/// of the text columns. The window is <c>rows + 1</c> ordered by the key (the "more" sentinel).
/// </summary>
internal static class ContentSql
{
    private const StringComparison Ci = StringComparison.OrdinalIgnoreCase;

    /// <summary>Date-family types a <c>yyyy-MM-dd</c> term compares with as a day range (times and intervals are left out).</summary>
    private static readonly HashSet<string> DayComparable = new(StringComparer.Ordinal)
    {
        "date", "datetime", "datetime2", "smalldatetime", "datetimeoffset", "timestamp", "timestamptz",
        "timestamp without time zone", "timestamp with time zone",
    };

    /// <summary>The text terms (<c>any</c> and <c>content</c>) of the request's positive clauses: content runs only with at least one.</summary>
    public static bool HasTerms(DbaSearchRequest r) =>
        r.Clauses.Any(c => !c.Negated && c.AnyOf.Any(IsText));

    public static bool IsText(DbaSearchAtom a) => a.Field is "any" or "content";

    /// <summary>How <paramref name="column"/> is searched on <paramref name="engine"/>, or null when it is not.</summary>
    public static ContentColumn? Searchable(BifrostDbProvider engine, ColumnDto column)
    {
        var family = TypeFamilies.FamilyOf(engine, column.DataType);
        var sqlite = engine == BifrostDbProvider.Sqlite;
        return family switch
        {
            TypeFamilies.Text => new ContentColumn(column, family, ContentCompare.Text),
            // SQLite keeps dates and GUIDs as text: LIKE reads them as they are stored.
            TypeFamilies.Date or TypeFamilies.Uuid when sqlite => new ContentColumn(column, family, ContentCompare.Text),
            TypeFamilies.Number => new ContentColumn(column, family, ContentCompare.Number),
            TypeFamilies.Date when DayComparable.Contains(TypeFamilies.Normalize(column.DataType)) => new ContentColumn(column, family, ContentCompare.Date),
            TypeFamilies.Uuid => new ContentColumn(column, family, ContentCompare.Uuid),
            _ => null,
        };
    }

    /// <summary>The term as a number, when it is one (invariant culture).</summary>
    public static object? AsNumber(BifrostDbProvider engine, string text)
    {
        if (!decimal.TryParse(text.Trim(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var d))
            return null;
        if (decimal.Truncate(d) == d && d is >= long.MinValue and <= long.MaxValue)
            return (long)d;
        return engine == BifrostDbProvider.Sqlite ? (double)d : d;
    }

    /// <summary>The term as a day (exactly <c>yyyy-MM-dd</c>), when it is one.</summary>
    public static DateTime? AsDay(string text) =>
        DateTime.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    public static Guid? AsGuid(string text) => Guid.TryParse(text.Trim(), out var g) ? g : null;

    /// <summary>
    /// The plan for <paramref name="table"/>, or null when no row of it can match (a clause no
    /// column or table name can satisfy, or no column left to search).
    /// </summary>
    public static ContentPlan? Plan(
        BifrostDbProvider engine, ISqlDialect dialect, IDbTable table, IReadOnlyList<ColumnDto> visibleColumns,
        DbaSearchRequest r, int rows, Func<ColumnDto, string, string> textExpr)
    {
        // Columns: searchable, then the type scope, then pure column: clauses.
        var columns = new List<ContentColumn>();
        foreach (var column in visibleColumns)
        {
            if (Searchable(engine, column) is not { } c)
                continue;
            if (r.Types.Count > 0 && !r.Types.Any(t => SearchMatcher.TypeNamed(t, c.Family, column.DataType)))
                continue;
            if (r.ExcludeTypes.Any(t => SearchMatcher.TypeNamed(t, c.Family, column.DataType)))
                continue;
            columns.Add(c);
        }
        foreach (var clause in r.Clauses.Where(c => c.AnyOf.All(a => a.Field == "column")))
        {
            bool Named(ContentColumn c) => clause.AnyOf.Any(a => SearchMatcher.NameMatches(c.Column.DbName, a.Text.Trim(), a.Mode));
            columns = clause.Negated ? columns.Where(c => !Named(c)).ToList() : columns.Where(Named).ToList();
        }
        if (columns.Count == 0)
            return null;

        var parameters = new List<KeyValuePair<string, object>>();
        string Param(object value)
        {
            var name = "@c" + parameters.Count.ToString(CultureInfo.InvariantCulture);
            parameters.Add(new(name, value));
            return name;
        }
        string Q(ColumnDto c) => dialect.EscapeIdentifier(c.DbName);

        var used = new HashSet<ContentColumn>();
        var conditions = new List<string>();
        foreach (var clause in r.Clauses)
        {
            if (clause.AnyOf.All(a => a.Field == "column"))
                continue; // applied to the columns above
            if (clause.Negated)
            {
                var texts = clause.AnyOf.Where(IsText).ToList();
                if (clause.AnyOf.Any(a => a.Field is "table" && SearchMatcher.NameMatches(table.DbName, a.Text.Trim(), a.Mode)))
                    return null;
                var textColumns = columns.Where(c => c.Compare == ContentCompare.Text).ToList();
                if (texts.Count == 0 || textColumns.Count == 0)
                    continue;
                var parts = new List<string>();
                foreach (var atom in texts)
                {
                    var p = Param(Pattern(dialect, atom));
                    parts.AddRange(textColumns.Select(c =>
                        $"COALESCE(LOWER({textExpr(c.Column, Q(c.Column))}), '') {Operator(atom, p, dialect)}"));
                }
                conditions.Add($"NOT ({string.Join(" OR ", parts)})");
                continue;
            }

            if (clause.AnyOf.Any(a => a.Field is "table" && SearchMatcher.NameMatches(table.DbName, a.Text.Trim(), a.Mode)))
                continue; // the table's own name satisfies this clause
            var alternatives = new List<string>();
            foreach (var atom in clause.AnyOf.Where(IsText))
            {
                string? textParam = null;
                foreach (var c in columns)
                {
                    switch (c.Compare)
                    {
                        case ContentCompare.Text:
                            textParam ??= Param(Pattern(dialect, atom));
                            alternatives.Add($"LOWER({textExpr(c.Column, Q(c.Column))}) {Operator(atom, textParam, dialect)}");
                            used.Add(c);
                            break;
                        case ContentCompare.Number when atom.Mode != "prefix" && AsNumber(engine, atom.Text) is { } n:
                            alternatives.Add($"{Q(c.Column)} = {Param(n)}");
                            used.Add(c);
                            break;
                        case ContentCompare.Date when atom.Mode != "prefix" && AsDay(atom.Text) is { } day:
                            alternatives.Add($"({Q(c.Column)} >= {Param(day)} AND {Q(c.Column)} < {Param(day.AddDays(1))})");
                            used.Add(c);
                            break;
                        case ContentCompare.Uuid when atom.Mode != "prefix" && AsGuid(atom.Text) is { } g:
                            alternatives.Add($"{Q(c.Column)} = {Param(g)}");
                            used.Add(c);
                            break;
                    }
                }
            }
            if (alternatives.Count == 0)
                return null; // nothing in this table can satisfy the clause
            conditions.Add("(" + string.Join(" OR ", alternatives) + ")");
        }
        if (used.Count == 0)
            return null;

        var read = columns.Where(used.Contains).ToList();
        var keys = table.KeyColumns.ToList();
        var order = (keys.Count > 0 ? keys : read.Select(c => c.Column)).Select(Q).ToList();
        var sql = new StringBuilder("SELECT ");
        // A searched column can be a key column too (a number term on an integer key): each read
        // column gets its own output name, or SQL Server finds ORDER BY [id] ambiguous.
        sql.Append(string.Join(", ", keys.Select(Q).Concat(read.Select((c, i) =>
            Q(c.Column) + " AS " + dialect.EscapeIdentifier(ReadAlias(i))))));
        sql.Append(" FROM ").Append(dialect.TableReference(table.TableSchema, table.DbName));
        sql.Append(" WHERE ").Append(string.Join(" AND ", conditions));
        sql.Append(dialect.Pagination(order, 0, rows + 1));
        return new ContentPlan(table, keys, read, sql.ToString(), parameters);
    }

    /// <summary>The output name of the <paramref name="i"/>th searched column (fixed text, never a model name).</summary>
    public static string ReadAlias(int i) => "__search_c" + i.ToString(CultureInfo.InvariantCulture);

    /// <summary>The LIKE (or equality, for <c>exact</c>) pattern of a term, lower-cased, wildcards escaped.</summary>
    private static string Pattern(ISqlDialect dialect, DbaSearchAtom atom)
    {
        var text = atom.Text.Trim().ToLowerInvariant();
        return atom.Mode switch
        {
            "exact" => text,
            "prefix" => dialect.EscapeLikeValue(text) + "%",
            _ => "%" + dialect.EscapeLikeValue(text) + "%",
        };
    }

    private static string Operator(DbaSearchAtom atom, string param, ISqlDialect dialect) =>
        atom.Mode == "exact" ? $"= {param}" : $"LIKE {param}{dialect.LikeEscapeClause}";

    /// <summary>Whether a read value meets a text term (the column the hit names is the first that does).</summary>
    public static bool ValueMatches(BifrostDbProvider engine, ContentColumn column, object? value, DbaSearchAtom atom)
    {
        if (value is null or DBNull)
            return false;
        var text = atom.Text.Trim();
        switch (column.Compare)
        {
            case ContentCompare.Number:
                return AsNumber(engine, text) is { } n && DataValues.SameValue(value, n);
            case ContentCompare.Date:
                return AsDay(text) is { } day && value switch
                {
                    DateTime d => d.Date == day,
                    DateTimeOffset o => o.Date == day,
                    DateOnly d => d.ToDateTime(TimeOnly.MinValue) == day,
                    _ => false,
                };
            case ContentCompare.Uuid:
                return AsGuid(text) is { } g && value is Guid v && v == g;
            default:
                var s = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
                return SearchMatcher.NameMatches(s, text, atom.Mode);
        }
    }
}
