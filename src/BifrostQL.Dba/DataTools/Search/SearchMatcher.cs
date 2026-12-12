using System.Text;
using BifrostQL.Dba.Contracts;

namespace BifrostQL.Dba.DataTools.Search;

/// <summary>
/// One catalog object the search can match: what the per-engine inventory queries return, with
/// the model's view (hidden, GraphQL table) added. <see cref="Table"/> is the owning table of a
/// column, index, constraint or trigger; null for the table itself and for schema-level objects.
/// </summary>
internal sealed record SearchObject(
    string Kind,
    string? SubKind,
    string Schema,
    string? Table,
    string Name,
    string? Detail,
    string? Definition,
    string? Comment,
    string? DataType = null,
    string? Family = null,
    bool HiddenInApi = false,
    string? GraphQlTable = null)
{
    /// <summary>The table this object belongs to or is: what <c>in:</c> and the table facet read.</summary>
    public string? ScopeTable => Table ?? (Kind is SearchKinds.Table or SearchKinds.View ? Name : null);
}

/// <summary>The kind names of <see cref="DbaSearchRequest.AllKinds"/>, in the order results are grouped.</summary>
internal static class SearchKinds
{
    public const string Schema = "schema", Table = "table", View = "view", Column = "column", Index = "index",
        Constraint = "constraint", Procedure = "procedure", Function = "function", Trigger = "trigger",
        Sequence = "sequence", Type = "type", Content = "content";

    public static readonly IReadOnlyList<string> Order =
        [Schema, Table, View, Column, Index, Constraint, Procedure, Function, Trigger, Sequence, Type];

    public static int Rank(string kind)
    {
        var i = Order.IndexOf(kind);
        return i < 0 ? Order.Count : i;
    }

    private static int IndexOf(this IReadOnlyList<string> list, string value)
    {
        for (var i = 0; i < list.Count; i++)
            if (list[i] == value) return i;
        return -1;
    }
}

/// <summary>A matched object, where it matched, and the term that placed it.</summary>
internal sealed record SearchMatch(SearchObject Object, string MatchedIn, int Rank, string? Snippet);

/// <summary>
/// The pure half of the search: whether an object meets a request (scopes, then every clause),
/// where it matched, the snippet around a match outside the name, the order, and the facets. All
/// comparisons are ordinal and case-insensitive; nothing here touches SQL.
/// </summary>
internal static class SearchMatcher
{
    /// <summary>The characters a snippet keeps on each side of the match.</summary>
    public const int SnippetRadius = 60;

    /// <summary>The longest definition a hit carries.</summary>
    public const int MaxDefinition = 4000;

    private const StringComparison Ci = StringComparison.OrdinalIgnoreCase;

    /// <summary>Whether a term of <paramref name="field"/> can match an object of this kind.</summary>
    public static bool Targets(string field, SearchObject o) => field switch
    {
        "any" => true,
        "content" => false,
        "fk" => o.Kind == SearchKinds.Constraint && o.SubKind == "foreign-key",
        _ => o.Kind == field,
    };

    /// <summary>Whether <paramref name="name"/> meets <paramref name="text"/> under <paramref name="mode"/>.</summary>
    public static bool NameMatches(string name, string text, string mode) => mode switch
    {
        "exact" => string.Equals(name, text, Ci),
        "prefix" => name.StartsWith(text, Ci),
        _ => name.Contains(text, Ci),
    };

    /// <summary>Where <paramref name="atom"/> matches <paramref name="o"/> (name, detail, comment, definition), or null.</summary>
    public static string? AtomMatch(DbaSearchAtom atom, SearchObject o)
    {
        if (!Targets(atom.Field, o))
            return null;
        var text = atom.Text.Trim();
        if (text.Length == 0)
            return null;
        if (NameMatches(o.Name, text, atom.Mode))
            return "name";
        if (atom.Mode == "exact")
            return null;
        if (TextMatches(o.Detail, text, atom.Mode))
            return "detail";
        if (atom.Field == "any")
        {
            if (TextMatches(o.Comment, text, atom.Mode))
                return "comment";
            if (TextMatches(o.Definition, text, atom.Mode))
                return "definition";
        }
        return null;
    }

    /// <summary>Contains, or for a prefix term an occurrence at the start of a word.</summary>
    public static bool TextMatches(string? haystack, string text, string mode)
    {
        if (haystack is null)
            return false;
        if (mode != "prefix")
            return haystack.Contains(text, Ci);
        for (var at = haystack.IndexOf(text, Ci); at >= 0; at = haystack.IndexOf(text, at + 1, Ci))
        {
            if (at == 0 || !char.IsLetterOrDigit(haystack[at - 1]))
                return true;
        }
        return false;
    }

    private static int PlaceRank(string where, DbaSearchAtom atom, SearchObject o) => where switch
    {
        "name" when string.Equals(o.Name, atom.Text.Trim(), Ci) => 0,
        "name" when o.Name.StartsWith(atom.Text.Trim(), Ci) => 1,
        "name" => 2,
        "detail" => 3,
        "comment" => 4,
        "definition" => 5,
        _ => 6,
    };

    /// <summary>Whether <paramref name="schema"/>.<paramref name="table"/> is named by <paramref name="reference"/> (<c>table</c> or <c>schema.table</c>).</summary>
    public static bool TableNamed(string reference, string schema, string table) =>
        string.Equals(reference, table, Ci) || string.Equals(reference, schema + "." + table, Ci);

    /// <summary>Whether a column of <paramref name="family"/> and <paramref name="dataType"/> is what a <c>type:</c> value names (a family, or part of the type name).</summary>
    public static bool TypeNamed(string reference, string? family, string? dataType) =>
        string.Equals(reference, family, Ci) || (dataType is not null && dataType.Contains(reference, Ci));

    /// <summary>The schema, table and type scopes of the request, kinds left out (content applies its own).</summary>
    public static bool InScope(DbaSearchRequest r, string schema, string? table)
    {
        if (r.Schemas.Count > 0 && !r.Schemas.Any(s => string.Equals(s, schema, Ci)))
            return false;
        if (r.ExcludeSchemas.Any(s => string.Equals(s, schema, Ci)))
            return false;
        if (r.Tables.Count > 0 && (table is null || !r.Tables.Any(t => TableNamed(t, schema, table))))
            return false;
        if (table is not null && r.ExcludeTables.Any(t => TableNamed(t, schema, table)))
            return false;
        return true;
    }

    /// <summary>The object's match against every scope and clause, or null.</summary>
    public static SearchMatch? Match(SearchObject o, DbaSearchRequest r)
    {
        if (r.Kinds.Count > 0 && !r.Kinds.Contains(o.Kind))
            return null;
        if (r.ExcludeKinds.Contains(o.Kind))
            return null;
        if (!r.IncludeHidden && o.HiddenInApi)
            return null;
        if (!InScope(r, o.Schema, o.ScopeTable))
            return null;
        if (r.Types.Count > 0 && (o.Kind != SearchKinds.Column || !r.Types.Any(t => TypeNamed(t, o.Family, o.DataType))))
            return null;
        if (o.Kind == SearchKinds.Column && r.ExcludeTypes.Any(t => TypeNamed(t, o.Family, o.DataType)))
            return null;

        string matchedIn = "scope";
        var rank = 6;
        string? snippet = null;
        foreach (var clause in r.Clauses)
        {
            if (clause.Negated)
            {
                if (clause.AnyOf.Any(a => AtomMatch(a, o) is not null))
                    return null;
                continue;
            }
            var best = (Where: (string?)null, Rank: int.MaxValue, Atom: (DbaSearchAtom?)null);
            foreach (var atom in clause.AnyOf)
            {
                if (AtomMatch(atom, o) is not { } where)
                    continue;
                var placeRank = PlaceRank(where, atom, o);
                if (placeRank < best.Rank)
                    best = (where, placeRank, atom);
            }
            if (best.Where is null)
                return null;
            if (best.Rank < rank)
            {
                rank = best.Rank;
                matchedIn = best.Where;
                snippet = best.Where switch
                {
                    "detail" => Snippet(o.Detail, best.Atom!.Text),
                    "comment" => Snippet(o.Comment, best.Atom!.Text),
                    "definition" => Snippet(o.Definition, best.Atom!.Text),
                    _ => null,
                };
            }
        }
        return new SearchMatch(o, matchedIn, rank, snippet);
    }

    /// <summary>Every match, in result order: by kind, then how well the name matched, then path.</summary>
    public static List<SearchMatch> Run(IEnumerable<SearchObject> objects, DbaSearchRequest r) =>
        objects.Select(o => Match(o, r)).OfType<SearchMatch>()
            .OrderBy(m => SearchKinds.Rank(m.Object.Kind))
            .ThenBy(m => m.Rank)
            .ThenBy(m => m.Object.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Object.Table ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Object.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>The text around the first occurrence of <paramref name="term"/>, whitespace folded, with ellipses where it was cut.</summary>
    public static string? Snippet(string? text, string term)
    {
        if (text is null)
            return null;
        term = term.Trim();
        var at = term.Length == 0 ? -1 : text.IndexOf(term, Ci);
        if (at < 0)
            return Fold(text.Length > SnippetRadius * 2 ? text[..(SnippetRadius * 2)] + "…" : text);
        var start = Math.Max(0, at - SnippetRadius);
        var end = Math.Min(text.Length, at + term.Length + SnippetRadius);
        return (start > 0 ? "…" : "") + Fold(text[start..end]) + (end < text.Length ? "…" : "");
    }

    private static string Fold(string text)
    {
        var sb = new StringBuilder(text.Length);
        var space = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                space = true;
                continue;
            }
            if (space && sb.Length > 0)
                sb.Append(' ');
            space = false;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    public static string? Cut(string? definition) =>
        definition is null || definition.Length <= MaxDefinition ? definition : definition[..MaxDefinition] + "…";

    /// <summary>The wire hit for a match.</summary>
    public static DbaSearchHit Hit(SearchMatch m) => new(
        m.Object.Kind, m.Object.SubKind, m.Object.Schema, m.Object.Table, m.Object.Name,
        m.Object.DataType, m.Object.Family, m.Object.Detail, m.MatchedIn, m.Snippet, Cut(m.Object.Definition),
        m.Object.HiddenInApi, m.Object.GraphQlTable);

    /// <summary>Counts over every object match plus every content hit, largest first.</summary>
    public static DbaSearchFacets Facets(IReadOnlyList<SearchMatch> matches, IReadOnlyList<DbaContentHit> content)
    {
        var kinds = new Dictionary<string, int>(StringComparer.Ordinal);
        var schemas = new Dictionary<string, int>(StringComparer.Ordinal);
        var tables = new Dictionary<string, int>(StringComparer.Ordinal);
        var families = new Dictionary<string, int>(StringComparer.Ordinal);
        static void Add(Dictionary<string, int> d, string? key)
        {
            if (key is null) return;
            d[key] = d.TryGetValue(key, out var n) ? n + 1 : 1;
        }
        foreach (var m in matches)
        {
            Add(kinds, m.Object.Kind);
            Add(schemas, m.Object.Schema);
            Add(tables, m.Object.ScopeTable is { } t ? m.Object.Schema + "." + t : null);
            Add(families, m.Object.Kind == SearchKinds.Column ? m.Object.Family : null);
        }
        foreach (var hit in content)
        {
            Add(kinds, SearchKinds.Content);
            Add(schemas, hit.Schema);
            Add(tables, hit.Schema + "." + hit.Table);
            Add(families, hit.Family);
        }
        static IReadOnlyList<DbaSearchFacet> List(Dictionary<string, int> d) =>
            d.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).Select(p => new DbaSearchFacet(p.Key, p.Value)).ToList();
        return new DbaSearchFacets(List(kinds), List(schemas), List(tables), List(families));
    }
}
