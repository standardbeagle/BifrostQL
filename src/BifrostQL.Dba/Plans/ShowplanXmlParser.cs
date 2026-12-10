using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using BifrostQL.Dba.Contracts;

namespace BifrostQL.Dba.Plans;

/// <summary>
/// SQL Server showplan XML (estimated <c>SHOWPLAN_XML</c>, actual <c>STATISTICS XML</c>, plan
/// cache and Query Store plans) to a <see cref="DbaPlan"/> (spec 2c). The root is the statement
/// (its type and <c>StatementSubTreeCost</c>); under it the <c>RelOp</c> tree, each operator with
/// its physical and logical op, estimates, run-time counters summed over threads, the object it
/// reads, seek and residual predicates, output columns and warnings. <c>MissingIndexes</c> feed
/// the advisor. DTDs are refused and nothing is resolved.
/// </summary>
public static class ShowplanXmlParser
{
    public const string Namespace = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
    private static readonly XNamespace Ns = Namespace;

    public static DbaPlan Parse(string xml)
    {
        XDocument doc;
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 256L * 1024 * 1024 };
            using var reader = XmlReader.Create(new StringReader(xml), settings);
            doc = XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            throw new DbaPlanParseException(DbaPlanParseException.Sentence, ex);
        }
        if (doc.Root is not { } root || root.Name != Ns + "ShowPlanXML")
            throw new DbaPlanParseException(DbaPlanParseException.Sentence);

        // The statements with a plan; a batch of only planless statements (SET, ...) shows them bare.
        var all = root.Descendants(Ns + "StmtSimple").ToList();
        var statements = all.Where(s => s.Element(Ns + "QueryPlan") is not null).ToList();
        if (statements.Count == 0) statements = all;
        if (statements.Count == 0)
            throw new DbaPlanParseException(DbaPlanParseException.Sentence);

        var isActual = root.Descendants(Ns + "RunTimeCountersPerThread").Any();
        var warnings = new List<string>();
        var missing = new List<DbaMissingIndexHint>();
        var statementNodes = new List<PlanNodeBuilder>();
        foreach (var stmt in statements)
        {
            var node = Statement(stmt, warnings, missing);
            if (node is not null) statementNodes.Add(node);
        }
        if (statementNodes.Count == 0)
            throw new DbaPlanParseException(DbaPlanParseException.Sentence);

        PlanNodeBuilder top;
        if (statementNodes.Count == 1)
        {
            top = statementNodes[0];
        }
        else
        {
            top = new PlanNodeBuilder("Batch");
            foreach (var s in statementNodes) top.Add(s);
        }
        return PlanNodeBuilder.Build(top, hasCostModel: true, isActual, warnings.Distinct().ToList(), missing);
    }

    private static PlanNodeBuilder? Statement(XElement stmt, List<string> planWarnings, List<DbaMissingIndexHint> missing)
    {
        var type = (string?)stmt.Attribute("StatementType") ?? "Statement";
        var node = new PlanNodeBuilder(type)
        {
            SubtreeCost = Num(stmt, "StatementSubTreeCost") ?? 0,
            EstimatedRows = Num(stmt, "StatementEstRows"),
        };
        node.Property("Optimization level", (string?)stmt.Attribute("StatementOptmLevel"));
        node.Property("Early abort", (string?)stmt.Attribute("StatementOptmEarlyAbortReason"));
        node.Property("Cardinality model", (string?)stmt.Attribute("CardinalityEstimationModelVersion"));
        node.Property("Query hash", (string?)stmt.Attribute("QueryHash"));
        node.Property("Plan hash", (string?)stmt.Attribute("QueryPlanHash"));

        var plan = stmt.Element(Ns + "QueryPlan");
        if (plan is not null)
        {
            node.Property("Degree of parallelism", (string?)plan.Attribute("DegreeOfParallelism"));
            node.Property("Memory grant (KB)", (string?)plan.Attribute("MemoryGrant"));
            node.Property("Compile time (ms)", (string?)plan.Attribute("CompileTime"));
            if (plan.Element(Ns + "MemoryGrantInfo") is { } grant)
            {
                node.Property("Granted memory (KB)", (string?)grant.Attribute("GrantedMemory"));
                node.Property("Max used memory (KB)", (string?)grant.Attribute("MaxUsedMemory"));
            }
            if (plan.Element(Ns + "Warnings") is { } stmtWarnings)
            {
                foreach (var w in WarningTexts(stmtWarnings))
                {
                    node.Warnings.Add(w);
                    planWarnings.Add(w);
                }
            }
            foreach (var group in plan.Elements(Ns + "MissingIndexes").Elements(Ns + "MissingIndexGroup"))
            {
                var impact = Num(group, "Impact");
                foreach (var mi in group.Elements(Ns + "MissingIndex"))
                {
                    var cols = mi.Elements(Ns + "ColumnGroup").ToList();
                    List<string> Usage(string usage) => cols.Where(c => (string?)c.Attribute("Usage") == usage)
                        .SelectMany(c => c.Elements(Ns + "Column")).Select(c => Unbracket((string?)c.Attribute("Name")) ?? "").Where(n => n.Length > 0).ToList();
                    missing.Add(new DbaMissingIndexHint(
                        new DbaPlanObject(Unbracket((string?)mi.Attribute("Database")), Unbracket((string?)mi.Attribute("Schema")), Unbracket((string?)mi.Attribute("Table")), null),
                        Usage("EQUALITY"), Usage("INEQUALITY"), Usage("INCLUDE"), impact));
                }
            }
            if (plan.Element(Ns + "RelOp") is { } relOp)
                node.Add(RelOp(relOp, planWarnings));
        }
        return node;
    }

    private static PlanNodeBuilder RelOp(XElement relOp, List<string> planWarnings)
    {
        var physical = (string?)relOp.Attribute("PhysicalOp") ?? "Operator";
        var node = new PlanNodeBuilder(physical)
        {
            LogicalOperator = (string?)relOp.Attribute("LogicalOp"),
            EstimatedRows = Num(relOp, "EstimateRows"),
            SubtreeCost = Num(relOp, "EstimatedTotalSubtreeCost"),
        };
        node.Property("Estimated I/O cost", (string?)relOp.Attribute("EstimateIO"));
        node.Property("Estimated CPU cost", (string?)relOp.Attribute("EstimateCPU"));
        node.Property("Estimated rebinds", (string?)relOp.Attribute("EstimateRebinds"));
        node.Property("Estimated rewinds", (string?)relOp.Attribute("EstimateRewinds"));
        node.Property("Estimated rows read", (string?)relOp.Attribute("EstimatedRowsRead"));
        node.Property("Execution mode", (string?)relOp.Attribute("EstimatedExecutionMode"));
        node.Property("Parallel", (string?)relOp.Attribute("Parallel"));
        node.Property("Node id", (string?)relOp.Attribute("NodeId"));

        if (relOp.Element(Ns + "RunTimeInformation") is { } runtime)
        {
            double rows = 0, executions = 0, elapsed = 0, reads = 0, physicalReads = 0;
            bool any = false, anyElapsed = false, anyReads = false;
            foreach (var thread in runtime.Elements(Ns + "RunTimeCountersPerThread"))
            {
                any = true;
                rows += Num(thread, "ActualRows") ?? 0;
                executions += Num(thread, "ActualExecutions") ?? 0;
                if (Num(thread, "ActualElapsedms") is { } ms) { elapsed = Math.Max(elapsed, ms); anyElapsed = true; }
                if (Num(thread, "ActualLogicalReads") is { } lr) { reads += lr; anyReads = true; }
                physicalReads += Num(thread, "ActualPhysicalReads") ?? 0;
            }
            if (any)
            {
                node.ActualRows = rows;
                node.ActualExecutions = executions;
                if (anyElapsed) node.ActualTimeMs = elapsed;
                if (anyReads)
                {
                    node.Property("Actual logical reads", reads.ToString(CultureInfo.InvariantCulture));
                    node.Property("Actual physical reads", physicalReads.ToString(CultureInfo.InvariantCulture));
                }
            }
        }

        if (relOp.Element(Ns + "Warnings") is { } warnings)
        {
            foreach (var w in WarningTexts(warnings))
            {
                node.Warnings.Add(w);
                planWarnings.Add(w);
            }
        }

        if (relOp.Element(Ns + "OutputList") is { } output)
        {
            foreach (var col in output.Elements(Ns + "ColumnReference"))
                node.OutputColumns.Add(ColumnName(col));
        }

        // The operator's own element (IndexScan, Hash, NestedLoops, ...) carries its object and
        // predicates; anything below a nested RelOp belongs to that child.
        foreach (var el in Own(relOp))
        {
            if (el.Name == Ns + "Object" && node.Object is null)
            {
                node.Object = new DbaPlanObject(
                    Unbracket((string?)el.Attribute("Database")), Unbracket((string?)el.Attribute("Schema")),
                    Unbracket((string?)el.Attribute("Table")), Unbracket((string?)el.Attribute("Index")));
                node.Property("Index kind", (string?)el.Attribute("IndexKind"));
                node.Property("Storage", (string?)el.Attribute("Storage"));
            }
            else if (el.Name == Ns + "SeekPredicates" || el.Name == Ns + "SeekPredicateNew" && el.Parent?.Name != Ns + "SeekPredicates")
            {
                node.Predicate("seek", SeekText(el));
            }
            else if (el.Name == Ns + "Predicate" && el.Parent?.Name != Ns + "SeekPredicates")
            {
                node.Predicate("filter", Scalars(el));
            }
            else if (el.Name == Ns + "ProbeResidual")
            {
                node.Predicate("join", Scalars(el));
            }
            else if (el.Name == Ns + "HashKeysProbe" || el.Name == Ns + "HashKeysBuild")
            {
                var cols = string.Join(", ", el.Elements(Ns + "ColumnReference").Select(ColumnName));
                node.Predicate(el.Name == Ns + "HashKeysProbe" ? "hash-probe" : "hash-build", cols);
            }
            else if (el.Name == Ns + "OrderBy")
            {
                var cols = string.Join(", ", el.Elements(Ns + "OrderByColumn").Select(o =>
                {
                    var c = o.Element(Ns + "ColumnReference");
                    var name = c is null ? "" : ColumnName(c);
                    return (string?)o.Attribute("Ascending") == "false" ? name + " DESC" : name;
                }));
                node.Predicate("order", cols);
            }
            else if (el.Name == Ns + "RelOp")
            {
                continue;
            }
        }

        // An operator's own element names Ordered/ForcedIndex etc.
        if (relOp.Elements().FirstOrDefault(e => e.Name != Ns + "OutputList" && e.Name != Ns + "RunTimeInformation"
                && e.Name != Ns + "Warnings" && e.Name != Ns + "MemoryFractions" && e.Name != Ns + "RunTimePartitionSummary"
                && e.Name != Ns + "InternalInfo") is { } opElement)
        {
            node.Property("Ordered", (string?)opElement.Attribute("Ordered"));
            node.Property("Scan direction", (string?)opElement.Attribute("ScanDirection"));
            if ((string?)opElement.Attribute("Lookup") is "1" or "true")
                node.LogicalOperator = "Key Lookup";
        }

        foreach (var child in ChildRelOps(relOp))
            node.Add(RelOp(child, planWarnings));
        return node;
    }

    /// <summary>Descendants of <paramref name="relOp"/> that are not under a nested RelOp.</summary>
    private static IEnumerable<XElement> Own(XElement relOp)
    {
        var stack = new Stack<XElement>(relOp.Elements().Reverse());
        while (stack.Count > 0)
        {
            var el = stack.Pop();
            yield return el;
            if (el.Name == Ns + "RelOp") continue;
            foreach (var c in el.Elements().Reverse())
                stack.Push(c);
        }
    }

    private static IEnumerable<XElement> ChildRelOps(XElement relOp) => Own(relOp).Where(e => e.Name == Ns + "RelOp");

    private static IEnumerable<string> WarningTexts(XElement warnings)
    {
        foreach (var attr in warnings.Attributes())
        {
            if (string.Equals(attr.Value, "true", StringComparison.OrdinalIgnoreCase) || attr.Value == "1")
                yield return attr.Name.LocalName switch
                {
                    "NoJoinPredicate" => "No join predicate",
                    "UnmatchedIndexes" => "Unmatched indexes (a filtered index could not be used)",
                    "FullUpdateForOnlineIndexBuild" => "Full update for online index build",
                    _ => Words(attr.Name.LocalName),
                };
        }
        foreach (var el in warnings.Elements())
        {
            yield return el.Name.LocalName switch
            {
                "SpillToTempDb" => "Spill to tempdb" + ((string?)el.Attribute("SpillLevel") is { } level ? " (level " + level + ")" : ""),
                "SortSpillDetails" or "HashSpillDetails" => "Spill to tempdb (" + Words(el.Name.LocalName.Replace("SpillDetails", "", StringComparison.Ordinal)).ToLowerInvariant() + ")",
                "PlanAffectingConvert" => "Type conversion may affect " + (((string?)el.Attribute("ConvertIssue"))?.ToLowerInvariant() ?? "the plan")
                    + ((string?)el.Attribute("Expression") is { } e ? ": " + e : ""),
                "MemoryGrantWarning" => "Memory grant: " + ((string?)el.Attribute("GrantWarningKind") ?? "warning"),
                "WaitForMemoryGrant" => "Waited for a memory grant",
                "ColumnsWithNoStatistics" => "Columns with no statistics: " + string.Join(", ", el.Elements(Ns + "ColumnReference").Select(ColumnName)),
                _ => Words(el.Name.LocalName),
            };
        }
    }

    private static string Scalars(XElement el) =>
        string.Join(" AND ", el.Descendants(Ns + "ScalarOperator").Select(s => (string?)s.Attribute("ScalarString"))
            .Where(s => !string.IsNullOrEmpty(s)).Distinct().Take(8)!);

    private static readonly Dictionary<string, string> ScanTypes = new(StringComparer.Ordinal)
    {
        ["EQ"] = "=", ["GT"] = ">", ["GE"] = ">=", ["LT"] = "<", ["LE"] = "<=", ["IS"] = "IS", ["IS NOT"] = "IS NOT",
    };

    /// <summary>
    /// A seek as <c>column op value</c> per key part: the RangeExpressions carry only the
    /// values (<c>(7)</c>), the RangeColumns name what they are compared with.
    /// </summary>
    private static string SeekText(XElement seek)
    {
        var parts = new List<string>();
        foreach (var range in seek.Descendants().Where(e => e.Name == Ns + "Prefix" || e.Name == Ns + "StartRange" || e.Name == Ns + "EndRange"))
        {
            var columns = range.Elements(Ns + "RangeColumns").Elements(Ns + "ColumnReference").Select(ColumnName).ToList();
            var values = range.Elements(Ns + "RangeExpressions").Elements(Ns + "ScalarOperator")
                .Select(v => (string?)v.Attribute("ScalarString") ?? "?").ToList();
            var op = ScanTypes.TryGetValue((string?)range.Attribute("ScanType") ?? "", out var o) ? o : (string?)range.Attribute("ScanType") ?? "=";
            for (var i = 0; i < columns.Count && i < values.Count; i++)
                parts.Add(columns[i] + " " + op + " " + values[i]);
        }
        return parts.Count > 0 ? string.Join(" AND ", parts.Distinct().Take(8)) : Scalars(seek);
    }

    private static string ColumnName(XElement col)
    {
        var table = Unbracket((string?)col.Attribute("Alias")) ?? Unbracket((string?)col.Attribute("Table"));
        var column = Unbracket((string?)col.Attribute("Column")) ?? "";
        return table is null ? column : table + "." + column;
    }

    private static string? Unbracket(string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        return name.Length >= 2 && name[0] == '[' && name[^1] == ']' ? name[1..^1].Replace("]]", "]", StringComparison.Ordinal) : name;
    }

    private static double? Num(XElement el, string attr) =>
        (string?)el.Attribute(attr) is { } s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static string Words(string pascal)
    {
        var sb = new System.Text.StringBuilder(pascal.Length + 8);
        for (var i = 0; i < pascal.Length; i++)
        {
            if (i > 0 && char.IsUpper(pascal[i]) && !char.IsUpper(pascal[i - 1])) sb.Append(' ');
            sb.Append(i == 0 ? pascal[i] : char.ToLowerInvariant(pascal[i]));
        }
        return sb.ToString();
    }
}
