using System.Data.Common;
using System.Globalization;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Advisor;

/// <summary>Level-1 input from the engine itself: ready patterns (SQL Server's missing-index DMVs), statements to analyze (MySQL digests, pg_stat_statements), notes.</summary>
public sealed record EngineAdvice(
    IReadOnlyList<AccessPattern> Patterns,
    IReadOnlyList<DbaWorkloadStatement> Statements,
    IReadOnlyList<string> Notes,
    DbaUnavailable? Unavailable = null)
{
    public static EngineAdvice None(DbaUnavailable? why = null, params string[] notes) => new([], [], notes, why);
}

/// <summary>
/// The index advisor every engine shares (spec 2f): reads the catalog for the scope, gathers the
/// input for the level, turns statements into access patterns, and hands them to
/// <see cref="CoveringAdvisor"/>. Level 1 is the engine's own advice; level 2 one candidate per
/// statement family of the workload; level 3 the consolidated covering set with the read/write
/// trade-off. The workload is the recording (<see cref="DbaSession.Workload"/>, slice D) or the top
/// queries; without either it falls back to the engine's statement statistics through
/// <see cref="IDbaQueryStats"/> (slice C) and then the engine's own list, saying so in the section.
/// Plans (<see cref="DbaSession.Plans"/>) add the engine's cost and confirm a table access.
/// </summary>
public abstract class IndexAdvisorSource : IDbaIndexAdvisorSource
{
    /// <summary>Statement families one analysis reads at most (heaviest first).</summary>
    public const int MaxStatements = 300;

    /// <summary>Statements whose plan is asked for at most (each plan is a round trip).</summary>
    public const int MaxPlans = 40;

    public const string FallbackSentence = "No recorded workload was available, so this advice uses the server's own statement statistics.";
    public const string NoInputSentence = "There is no workload to analyze yet. Record one (Recording tab) or run the statements you care about, then analyze again.";

    protected abstract IAdvisorCatalog Catalog { get; }

    /// <summary>The top-queries source this engine's query statistics answer (cache, statements, digest, recording).</summary>
    protected abstract string TopQuerySource { get; }

    /// <summary>The engine's own advice for level 1, and its statement list as the last-resort workload.</summary>
    protected abstract Task<EngineAdvice> EngineAdviceAsync(DbaSession session, DbConnection conn, IReadOnlyList<AdvisorTable> tables, bool level1, CancellationToken ct);

    public async Task<DbaSection<DbaIndexSuggestions>> SuggestAsync(DbaSession session, DbaIndexSuggestionsRequest request, CancellationToken ct)
    {
        var rules = IndexEngineRules.For(session.Engine, session.Capabilities.MajorVersion);
        var partial = new List<DbaUnavailable>();
        if (session.Capabilities.Features.TryGetValue(DbaFeatures.Advisor, out var feature))
            partial.AddRange(feature.Partial);
        var notes = new List<string>();

        IReadOnlyList<AdvisorTable> tables;
        EngineAdvice engine;
        string database;
        await using (var conn = await session.OpenAsync(ct))
        {
            tables = await Catalog.TablesAsync(session, conn, request.Scope, ct);
            if (tables.Count == 0)
                return DbaSection<DbaIndexSuggestions>.PartialOf(Empty(["No tables to analyze in this scope."]), partial);
            if (tables.Count > AdvisorCatalogs.MaxTables)
            {
                tables = tables.Take(AdvisorCatalogs.MaxTables).ToList();
                notes.Add($"Only the first {AdvisorCatalogs.MaxTables} tables were analyzed; choose a schema or a table to narrow the scope.");
            }
            engine = await EngineAdviceAsync(session, conn, tables, request.Level != 2, ct);
            database = conn.Database;
        }
        notes.AddRange(engine.Notes);

        IReadOnlyList<DbaWorkloadStatement> statements;
        if (request.Level == 1)
        {
            if (engine.Unavailable is { } why && engine.Patterns.Count == 0 && engine.Statements.Count == 0)
                return notes.Count > 0
                    ? DbaSection<DbaIndexSuggestions>.PartialOf(Empty(notes), [.. partial, why])
                    : DbaSection<DbaIndexSuggestions>.Missing(why);
            statements = engine.Statements;
        }
        else
        {
            var (workload, missing) = await WorkloadAsync(session, request, engine, partial, ct);
            if (workload is null)
                return DbaSection<DbaIndexSuggestions>.Missing(missing!);
            statements = workload;
        }

        var ranHere = statements.Where(s => RanIn(s, session.Engine, database, tables)).ToList();
        if (statements.Count - ranHere.Count is > 0 and var elsewhere)
            notes.Add($"{elsewhere} statement{(elsewhere == 1 ? "" : "s")} ran in another database on this server and {(elsewhere == 1 ? "was" : "were")} skipped.");

        // Level 3 consolidates the engine's own measured suggestions with the workload's.
        var fromStatements = new List<AccessPattern>();
        var unmatched = await PatternsAsync(session, ranHere, tables, null, fromStatements, ct);
        var patterns = FoldEngineAdvice(request.Level != 2 ? engine.Patterns : [], fromStatements);
        if (unmatched > 0)
            notes.Add($"{unmatched} statement{(unmatched == 1 ? "" : "s")} touched no table in this scope and {(unmatched == 1 ? "was" : "were")} skipped.");

        var readMostly = CoveringAdvisor.ReadMostly(request.ReadMostly, patterns, session.Capabilities.CanWriteDdl == DbaWriteAbility.No);
        var served = 0;
        var candidates = new List<IndexCandidate>();
        foreach (var p in patterns.Where(p => !p.IsWrite))
        {
            var c = CoveringAdvisor.Candidate(p, rules, out var already);
            if (already) served++;
            if (c is null) continue;
            // One candidate per distinct index: identical proposals pool their statement families.
            var same = candidates.FindIndex(x => ReferenceEquals(x.Table, c.Table) && x.Keys.SequenceEqual(c.Keys) && x.Includes.SequenceEqual(c.Includes));
            if (same >= 0)
                candidates[same] = candidates[same] with { Patterns = [.. candidates[same].Patterns, .. c.Patterns] };
            else
                candidates.Add(c);
        }

        IReadOnlyList<IndexCandidate> chosen = candidates;
        if (request.Level == 3)
        {
            chosen = candidates.GroupBy(c => c.Table)
                .SelectMany(g => CoveringAdvisor.Consolidate(g.ToList(), rules, readMostly.On, CoveringAdvisor.WritesOn(g.Key, patterns), notes))
                .ToList();
        }
        if (patterns.Count == 0 && notes.Count == 0)
            notes.Add(request.Level == 1 ? "The engine has no index suggestions for this scope right now." : NoInputSentence);
        else if (chosen.Count == 0 && patterns.Count > 0)
            notes.Add(served > 0
                ? "Every statement that could use an index already has one that serves it about as well."
                : "None of the statements filters, joins or sorts in a way an index can serve.");

        var result = CoveringAdvisor.Finish(request.Level, chosen, patterns, rules, readMostly, served, notes);
        DbaSuggestionStore.Remember(session.ConnectionKey, result.Suggestions, readMostly.On);

        // A cancelled or failed CREATE INDEX CONCURRENTLY leaves an INVALID index: never used, always maintained.
        var drops = result.DropCandidates.ToList();
        foreach (var ix in tables.SelectMany(t => t.Indexes).Where(i => i.Invalid && drops.All(d => d.Index != i.Ref)))
            drops.Add(new DbaDropCandidate(ix.Ref, ix.Name, "invalid", null));
        return DbaSection<DbaIndexSuggestions>.PartialOf(
            new DbaIndexSuggestions(result.Suggestions, drops, result.Notes, result.Summary), partial);
    }

    /// <summary>
    /// Whether a statement ran in the analyzed database. The server's statement statistics hold every
    /// database's statements, and a copy of this one has the same table names. On MySQL a schema is a
    /// database, so the tables in scope name it; a SQLite connection reads one file. A statement the
    /// engine names no database for counts as this one's.
    /// </summary>
    private static bool RanIn(DbaWorkloadStatement s, BifrostDbProvider engine, string database, IReadOnlyList<AdvisorTable> tables) =>
        string.IsNullOrEmpty(s.Database) || engine switch
        {
            BifrostDbProvider.Sqlite => true,
            BifrostDbProvider.MySql => tables.Any(t => string.Equals(t.Schema, s.Database, StringComparison.OrdinalIgnoreCase)),
            BifrostDbProvider.PostgreSql => string.Equals(s.Database, database, StringComparison.Ordinal),
            _ => string.Equals(s.Database, database, StringComparison.OrdinalIgnoreCase),
        };

    private static DbaIndexSuggestions Empty(IReadOnlyList<string> notes) => new([], [], notes, null);

    /// <summary>
    /// The statements for levels 2 and 3: the recording when one is named (its absence is the
    /// answer), else the top queries through the workload seam, then the engine's statement
    /// statistics through the query-stats seam, then the engine's own list.
    /// </summary>
    private async Task<(IReadOnlyList<DbaWorkloadStatement>? Statements, DbaUnavailable? Missing)> WorkloadAsync(
        DbaSession session, DbaIndexSuggestionsRequest request, EngineAdvice engine, List<DbaUnavailable> partial, CancellationToken ct)
    {
        var fromRecording = request.RecordingId is not null;
        var workload = await session.Workload.GetWorkloadAsync(session, request.RecordingId, !fromRecording || request.TopQueries, ct);
        if (workload.Data is { } data)
        {
            partial.AddRange(workload.Partial);
            return (data, null);
        }
        if (fromRecording)
            return (null, workload.Unavailable);

        var fallback = WorkloadReason(workload.Unavailable, FallbackSentence);
        var top = await TopQueriesAsync(session, ct);
        if (top.Count > 0)
        {
            partial.Add(fallback);
            return (top, null);
        }
        if (engine.Statements.Count > 0 || (request.Level == 3 && engine.Patterns.Count > 0))
        {
            partial.Add(fallback);
            return (engine.Statements, null);
        }
        return (null, WorkloadReason(workload.Unavailable, NoInputSentence));
    }

    /// <summary>
    /// The advisor's reason when the workload seam had nothing. The card's heading comes from the
    /// code and its body from the sentence, so they must tell one story: a real cause (a missing
    /// extension, a permission) keeps its own sentence and remedy, with <paramref name="sentence"/>
    /// after it; with no real cause the code is "not applicable" and the sentence is ours alone.
    /// </summary>
    internal static DbaUnavailable WorkloadReason(DbaUnavailable? why, string sentence) =>
        why is { Code: not (DbaReasonCode.NotApplicable or DbaReasonCode.NotImplemented) }
            ? new DbaUnavailable(why.Code, $"{why.Sentence} {sentence}", why.Remedy, DbaFeatures.Advisor)
            : new DbaUnavailable(DbaReasonCode.NotApplicable, sentence, null, DbaFeatures.Advisor);

    private async Task<IReadOnlyList<DbaWorkloadStatement>> TopQueriesAsync(DbaSession session, CancellationToken ct)
    {
        DbaSection<DbaTopQueries> top;
        try
        {
            top = await session.Provider.QueryStats.TopQueriesAsync(session,
                new DbaTopQueriesRequest(TopQuerySource, "reads", false, null, DbaTopQueriesRequest.MaxLimit, null), ct);
        }
        catch (Exception ex) when (ex is DbException or ArgumentException or BifrostExecutionError)
        {
            BifrostErrorSink.Handled(nameof(IndexAdvisorSource), "top queries were not available to the advisor", ex);
            return [];
        }
        if (top.Data is not { } rows)
            return [];
        var result = new List<DbaWorkloadStatement>();
        foreach (var row in rows.Rows)
        {
            var text = row.TextPreview;
            if (result.Count < 30 && text.EndsWith('…'))
            {
                try
                {
                    var detail = await session.Provider.QueryStats.QueryDetailAsync(session, new DbaQueryDetailRequest(row.QueryRef), ct);
                    if (detail.Data?.Text is { Length: > 0 } full) text = full;
                }
                catch (Exception ex) when (ex is DbException or ArgumentException or BifrostExecutionError)
                {
                    BifrostErrorSink.Handled(nameof(IndexAdvisorSource), "a query's full text was not available to the advisor", ex);
                }
            }
            var executions = Number(row.Values, "executions") ?? 1;
            result.Add(new DbaWorkloadStatement(row.QueryRef, text, (long)executions, (long)(Number(row.Values, "duration") ?? 0),
                (long?)Number(row.Values, "reads"), row.Database));
        }
        return result;
    }

    private static double? Number(IReadOnlyDictionary<string, object?> values, string key) =>
        values.TryGetValue(key, out var v) && v is not null
            ? v switch
            {
                System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Number } e => e.GetDouble(),
                IConvertible c when v is not string => c.ToDouble(CultureInfo.InvariantCulture),
                _ => null,
            }
            : null;

    /// <summary>
    /// Analyzes each statement into access patterns; asks for a plan of the heaviest reads to
    /// confirm the table and take the engine's cost; plan-reported missing indexes become engine
    /// patterns. Returns how many statements touched no table in scope.
    /// </summary>
    private static async Task<int> PatternsAsync(
        DbaSession session, IReadOnlyList<DbaWorkloadStatement> statements, IReadOnlyList<AdvisorTable> tables,
        string? forcedBasis, List<AccessPattern> patterns, CancellationToken ct)
    {
        var unmatched = 0;
        var plansLeft = MaxPlans;
        var plansWork = true;
        foreach (var s in statements.OrderByDescending(s => s.LogicalReads ?? s.TotalDurationUs).ThenByDescending(s => s.Executions).Take(MaxStatements))
        {
            var accesses = SqlAccessAnalyzer.Analyze(s.Text, tables, session.Engine);
            if (accesses.Count == 0)
            {
                unmatched++;
                continue;
            }
            var executions = Math.Max(1, s.Executions);
            var firstOfStatement = patterns.Count;
            DbaPlan? plan = null;
            var isRead = accesses.All(a => !a.IsWriteTarget);
            if (plansWork && isRead && plansLeft-- > 0)
                (plan, plansWork) = await PlanAsync(session, s.Text, ct);

            foreach (var a in accesses)
            {
                if (a.IsWriteTarget)
                    patterns.Add(new AccessPattern(a.Table, [], [], [], a.Referenced, false, executions, s.Fingerprint, "heuristic", null, IsWrite: true));
                if (a.IsWriteTarget && a.Equality.Count == 0 && a.Range.Count == 0)
                    continue;
                var confirmed = plan is not null && Touches(plan.Root, a.Table);
                var basis = forcedBasis ?? (confirmed ? "workload" : "heuristic");
                double? cost = confirmed ? plan!.Root.EstimatedSubtreeCost : null;
                // What the engine measured (MySQL statement history): rows examined per run is only this
                // table's when the statement reads one table; "no index used" holds for each table it read.
                double? examined = accesses.Count == 1 && s.RowsExamined is { } rows && s.SampledExecutions > 0 ? rows / (double)s.SampledExecutions : null;
                patterns.Add(new AccessPattern(a.Table, a.Equality, a.Range, a.Order, a.Referenced, a.SelectsAll, executions, s.Fingerprint, basis, cost,
                    RowsExaminedPerRun: examined, NoIndexUsed: s.NoIndexUsed == true && !a.IsWriteTarget));
            }
            if (plan is not null)
            {
                foreach (var hint in plan.MissingIndexes)
                {
                    var table = tables.FirstOrDefault(t => hint.Table.Table is { } hintTable && Same(t.Name, hintTable) && (hint.Table.Schema is null || Same(t.Schema, hint.Table.Schema)));
                    if (table is null) continue;
                    var eq = hint.EqualityColumns.Select(Unquote).Where(c => table.Column(c) is not null).Select(c => table.Column(c)!.Name).ToList();
                    var range = hint.InequalityColumns.Select(Unquote).Where(c => table.Column(c) is not null).Select(c => table.Column(c)!.Name).ToList();
                    var include = hint.IncludeColumns.Select(Unquote).Where(c => table.Column(c) is not null).Select(c => table.Column(c)!.Name);
                    if (eq.Count + range.Count == 0) continue;
                    var hinted = eq.Concat(range).Concat(include).ToHashSet(StringComparer.Ordinal);
                    // The statement's own read of that table seeks on the same columns: the engine
                    // confirms that need, so it is one pattern that keeps every column the statement
                    // reads. A second, engine-only pattern made a second suggestion for the same
                    // need without the columns the statement selects (SQL Server often leaves them
                    // out of the hint), and that key-only one could rank first.
                    var own = OwnRead(patterns, firstOfStatement, table, eq.Concat(range));
                    if (own >= 0)
                    {
                        var p = patterns[own];
                        patterns[own] = p with
                        {
                            Referenced = p.Referenced.Union(hinted, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal),
                            Basis = "engine",
                            CostBefore = p.CostBefore ?? plan.Root.EstimatedSubtreeCost,
                        };
                        continue;
                    }
                    patterns.Add(new AccessPattern(table, eq, range, [], hinted, false,
                        executions, s.Fingerprint, "engine", plan.Root.EstimatedSubtreeCost));
                }
            }
        }
        return unmatched;
    }

    /// <summary>
    /// Joins the engine's own advice (SQL Server's missing-index DMVs) to the statements' patterns.
    /// A DMV entry that seeks exactly the columns a statement's read of the same table seeks is the
    /// engine's record of that statement's need, not a second need: it folds into the statement's
    /// pattern (which gains the hinted columns and the engine basis) instead of standing beside it,
    /// where the same executions were counted twice and drew a second index for one statement.
    /// </summary>
    internal static List<AccessPattern> FoldEngineAdvice(IReadOnlyList<AccessPattern> engineAdvice, IReadOnlyList<AccessPattern> fromStatements)
    {
        var statements = fromStatements.ToList();
        var result = new List<AccessPattern>();
        foreach (var e in engineAdvice)
        {
            var own = OwnRead(statements, 0, e.Table, e.Equality.Concat(e.Range));
            if (own < 0)
            {
                result.Add(e);
                continue;
            }
            var p = statements[own];
            statements[own] = p with
            {
                Referenced = p.Referenced.Union(e.Referenced, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal),
                Basis = "engine",
                CostBefore = p.CostBefore ?? e.CostBefore,
            };
        }
        result.AddRange(statements);
        return result;
    }

    /// <summary>
    /// The index of this statement's read pattern on <paramref name="table"/> whose seek columns
    /// (equality and range) are exactly <paramref name="seek"/>; -1 when there is none.
    /// </summary>
    private static int OwnRead(List<AccessPattern> patterns, int from, AdvisorTable table, IEnumerable<string> seek)
    {
        var wanted = seek.ToHashSet(StringComparer.Ordinal);
        for (var i = from; i < patterns.Count; i++)
        {
            var p = patterns[i];
            if (!p.IsWrite && (ReferenceEquals(p.Table, table) || (Same(p.Table.Name, table.Name) && Same(p.Table.Schema, table.Schema))) && wanted.SetEquals(p.Equality.Concat(p.Range)))
                return i;
        }
        return -1;
    }

    private static async Task<(DbaPlan? Plan, bool KeepAsking)> PlanAsync(DbaSession session, string statement, CancellationToken ct)
    {
        try
        {
            var section = await session.Plans.GetPlanAsync(session, statement, ct);
            if (section.Data is { } plan) return (plan, true);
            // Not implemented, no permission, no showplan: the next statement will not fare better.
            return (null, section.Unavailable?.Code is not (DbaReasonCode.NotImplemented or DbaReasonCode.Permission or DbaReasonCode.NotApplicable or DbaReasonCode.ExtensionMissing));
        }
        catch (Exception ex) when (ex is DbException or ArgumentException or BifrostExecutionError or FormatException)
        {
            // A parameterized digest ($1, ?, @p0) often cannot be explained as text: advice falls back to the text.
            return (null, true);
        }
    }

    private static bool Touches(DbaPlanNode node, AdvisorTable table) =>
        (node.Object?.Table is { } t && Same(Unquote(t), table.Name)) || node.Children.Any(c => Touches(c, table));

    private static bool Same(string a, string b) => string.Equals(Unquote(a), b, StringComparison.OrdinalIgnoreCase);

    private static string Unquote(string name) => name.Trim().Trim('[', ']', '"', '`');
}
