using BifrostQL.Dba.Contracts;

namespace BifrostQL.Dba.Plans;

/// <summary>
/// A plan text the engine returned that does not parse as its format. A client-caused refusal
/// (the bridge answers 400): the statement or the stored plan is the cause, never the host.
/// </summary>
public sealed class DbaPlanParseException(string message, Exception? inner = null) : ArgumentException(message, inner)
{
    public const string Sentence = "The database returned a plan this view cannot read.";
}

/// <summary>
/// The mutable form of one plan operator while a parser walks an engine's format. Each parser
/// fills what its format carries; <see cref="Build"/> turns the tree into <see cref="DbaPlanNode"/>s
/// with stable ids (pre-order <c>n0</c>, <c>n1</c>, ...) and each node's share of the plan's cost.
/// </summary>
internal sealed class PlanNodeBuilder(string op)
{
    public string Operator { get; set; } = op;
    public string? LogicalOperator { get; set; }
    public DbaPlanObject? Object { get; set; }
    public double? EstimatedRows { get; set; }
    public double? ActualRows { get; set; }
    public double? ActualExecutions { get; set; }

    /// <summary>The cost of this operator and everything under it, when the format gives it.</summary>
    public double? SubtreeCost { get; set; }

    /// <summary>The cost of this operator alone, when the format gives that instead (MySQL JSON).</summary>
    public double? SelfCost { get; set; }

    public double? ActualTimeMs { get; set; }
    public List<DbaPlanPredicate> Predicates { get; } = [];
    public List<string> OutputColumns { get; } = [];
    public List<string> Warnings { get; } = [];
    public Dictionary<string, string> Properties { get; } = new(StringComparer.Ordinal);
    public List<PlanNodeBuilder> Children { get; } = [];

    public PlanNodeBuilder Add(PlanNodeBuilder child)
    {
        Children.Add(child);
        return child;
    }

    public void Property(string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            Properties[key] = value;
    }

    public void Predicate(string kind, string? text)
    {
        if (!string.IsNullOrWhiteSpace(text))
            Predicates.Add(new DbaPlanPredicate(kind, text.Trim()));
    }

    /// <summary>
    /// Fills the missing half of each node's cost (subtree = self + children; self = subtree -
    /// children, never below zero), then returns the tree with each node's self cost as a
    /// percentage of the root's subtree cost. Without a cost model every cost stays null.
    /// </summary>
    public static DbaPlan Build(PlanNodeBuilder root, bool hasCostModel, bool isActual, IReadOnlyList<string> warnings, IReadOnlyList<DbaMissingIndexHint> missingIndexes)
    {
        if (hasCostModel)
            FillCosts(root);
        var total = hasCostModel ? root.SubtreeCost : null;
        var next = 0;
        return new DbaPlan(Freeze(root, total, ref next), hasCostModel, isActual, warnings, missingIndexes);
    }

    private static double FillCosts(PlanNodeBuilder node)
    {
        double childSum = 0;
        foreach (var child in node.Children)
            childSum += FillCosts(child);
        if (node.SubtreeCost is null)
            node.SubtreeCost = (node.SelfCost ?? 0) + childSum;
        else if (node.SubtreeCost < childSum)
            // An engine's rounded total under its parts (MySQL's query_cost omits a const
            // table's eval_cost): the whole is at least its parts, so shares add to 100.
            node.SubtreeCost = childSum;
        node.SelfCost ??= Math.Max(0, node.SubtreeCost.Value - childSum);
        return node.SubtreeCost.Value;
    }

    private static DbaPlanNode Freeze(PlanNodeBuilder node, double? total, ref int next)
    {
        var id = "n" + next.ToString(System.Globalization.CultureInfo.InvariantCulture);
        next++;
        double? pct = total is > 0 && node.SelfCost is { } self ? Math.Round(Math.Min(100, self / total.Value * 100), 2) : total is not null ? 0 : null;
        var children = new List<DbaPlanNode>(node.Children.Count);
        foreach (var child in node.Children)
            children.Add(Freeze(child, total, ref next));
        return new DbaPlanNode(
            id, node.Operator, node.LogicalOperator, node.Object,
            node.EstimatedRows, node.ActualRows, node.ActualExecutions,
            total is null ? null : node.SubtreeCost, pct, node.ActualTimeMs,
            node.Predicates, node.OutputColumns, node.Warnings, node.Properties, children);
    }

    /// <summary>Every operator in pre-order (tests, the advisor).</summary>
    public static IEnumerable<DbaPlanNode> Walk(DbaPlanNode node)
    {
        yield return node;
        foreach (var child in node.Children)
        foreach (var n in Walk(child))
            yield return n;
    }
}
