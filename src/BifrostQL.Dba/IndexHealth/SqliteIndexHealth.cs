using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.IndexHealth;

/// <summary>
/// SQLite index health (spec 1.4, 2b). Every b-tree page is read from the database file by
/// <see cref="SqliteBTreeReader"/> (the bundled SQLite has no <c>dbstat</c>): density is the
/// share of leaf and interior page bytes in use, and fragmentation the share of consecutive leaf
/// pages, in key order, whose page number goes backwards (the same "out of order" measure SQL
/// Server reports). Quick mode skips a file over <see cref="QuickPageLimit"/> pages. SQLite keeps no usage counters, so usage comes from
/// the plans of a recorded workload when there is one.
/// </summary>
public sealed class SqliteIndexHealth : IndexHealthBase<SqliteIndexHealth.Scope>
{
    public sealed record Scope(string Schema, string? Table, string? Index) : IndexHealthScope((string?)null);

    internal static readonly IndexHealthStyle HealthStyle = new(
        LightAction: null,
        HeavyAction: "reindex",
        TableAction: "vacuum",
        IndexActions: ["reindex", "analyze"],
        TableActions: ["vacuum", "reindex", "analyze"],
        FragmentationEstimated: false,
        WritesEstimated: false,
        HasSeeks: false,
        HasLookups: false,
        SupportsInclude: false,
        ScansLabel: "Times used");

    protected override IndexHealthStyle Style => HealthStyle;

    /// <summary>Above this many pages Quick mode reads no pages; Sampled and Detailed read them all.</summary>
    public const long QuickPageLimit = 25_000;

    public const string LargeFileSentence = "This file is large, so Quick mode reads no pages. Sampled reads every page for fragmentation and density.";
    public const string NoFileSentence = "This database has no file to read pages from (an in-memory or temporary database, or an encrypted file).";
    public const string WalSentence = "Pages still in the write-ahead log are not counted until the next checkpoint.";
    public const string ChangedSentence = "Some indexes changed while they were read and are left out. Scan again.";
    public const string NoUsageSentence =
        "SQLite keeps no usage counters. Record a workload on the Recording tab and index usage is read from the plans of what bifrostui ran.";
    public const string WorkloadUsageSentence = "Usage is counted from the plans of the recorded workload, not from the database.";

    /// <summary>The most recorded statements whose plans are read for usage.</summary>
    public const int MaxWorkloadStatements = 200;

    internal const string DatabasesSql = "SELECT name FROM pragma_database_list";

    // Schema-qualified catalog: the schema name is one PRAGMA database_list returned, escaped.
    private static string IndexesSql(string quotedSchema) => $"""
        SELECT m.name, il.name, il."unique", il.origin, il.partial, ix.seqno, ix.cid, ix.name, ix."desc", ix."key", idx.sql,
               lower(m.sql) LIKE '%without rowid%'
          FROM {quotedSchema}.sqlite_master m
          JOIN pragma_index_list(m.name, @s) il
          JOIN pragma_index_xinfo(il.name, @s) ix
          LEFT JOIN {quotedSchema}.sqlite_master idx ON idx.type = 'index' AND idx.name = il.name
         WHERE m.type = 'table' AND m.name NOT LIKE 'sqlite\_%' ESCAPE '\'
           AND (@t IS NULL OR m.name = @t)
         ORDER BY m.name, il.name, ix.seqno
        """;

    private static string TablesSql(string quotedSchema) => $"""
        SELECT m.name, lower(m.sql) LIKE '%without rowid%',
               (SELECT group_concat(name, char(31)) FROM (SELECT p.name FROM pragma_table_info(m.name, @s) p WHERE p.pk > 0 ORDER BY p.pk)),
               (SELECT count(*) FROM pragma_table_info(m.name, @s) p WHERE p.pk > 0),
               (SELECT max(upper(p.type)) FROM pragma_table_info(m.name, @s) p WHERE p.pk > 0)
          FROM {quotedSchema}.sqlite_master m
         WHERE m.type = 'table' AND m.name NOT LIKE 'sqlite\_%' ESCAPE '\'
           AND (@t IS NULL OR m.name = @t)
         ORDER BY m.name
        """;

    private static string PageCountSql(string quotedSchema) => $"PRAGMA {quotedSchema}.page_count";

    internal const string FileSql = "SELECT file FROM pragma_database_list WHERE name = @s";

    private static string RootPagesSql(string quotedSchema) =>
        $"SELECT name, rootpage FROM {quotedSchema}.sqlite_master WHERE type IN ('table', 'index') AND rootpage > 0";

    protected override async Task<Scope> ResolveScopeAsync(DbaSession session, DbaNodeId? id, CancellationToken ct)
    {
        var schema = id is not null && id.TryName('s', out var s) ? s : "main";
        string? table = id is not null && id.TryName('t', out var t) ? t : null;
        string? index = id is not null && id.TryName('i', out var i) ? i : null;
        if (index is not null && table is null)
            throw DbaNodeRefCodec.Invalid();

        await using var conn = await session.OpenAsync(ct);
        var schemas = new List<string>();
        await using (var cmd = session.Command(conn, DatabasesSql))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
                schemas.Add(r.GetString(0));
        }
        if (!schemas.Contains(schema, StringComparer.Ordinal))
            throw id is null ? new InvalidOperationException("SQLite has no main database.") : Missing(id);
        if (table is not null)
        {
            var quoted = session.Dialect.EscapeIdentifier(schema);
            await using var cmd = session.Command(conn,
                $"SELECT count(*) FROM {quoted}.sqlite_master WHERE type = 'table' AND name = @t AND (@i IS NULL OR EXISTS (SELECT 1 FROM {quoted}.sqlite_master WHERE type = 'index' AND tbl_name = @t AND name = @i))");
            Text(cmd, "@t", table);
            Text(cmd, "@i", index);
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture) == 0)
                throw Missing(id!);
        }
        return new Scope(schema, table, index);
    }

    protected override async Task<IReadOnlyList<IndexInfo>> IndexesAsync(DbaSession session, DbConnection conn, Scope scope, CancellationToken ct)
    {
        var quoted = session.Dialect.EscapeIdentifier(scope.Schema);
        var tables = new List<(string Name, bool WithoutRowid, List<string> Pk, string? RowidAlias)>();
        await using (var cmd = session.Command(conn, TablesSql(quoted)))
        {
            Text(cmd, "@s", scope.Schema);
            Text(cmd, "@t", scope.Table);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var withoutRowid = GetBool(r, 1);
                var pk = (GetString(r, 2) ?? "").Split('\u001f', StringSplitOptions.RemoveEmptyEntries).ToList();
                var alias = !withoutRowid && GetLong(r, 3) == 1 && GetString(r, 4) == "INTEGER" ? pk[0] : null;
                tables.Add((r.GetString(0), withoutRowid, pk, alias));
            }
        }

        var list = new List<IndexInfo>();
        foreach (var table in tables)
        {
            if (scope.Index is not null)
                break;
            var key = table.WithoutRowid ? table.Pk : [table.RowidAlias ?? "rowid"];
            list.Add(new IndexInfo(
                TableRef(scope.Schema, table.Name), TableRef(scope.Schema, table.Name), scope.Schema, table.Name, table.Name, "TABLE",
                key.Select(k => new IndexKeyColumn(k)).ToList(), [], [], null,
                Unique: true, Primary: true, ConstraintBacking: true, CoversAllColumns: true, Comparable: true, IsTable: true));
        }

        var entries = new List<(string Table, string Index, bool Unique, string Origin, bool Partial, long Cid, string? Column, bool Desc, bool Key, string? Sql)>();
        await using (var cmd = session.Command(conn, IndexesSql(quoted)))
        {
            Text(cmd, "@s", scope.Schema);
            Text(cmd, "@t", scope.Table);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                entries.Add((r.GetString(0), r.GetString(1), GetBool(r, 2), r.GetString(3), GetBool(r, 4),
                    GetLong(r, 6) ?? 0, GetString(r, 7), GetBool(r, 8), GetBool(r, 9), GetString(r, 10)));
            }
        }
        foreach (var index in entries.GroupBy(e => (e.Table, e.Index)))
        {
            if (scope.Index is not null && !string.Equals(index.Key.Index, scope.Index, StringComparison.Ordinal))
                continue;
            var table = tables.FirstOrDefault(t => t.Name == index.Key.Table);
            var first = index.First();
            var keys = index.Where(e => e.Key).Select(e => new IndexKeyColumn(e.Column ?? "(expression)", e.Desc)).ToList();
            var aux = index.Where(e => !e.Key).Select(e => e.Column ?? table.RowidAlias ?? "rowid").ToList();
            var origin = first.Origin;
            list.Add(new IndexInfo(
                IndexRef(scope.Schema, index.Key.Table, index.Key.Index), TableRef(scope.Schema, index.Key.Table),
                scope.Schema, index.Key.Table, index.Key.Index, "INDEX",
                keys, [], aux,
                first.Partial ? PartialFilter(first.Sql) : null,
                Unique: first.Unique,
                Primary: origin == "pk",
                ConstraintBacking: origin is "pk" or "u",
                CoversAllColumns: origin == "pk" && table.WithoutRowid,
                Comparable: index.Where(e => e.Key).All(e => e.Column is not null)));
        }
        return list;
    }

    /// <summary>The predicate of a partial index: the text after the last top-level WHERE of its CREATE INDEX.</summary>
    internal static string? PartialFilter(string? createIndexSql)
    {
        if (string.IsNullOrEmpty(createIndexSql))
            return null;
        var depth = 0;
        var at = -1;
        for (var i = 0; i < createIndexSql.Length; i++)
        {
            var c = createIndexSql[i];
            if (c == '(') depth++;
            else if (c == ')') depth--;
            else if (depth == 0 && i + 5 <= createIndexSql.Length
                     && string.Compare(createIndexSql, i, "WHERE", 0, 5, StringComparison.OrdinalIgnoreCase) == 0
                     && (i == 0 || !char.IsLetterOrDigit(createIndexSql[i - 1]))
                     && (i + 5 == createIndexSql.Length || !char.IsLetterOrDigit(createIndexSql[i + 5])))
                at = i + 5;
        }
        return at < 0 ? null : IndexOverlap.NormalizeFilter(createIndexSql[at..]);
    }

    private static DbaNodeRef TableRef(string schema, string table) =>
        DbaNodeRefCodec.For(BifrostDbProvider.Sqlite).Name('s', schema).Name('t', table).Ref(DbaNodeKinds.Table);

    private static DbaNodeRef IndexRef(string schema, string table, string index) =>
        DbaNodeRefCodec.For(BifrostDbProvider.Sqlite).Name('s', schema).Name('t', table).Name('i', index).Ref(DbaNodeKinds.Index);

    protected override async Task<DbaSection<IReadOnlyList<IndexPhysical>>> PhysicalAsync(
        DbaSession session, DbConnection conn, Scope scope, IReadOnlyList<IndexInfo> indexes, DbaScanMode mode, CancellationToken ct)
    {
        var quoted = session.Dialect.EscapeIdentifier(scope.Schema);
        long pageCount;
        await using (var cmd = session.Command(conn, PageCountSql(quoted)))
            pageCount = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);

        var notes = new List<DbaUnavailable>();
        if (mode == DbaScanMode.Quick && pageCount > QuickPageLimit)
        {
            notes.Add(new DbaUnavailable(DbaReasonCode.NotApplicable, LargeFileSentence, null, DbaFeatures.IndexHealth));
            return DbaSection<IReadOnlyList<IndexPhysical>>.PartialOf([], notes);
        }

        string? file;
        await using (var cmd = session.Command(conn, FileSql))
        {
            Text(cmd, "@s", scope.Schema);
            file = await cmd.ExecuteScalarAsync(ct) as string;
        }
        using var reader = file is null ? null : await SqliteBTreeReader.TryOpenAsync(file, ct);
        if (reader is null)
            return DbaSection<IReadOnlyList<IndexPhysical>>.Missing(
                new DbaUnavailable(DbaReasonCode.NotApplicable, NoFileSentence, null, DbaFeatures.IndexHealth));

        string? journal;
        await using (var cmd = session.Command(conn, $"PRAGMA {quoted}.journal_mode"))
            journal = await cmd.ExecuteScalarAsync(ct) as string;
        if (string.Equals(journal, "wal", StringComparison.OrdinalIgnoreCase) && new FileInfo(file + "-wal") is { Exists: true, Length: > 32 })
            notes.Add(new DbaUnavailable(DbaReasonCode.NotApplicable, WalSentence, null, DbaFeatures.IndexHealth));

        var byName = indexes.ToDictionary(i => i.Name, StringComparer.Ordinal);
        var roots = new List<(string Name, long Root)>();
        await using (var cmd = session.Command(conn, RootPagesSql(quoted)))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                var name = r.GetString(0);
                if (byName.ContainsKey(name))
                    roots.Add((name, r.GetInt64(1)));
            }
        }

        var rows = new List<IndexPhysical>();
        foreach (var (name, root) in roots)
        {
            var m = new PageMeasure();
            try
            {
                await reader.WalkAsync(root, m, ct);
            }
            catch (InvalidDataException)
            {
                // A page changed under the walk (a writer between checkpoints) or the file is damaged: skip this tree.
                if (!notes.Any(n => n.Sentence == ChangedSentence))
                    notes.Add(new DbaUnavailable(DbaReasonCode.NotApplicable, ChangedSentence, null, DbaFeatures.IndexHealth));
                continue;
            }
            var index = byName[name];
            rows.Add(new IndexPhysical(index, index.Ref, null, m.Bytes, m.Pages, m.FragmentationPct,
                m.Measured > 0 ? 100.0 * m.Used / m.Measured : null, null, "measured"));
        }
        rows.Sort((a, b) => (b.Pages ?? 0).CompareTo(a.Pages ?? 0));
        return DbaSection<IReadOnlyList<IndexPhysical>>.PartialOf(rows, notes);
    }

    /// <summary>One b-tree's pages, in key order (<see cref="SqliteBTreeReader"/>).</summary>
    internal sealed class PageMeasure
    {
        public long Pages;
        public long Bytes;
        public long Used;
        public long Measured;
        private long _leaves;
        private long _outOfOrder;
        private long _previousLeaf = -1;
        private bool _pageLevel;

        public void Add(long pageNo, string pageType, long unused, long pageSize)
        {
            _pageLevel = true;
            Pages++;
            Bytes += pageSize;
            if (pageType == "overflow")
                return;
            Measured += pageSize;
            Used += pageSize - unused;
            if (pageType != "leaf")
                return;
            if (_previousLeaf >= 0 && pageNo < _previousLeaf)
                _outOfOrder++;
            _previousLeaf = pageNo;
            _leaves++;
        }

        /// <summary>Out-of-order leaf transitions over all transitions; null in aggregate mode.</summary>
        public double? FragmentationPct => !_pageLevel ? null : _leaves < 2 ? 0 : 100.0 * _outOfOrder / (_leaves - 1);
    }

    protected override async Task<DbaSection<UsageResult>> UsageAsync(
        DbaSession session, DbConnection conn, Scope scope, IReadOnlyList<IndexInfo> indexes, CancellationToken ct)
    {
        var workload = await session.Workload.GetWorkloadAsync(session, null, false, ct);
        if (workload.Data is not { Count: > 0 } statements)
            return DbaSection<UsageResult>.Missing(DbaUnavailable.NotApplicable(DbaFeatures.IndexUsage, NoUsageSentence));

        var uses = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var statement in statements.OrderByDescending(s => s.Executions).Take(MaxWorkloadStatements))
        {
            var plan = await session.Plans.GetPlanAsync(session, statement.Text, ct);
            if (plan.Data is null)
                continue;
            foreach (var name in WorkloadIndexUsage.IndexesIn(plan.Data))
                uses[name] = uses.GetValueOrDefault(name) + statement.Executions;
        }
        var rows = indexes.Where(i => !i.IsTable)
            .Select(i => new IndexUsage(i, null, uses.GetValueOrDefault(i.Name), null, null, null))
            .OrderBy(u => u.Reads)
            .ToList();
        return DbaSection<UsageResult>.PartialOf(new UsageResult(rows, null),
            [new DbaUnavailable(DbaReasonCode.NotApplicable, WorkloadUsageSentence, null, DbaFeatures.IndexUsage)]);
    }
}

/// <summary>The indexes a normalized plan reads, by name.</summary>
public static class WorkloadIndexUsage
{
    public static IReadOnlySet<string> IndexesIn(DbaPlan plan)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<DbaPlanNode>();
        stack.Push(plan.Root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node.Object?.Index is { Length: > 0 } index)
                names.Add(index);
            foreach (var child in node.Children)
                stack.Push(child);
        }
        return names;
    }
}
