using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using BifrostQL.Dba.Contracts;

namespace BifrostQL.Dba.Plans;

/// <summary>One row of SQLite's <c>EXPLAIN QUERY PLAN</c>: id, parent id, detail.</summary>
public sealed record SqliteEqpRow(int Id, int Parent, string Detail);

/// <summary>
/// SQLite <c>EXPLAIN QUERY PLAN</c> rows to a <see cref="DbaPlan"/> (spec 2c): a tree by parent id
/// under a "QUERY PLAN" root. The detail is read for <c>SCAN</c> / <c>SEARCH</c> with the table,
/// <c>USING [COVERING] INDEX x (a=? AND b&gt;?)</c>, <c>USING INTEGER PRIMARY KEY</c> and
/// <c>USE TEMP B-TREE FOR …</c>. SQLite has no cost model, so every cost stays null and the
/// viewer sizes operators evenly. The raw form is the rows as <c>id|parent|detail</c> lines.
/// </summary>
public static partial class SqlitePlanParser
{
    [GeneratedRegex(@"^(?<op>SCAN|SEARCH)\s+(?:TABLE\s+)?(?<table>""(?:[^""]|"""")+""|\S+)(?:\s+AS\s+(?<alias>\S+))?(?<rest>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex AccessRegex();

    [GeneratedRegex(@"USING\s+(?<covering>COVERING\s+)?INDEX\s+(?<index>""(?:[^""]|"""")+""|\S+)(?:\s+\((?<cond>.*)\))?", RegexOptions.CultureInvariant)]
    private static partial Regex IndexRegex();

    [GeneratedRegex(@"USING\s+(?:INTEGER\s+)?PRIMARY\s+KEY(?:\s+\((?<cond>.*)\))?", RegexOptions.CultureInvariant)]
    private static partial Regex RowidRegex();

    public static DbaPlan Parse(IReadOnlyList<SqliteEqpRow> rows)
    {
        var root = new PlanNodeBuilder("QUERY PLAN");
        var byId = new Dictionary<int, PlanNodeBuilder>();
        var warnings = new List<string>();
        foreach (var row in rows)
        {
            var node = Node(row.Detail, warnings);
            byId[row.Id] = node;
            (byId.TryGetValue(row.Parent, out var parent) ? parent : root).Add(node);
        }
        return PlanNodeBuilder.Build(root, hasCostModel: false, isActual: false, warnings.Distinct().ToList(), []);
    }

    /// <summary>The raw text the bridge returns: one <c>id|parent|detail</c> line per row.</summary>
    public static string Raw(IReadOnlyList<SqliteEqpRow> rows)
    {
        var sb = new StringBuilder();
        foreach (var r in rows)
            sb.Append(r.Id.ToString(CultureInfo.InvariantCulture)).Append('|').Append(r.Parent.ToString(CultureInfo.InvariantCulture)).Append('|').Append(r.Detail).Append('\n');
        return sb.ToString();
    }

    /// <summary>Reads <see cref="Raw"/> back (fixtures).</summary>
    public static IReadOnlyList<SqliteEqpRow> ReadRaw(string raw)
    {
        var rows = new List<SqliteEqpRow>();
        foreach (var line in raw.Split('\n'))
        {
            if (line.Length == 0) continue;
            var parts = line.Split('|', 3);
            if (parts.Length != 3 || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)
                || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parent))
                throw new DbaPlanParseException(DbaPlanParseException.Sentence);
            rows.Add(new SqliteEqpRow(id, parent, parts[2]));
        }
        return rows;
    }

    private static PlanNodeBuilder Node(string detail, List<string> warnings)
    {
        var access = AccessRegex().Match(detail);
        if (!access.Success)
        {
            var other = new PlanNodeBuilder(detail.StartsWith("USE TEMP B-TREE", StringComparison.Ordinal) ? "USE TEMP B-TREE" : detail);
            other.Property("Detail", detail);
            if (detail.StartsWith("USE TEMP B-TREE", StringComparison.Ordinal))
            {
                other.Predicate("order", detail["USE TEMP B-TREE".Length..].Trim());
                other.Warnings.Add("Sorts in a temporary B-tree");
                warnings.Add("Sorts in a temporary B-tree");
            }
            return other;
        }
        var op = access.Groups["op"].Value;
        var table = Unquote(access.Groups["table"].Value);
        var rest = access.Groups["rest"].Value;
        string? index = null;
        var label = op;
        var ix = IndexRegex().Match(rest);
        if (ix.Success)
        {
            index = Unquote(ix.Groups["index"].Value);
            label = op + (ix.Groups["covering"].Success ? " (covering index)" : " (index)");
        }
        var pk = RowidRegex().Match(rest);
        if (!ix.Success && pk.Success)
        {
            index = "PRIMARY KEY";
            label = op + " (primary key)";
        }
        var node = new PlanNodeBuilder(label)
        {
            LogicalOperator = op == "SCAN" ? "Scan" : "Search",
            Object = new DbaPlanObject(null, null, table, index),
        };
        node.Property("Detail", detail);
        if (access.Groups["alias"].Success) node.Property("Alias", access.Groups["alias"].Value);
        var cond = ix.Success && ix.Groups["cond"].Success ? ix.Groups["cond"].Value : pk.Success && pk.Groups["cond"].Success ? pk.Groups["cond"].Value : null;
        node.Predicate(op == "SEARCH" ? "seek" : "filter", cond);
        if (op == "SCAN" && index is null)
            node.Property("Reads", "every row of the table");
        return node;
    }

    private static string Unquote(string name) =>
        name.Length >= 2 && name[0] == '"' && name[^1] == '"' ? name[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal) : name;
}
