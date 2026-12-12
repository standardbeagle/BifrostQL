using BifrostQL.Dba.Contracts;

namespace BifrostQL.Dba.Catalog;

/// <summary>One step of a leaf's path below the space root: its name, kind and (optional) ref.</summary>
internal readonly record struct DbaSpaceStep(string Name, string Kind, DbaNodeRef? Ref);

/// <summary>
/// Builds the <c>dba-space</c> tree (spec 2d) from leaf rows: each leaf carries its path below the
/// root (schema → table → [partition] → index or data) and its bytes. Inner nodes sum their
/// children, <see cref="DbaSpaceNode.UnusedPct"/> is the reserved-but-unused share, and the tree is
/// cut at the requested depth after summing, so a shallow tree still totals every byte. Children
/// come largest first.
/// </summary>
internal sealed class DbaSpaceBuilder
{
    private readonly Node _root;

    public DbaSpaceBuilder(string rootName, string rootKind, DbaNodeRef? rootRef)
    {
        _root = new Node(rootName, rootKind, rootRef);
    }

    public void Add(IReadOnlyList<DbaSpaceStep> path, long reservedBytes, long usedBytes, double? fragmentationPct = null)
    {
        var node = _root;
        foreach (var step in path)
        {
            var key = (step.Kind, step.Name, step.Ref?.Id);
            if (!node.Children.TryGetValue(key, out var child))
            {
                child = new Node(step.Name, step.Kind, step.Ref);
                node.Children.Add(key, child);
            }
            node = child;
        }
        node.Reserved += Math.Max(0, reservedBytes);
        node.Used += Math.Max(0, usedBytes);
        if (fragmentationPct is { } f)
            node.Fragmentation = f;
    }

    /// <summary>The summed tree, cut below <paramref name="depth"/> levels under the root.</summary>
    public DbaSpaceNode Build(int depth) => Build(_root, depth);

    private static DbaSpaceNode Build(Node node, int depth)
    {
        var children = node.Children.Values.Select(c => Build(c, depth - 1)).ToList();
        var reserved = node.Reserved + children.Sum(c => c.ReservedBytes);
        var used = node.Used + children.Sum(c => c.UsedBytes);
        double? unused = reserved > 0 ? Math.Round(100.0 * (reserved - Math.Min(used, reserved)) / reserved, 1) : null;
        var shown = depth > 0
            ? children.OrderByDescending(c => c.ReservedBytes).ThenBy(c => c.Name, StringComparer.Ordinal).ToArray()
            : [];
        return new DbaSpaceNode(node.Ref, node.Name, node.Kind, reserved, used, node.Fragmentation, unused, shown);
    }

    private sealed class Node(string name, string kind, DbaNodeRef? reference)
    {
        public string Name { get; } = name;
        public string Kind { get; } = kind;
        public DbaNodeRef? Ref { get; } = reference;
        public long Reserved { get; set; }
        public long Used { get; set; }
        public double? Fragmentation { get; set; }
        public Dictionary<(string, string, string?), Node> Children { get; } = [];
    }
}

/// <summary>The space kinds a <see cref="DbaSpaceNode.Kind"/> may carry.</summary>
internal static class DbaSpaceKinds
{
    public const string Database = "database";
    public const string Schema = "schema";
    public const string Table = "table";
    public const string Partition = "partition";
    public const string Index = "index";
    /// <summary>A table's own rows (heap, clustered index, InnoDB PRIMARY, a Postgres heap + TOAST).</summary>
    public const string Data = "data";
    /// <summary>Pages the file holds but no object uses (SQLite freelist).</summary>
    public const string Free = "free";

    /// <summary>The most leaf rows one space call reads; the largest come first (cap+1 sentinel).</summary>
    public const int MaxLeaves = 20_000;

    /// <summary>The note a space tree carries when <see cref="MaxLeaves"/> cut it: its totals are a lower bound.</summary>
    public const string TruncatedSentence = "Showing the largest 20,000 objects; smaller ones are left out of the totals.";

    public static DbaUnavailable Truncated(string feature) => new(DbaReasonCode.NotApplicable, TruncatedSentence, null, feature);
}
