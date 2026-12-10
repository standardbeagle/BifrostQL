using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using BifrostQL.Dba.Contracts;

namespace BifrostQL.Dba.Plans;

/// <summary>
/// MySQL plans to a <see cref="DbaPlan"/> (spec 2c): <c>EXPLAIN FORMAT=JSON</c> (version 1:
/// <c>query_block</c> with <c>nested_loop</c>, <c>table</c>, <c>ordering_operation</c>,
/// <c>grouping_operation</c>, unions, materialized and attached subqueries; a table's own cost is
/// <c>read_cost + eval_cost</c>), and the <c>EXPLAIN ANALYZE</c> TREE text (an indented
/// <c>-&gt; </c> list with <c>(cost=… rows=…)</c> and <c>(actual time=a..b rows=… loops=…)</c>,
/// where cost is the subtree's).
/// </summary>
public static partial class MySqlPlanParser
{
    private static readonly Dictionary<string, string> AccessTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ALL"] = "Full table scan",
        ["index"] = "Full index scan",
        ["range"] = "Index range scan",
        ["ref"] = "Index lookup",
        ["eq_ref"] = "Unique index lookup",
        ["const"] = "Constant row lookup",
        ["system"] = "System table",
        ["fulltext"] = "Full-text index lookup",
        ["ref_or_null"] = "Index lookup (or null)",
        ["index_merge"] = "Index merge",
        ["unique_subquery"] = "Unique subquery lookup",
        ["index_subquery"] = "Index subquery lookup",
    };

    // ---- FORMAT=JSON ------------------------------------------------------------------------

    public static DbaPlan ParseJson(string json)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 512 });
        }
        catch (JsonException ex)
        {
            throw new DbaPlanParseException(DbaPlanParseException.Sentence, ex);
        }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("query_block", out var block))
                throw new DbaPlanParseException(DbaPlanParseException.Sentence);
            var warnings = new List<string>();
            var root = QueryBlock(block, warnings);
            return PlanNodeBuilder.Build(root, hasCostModel: true, isActual: false, warnings.Distinct().ToList(), []);
        }
    }

    private static PlanNodeBuilder QueryBlock(JsonElement block, List<string> warnings)
    {
        var id = block.TryGetProperty("select_id", out var sid) ? sid.ToString() : null;
        var node = new PlanNodeBuilder(id is null ? "Query block" : "Query block #" + id);
        if (block.TryGetProperty("cost_info", out var cost) && Num(cost, "query_cost") is { } qc)
            node.SubtreeCost = qc;
        if (Str(block, "message") is { } message)
            node.Property("Message", message);
        Body(block, node, warnings);
        return node;
    }

    /// <summary>The operations a query block or an operation wraps, appended under <paramref name="parent"/>.</summary>
    private static void Body(JsonElement el, PlanNodeBuilder parent, List<string> warnings)
    {
        foreach (var prop in el.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "table":
                    parent.Add(Table(prop.Value, warnings));
                    break;
                case "nested_loop" when prop.Value.ValueKind == JsonValueKind.Array:
                    var loop = parent.Add(new PlanNodeBuilder("Nested loop"));
                    foreach (var item in prop.Value.EnumerateArray())
                        Body(item, loop, warnings);
                    break;
                case "ordering_operation":
                case "grouping_operation":
                case "duplicates_removal":
                case "windowing":
                case "buffer_result":
                    parent.Add(Operation(prop.Name, prop.Value, warnings));
                    break;
                case "union_result":
                    var union = parent.Add(new PlanNodeBuilder("Union result"));
                    if (prop.Value.TryGetProperty("query_specifications", out var specs) && specs.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var spec in specs.EnumerateArray())
                            if (spec.TryGetProperty("query_block", out var qb)) union.Add(QueryBlock(qb, warnings));
                    }
                    if (prop.Value.TryGetProperty("table_name", out var un)) union.Property("Table", un.ToString());
                    break;
                case "query_block":
                    parent.Add(QueryBlock(prop.Value, warnings));
                    break;
            }
        }
    }

    private static PlanNodeBuilder Operation(string name, JsonElement op, List<string> warnings)
    {
        var label = name switch
        {
            "ordering_operation" => Bool(op, "using_filesort") ? "Sort (filesort)" : "Ordering (by index)",
            "grouping_operation" => Bool(op, "using_temporary_table") ? "Group (temporary table)" : "Group",
            "duplicates_removal" => "Remove duplicates",
            "windowing" => "Window",
            _ => "Buffer result",
        };
        var node = new PlanNodeBuilder(label);
        if (op.TryGetProperty("cost_info", out var cost))
            node.SelfCost = Num(cost, "sort_cost") ?? 0;
        if (Bool(op, "using_temporary_table"))
            Warn(node, warnings, "Uses a temporary table");
        if (Bool(op, "using_filesort"))
            Warn(node, warnings, "Sorts with a filesort");
        Body(op, node, warnings);
        return node;
    }

    private static PlanNodeBuilder Table(JsonElement table, List<string> warnings)
    {
        var access = Str(table, "access_type") ?? "";
        var covering = Bool(table, "using_index");
        var op = AccessTypes.TryGetValue(access, out var label) ? label : access.Length > 0 ? access : "Table";
        if (covering) op = "Covering " + char.ToLowerInvariant(op[0]) + op[1..];
        var name = Str(table, "table_name");
        var node = new PlanNodeBuilder(op)
        {
            LogicalOperator = access.Length > 0 ? access : null,
            Object = new DbaPlanObject(null, null, name, Str(table, "key")),
            EstimatedRows = Num(table, "rows_produced_per_join"),
        };
        if (table.TryGetProperty("cost_info", out var cost))
        {
            node.SelfCost = (Num(cost, "read_cost") ?? 0) + (Num(cost, "eval_cost") ?? 0);
            node.Property("Prefix cost", Str(cost, "prefix_cost"));
            node.Property("Data read per join", Str(cost, "data_read_per_join"));
        }
        node.Property("Rows examined per scan", Str(table, "rows_examined_per_scan"));
        node.Property("Filtered (%)", Str(table, "filtered"));
        node.Property("Possible keys", List(table, "possible_keys"));
        node.Property("Used key parts", List(table, "used_key_parts"));
        node.Property("Key length", Str(table, "key_length"));
        node.Property("Ref", List(table, "ref"));
        node.Property("Partitions", List(table, "partitions"));
        node.Predicate("index-cond", Str(table, "index_condition"));
        node.Predicate("filter", Str(table, "attached_condition"));
        if (table.TryGetProperty("used_columns", out var used) && used.ValueKind == JsonValueKind.Array)
            node.OutputColumns.AddRange(used.EnumerateArray().Select(c => name is null ? c.ToString() : name + "." + c));
        if (access == "ALL" && Num(table, "rows_examined_per_scan") is >= 1000)
            Warn(node, warnings, "Full table scan");
        if (Bool(table, "using_join_buffer") || Str(table, "using_join_buffer") is { Length: > 0 })
            node.Property("Join buffer", Str(table, "using_join_buffer") ?? "yes");

        if (table.TryGetProperty("materialized_from_subquery", out var mat))
        {
            var m = node.Add(new PlanNodeBuilder("Materialize"));
            if (mat.TryGetProperty("query_block", out var qb)) m.Add(QueryBlock(qb, warnings));
        }
        foreach (var key in new[] { "attached_subqueries", "optimized_away_subqueries" })
        {
            if (table.TryGetProperty(key, out var subs) && subs.ValueKind == JsonValueKind.Array)
            {
                foreach (var sub in subs.EnumerateArray())
                    if (sub.TryGetProperty("query_block", out var qb)) node.Add(QueryBlock(qb, warnings));
            }
        }
        return node;
    }

    // ---- EXPLAIN ANALYZE (TREE) ----------------------------------------------------------------

    [GeneratedRegex(@"\(cost=(?<cost>[0-9.e+\-]+)(?:\.\.(?<cost2>[0-9.e+\-]+))?\s+rows=(?<rows>[0-9.e+\-]+)\)", RegexOptions.CultureInvariant)]
    private static partial Regex CostRegex();

    [GeneratedRegex(@"\(actual time=(?<t1>[0-9.e+\-]+)\.\.(?<t2>[0-9.e+\-]+)\s+rows=(?<rows>[0-9.e+\-]+)\s+loops=(?<loops>[0-9]+)\)", RegexOptions.CultureInvariant)]
    private static partial Regex ActualRegex();

    [GeneratedRegex(@"^(?<op>.+?) on (?<table>`[^`]+`|\S+)(?: using (?<index>`[^`]+`|\S+))?(?<rest>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex OnRegex();

    public static DbaPlan ParseTree(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var stack = new List<(int Indent, PlanNodeBuilder Node)>();
        PlanNodeBuilder? root = null;
        var warnings = new List<string>();
        var actual = false;
        foreach (var raw in lines)
        {
            var arrow = raw.IndexOf("-> ", StringComparison.Ordinal);
            if (arrow < 0 || raw[..arrow].Trim().Length > 0)
            {
                // A wrapped continuation of the previous operator's description.
                if (stack.Count > 0 && raw.Trim().Length > 0)
                    stack[^1].Node.Property("More", ((stack[^1].Node.Properties.GetValueOrDefault("More") ?? "") + " " + raw.Trim()).Trim());
                continue;
            }
            var node = TreeLine(raw[(arrow + 3)..], warnings, ref actual);
            while (stack.Count > 0 && stack[^1].Indent >= arrow)
                stack.RemoveAt(stack.Count - 1);
            if (stack.Count == 0)
            {
                if (root is null) root = node;
                else
                {
                    // Several top-level iterators (rare): gather them under one root.
                    if (root.Operator != "Plan") { var wrap = new PlanNodeBuilder("Plan"); wrap.Add(root); root = wrap; }
                    root.Add(node);
                }
            }
            else
            {
                stack[^1].Node.Add(node);
            }
            stack.Add((arrow, node));
        }
        if (root is null)
            throw new DbaPlanParseException(DbaPlanParseException.Sentence);
        var hasCost = HasCost(root);
        return PlanNodeBuilder.Build(root, hasCost, actual, warnings.Distinct().ToList(), []);
    }

    private static bool HasCost(PlanNodeBuilder node) => node.SubtreeCost is not null || node.Children.Any(HasCost);

    private static PlanNodeBuilder TreeLine(string line, List<string> warnings, ref bool actual)
    {
        var description = line;
        double? cost = null, rows = null;
        var c = CostRegex().Match(line);
        if (c.Success)
        {
            cost = Parse(c.Groups["cost2"].Success ? c.Groups["cost2"].Value : c.Groups["cost"].Value);
            rows = Parse(c.Groups["rows"].Value);
        }
        var a = ActualRegex().Match(line);
        var cut = new[] { c.Success ? c.Index : -1, a.Success ? a.Index : -1, line.IndexOf("(never executed)", StringComparison.Ordinal) }
            .Where(i => i >= 0).DefaultIfEmpty(line.Length).Min();
        description = line[..cut].Trim();

        string op = description;
        DbaPlanObject? obj = null;
        string? predicate = null;
        var colon = description.IndexOf(": ", StringComparison.Ordinal);
        var on = OnRegex().Match(description);
        if (on.Success && (colon < 0 || on.Groups["op"].Index + on.Groups["op"].Length < colon))
        {
            op = on.Groups["op"].Value;
            obj = new DbaPlanObject(null, null, Unquote(on.Groups["table"].Value), on.Groups["index"].Success ? Unquote(on.Groups["index"].Value) : null);
            var rest = on.Groups["rest"].Value.Trim();
            if (rest.Length > 0) predicate = rest;
        }
        else if (colon > 0)
        {
            op = description[..colon];
            predicate = description[(colon + 2)..];
        }

        var node = new PlanNodeBuilder(op) { Object = obj, EstimatedRows = rows, SubtreeCost = cost };
        node.Property("Description", description);
        node.Predicate(op.StartsWith("Filter", StringComparison.Ordinal) ? "filter" : op.Contains("join", StringComparison.OrdinalIgnoreCase) ? "join" : "condition", predicate);
        if (a.Success)
        {
            actual = true;
            var loops = Parse(a.Groups["loops"].Value) ?? 0;
            node.ActualExecutions = loops;
            node.ActualRows = (Parse(a.Groups["rows"].Value) ?? 0) * loops;
            node.ActualTimeMs = (Parse(a.Groups["t2"].Value) ?? 0) * loops;
            node.Property("First row (ms)", a.Groups["t1"].Value);
        }
        else if (line.Contains("(never executed)", StringComparison.Ordinal))
        {
            actual = true;
            node.ActualExecutions = 0;
            node.ActualRows = 0;
            node.Warnings.Add("Never executed");
        }
        if (op.StartsWith("Table scan", StringComparison.Ordinal) && (node.ActualRows ?? rows) is >= 1000)
            Warn(node, warnings, "Full table scan");
        if (op.Contains("temporary table", StringComparison.OrdinalIgnoreCase))
            Warn(node, warnings, "Uses a temporary table");
        return node;
    }

    // ---- helpers -----------------------------------------------------------------------------

    private static string Unquote(string name) =>
        name.Length >= 2 && name[0] == '`' && name[^1] == '`' ? name[1..^1].Replace("``", "`", StringComparison.Ordinal) : name;

    private static void Warn(PlanNodeBuilder node, List<string> warnings, string text)
    {
        node.Warnings.Add(text);
        warnings.Add(text);
    }

    private static double? Parse(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static string? Str(JsonElement el, string key) =>
        el.TryGetProperty(key, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => v.ToString(),
        } : null;

    private static string? List(JsonElement el, string key) =>
        el.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array ? string.Join(", ", v.EnumerateArray().Select(e => e.ToString())) : Str(el, key);

    private static bool Bool(JsonElement el, string key) =>
        el.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;

    // MySQL writes costs as strings ("12.50") or numbers.
    private static double? Num(JsonElement el, string key)
    {
        if (!el.TryGetProperty(key, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetDouble(out var d) => d,
            JsonValueKind.String => Parse(v.GetString() ?? ""),
            _ => null,
        };
    }
}
