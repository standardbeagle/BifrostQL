using BifrostQL.Dba.Contracts;

namespace BifrostQL.Dba.IndexHealth;

/// <summary>
/// Duplicate and overlapping indexes (spec 2b), computed the same way on every engine from the
/// catalog's key lists. The one home of these rules:
/// <list type="bullet">
/// <item><b>exact-duplicate</b>: same table, same type, same effective keys (implicit suffix
/// included) in the same order and direction, same include set, same filter, same uniqueness.</item>
/// <item><b>left-prefix</b>: A's declared keys are a prefix of B's, A is not unique, the filters
/// are equal and A's includes are within B's keys and includes (or B carries every column).</item>
/// <item><b>include-overlap</b>: the same declared keys with different includes, so one index with
/// the union serves both. On an engine without INCLUDE the trailing key column plays the include:
/// the same keys but the last, with different last columns.</item>
/// </list>
/// Only comparable b-trees take part; a primary key, unique index or constraint is never the
/// one called redundant.
/// </summary>
public static class IndexOverlap
{
    public const string ExactDuplicate = "exact-duplicate";
    public const string LeftPrefix = "left-prefix";
    public const string IncludeOverlap = "include-overlap";

    public static IReadOnlyList<DbaOverlapGroup> Find(IEnumerable<IndexInfo> indexes, bool supportsInclude)
    {
        var groups = new List<DbaOverlapGroup>();
        foreach (var table in indexes.Where(i => i.Comparable && !i.Disabled && !i.Invalid).GroupBy(i => i.TableRef.Id, StringComparer.Ordinal))
        {
            var list = table.OrderBy(i => i.Name, StringComparer.Ordinal).ToList();
            var paired = new HashSet<(string, string)>();

            // Exact duplicates, as one group per set of identical indexes.
            var seen = new HashSet<IndexInfo>(ReferenceEqualityComparer.Instance);
            foreach (var index in list)
            {
                if (seen.Contains(index))
                    continue;
                var same = list.Where(o => !ReferenceEquals(o, index) && !seen.Contains(o) && IsExactDuplicate(index, o)).ToList();
                if (same.Count == 0)
                    continue;
                var members = new List<IndexInfo> { index };
                members.AddRange(same);
                foreach (var m in members)
                    seen.Add(m);
                foreach (var a in members)
                foreach (var b in members)
                    paired.Add((a.Name, b.Name));
                groups.Add(ExactGroup(members));
            }

            // Left-prefix redundancy, one group per (redundant, dominating) pair.
            foreach (var a in list)
            {
                foreach (var b in list)
                {
                    if (ReferenceEquals(a, b) || paired.Contains((a.Name, b.Name)) || !IsLeftPrefixRedundant(a, b))
                        continue;
                    paired.Add((a.Name, b.Name));
                    paired.Add((b.Name, a.Name));
                    groups.Add(new DbaOverlapGroup(
                        LeftPrefix, a.TableRef, [a.Ref, b.Ref], [a.Name, b.Name],
                        $"{a.Name} ({Keys(a.Keys)}) is a left prefix of {b.Name} ({Keys(b.Keys)}), which serves the same seeks: drop {a.Name}."));
                }
            }

            // Include overlap: the same keys, different includes (or trailing key columns).
            for (var x = 0; x < list.Count; x++)
            {
                for (var y = x + 1; y < list.Count; y++)
                {
                    var (a, b) = (list[x], list[y]);
                    if (paired.Contains((a.Name, b.Name)))
                        continue;
                    var group = supportsInclude ? IncludeOverlapGroup(a, b) : KeySuffixOverlapGroup(a, b);
                    if (group is null)
                        continue;
                    paired.Add((a.Name, b.Name));
                    paired.Add((b.Name, a.Name));
                    groups.Add(group);
                }
            }
        }
        return groups;
    }

    public static bool IsExactDuplicate(IndexInfo a, IndexInfo b) =>
        string.Equals(a.Type, b.Type, StringComparison.OrdinalIgnoreCase)
        && a.Unique == b.Unique
        && SameFilter(a, b)
        && SameKeys(a.EffectiveKeys, b.EffectiveKeys)
        && SameSet(a.Includes, b.Includes);

    /// <summary>A is redundant to B: A's keys lead B's, A enforces nothing, and B carries what A includes.</summary>
    public static bool IsLeftPrefixRedundant(IndexInfo a, IndexInfo b)
    {
        if (a.Unique || a.Primary || a.ConstraintBacking || a.IsTable || a.CoversAllColumns)
            return false;
        if (!SameFilter(a, b) || a.Keys.Count > b.Keys.Count || a.Keys.Count == 0)
            return false;
        for (var i = 0; i < a.Keys.Count; i++)
        {
            if (!SameKey(a.Keys[i], b.Keys[i]))
                return false;
        }
        if (b.CoversAllColumns)
            return true;
        var carried = new HashSet<string>(b.Keys.Select(k => k.Name).Concat(b.Includes), StringComparer.OrdinalIgnoreCase);
        return a.Includes.All(carried.Contains);
    }

    private static DbaOverlapGroup ExactGroup(List<IndexInfo> members)
    {
        // Keep the one that enforces something; otherwise the first by name. The others go first.
        var keeper = members.FirstOrDefault(m => m.Primary || m.ConstraintBacking || m.IsTable) ?? members[0];
        var drop = members.Where(m => !ReferenceEquals(m, keeper)).ToList();
        var ordered = drop.Append(keeper).ToList();
        var names = string.Join(", ", drop.Select(d => d.Name));
        return new DbaOverlapGroup(
            ExactDuplicate, keeper.TableRef, ordered.Select(m => m.Ref).ToList(), ordered.Select(m => m.Name).ToList(),
            $"{names} {(drop.Count == 1 ? "duplicates" : "duplicate")} {keeper.Name} ({Keys(keeper.Keys)}): every write maintains both. Drop {names}.");
    }

    private static DbaOverlapGroup? IncludeOverlapGroup(IndexInfo a, IndexInfo b)
    {
        if (!SameFilter(a, b) || !SameKeys(a.Keys, b.Keys) || SameSet(a.Includes, b.Includes) || a.CoversAllColumns || b.CoversAllColumns)
            return null;
        var union = a.Includes.Concat(b.Includes).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList();
        return new DbaOverlapGroup(
            IncludeOverlap, a.TableRef, [a.Ref, b.Ref], [a.Name, b.Name],
            $"{a.Name} and {b.Name} share the key ({Keys(a.Keys)}) and differ only in included columns. One index on ({Keys(a.Keys)}) INCLUDE ({string.Join(", ", union)}) serves both.");
    }

    private static DbaOverlapGroup? KeySuffixOverlapGroup(IndexInfo a, IndexInfo b)
    {
        if (!SameFilter(a, b) || a.Keys.Count < 2 || a.Keys.Count != b.Keys.Count || a.Unique || b.Unique
            || a.CoversAllColumns || b.CoversAllColumns || a.Primary || b.Primary)
            return null;
        var lead = a.Keys.Count - 1;
        for (var i = 0; i < lead; i++)
        {
            if (!SameKey(a.Keys[i], b.Keys[i]))
                return null;
        }
        if (SameKey(a.Keys[lead], b.Keys[lead]))
            return null;
        var leading = a.Keys.Take(lead).ToList();
        return new DbaOverlapGroup(
            IncludeOverlap, a.TableRef, [a.Ref, b.Ref], [a.Name, b.Name],
            $"{a.Name} and {b.Name} share the leading key ({Keys(leading)}) and differ only in their last column. "
            + $"If {a.Keys[lead].Name} and {b.Keys[lead].Name} are only read, not filtered or sorted on, one index on "
            + $"({Keys(leading)}, {a.Keys[lead].Name}, {b.Keys[lead].Name}) covers both.");
    }

    private static bool SameKeys(IReadOnlyList<IndexKeyColumn> a, IReadOnlyList<IndexKeyColumn> b) =>
        a.Count == b.Count && a.Zip(b).All(p => SameKey(p.First, p.Second));

    private static bool SameKey(IndexKeyColumn a, IndexKeyColumn b) =>
        a.Descending == b.Descending && string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);

    private static bool SameSet(IReadOnlyList<string> a, IReadOnlyList<string> b) =>
        new HashSet<string>(a, StringComparer.OrdinalIgnoreCase).SetEquals(b);

    private static bool SameFilter(IndexInfo a, IndexInfo b) =>
        string.Equals(NormalizeFilter(a.Filter), NormalizeFilter(b.Filter), StringComparison.OrdinalIgnoreCase);

    /// <summary>Whitespace-collapsed filter text, so two spellings of one predicate compare equal.</summary>
    public static string? NormalizeFilter(string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
            return null;
        var parts = filter.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var text = string.Join(' ', parts);
        while (text.Length > 2 && text[0] == '(' && text[^1] == ')' && Balanced(text[1..^1]))
            text = text[1..^1].Trim();
        return text;
    }

    private static bool Balanced(string text)
    {
        var depth = 0;
        foreach (var c in text)
        {
            if (c == '(') depth++;
            else if (c == ')' && --depth < 0) return false;
        }
        return depth == 0;
    }

    private static string Keys(IEnumerable<IndexKeyColumn> keys) => string.Join(", ", keys.Select(k => k.ToString()));
}
