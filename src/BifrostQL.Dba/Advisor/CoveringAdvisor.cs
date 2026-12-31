using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;

namespace BifrostQL.Dba.Advisor;

/// <summary>
/// The advisor's pure core (spec 2f levels 2 and 3): one candidate per statement family, then the
/// covering consolidation, the read/write trade-off and the overlap with existing indexes. No
/// database, no I/O: each engine's source reads its catalog and workload into
/// <see cref="AdvisorTable"/>/<see cref="AccessPattern"/> and hands them here.
///
/// <para>The cost model counts 8 KiB page reads per run of the workload: a full scan reads the
/// table; a seek reads about three upper pages plus the matching entries; a non-covering seek adds
/// one page per matching row for the lookup. An equality column keeps 1/distinct of the rows
/// (statistics, else √rows), a range keeps 30 % (the optimizer's own guess). It is an estimate,
/// labelled so; its job is ranking, and the engine's plan cost is shown beside it when known.</para>
/// </summary>
public static class CoveringAdvisor
{
    /// <summary>Page-equivalents one write to a table costs each index on it, before width.</summary>
    public const double WriteBaseCost = 2.0;

    /// <summary>The write share under which "Read-mostly" turns on by itself (spec 2f: 1 % of reads).</summary>
    public const double ReadMostlyWriteShare = 0.01;

    /// <summary>The range selectivity the engines' optimizers assume without a histogram.</summary>
    public const double RangeSelectivity = 0.3;

    public const int MaxSuggestions = 25;

    public sealed record Result(
        IReadOnlyList<DbaIndexSuggestion> Suggestions,
        IReadOnlyList<DbaDropCandidate> DropCandidates,
        IReadOnlyList<string> Notes,
        DbaAdvisorSummary Summary);

    /// <summary>The executions of the workload's write patterns on <paramref name="table"/>.</summary>
    public static double WritesOn(AdvisorTable table, IEnumerable<AccessPattern> patterns) =>
        patterns.Where(p => p.IsWrite && ReferenceEquals(p.Table, table)).Sum(p => p.Executions);

    /// <summary>
    /// Read-mostly decides λ (the weight of write cost): on, the advisor may propose several wide
    /// covering indexes (FILLFACTOR 100, page compression where supported); off, each index must
    /// pay for its maintenance. An explicit choice wins; otherwise it is on when writes are under
    /// 1 % of the workload's statements or the connection cannot write.
    /// </summary>
    public static (bool On, string Reason, double? WriteShare) ReadMostly(bool? requested, IReadOnlyList<AccessPattern> patterns, bool connectionReadOnly)
    {
        var writes = patterns.Where(p => p.IsWrite).Sum(p => p.Executions);
        var reads = patterns.Where(p => !p.IsWrite).Sum(p => p.Executions);
        double? share = writes + reads > 0 ? writes / (writes + reads) : null;
        if (requested is { } chosen)
            return (chosen, chosen ? "Read-mostly is on (your choice): write cost is not weighed." : "Read-mostly is off (your choice): each index must pay for its writes.", share);
        if (connectionReadOnly)
            return (true, "Read-mostly is on: this connection is read-only.", share);
        if (share is null)
            return (true, "Read-mostly is on: the workload has no writes.", share);
        var pct = (share.Value * 100).ToString(share.Value < 0.001 ? "0.###" : "0.#", CultureInfo.InvariantCulture);
        return share.Value < ReadMostlyWriteShare
            ? (true, $"Read-mostly is on: writes are {pct}% of the workload.", share)
            : (false, $"Read-mostly is off: writes are {pct}% of the workload, so each index must pay for them.", share);
    }

    // ---- costs ------------------------------------------------------------------------------

    private static double Distinct(AdvisorTable t, string column)
    {
        var rows = Math.Max(1, t.Rows);
        var d = t.Column(column)?.Distinct;
        return d is > 0 ? Math.Min(d.Value, rows) : Math.Max(1, Math.Sqrt(rows));
    }

    private static int EntryBytes(AdvisorTable t, IEnumerable<string> columns, IndexEngineRules rules) =>
        columns.Distinct(StringComparer.Ordinal).Where(c => !t.ImplicitColumns.Contains(c)).Sum(c => t.Column(c)?.AvgBytes ?? 8)
        + rules.RowOverheadBytes
        + t.ImplicitColumns.Sum(c => t.Column(c)?.AvgBytes ?? 8);

    private static bool Covers(AccessPattern p, IReadOnlyCollection<string> held)
    {
        if (p.SelectsAll)
            return p.Table.Columns.All(c => held.Contains(c.Name));
        return p.Referenced.All(held.Contains);
    }

    /// <summary>
    /// Pages one execution of <paramref name="p"/> reads through an index with these columns, or
    /// +∞ when the index cannot drive the access. <paramref name="wholeRow"/> marks the table's own
    /// b-tree (a clustered index, InnoDB's primary key, a SQLite rowid table): it covers every column.
    /// </summary>
    public static double AccessPages(AccessPattern p, IReadOnlyList<DbaIndexKeyColumn> keys, IReadOnlyCollection<string> includes, bool wholeRow, IndexEngineRules rules)
    {
        var t = p.Table;
        var rows = Math.Max(1, (double)t.Rows);
        var sel = 1.0;
        var m = 0;
        foreach (var k in keys)
        {
            if (!p.Equality.Contains(k.Column, StringComparer.Ordinal)) break;
            sel /= Distinct(t, k.Column);
            m++;
        }
        var rangeUsed = m < keys.Count && p.Range.Contains(keys[m].Column, StringComparer.Ordinal);
        if (rangeUsed) sel *= RangeSelectivity;

        var held = new HashSet<string>(keys.Select(k => k.Column), StringComparer.Ordinal);
        held.UnionWith(includes);
        held.UnionWith(t.ImplicitColumns);
        var covering = wholeRow || Covers(p, held);
        var width = wholeRow ? t.RowBytes : EntryBytes(t, held, rules);

        if (m == 0 && !rangeUsed)
        {
            // No seek. A covering index that hands back the order skips the sort: an ordered scan
            // of the (narrower) index instead of a scan and a sort of the table.
            // The table's own b-tree in that order does the same at the price of a plain scan.
            if (covering && p.Order.Count > 0 && keys.Count > 0 && keys[0].Column == p.Order[0].Column)
                return wholeRow ? t.Pages : rows * width / 8192d;
            return double.PositiveInfinity;
        }
        var matched = Math.Max(1, rows * sel);
        return 3 + matched * width / 8192d + (covering ? 0 : matched);
    }

    /// <summary>Pages per execution today: the cheapest of a full scan and every usable existing index.</summary>
    public static double CurrentPages(AccessPattern p, IndexEngineRules rules)
    {
        var t = p.Table;
        // A scan reads the table; with ORDER BY it also sorts it (about half a read again).
        var best = t.Pages * (p.Order.Count > 0 && p.Equality.Count == 0 && p.Range.Count == 0 ? 1.5 : 1.0);
        foreach (var ix in t.Indexes)
        {
            if (ix.Disabled || ix.Invalid || ix.HasFilter) continue;
            var wholeRow = ix.Clustered;
            best = Math.Min(best, AccessPages(p, ix.Keys, ix.Includes.ToArray(), wholeRow, rules));
        }
        // What the engine measured overrules a model that thinks an existing index serves the
        // statement: it ran with no index (a scan), or it examined more rows than the model reads.
        if (p.NoIndexUsed)
            best = Math.Max(best, t.Pages);
        if (p.RowsExaminedPerRun is { } examined)
            best = Math.Max(best, Math.Min(t.Pages, examined * t.RowBytes / 8192d));
        return best;
    }

    private static double Saved(AccessPattern p, IReadOnlyList<DbaIndexKeyColumn> keys, IReadOnlyCollection<string> includes, IndexEngineRules rules)
    {
        var before = CurrentPages(p, rules);
        var after = AccessPages(p, keys, includes, false, rules);
        return Math.Max(0, before - after) * p.Executions;
    }

    /// <summary>Whether reading an index with these keys, forwards or backwards, gives the rows in <paramref name="order"/>.</summary>
    private static bool Returns(IReadOnlyList<DbaIndexKeyColumn> keys, IReadOnlyList<DbaIndexKeyColumn> order) =>
        order.Count <= keys.Count
        && order.Zip(keys).All(x => x.First.Column == x.Second.Column)
        && order.Zip(keys).Select(x => x.First.Desc == x.Second.Desc).Distinct().Count() == 1;

    // ---- level 2: one candidate per family ---------------------------------------------------

    /// <summary>
    /// The index that serves <paramref name="p"/> alone: equality columns (most selective first),
    /// then one range column, or the ORDER BY/GROUP BY columns when they let the sort be skipped;
    /// every other referenced column as INCLUDE. Null when nothing can seek, or an existing index
    /// already serves it about as well (<paramref name="alreadyServed"/> true).
    /// </summary>
    public static IndexCandidate? Candidate(AccessPattern p, IndexEngineRules rules, out bool alreadyServed)
    {
        alreadyServed = false;
        var t = p.Table;
        var rationale = new List<string>();
        if (p.NoIndexUsed)
            rationale.Add(p.RowsExaminedPerRun is { } r
                ? $"The engine ran it with no index, examining about {Math.Round(r):0} rows per run."
                : "The engine ran it with no index.");
        else if (p.RowsExaminedPerRun is { } examined && examined > Math.Max(100, t.Rows / 10d))
            rationale.Add($"The engine examined about {Math.Round(examined):0} rows per run.");
        var eq = p.Equality
            .Where(c => t.Column(c) is { KeyEligible: true })
            .OrderByDescending(c => Distinct(t, c))
            .ToList();
        var keys = eq.Select(c => new DbaIndexKeyColumn(c, false)).ToList();
        var range = p.Range.Where(c => t.Column(c) is { KeyEligible: true } && !eq.Contains(c)).ToList();
        var order = p.Order.Where(o => t.Column(o.Column) is { KeyEligible: true } && !eq.Contains(o.Column)).ToList();
        if (range.Count > 0)
        {
            if (order.Count > 0 && order[0].Column == range[0])
            {
                keys.AddRange(order);
                rationale.Add($"The range on {range[0]} is also the sort, so the index returns rows in order.");
            }
            else
                keys.Add(new DbaIndexKeyColumn(range[0], false));
        }
        else if (order.Count > 0)
        {
            // Nothing to seek and no sort to skip: an index would only be a narrower copy to scan,
            // which no other scan is offered either.
            if (eq.Count == 0 && p.Basis != "engine" && t.Indexes.Any(ix => ix.Clustered && Returns(ix.Keys, order)))
            {
                alreadyServed = true;
                return null;
            }
            keys.AddRange(order);
            rationale.Add(eq.Count > 0
                ? $"Rows come back already sorted by {string.Join(", ", order.Select(o => o.Column))}, so the sort is skipped."
                : $"An ordered read of the index replaces a scan and a sort by {string.Join(", ", order.Select(o => o.Column))}.");
        }
        if (keys.Count == 0)
            return null;

        // Extended keys (InnoDB, SQLite): trailing primary-key columns ride along anyway.
        if (rules.ExtendedKeys)
            while (keys.Count > 1 && t.ImplicitColumns.Contains(keys[^1].Column))
                keys.RemoveAt(keys.Count - 1);
        keys = keys.DistinctBy(k => k.Column).ToList();

        // Key byte limit: trailing columns move to INCLUDE (or are dropped when INCLUDE is missing).
        var keyLimitNote = false;
        while (rules.MaxKeyBytes is { } maxBytes && keys.Count > 1 && keys.Sum(k => t.Column(k.Column)?.MaxBytes ?? 0) > maxBytes)
        {
            keys.RemoveAt(keys.Count - 1);
            keyLimitNote = true;
        }
        if (keyLimitNote)
            rationale.Add($"The key is cut to fit the {rules.MaxKeyBytes}-byte key limit.");
        var eqCount = keys.TakeWhile(k => eq.Contains(k.Column)).Count();

        var keySet = keys.Select(k => k.Column).ToHashSet(StringComparer.Ordinal);
        var wanted = (p.SelectsAll ? t.Columns.Select(c => c.Name) : p.Referenced)
            .Where(c => !keySet.Contains(c) && !t.ImplicitColumns.Contains(c))
            .ToList();
        var excluded = wanted.Where(c => t.Column(c) is not { IndexEligible: true }).ToList();
        var includes = wanted.Where(c => t.Column(c) is { IndexEligible: true }).OrderBy(c => t.Column(c)!.Ordinal).ToList();
        if (excluded.Count > 0)
            rationale.Add($"Left out of the index ({string.Join(", ", excluded)}): this engine cannot index that type without a prefix, so those reads still look up the row.");

        var keyOnly = excluded.Count > 0;
        var includeBytes = includes.Sum(c => t.Column(c)!.AvgBytes);
        if (p.SelectsAll && includeBytes > 0.6 * t.RowBytes)
        {
            rationale.Add("The statement selects every column, so a covering index would copy the table: key columns only.");
            includes.Clear();
            keyOnly = true;
        }
        var totalColumns = keys.Count + includes.Count;
        if (rules.MaxTotalColumns is { } maxCols && totalColumns > maxCols)
        {
            rationale.Add($"Covering would need {totalColumns} columns, over this engine's {maxCols}: key columns only.");
            includes.Clear();
            keyOnly = true;
        }
        if (!rules.SupportsInclude && includes.Count > 0 && rules.MaxKeyBytes is { } limit
            && keys.Concat(includes.Select(c => new DbaIndexKeyColumn(c, false))).Sum(k => t.Column(k.Column)?.MaxBytes ?? 0) > limit)
        {
            rationale.Add($"Covering columns would push the key past {limit} bytes on this engine: key columns only.");
            includes.Clear();
            keyOnly = true;
        }

        var candidate = new IndexCandidate(t, keys, eqCount, includes, [p], p.Basis, rationale, keyOnly);
        var before = CurrentPages(p, rules);
        var after = AccessPages(p, keys, includes, false, rules);
        // The engine measured the need itself (missing-index DMVs, a plan's MissingIndexes): trust it.
        if (after >= before * 0.8 && p.Basis != "engine")
        {
            alreadyServed = true;
            return null;
        }
        return candidate;
    }

    // ---- level 3: covering consolidation ------------------------------------------------------

    /// <summary>
    /// The minimal set per table (spec 2f level 3): equality prefixes re-ordered by how many
    /// families share each column, then B merged into A when B's key is a prefix of A's (or B's
    /// equality set fits A's equality prefix), with A's INCLUDE growing to B's. With
    /// <paramref name="readMostly"/> off, each index is scored reads saved − writes × width cost; a
    /// covering index that loses to its key-only form becomes key-only, and one that saves less
    /// than it costs is dropped.
    /// </summary>
    public static IReadOnlyList<IndexCandidate> Consolidate(IReadOnlyList<IndexCandidate> candidates, IndexEngineRules rules, bool readMostly, double tableWrites, List<string> notes)
    {
        if (candidates.Count == 0) return [];
        var table = candidates[0].Table;

        // Rank equality columns: shared by more (weighted) families first, then more selective.
        var share = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var c in candidates)
            foreach (var k in c.Keys.Take(c.EqualityCount))
                share[k.Column] = share.GetValueOrDefault(k.Column) + c.Patterns.Sum(p => p.Executions);
        IndexCandidate Reorder(IndexCandidate c)
        {
            var eq = c.Keys.Take(c.EqualityCount)
                .OrderByDescending(k => share.GetValueOrDefault(k.Column))
                .ThenByDescending(k => Distinct(table, k.Column))
                .ThenBy(k => k.Column, StringComparer.Ordinal);
            return c with { Keys = eq.Concat(c.Keys.Skip(c.EqualityCount)).ToList() };
        }

        var ordered = candidates.Select(Reorder)
            .OrderByDescending(c => c.Keys.Count)
            .ThenByDescending(c => c.Patterns.Sum(p => p.Executions))
            .ToList();
        var kept = new List<IndexCandidate>();
        foreach (var c in ordered)
        {
            var mergeIndex = kept.FindIndex(k => Absorbs(k, c, rules));
            if (mergeIndex < 0)
            {
                kept.Add(c);
                continue;
            }
            var k = kept[mergeIndex];
            var keyCols = k.Keys.Select(x => x.Column).ToHashSet(StringComparer.Ordinal);
            var includes = k.Includes.Concat(c.Includes).Where(x => !keyCols.Contains(x)).Distinct(StringComparer.Ordinal)
                .OrderBy(x => table.Column(x)?.Ordinal ?? int.MaxValue).ToList();
            kept[mergeIndex] = k with
            {
                Includes = k.KeyOnly || c.KeyOnly ? k.Includes : includes,
                Patterns = [.. k.Patterns, .. c.Patterns],
                Basis = Stronger(k.Basis, c.Basis),
                Rationale = [.. k.Rationale, .. c.Rationale.Where(r => !k.Rationale.Contains(r))],
            };
        }

        var lambda = readMostly ? 0.0 : 1.0;
        var scored = new List<IndexCandidate>();
        foreach (var c in kept)
        {
            var covering = Score(c, rules, lambda, tableWrites);
            var choice = c;
            if (!readMostly && c.Includes.Count > 0)
            {
                var narrow = c with { Includes = [], KeyOnly = true };
                if (Score(narrow, rules, lambda, tableWrites) > covering)
                {
                    choice = narrow with { Rationale = [.. c.Rationale, "Writes outweigh what the INCLUDE columns save: key columns only."] };
                    covering = Score(narrow, rules, lambda, tableWrites);
                }
            }
            if (covering <= 0)
            {
                notes.Add($"An index on {table.DisplayName} ({string.Join(", ", c.Keys.Select(k => k.Column))}) would cost more in writes than it saves in reads, so it is not suggested.");
                continue;
            }
            scored.Add(choice);
        }
        return Cover(scored, rules, lambda, tableWrites, notes);
    }

    /// <summary>
    /// The set cover over the candidates that survived the merge. Two indexes with different keys
    /// can each serve the same statement (a seek on (a, b) and one on (a, c) both serve
    /// <c>a = ? AND b &gt; ? AND c LIKE ?</c>), and a statement's saving must count once. Taken
    /// best first, a candidate is kept only when it reads materially fewer pages than the indexes
    /// already kept, for the families together; then every family belongs to the kept index that
    /// reads it cheapest, so <see cref="ReadsSaved"/> never sums one family under two indexes.
    /// </summary>
    private static List<IndexCandidate> Cover(List<IndexCandidate> scored, IndexEngineRules rules, double lambda, double tableWrites, List<string> notes)
    {
        var families = scored.SelectMany(c => c.Patterns).Distinct(ReferenceEqualityComparer.Instance).Cast<AccessPattern>().ToList();
        var current = families.ToDictionary<AccessPattern, AccessPattern, double>(p => p, p => CurrentPages(p, rules), ReferenceEqualityComparer.Instance);
        var best = new Dictionary<AccessPattern, double>(current, ReferenceEqualityComparer.Instance);
        double Pages(IndexCandidate c, AccessPattern p) => AccessPages(p, c.Keys, c.Includes.ToArray(), false, rules);

        var accepted = new List<IndexCandidate>();
        foreach (var c in scored.OrderByDescending(c => Score(c, rules, lambda, tableWrites)))
        {
            var marginal = families.Sum(p => Math.Max(0, best[p] - Pages(c, p)) * p.Executions);
            var alone = ReadsSaved(c, rules);
            if (accepted.Count > 0 && (marginal < 0.2 * alone || marginal - lambda * ExtraWrites(c, rules, tableWrites) <= 0))
            {
                var other = accepted.MinBy(a => c.Patterns.Sum(p => Math.Min(current[p], Pages(a, p))))!;
                notes.Add($"An index on {c.Table.DisplayName} ({string.Join(", ", c.Keys.Select(k => k.Column))}) is not suggested: {rules.IndexName(other.Table.Name, other.Keys.Select(k => k.Column), other.Includes)} already serves the same statements about as well.");
                continue;
            }
            foreach (var p in families)
                best[p] = Math.Min(best[p], Pages(c, p));
            accepted.Add(c);
        }

        // Each family belongs to the one kept index that reads it cheapest.
        var owned = accepted.ToDictionary<IndexCandidate, IndexCandidate, List<AccessPattern>>(c => c, _ => [], ReferenceEqualityComparer.Instance);
        foreach (var p in families)
        {
            IndexCandidate? owner = null;
            var ownerPages = current[p];
            foreach (var c in accepted)
                if (Pages(c, p) is var after && after < ownerPages) { owner = c; ownerPages = after; }
            if (owner is not null)
                owned[owner].Add(p);
        }

        var result = new List<IndexCandidate>();
        foreach (var c in accepted)
        {
            var mine = owned[c];
            if (mine.Count == 0) continue;
            var choice = c with { Patterns = mine };
            var familyCount = mine.Select(p => p.Fingerprint).Distinct(StringComparer.Ordinal).Count();
            if (familyCount > 1)
                choice = choice with { Rationale = [$"One index serves {familyCount} statement families.", .. choice.Rationale] };
            result.Add(choice);
        }
        return result;
    }

    private static string Stronger(string a, string b)
    {
        static int Rank(string s) => s switch { "whatif" => 4, "engine" => 3, "workload" => 2, _ => 1 };
        return Rank(a) >= Rank(b) ? a : b;
    }

    private static bool Absorbs(IndexCandidate a, IndexCandidate b, IndexEngineRules rules)
    {
        if (b.Keys.Count > a.Keys.Count) return false;
        var prefix = true;
        for (var i = 0; i < b.Keys.Count; i++)
            if (a.Keys[i] != b.Keys[i]) { prefix = false; break; }
        var fits = prefix
            || (b.Keys.Count == b.EqualityCount && a.EqualityCount >= b.Keys.Count
                && b.Keys.Select(k => k.Column).ToHashSet(StringComparer.Ordinal)
                    .SetEquals(a.Keys.Take(b.Keys.Count).Select(k => k.Column)));
        if (!fits) return false;
        // The union must still fit the engine.
        var cols = a.Keys.Count + a.Includes.Union(b.Includes).Count(c => !a.Keys.Any(k => k.Column == c));
        return rules.MaxTotalColumns is not { } max || cols <= max;
    }

    /// <summary>Reads saved by the families it serves minus λ × writes × the per-entry write cost.</summary>
    public static double Score(IndexCandidate c, IndexEngineRules rules, double lambda, double tableWrites) =>
        ReadsSaved(c, rules) - lambda * ExtraWrites(c, rules, tableWrites);

    public static double ReadsSaved(IndexCandidate c, IndexEngineRules rules) =>
        c.Patterns.Sum(p => Saved(p, c.Keys, c.Includes.ToArray(), rules));

    /// <summary>Page writes the index adds per run of the workload: each table write maintains it, wider entries cost more.</summary>
    public static double ExtraWrites(IndexCandidate c, IndexEngineRules rules, double tableWrites) =>
        tableWrites * (WriteBaseCost + EntryBytes(c.Table, c.Keys.Select(k => k.Column).Concat(c.Includes), rules) / 256d);

    // ---- output -------------------------------------------------------------------------------

    /// <summary>
    /// Turns the chosen candidates into suggestions, finds the existing indexes each makes
    /// redundant (its key a prefix of the new key, its columns all held, not unique, not a
    /// constraint, not filtered), and sums the trade-off for the summary.
    /// </summary>
    public static Result Finish(
        int level,
        IReadOnlyList<IndexCandidate> chosen,
        IReadOnlyList<AccessPattern> patterns,
        IndexEngineRules rules,
        (bool On, string Reason, double? WriteShare) readMostly,
        int alreadyServed,
        IReadOnlyList<string> notes)
    {
        var suggestions = new List<DbaIndexSuggestion>();
        var drops = new List<DbaDropCandidate>();
        var served = new HashSet<string>(StringComparer.Ordinal);
        double totalSaved = 0, totalWrites = 0;
        long totalSize = 0;
        var ranked = chosen
            .Select(c => (c, saved: ReadsSaved(c, rules), writes: ExtraWrites(c, rules, WritesOn(c.Table, patterns))))
            .OrderByDescending(x => x.saved - (readMostly.On ? 0 : x.writes))
            .Take(MaxSuggestions)
            .ToList();
        var maxSaved = ranked.Count == 0 ? 1 : Math.Max(1, ranked.Max(x => x.saved));

        foreach (var (c, saved, writes) in ranked)
        {
            var t = c.Table;
            var name = rules.IndexName(t.Name, c.Keys.Select(k => k.Column), c.Includes);
            var held = c.Keys.Select(k => k.Column).Concat(c.Includes).Concat(t.ImplicitColumns).ToHashSet(StringComparer.Ordinal);
            var supersedes = new List<DbaNodeRef>();
            foreach (var ix in t.Indexes)
            {
                // An INVALID or disabled index serves nothing: it is listed for what it is, not as superseded.
                if (ix.Primary || ix.Unique || ix.Clustered || ix.HasFilter || ix.BacksConstraint || ix.Invalid || ix.Disabled
                    || ix.Keys.Count == 0 || ix.Keys.Count > c.Keys.Count)
                    continue;
                var isPrefix = ix.Keys.Select((k, i) => c.Keys[i].Column == k.Column && c.Keys[i].Desc == k.Desc).All(x => x);
                if (!isPrefix || !ix.Includes.All(held.Contains))
                    continue;
                supersedes.Add(ix.Ref);
                if (drops.All(d => d.Index != ix.Ref))
                    drops.Add(new DbaDropCandidate(ix.Ref, ix.Name, "superseded", name));
            }

            double? costBefore = null, costAfter = null;
            var planned = c.Patterns.Where(p => p.CostBefore is not null).ToList();
            if (planned.Count > 0)
            {
                costBefore = planned.Sum(p => p.CostBefore!.Value * p.Executions);
                var ratio = planned.Sum(p => CurrentPages(p, rules) * p.Executions) is var b && b > 0
                    ? planned.Sum(p => Math.Min(CurrentPages(p, rules), AccessPages(p, c.Keys, c.Includes.ToArray(), false, rules)) * p.Executions) / b
                    : 1;
                costAfter = costBefore * ratio;
            }

            var size = rules.EstimateBytes(t, c.Keys.Select(k => k.Column).Concat(c.Includes), readMostly.On);
            var queries = c.Patterns.Select(p => p.Fingerprint).Distinct(StringComparer.Ordinal).ToList();
            foreach (var q in queries) served.Add(q);
            totalSaved += saved;
            totalWrites += writes;
            totalSize += size;

            var rationale = new List<string>(c.Rationale);
            if (!c.KeyOnly && c.Includes.Count > 0)
                rationale.Insert(0, "Covering: every column the statements read is in the index, so they never touch the table.");
            if (supersedes.Count > 0)
                rationale.Add($"Makes {string.Join(", ", t.Indexes.Where(i => supersedes.Contains(i.Ref)).Select(i => i.Name))} redundant.");

            suggestions.Add(new DbaIndexSuggestion(
                SuggestionId(t, c),
                level,
                t.Ref,
                t.DisplayName,
                c.Keys,
                c.Includes,
                null,
                false,
                c.Basis,
                new DbaSuggestionBenefit(Math.Round(saved / maxSaved, 3), null, costBefore, costAfter, queries),
                new DbaSuggestionCost(size, null, IndexEngineRules.BuildClass(t.TableBytes ?? t.Pages * 8192)),
                supersedes,
                true,
                name,
                rationale,
                c.KeyOnly,
                Math.Round(saved, 1),
                Math.Round(writes, 1)));
        }

        var readFamilies = patterns.Where(p => !p.IsWrite).Select(p => p.Fingerprint).Distinct(StringComparer.Ordinal).Count();
        var tablesBytes = chosen.Select(c => c.Table).Distinct().Sum(t => (long)(t.TableBytes ?? t.Pages * 8192));
        var summary = new DbaAdvisorSummary(
            readMostly.On, readMostly.Reason, readFamilies, served.Count, alreadyServed, readMostly.WriteShare,
            totalSize, chosen.Count == 0 ? null : tablesBytes, Math.Round(totalSaved, 1), Math.Round(totalWrites, 1));
        return new Result(suggestions, drops, notes, summary);
    }

    /// <summary>A stable id: the same index on the same table always gets the same id.</summary>
    public static string SuggestionId(AdvisorTable t, IndexCandidate c)
    {
        var text = t.Ref.Id + "|" + string.Join(",", c.Keys.Select(k => k.Column + (k.Desc ? " desc" : ""))) + "|" + string.Join(",", c.Includes);
        return "sg_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();
    }
}
