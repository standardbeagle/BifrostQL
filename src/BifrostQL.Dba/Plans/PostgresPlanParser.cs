using System.Globalization;
using System.Text.Json;
using BifrostQL.Dba.Contracts;

namespace BifrostQL.Dba.Plans;

/// <summary>
/// PostgreSQL <c>EXPLAIN (FORMAT JSON …)</c> to a <see cref="DbaPlan"/> (spec 2c). Each
/// <c>Plan</c>/<c>Plans[]</c> node keeps its node type, join type or strategy, startup and total
/// cost (Total Cost is the subtree's), estimated rows per loop, and with ANALYZE the actual rows
/// (per loop times loops, so they compare to the estimate the same way SQL Server's do), loops,
/// time, buffers and rows removed by filters. A sort that went to disk is a warning.
/// </summary>
public static class PostgresPlanParser
{
    private static readonly (string Key, string Kind)[] PredicateKeys =
    [
        ("Index Cond", "index-cond"), ("Recheck Cond", "recheck"), ("Filter", "filter"), ("Join Filter", "join"),
        ("Hash Cond", "join"), ("Merge Cond", "join"), ("TID Cond", "tid-cond"), ("One-Time Filter", "filter"),
    ];

    private static readonly string[] PropertyKeys =
    [
        "Parent Relationship", "Scan Direction", "Startup Cost", "Plan Width", "Actual Startup Time", "Actual Total Time",
        "Rows Removed by Filter", "Rows Removed by Index Recheck", "Rows Removed by Join Filter", "Heap Fetches",
        "Shared Hit Blocks", "Shared Read Blocks", "Shared Dirtied Blocks", "Shared Written Blocks",
        "Temp Read Blocks", "Temp Written Blocks", "Sort Method", "Sort Space Used", "Sort Space Type",
        "Hash Buckets", "Hash Batches", "Peak Memory Usage", "Workers Planned", "Workers Launched",
        "Partial Mode", "Subplan Name", "CTE Name", "Function Name", "Alias", "Group Key", "Sort Key",
        "Presorted Key", "Cache Key", "Cache Hits", "Cache Misses", "Exact Heap Blocks", "Lossy Heap Blocks",
    ];

    public static DbaPlan Parse(string json)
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
            var top = doc.RootElement;
            if (top.ValueKind == JsonValueKind.Array)
            {
                if (top.GetArrayLength() == 0) throw new DbaPlanParseException(DbaPlanParseException.Sentence);
                top = top[0];
            }
            if (top.ValueKind != JsonValueKind.Object || !top.TryGetProperty("Plan", out var plan) || plan.ValueKind != JsonValueKind.Object)
                throw new DbaPlanParseException(DbaPlanParseException.Sentence);

            var warnings = new List<string>();
            var isActual = plan.TryGetProperty("Actual Loops", out _);
            var root = Node(plan, warnings);
            if (Num(top, "Planning Time") is { } planning) root.Property("Planning time (ms)", Fmt(planning));
            if (Num(top, "Execution Time") is { } execution) root.Property("Execution time (ms)", Fmt(execution));
            if (top.TryGetProperty("Settings", out var settings) && settings.ValueKind == JsonValueKind.Object)
            {
                foreach (var s in settings.EnumerateObject())
                    root.Property("Setting " + s.Name, s.Value.ToString());
            }
            if (top.TryGetProperty("Triggers", out var triggers) && triggers.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in triggers.EnumerateArray())
                    if (Str(t, "Trigger Name") is { } name) root.Property("Trigger " + name + " (ms)", Num(t, "Time") is { } ms ? Fmt(ms) : "");
            }
            return PlanNodeBuilder.Build(root, hasCostModel: true, isActual, warnings.Distinct().ToList(), []);
        }
    }

    private static PlanNodeBuilder Node(JsonElement plan, List<string> planWarnings)
    {
        var type = Str(plan, "Node Type") ?? "Node";
        var node = new PlanNodeBuilder(type)
        {
            LogicalOperator = Str(plan, "Join Type") is { } jt ? jt + " join" : Str(plan, "Strategy") ?? Str(plan, "Operation") ?? Str(plan, "Command"),
            EstimatedRows = Num(plan, "Plan Rows"),
            SubtreeCost = Num(plan, "Total Cost"),
        };
        var relation = Str(plan, "Relation Name");
        var index = Str(plan, "Index Name");
        if (relation is not null || index is not null)
            node.Object = new DbaPlanObject(null, Str(plan, "Schema"), relation, index);

        if (Num(plan, "Actual Loops") is { } loops)
        {
            node.ActualExecutions = loops;
            node.ActualRows = (Num(plan, "Actual Rows") ?? 0) * loops;
            if (Num(plan, "Actual Total Time") is { } ms)
                node.ActualTimeMs = ms * loops;
            if (loops == 0)
                node.Warnings.Add("Never executed");
        }

        foreach (var (key, kind) in PredicateKeys)
            node.Predicate(kind, Str(plan, key));
        foreach (var key in PropertyKeys)
        {
            if (plan.TryGetProperty(key, out var v))
                node.Property(key, v.ValueKind == JsonValueKind.Array ? string.Join(", ", v.EnumerateArray().Select(e => e.ToString())) : v.ToString());
        }
        if (plan.TryGetProperty("Output", out var output) && output.ValueKind == JsonValueKind.Array)
            node.OutputColumns.AddRange(output.EnumerateArray().Select(e => e.ToString()));

        if (string.Equals(Str(plan, "Sort Space Type"), "Disk", StringComparison.Ordinal))
            Warn(node, planWarnings, "Sort spilled to disk");
        if (Num(plan, "Hash Batches") is > 1)
            Warn(node, planWarnings, "Hash spilled to disk (batches > 1)");
        if (Num(plan, "Rows Removed by Filter") is { } removed && node.ActualRows is { } kept && removed > 10 * Math.Max(kept, 1) && removed >= 1000)
            Warn(node, planWarnings, "The filter discards most rows it reads");

        if (plan.TryGetProperty("Plans", out var children) && children.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in children.EnumerateArray())
                node.Add(Node(child, planWarnings));
        }
        return node;
    }

    private static void Warn(PlanNodeBuilder node, List<string> planWarnings, string text)
    {
        node.Warnings.Add(text);
        planWarnings.Add(text);
    }

    private static string? Str(JsonElement el, string key) =>
        el.TryGetProperty(key, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => v.ToString(),
        } : null;

    private static double? Num(JsonElement el, string key) =>
        el.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : null;

    private static string Fmt(double v) => v.ToString(CultureInfo.InvariantCulture);
}
