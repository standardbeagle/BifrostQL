using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;

namespace BifrostQL.Dba.Advisor;

/// <summary>
/// Reads one statement's text for how it touches each catalog table (spec 2f level 2): which
/// columns it filters with equality, which with a range, what it orders or groups by, and every
/// column it references. It is a tokenizer plus clause tracking, not a SQL parser: it resolves
/// names only against the catalog tables it is given (anything else is ignored), so it can be
/// fed any engine's text, including BifrostQL's own generated SQL and pg_stat_statements'
/// <c>$1</c> text. Text-derived advice is labelled <c>heuristic</c> unless a plan confirms it.
/// The text is never logged, never executed and never put into other SQL.
/// </summary>
public static class SqlAccessAnalyzer
{
    /// <summary>What one statement does to one table occurrence (an alias).</summary>
    public sealed record TableAccess(
        AdvisorTable Table,
        IReadOnlyList<string> Equality,
        IReadOnlyList<string> Range,
        IReadOnlyList<DbaIndexKeyColumn> Order,
        IReadOnlySet<string> Referenced,
        bool SelectsAll,
        bool IsWriteTarget);

    private enum K { Word, QIdent, Literal, Param, Op, Punct }

    private readonly record struct Tok(K Kind, string Text, string Upper);

    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "SELECT", "FROM", "WHERE", "AND", "OR", "NOT", "NULL", "IS", "IN", "LIKE", "ILIKE", "BETWEEN", "JOIN",
        "INNER", "LEFT", "RIGHT", "FULL", "OUTER", "CROSS", "ON", "AS", "ORDER", "BY", "GROUP", "HAVING", "LIMIT",
        "OFFSET", "TOP", "DISTINCT", "ALL", "UNION", "EXCEPT", "INTERSECT", "CASE", "WHEN", "THEN", "ELSE", "END",
        "ASC", "DESC", "EXISTS", "INSERT", "INTO", "VALUES", "UPDATE", "SET", "DELETE", "WITH", "FETCH", "NEXT",
        "ROWS", "ROW", "ONLY", "FIRST", "LAST", "NULLS", "TRUE", "FALSE", "ESCAPE", "COLLATE", "OVER", "PARTITION",
        "APPLY", "LATERAL", "USING", "RETURNING", "FOR", "ANY", "SOME", "CAST", "INTERVAL", "NATURAL", "STRAIGHT_JOIN",
        "OUTPUT", "INSERTED", "DELETED", "MERGE", "MATCHED", "TABLESAMPLE", "NOLOCK", "READPAST", "UPDLOCK", "PERCENT",
        "TIES", "RECURSIVE", "WINDOW", "QUALIFY", "SIMILAR", "REGEXP", "RLIKE", "GLOB", "MATCH", "AGAINST", "LOCK",
        "SHARE", "MODE", "SKIP", "LOCKED", "NOWAIT", "OF", "INDEX", "FORCE", "IGNORE", "USE", "HIGH_PRIORITY",
    };

    private static readonly HashSet<string> FromEnders = new(StringComparer.Ordinal)
    {
        "WHERE", "GROUP", "ORDER", "HAVING", "LIMIT", "OFFSET", "UNION", "EXCEPT", "INTERSECT", "ON", "USING",
        "SET", "FETCH", "FOR", "WINDOW", "RETURNING", "VALUES", "SELECT", "OUTPUT", "QUALIFY",
    };

    private static readonly HashSet<string> JoinWords = new(StringComparer.Ordinal)
    {
        "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "OUTER", "CROSS", "NATURAL", "STRAIGHT_JOIN", "APPLY", "LATERAL",
    };

    /// <summary>
    /// The table accesses in <paramref name="sql"/>, resolved against <paramref name="tables"/>.
    /// An occurrence the catalog does not know (a CTE, a derived table, another database) is skipped.
    /// </summary>
    public static IReadOnlyList<TableAccess> Analyze(string sql, IReadOnlyList<AdvisorTable> tables, BifrostDbProvider engine)
    {
        ArgumentNullException.ThrowIfNull(sql);
        if (tables.Count == 0 || sql.Length == 0)
            return [];
        var toks = Tokenize(sql, engine);
        var occurrences = new List<Occurrence>();
        var consumed = new HashSet<int>();
        FindTables(toks, tables, occurrences, consumed);
        if (occurrences.Count == 0)
            return [];

        var byAlias = new Dictionary<string, Occurrence>(StringComparer.OrdinalIgnoreCase);
        foreach (var occ in occurrences)
        {
            byAlias.TryAdd(occ.Alias, occ);
            byAlias.TryAdd(occ.Table.Name, occ);
        }

        Walk(toks, occurrences, byAlias, consumed);

        return occurrences
            .Select(o => o.Build())
            .Where(a => a.Referenced.Count > 0 || a.SelectsAll || a.IsWriteTarget || a.Equality.Count > 0 || a.Range.Count > 0)
            .ToArray();
    }

    // ---- table occurrences -----------------------------------------------------------------

    private sealed class Occurrence(AdvisorTable table, string alias, bool writeTarget)
    {
        public AdvisorTable Table { get; } = table;
        public string Alias { get; } = alias;
        public bool WriteTarget { get; } = writeTarget;
        public List<string> OwnEquality { get; } = [];
        public List<string> JoinEquality { get; } = [];
        public List<string> Range { get; } = [];
        public List<DbaIndexKeyColumn> Order { get; } = [];
        public HashSet<string> Referenced { get; } = new(StringComparer.Ordinal);
        public bool SelectsAll { get; set; }

        public TableAccess Build()
        {
            // A table with its own filter drives the join: its join columns are not its seek key.
            // One without is the inner side, sought by the join column (spec 2f level 2).
            var equality = (OwnEquality.Count > 0 || Range.Count > 0 ? OwnEquality : OwnEquality.Concat(JoinEquality))
                .Distinct(StringComparer.Ordinal).ToList();
            var range = Range.Where(r => !equality.Contains(r, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal).ToList();
            var order = Order.GroupBy(o => o.Column, StringComparer.Ordinal).Select(g => g.First()).ToList();
            return new TableAccess(Table, equality, range, order, Referenced, SelectsAll, WriteTarget);
        }
    }

    private static void FindTables(List<Tok> toks, IReadOnlyList<AdvisorTable> tables, List<Occurrence> occurrences, HashSet<int> consumed)
    {
        for (var i = 0; i < toks.Count; i++)
        {
            var t = toks[i];
            if (t.Kind != K.Word)
                continue;
            var write = false;
            int start;
            if (t.Upper is "FROM" or "JOIN" or "APPLY")
                start = i + 1;
            else if (t.Upper == "INTO" || (t.Upper == "UPDATE" && !IsWord(toks, i - 1, "FOR") && !IsWord(toks, i - 1, "KEY") && !IsWord(toks, i - 1, "ON")))
            {
                start = i + 1;
                write = true;
            }
            else
                continue;

            // DELETE FROM t / DELETE t (SQL Server) / INSERT INTO t / UPDATE t: the target is written.
            if (t.Upper == "FROM" && IsWord(toks, i - 1, "DELETE"))
                write = true;
            var depth = 0;
            var j = start;
            while (j < toks.Count)
            {
                if (toks[j].Kind == K.Punct && toks[j].Text == "(")
                {
                    // A derived table or a table function: skip it and its alias.
                    j = SkipParens(toks, j);
                    j = SkipAlias(toks, j);
                }
                else
                {
                    var (table, next) = ReadTableName(toks, j, tables, intoTarget: t.Upper == "INTO");
                    if (next == j)
                        break;
                    for (var c = j; c < next; c++) consumed.Add(c);
                    var aliasEnd = next;
                    string? alias = null;
                    if (IsWord(toks, aliasEnd, "AS"))
                    {
                        consumed.Add(aliasEnd);
                        aliasEnd++;
                    }
                    if (aliasEnd < toks.Count && IsAliasToken(toks[aliasEnd]))
                    {
                        alias = toks[aliasEnd].Text;
                        consumed.Add(aliasEnd);
                        aliasEnd++;
                    }
                    if (table is not null)
                        occurrences.Add(new Occurrence(table, alias ?? table.Name, write));
                    j = aliasEnd;
                    // SQL Server hints: WITH (NOLOCK)
                    if (IsWord(toks, j, "WITH") && j + 1 < toks.Count && toks[j + 1].Text == "(")
                        j = SkipParens(toks, j + 1);
                }
                // A comma continues a FROM list; anything else ends it (JOIN is found by the outer loop).
                if (t.Upper == "FROM" && depth == 0 && j < toks.Count && toks[j].Kind == K.Punct && toks[j].Text == ",")
                {
                    j++;
                    continue;
                }
                break;
            }
        }
    }

    private static int SkipParens(List<Tok> toks, int open)
    {
        var depth = 0;
        for (var j = open; j < toks.Count; j++)
        {
            if (toks[j].Kind != K.Punct) continue;
            if (toks[j].Text == "(") depth++;
            else if (toks[j].Text == ")" && --depth == 0) return j + 1;
        }
        return toks.Count;
    }

    private static int SkipAlias(List<Tok> toks, int j)
    {
        if (IsWord(toks, j, "AS")) j++;
        if (j < toks.Count && IsAliasToken(toks[j])) j++;
        // A column list after a derived-table alias: (a, b)
        if (j < toks.Count && toks[j].Kind == K.Punct && toks[j].Text == "(") j = SkipParens(toks, j);
        return j;
    }

    private static bool IsAliasToken(Tok t) =>
        t.Kind == K.QIdent || (t.Kind == K.Word && !Keywords.Contains(t.Upper) && !JoinWords.Contains(t.Upper) && !FromEnders.Contains(t.Upper));

    /// <summary>schema.table or table (or db.schema.table); the catalog table, or null for an unknown name.</summary>
    private static (AdvisorTable? Table, int Next) ReadTableName(List<Tok> toks, int j, IReadOnlyList<AdvisorTable> tables, bool intoTarget)
    {
        var parts = new List<string>();
        var k = j;
        while (k < toks.Count && (toks[k].Kind == K.QIdent || (toks[k].Kind == K.Word && (parts.Count > 0 || !Keywords.Contains(toks[k].Upper)))))
        {
            parts.Add(toks[k].Text);
            k++;
            if (k < toks.Count && toks[k].Kind == K.Punct && toks[k].Text == ".")
                k++;
            else
                break;
        }
        if (parts.Count == 0)
            return (null, j);
        // A function call in FROM (generate_series(...), OPENJSON(...)); after INTO it is the column list.
        if (!intoTarget && k < toks.Count && toks[k].Kind == K.Punct && toks[k].Text == "(")
            return (null, SkipParens(toks, k));
        var name = parts[^1];
        var schema = parts.Count >= 2 ? parts[^2] : null;
        return (Resolve(tables, schema, name), k);
    }

    private static AdvisorTable? Resolve(IReadOnlyList<AdvisorTable> tables, string? schema, string name)
    {
        IEnumerable<AdvisorTable> Named(StringComparison cmp) => tables.Where(t => string.Equals(t.Name, name, cmp)
            && (schema is null || string.Equals(t.Schema, schema, cmp) || string.IsNullOrEmpty(t.Schema)));
        var exact = Named(StringComparison.Ordinal).ToList();
        if (exact.Count == 1) return exact[0];
        var loose = exact.Count > 1 ? exact : Named(StringComparison.OrdinalIgnoreCase).ToList();
        if (loose.Count == 1) return loose[0];
        // Unqualified and in several schemas: prefer the default schemas.
        return loose.FirstOrDefault(t => t.Schema is "dbo" or "public" or "main") ?? loose.FirstOrDefault();
    }

    // ---- the walk ----------------------------------------------------------------------------

    private sealed class Group
    {
        public bool HasOr;
        public Group? Parent;
        public bool Negated;
    }

    private sealed record Pred(Occurrence Occ, string Column, string Kind, Group Group, Occurrence? Other = null, string? OtherColumn = null);

    private enum Clause { None, Select, From, Where, On, GroupBy, OrderBy, Having, Set, Other }

    private static void Walk(List<Tok> toks, List<Occurrence> occurrences, Dictionary<string, Occurrence> byAlias, HashSet<int> consumed)
    {
        var clauseStack = new Stack<(Clause Clause, Group Group, Group Level)>();
        var clause = Clause.None;
        var level = new Group();
        var group = level;
        var preds = new List<Pred>();
        var afterAs = false;
        var negateNext = false;

        for (var i = 0; i < toks.Count; i++)
        {
            var t = toks[i];
            if (t.Kind == K.Punct && t.Text == "(")
            {
                clauseStack.Push((clause, group, level));
                level = group = new Group { Parent = group, Negated = negateNext };
                negateNext = false;
                continue;
            }
            if (t.Kind == K.Punct && t.Text == ")")
            {
                if (clauseStack.Count > 0)
                    (clause, group, level) = clauseStack.Pop();
                continue;
            }
            if (consumed.Contains(i))
                continue;

            if (t.Kind == K.Word)
            {
                switch (t.Upper)
                {
                    case "SELECT": clause = Clause.Select; afterAs = false; continue;
                    case "FROM": clause = Clause.From; continue;
                    case "WHERE": clause = Clause.Where; group = new Group { Parent = level }; continue;
                    case "ON": clause = Clause.On; group = new Group { Parent = level }; continue;
                    case "HAVING": clause = Clause.Having; continue;
                    case "SET": clause = Clause.Set; continue;
                    case "GROUP" when IsWord(toks, i + 1, "BY"): clause = Clause.GroupBy; i++; continue;
                    case "ORDER" when IsWord(toks, i + 1, "BY"):
                        // ROW_NUMBER() OVER (ORDER BY ...) orders a window, not the result.
                        clause = IsWindowOrder(toks, i) ? Clause.Other : Clause.OrderBy;
                        i++;
                        continue;
                    case "JOIN": case "INNER": case "LEFT": case "RIGHT": case "FULL": case "CROSS":
                        clause = Clause.From; continue;
                    case "LIMIT": case "OFFSET": case "FETCH": case "RETURNING": case "OUTPUT":
                        clause = Clause.Other; continue;
                    case "UNION": case "EXCEPT": case "INTERSECT":
                        clause = Clause.None; continue;
                    case "OR" when clause is Clause.Where or Clause.On:
                        group.HasOr = true; continue;
                    case "NOT" when clause is Clause.Where or Clause.On && !IsWord(toks, i + 1, "NULL"):
                        if (i + 1 < toks.Count && toks[i + 1].Text == "(") negateNext = true;
                        continue;
                    case "AS":
                        afterAs = true; continue;
                }
            }

            // SELECT * / t.*
            if (t.Kind == K.Op && t.Text == "*" && clause == Clause.Select)
            {
                if (i >= 2 && toks[i - 1].Text == "." && byAlias.TryGetValue(toks[i - 2].Text, out var star))
                    star.SelectsAll = true;
                else if (i >= 1 && toks[i - 1].Text != ".")
                    foreach (var o in occurrences) o.SelectsAll = true;
                continue;
            }

            if (t.Kind is not (K.Word or K.QIdent) || (t.Kind == K.Word && Keywords.Contains(t.Upper)))
            {
                afterAs = false;
                continue;
            }
            if (afterAs)
            {
                // A column alias (SELECT x AS y): not a column.
                afterAs = false;
                continue;
            }

            var (occ, column, end) = ReadColumn(toks, i, occurrences, byAlias);
            if (occ is null || column is null)
            {
                i = Math.Max(i, end - 1);
                continue;
            }
            occ.Referenced.Add(column);
            var next = end;

            switch (clause)
            {
                case Clause.OrderBy:
                case Clause.GroupBy:
                    var desc = IsWord(toks, next, "DESC");
                    if (clause == Clause.OrderBy || !occ.Order.Any(o => o.Column == column))
                        occ.Order.Add(new DbaIndexKeyColumn(column, desc));
                    break;
                case Clause.Where:
                case Clause.On:
                    ClassifyPredicate(toks, i, next, occ, column, group, occurrences, byAlias, preds);
                    break;
            }
            i = next - 1;
        }

        foreach (var p in preds)
        {
            if (!Sargable(p.Group))
                continue;
            switch (p.Kind)
            {
                case "eq": p.Occ.OwnEquality.Add(p.Column); break;
                case "range": p.Occ.Range.Add(p.Column); break;
                case "join":
                    if (!ReferenceEquals(p.Occ, p.Other))
                    {
                        p.Occ.JoinEquality.Add(p.Column);
                        p.Other!.JoinEquality.Add(p.OtherColumn!);
                    }
                    break;
            }
        }
    }

    private static bool Sargable(Group g)
    {
        for (var x = g; x is not null; x = x.Parent)
        {
            if (x.HasOr || x.Negated) return false;
        }
        return true;
    }

    private static bool IsWindowOrder(List<Tok> toks, int orderIndex)
    {
        // ... OVER ( [PARTITION BY ...] ORDER BY
        var depth = 0;
        for (var j = orderIndex - 1; j >= 0; j--)
        {
            if (toks[j].Text == ")") depth++;
            else if (toks[j].Text == "(")
            {
                if (depth == 0) return IsWord(toks, j - 1, "OVER") || IsWord(toks, j - 1, "WITHIN");
                depth--;
            }
        }
        return false;
    }

    private static void ClassifyPredicate(
        List<Tok> toks, int start, int next, Occurrence occ, string column, Group group,
        List<Occurrence> occurrences, Dictionary<string, Occurrence> byAlias, List<Pred> preds)
    {
        // col op value
        if (next < toks.Count)
        {
            var op = toks[next];
            if (op.Kind == K.Op)
            {
                var kind = op.Text switch
                {
                    "=" => "eq",
                    "<" or ">" or "<=" or ">=" => "range",
                    _ => null,
                };
                if (kind is null)
                    return;
                var (otherOcc, otherCol, _) = next + 1 < toks.Count ? ReadColumn(toks, next + 1, occurrences, byAlias) : (null, null, next + 1);
                if (otherOcc is not null && otherCol is not null)
                {
                    if (kind == "eq")
                        preds.Add(new Pred(occ, column, "join", group, otherOcc, otherCol));
                    return;
                }
                preds.Add(new Pred(occ, column, kind, group));
                return;
            }
            if (op.Kind == K.Word)
            {
                switch (op.Upper)
                {
                    case "IN":
                        preds.Add(new Pred(occ, column, "eq", group));
                        return;
                    case "BETWEEN":
                        preds.Add(new Pred(occ, column, "range", group));
                        return;
                    case "LIKE" or "ILIKE":
                        // A leading wildcard cannot seek.
                        if (next + 1 < toks.Count && !(toks[next + 1].Kind == K.Literal && toks[next + 1].Text.StartsWith("'%", StringComparison.Ordinal)))
                            preds.Add(new Pred(occ, column, "range", group));
                        return;
                    case "IS" when IsWord(toks, next + 1, "NULL"):
                        preds.Add(new Pred(occ, column, "eq", group));
                        return;
                }
            }
        }
        // value op col (reversed): 5 < col, @p = col
        if (start >= 2 && toks[start - 1].Kind == K.Op && toks[start - 2].Kind is K.Literal or K.Param)
        {
            var kind = toks[start - 1].Text switch
            {
                "=" => "eq",
                "<" or ">" or "<=" or ">=" => "range",
                _ => null,
            };
            if (kind is not null)
                preds.Add(new Pred(occ, column, kind, group));
        }
    }

    /// <summary>[qualifier.]column at <paramref name="i"/>: the occurrence and the catalog column name.</summary>
    private static (Occurrence? Occ, string? Column, int End) ReadColumn(
        List<Tok> toks, int i, List<Occurrence> occurrences, Dictionary<string, Occurrence> byAlias)
    {
        var parts = new List<string>();
        var k = i;
        while (k < toks.Count && (toks[k].Kind == K.QIdent || (toks[k].Kind == K.Word && (parts.Count > 0 || !Keywords.Contains(toks[k].Upper)))))
        {
            parts.Add(toks[k].Text);
            k++;
            if (k + 1 < toks.Count && toks[k].Text == "." && toks[k].Kind == K.Punct && toks[k + 1].Kind is K.Word or K.QIdent)
                k++;
            else
                break;
        }
        if (parts.Count == 0)
            return (null, null, i + 1);
        // A function call, not a column.
        if (k < toks.Count && toks[k].Kind == K.Punct && toks[k].Text == "(")
            return (null, null, k);

        var name = parts[^1];
        if (parts.Count >= 2)
        {
            if (!byAlias.TryGetValue(parts[^2], out var occ))
                return (null, null, k);
            var col = occ.Table.Column(name);
            return col is null ? (null, null, k) : (occ, col.Name, k);
        }

        Occurrence? found = null;
        string? foundName = null;
        foreach (var occ in occurrences)
        {
            var col = occ.Table.Column(name);
            if (col is null) continue;
            if (found is not null && !ReferenceEquals(found.Table, occ.Table))
                return (null, null, k); // ambiguous between tables
            found ??= occ;
            foundName = col.Name;
        }
        return (found, foundName, k);
    }

    private static bool IsWord(List<Tok> toks, int i, string upper) =>
        i >= 0 && i < toks.Count && toks[i].Kind == K.Word && toks[i].Upper == upper;

    // ---- tokenizer ----------------------------------------------------------------------------

    private static List<Tok> Tokenize(string s, BifrostDbProvider engine)
    {
        var toks = new List<Tok>();
        var i = 0;
        var mysql = engine == BifrostDbProvider.MySql;
        while (i < s.Length)
        {
            var c = s[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '-' && At(s, i + 1) == '-' || (mysql && c == '#'))
            {
                while (i < s.Length && s[i] != '\n') i++;
                continue;
            }
            if (c == '/' && At(s, i + 1) == '*')
            {
                var close = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = close < 0 ? s.Length : close + 2;
                continue;
            }
            // N'..', E'..', X'..', B'..' prefixes
            if ((c is 'N' or 'n' or 'E' or 'e' or 'X' or 'x' or 'B' or 'b') && At(s, i + 1) == '\'' && (i == 0 || !IsIdentChar(s[i - 1])))
            {
                i++;
                c = '\'';
            }
            if (c == '\'' || (mysql && c == '"'))
            {
                var startQ = i;
                i = SkipQuoted(s, i, c, mysql || At(s, i - 1) is 'E' or 'e');
                toks.Add(new Tok(K.Literal, s[startQ..i], ""));
                continue;
            }
            if (c == '"' || c == '`')
            {
                var end = s.IndexOf(c, i + 1);
                while (end >= 0 && At(s, end + 1) == c) end = s.IndexOf(c, end + 2);
                var stop = end < 0 ? s.Length : end;
                var text = s[(i + 1)..stop].Replace(new string(c, 2), c.ToString(), StringComparison.Ordinal);
                toks.Add(new Tok(K.QIdent, text, text.ToUpperInvariant()));
                i = end < 0 ? s.Length : end + 1;
                continue;
            }
            if (c == '[' && engine is BifrostDbProvider.SqlServer or BifrostDbProvider.Sqlite)
            {
                var end = s.IndexOf(']', i + 1);
                while (end >= 0 && At(s, end + 1) == ']') end = s.IndexOf(']', end + 2);
                var stop = end < 0 ? s.Length : end;
                var text = s[(i + 1)..stop].Replace("]]", "]", StringComparison.Ordinal);
                toks.Add(new Tok(K.QIdent, text, text.ToUpperInvariant()));
                i = end < 0 ? s.Length : end + 1;
                continue;
            }
            if (c == '$')
            {
                if (char.IsAsciiDigit(At(s, i + 1)))
                {
                    var j = i + 1;
                    while (j < s.Length && char.IsAsciiDigit(s[j])) j++;
                    toks.Add(new Tok(K.Param, s[i..j], ""));
                    i = j;
                    continue;
                }
                // $tag$ ... $tag$
                var tagEnd = s.IndexOf('$', i + 1);
                if (tagEnd > i && s[(i + 1)..tagEnd].All(IsIdentChar))
                {
                    var tag = s[i..(tagEnd + 1)];
                    var close = s.IndexOf(tag, tagEnd + 1, StringComparison.Ordinal);
                    var stop = close < 0 ? s.Length : close + tag.Length;
                    toks.Add(new Tok(K.Literal, "$$", ""));
                    i = stop;
                    continue;
                }
            }
            if (c is '@' or '?' || (c == ':' && At(s, i + 1) != ':' && IsIdentStart(At(s, i + 1)) && At(s, i - 1) != ':'))
            {
                var j = i + 1;
                while (j < s.Length && (IsIdentChar(s[j]) || s[j] == '@')) j++;
                toks.Add(new Tok(K.Param, s[i..j], ""));
                i = j;
                continue;
            }
            if (c == ':' && At(s, i + 1) == ':')
            {
                // A Postgres cast: ::type[(n)] is not a column.
                i += 2;
                while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
                while (i < s.Length && (IsIdentChar(s[i]) || s[i] is ' ' && IsTypeContinuation(s, i))) i++;
                if (At(s, i) == '(') { var close = s.IndexOf(')', i); i = close < 0 ? s.Length : close + 1; }
                while (At(s, i) == '[' && At(s, i + 1) == ']') i += 2;
                continue;
            }
            if (char.IsAsciiDigit(c) || (c == '.' && char.IsAsciiDigit(At(s, i + 1))))
            {
                var j = i;
                while (j < s.Length && (char.IsAsciiLetterOrDigit(s[j]) || s[j] == '.')) j++;
                toks.Add(new Tok(K.Literal, s[i..j], ""));
                i = j;
                continue;
            }
            if (IsIdentStart(c))
            {
                var j = i;
                while (j < s.Length && IsIdentChar(s[j])) j++;
                var w = s[i..j];
                toks.Add(new Tok(K.Word, w, w.ToUpperInvariant()));
                i = j;
                continue;
            }
            var two = i + 1 < s.Length ? s.Substring(i, 2) : "";
            if (two is "<=" or ">=" or "<>" or "!=" or "||" or "->" or "#>")
            {
                toks.Add(new Tok(K.Op, two, two));
                i += 2;
                continue;
            }
            if (c is '=' or '<' or '>' or '+' or '-' or '*' or '/' or '%' or '|' or '&' or '^' or '~' or '!')
            {
                toks.Add(new Tok(K.Op, c.ToString(), c.ToString()));
                i++;
                continue;
            }
            toks.Add(new Tok(K.Punct, c.ToString(), c.ToString()));
            i++;
        }
        return toks;
    }

    private static bool IsTypeContinuation(string s, int i)
    {
        // "double precision", "character varying", "timestamp with time zone"
        var rest = s[(i + 1)..];
        return rest.StartsWith("precision", StringComparison.OrdinalIgnoreCase)
            || rest.StartsWith("varying", StringComparison.OrdinalIgnoreCase)
            || rest.StartsWith("with time zone", StringComparison.OrdinalIgnoreCase)
            || rest.StartsWith("without time zone", StringComparison.OrdinalIgnoreCase)
            || rest.StartsWith("time zone", StringComparison.OrdinalIgnoreCase)
            || rest.StartsWith("zone", StringComparison.OrdinalIgnoreCase);
    }

    private static int SkipQuoted(string s, int i, char q, bool backslash)
    {
        var j = i + 1;
        while (j < s.Length)
        {
            if (backslash && s[j] == '\\') { j += 2; continue; }
            if (s[j] == q)
            {
                if (At(s, j + 1) == q) { j += 2; continue; }
                return j + 1;
            }
            j++;
        }
        return s.Length;
    }

    private static char At(string s, int i) => i >= 0 && i < s.Length ? s[i] : '\0';

    private static bool IsIdentStart(char c) => char.IsLetter(c) || c == '_' || c == '#';

    private static bool IsIdentChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '$' or '#';
}
