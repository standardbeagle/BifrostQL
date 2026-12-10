namespace BifrostQL.Dba.Monitor;

/// <summary>
/// The blocking tree (spec 2g) from (waiting session, blocking session) pairs: each head blocker
/// (blocks others, waits on nobody) roots a tree of the sessions waiting on it, depth-first. A
/// session waiting on several blockers (Postgres' <c>pg_blocking_pids</c>) lists them all in
/// <see cref="BlockingNode.BlockedBy"/> and hangs under the first. Sessions that wait on each
/// other in a ring have no head: they are marked <see cref="BlockingNode.InCycle"/> and the
/// chain reports <see cref="HasCycle"/>, a deadlock in progress the engine has not yet broken.
/// </summary>
public sealed class BlockingChain
{
    private BlockingChain(IReadOnlyList<BlockingNode> nodes, bool hasCycle)
    {
        Nodes = nodes;
        HasCycle = hasCycle;
    }

    /// <summary>Every session in a chain, in tree order (a parent before the sessions waiting on it).</summary>
    public IReadOnlyList<BlockingNode> Nodes { get; }

    public bool HasCycle { get; }

    public static BlockingChain Build(IEnumerable<(string Session, string Blocker)> pairs)
    {
        var blockersOf = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var waitersOf = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var all = new SortedSet<string>(SessionIdComparer.Instance);
        foreach (var (session, blocker) in pairs)
        {
            if (string.IsNullOrEmpty(session) || string.IsNullOrEmpty(blocker))
                continue;
            Get(blockersOf, session).Add(blocker);
            Get(waitersOf, blocker).Add(session);
            all.Add(session);
            all.Add(blocker);
        }

        var inCycle = CycleMembers(all, waitersOf);
        var nodes = new List<BlockingNode>();
        var visited = new HashSet<string>(StringComparer.Ordinal);

        var heads = all.Where(s => !blockersOf.ContainsKey(s)).ToList();
        foreach (var head in heads)
            Walk(head, head, true);
        // Whatever is left is reachable only from a ring: root each ring at its lowest session.
        foreach (var session in all.Where(inCycle.Contains))
            if (!visited.Contains(session))
                Walk(session, session, false);
        // Sessions waiting on a ring member that a walk did not reach (cannot happen: walks follow waiters).
        foreach (var session in all)
            if (!visited.Contains(session))
                Walk(session, session, false);

        return new BlockingChain(nodes, inCycle.Count > 0);

        int Walk(string session, string head, bool isHead)
        {
            if (!visited.Add(session))
                return 0;
            var index = nodes.Count;
            var depth = 0;
            if (blockersOf.TryGetValue(session, out var blockers) && session != head)
                depth = nodes.Where(n => blockers.Contains(n.Session)).Select(n => n.Depth + 1).DefaultIfEmpty(0).Max();
            nodes.Add(new BlockingNode(
                session,
                blockers is null ? null : string.Join(", ", blockers.OrderBy(b => b, SessionIdComparer.Instance)),
                depth, isHead && session == head, head, inCycle.Contains(session), 0));
            var below = 0;
            if (waitersOf.TryGetValue(session, out var waiters))
                foreach (var waiter in waiters.OrderBy(w => w, SessionIdComparer.Instance))
                    below += Walk(waiter, head, isHead);
            nodes[index] = nodes[index] with { BlockedCount = below };
            return below + 1;
        }
    }

    private static SortedSet<string> Get(Dictionary<string, SortedSet<string>> map, string key)
    {
        if (!map.TryGetValue(key, out var set))
            map[key] = set = new SortedSet<string>(SessionIdComparer.Instance);
        return set;
    }

    /// <summary>Sessions on a directed ring (Tarjan's strongly connected components of size &gt; 1, or a self-wait).</summary>
    private static HashSet<string> CycleMembers(IEnumerable<string> all, Dictionary<string, SortedSet<string>> edges)
    {
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var low = new Dictionary<string, int>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var members = new HashSet<string>(StringComparer.Ordinal);
        var next = 0;

        foreach (var v in all)
            if (!index.ContainsKey(v))
                Connect(v);
        return members;

        void Connect(string v)
        {
            index[v] = low[v] = next++;
            stack.Push(v);
            onStack.Add(v);
            if (edges.TryGetValue(v, out var outs))
            {
                foreach (var w in outs)
                {
                    if (!index.ContainsKey(w))
                    {
                        Connect(w);
                        low[v] = Math.Min(low[v], low[w]);
                    }
                    else if (onStack.Contains(w))
                    {
                        low[v] = Math.Min(low[v], index[w]);
                    }
                }
            }
            if (low[v] != index[v])
                return;
            var component = new List<string>();
            string popped;
            do
            {
                popped = stack.Pop();
                onStack.Remove(popped);
                component.Add(popped);
            } while (popped != v);
            if (component.Count > 1 || (edges.TryGetValue(v, out var self) && self.Contains(v)))
                members.UnionWith(component);
        }
    }
}

/// <param name="Session">The session (SPID, pid or processlist id) as text.</param>
/// <param name="BlockedBy">The sessions it waits on, comma-separated; null for a head blocker.</param>
/// <param name="Depth">0 for a head blocker (or a ring's root), else one more than its deepest blocker.</param>
/// <param name="IsHead">True for a session that blocks others and waits on nobody.</param>
/// <param name="Head">The tree's root: the head blocker, or the ring's lowest session.</param>
/// <param name="InCycle">True when the session waits on a ring of sessions that includes itself.</param>
/// <param name="BlockedCount">Sessions waiting on this one, directly or through others.</param>
public sealed record BlockingNode(string Session, string? BlockedBy, int Depth, bool IsHead, string Head, bool InCycle, int BlockedCount);

/// <summary>Orders session ids numerically when they are numbers (52 before 117), else ordinally.</summary>
internal sealed class SessionIdComparer : IComparer<string>
{
    public static readonly SessionIdComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;
        var xn = long.TryParse(x, out var xl);
        var yn = long.TryParse(y, out var yl);
        if (xn && yn) return xl.CompareTo(yl);
        if (xn != yn) return xn ? -1 : 1;
        return string.CompareOrdinal(x, y);
    }
}
