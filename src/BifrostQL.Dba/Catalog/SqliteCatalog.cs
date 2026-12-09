using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;
using static BifrostQL.Dba.Catalog.DbaCatalogKit;

namespace BifrostQL.Dba.Catalog;

/// <summary>
/// SQLite (spec 1.4, 2a): connection → database files (main, temp, attached) → tables → indexes.
/// Sizes come from the <c>dbstat</c> virtual table when the build has it (reserved = pages, used =
/// pages minus their unused bytes), else from <see cref="SqliteBtreeSizes"/>, which walks the
/// database file the same way. Row counts are
/// <c>sqlite_stat1</c> estimates (after ANALYZE). A schema name only ever enters SQL text as a
/// name <c>pragma_database_list</c> returned, quoted by the dialect; tables and indexes are
/// parameters.
/// </summary>
public sealed class SqliteCatalog : IDbaCatalog
{
    private const BifrostDbProvider Engine = BifrostDbProvider.Sqlite;
    private const char S = 's', T = 't', I = 'i';

    /// <summary>The largest table data btree the tree counts exactly when there is no estimate.</summary>
    internal const long SmallTableBytes = 4L * 1024 * 1024;

    public const string NoStatsSentence = "Row estimates need ANALYZE; Count gives an exact number.";
    public const string NoDbStatSentence = "Object sizes need the dbstat table or a database file this host can read; file totals still show.";

    private static readonly DbaColumnSpec[] DatabaseColumns = [ColReserved, ColUsed, ColFree];
    private static readonly DbaColumnSpec[] TableColumns = [ColRowsEstimated, ColReserved, ColUsed, ColData, ColIndex];
    private static readonly DbaColumnSpec[] IndexColumns = [ColRowsEstimated, ColReserved, ColUsed];

    public async Task<DbaSection<DbaTreePage>> TreeChildrenAsync(DbaSession session, DbaTreeChildrenRequest request, CancellationToken ct)
    {
        if (request.Parent is null)
            return DbaSection<DbaTreePage>.Ok(Page([await ServerNodeAsync(session, ct)], request, DatabaseColumns));

        var id = DbaNodeRefCodec.Parse(request.Parent, Engine);
        await using var conn = await session.OpenAsync(ct);
        var missing = new List<DbaUnavailable>();
        switch (request.Parent.Kind)
        {
            case DbaNodeKinds.Server:
                return Section(Page(await DatabasesAsync(session, conn, request, ct), request, DatabaseColumns), missing);
            case DbaNodeKinds.Database:
            {
                var schema = await ResolveSchemaAsync(session, conn, request.Parent, id, ct);
                return Section(Page(await TablesAsync(session, conn, schema, request, missing, ct), request, TableColumns), missing);
            }
            case DbaNodeKinds.Table:
            {
                var schema = await ResolveSchemaAsync(session, conn, request.Parent, id, ct);
                var table = await ResolveObjectAsync(session, conn, schema, "table", id.Name(T), request.Parent, ct);
                return Section(Page(await IndexesAsync(session, conn, schema, table, request, missing, ct), request, IndexColumns), missing);
            }
            default:
                throw Unsupported();
        }
    }

    private static async Task<DbaNode> ServerNodeAsync(DbaSession session, CancellationToken ct)
    {
        await using var conn = await session.OpenAsync(ct);
        var file = await FirstAsync(session, conn, "SELECT file FROM pragma_database_list WHERE name = 'main'", null, r => r.Str(0), ct);
        var name = string.IsNullOrEmpty(file) ? "SQLite (in memory)" : Path.GetFileName(file);
        return Node(new DbaNodeRef(DbaNodeKinds.Server, DbaNodeRefCodec.For(Engine).Build()), name, true, new DbaNodeMetrics(), ["sqlite " + session.Capabilities.Version]);
    }

    private static async Task<List<DbaNode>> DatabasesAsync(DbaSession session, DbConnection conn, DbaTreeChildrenRequest request, CancellationToken ct)
    {
        var dbs = await ReadAsync(session, conn,
            "SELECT name, file FROM pragma_database_list ORDER BY seq LIMIT @lim OFFSET @off",
            cmd => Paging(cmd, request), r => (Name: r.StrOr(0, ""), File: r.Str(1)), ct);
        var nodes = new List<DbaNode>(dbs.Count);
        foreach (var db in dbs)
        {
            var pages = await PagesAsync(session, conn, db.Name, ct);
            nodes.Add(Node(
                DbaNodeRefCodec.For(Engine).Name(S, db.Name).Ref(DbaNodeKinds.Database),
                db.Name,
                pages.Tables > 0,
                new DbaNodeMetrics(
                    ReservedBytes: pages.PageCount * pages.PageSize,
                    UsedBytes: (pages.PageCount - pages.Freelist) * pages.PageSize,
                    FreeBytes: pages.Freelist * pages.PageSize),
                Badges((db.Name == "main", "current"), (string.IsNullOrEmpty(db.File), "in-memory"))));
        }
        return nodes;
    }

    private sealed record Pages(long PageSize, long PageCount, long Freelist, long Tables, string? JournalMode, string? AutoVacuum);

    private static async Task<Pages> PagesAsync(DbaSession session, DbConnection conn, string schema, CancellationToken ct)
    {
        var q = session.Dialect.EscapeIdentifier(schema);
        async Task<string?> Pragma(string name) =>
            await FirstAsync(session, conn, $"PRAGMA {q}.{name}", null, r => r.Str(0), ct);
        var pageSize = long.Parse(await Pragma("page_size") ?? "0", System.Globalization.CultureInfo.InvariantCulture);
        var pageCount = long.Parse(await Pragma("page_count") ?? "0", System.Globalization.CultureInfo.InvariantCulture);
        var freelist = long.Parse(await Pragma("freelist_count") ?? "0", System.Globalization.CultureInfo.InvariantCulture);
        var journal = await Pragma("journal_mode");
        var autoVacuum = await Pragma("auto_vacuum") switch { "1" => "full", "2" => "incremental", "0" => "none", var v => v };
        var tables = await FirstAsync(session, conn,
            $"SELECT COUNT(*) FROM {q}.sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite\\_%' ESCAPE '\\'", null, r => r.LongOr(0, 0), ct);
        return new Pages(pageSize, pageCount, freelist, tables, journal, autoVacuum);
    }

    /// <summary>
    /// Where a call's per-btree sizes come from: the <c>dbstat</c> virtual table, or (a build
    /// without it, such as the bundled <c>e_sqlite3</c>) a read-only walk of the database file
    /// handed to the query as a JSON parameter. With neither (an in-memory database, a file over
    /// <see cref="SqliteBtreeSizes.MaxFileBytes"/>) the sizes are empty and the level says why.
    /// </summary>
    private sealed record SizeSource(string Cte, string? Json)
    {
        public void Bind(DbCommand cmd) => DbaSession.Param(cmd, "@sz", Json);
    }

    private const string DbStatCte = "sz AS (SELECT name, SUM(pgsize) AS reserved, SUM(pgsize - unused) AS used FROM dbstat(@s) GROUP BY name)";
    private const string JsonCte = "sz AS (SELECT json_extract(j.value, '$.n') AS name, json_extract(j.value, '$.r') AS reserved, json_extract(j.value, '$.u') AS used FROM json_each(@sz) j)";
    private const string EmptyCte = "sz AS (SELECT NULL AS name, NULL AS reserved, NULL AS used WHERE 0)";

    private static async Task<SizeSource> SizesAsync(DbaSession session, DbConnection conn, string schema, List<DbaUnavailable> missing, CancellationToken ct)
    {
        if (session.Capabilities.Has(DbaCapabilityFlags.DbStat))
            return new SizeSource(DbStatCte, null);
        var q = session.Dialect.EscapeIdentifier(schema);
        var file = await FirstAsync(session, conn, "SELECT file FROM pragma_database_list WHERE name = @s",
            cmd => DbaSession.Param(cmd, "@s", schema), r => r.Str(0), ct);
        var roots = await ReadAsync(session, conn, $"SELECT name, rootpage FROM {q}.sqlite_master WHERE rootpage > 0", null,
            r => (Name: r.StrOr(0, ""), Root: r.LongOr(1, 0)), ct);
        var sizes = await SqliteBtreeSizes.MeasureAsync(file, roots.Select(r => r.Root).ToList(), ct);
        if (sizes is null)
        {
            missing.Add(new DbaUnavailable(DbaReasonCode.BuildOption, NoDbStatSentence, null, DbaFeatures.Space));
            return new SizeSource(EmptyCte, null);
        }
        var json = System.Text.Json.JsonSerializer.Serialize(roots
            .Where(r => sizes.ContainsKey(r.Root))
            .Select(r => new SizeRow(r.Name, sizes[r.Root].Reserved, sizes[r.Root].Used)));
        return new SizeSource(JsonCte, json);
    }

    private sealed record SizeRow(
        [property: System.Text.Json.Serialization.JsonPropertyName("n")] string Name,
        [property: System.Text.Json.Serialization.JsonPropertyName("r")] long Reserved,
        [property: System.Text.Json.Serialization.JsonPropertyName("u")] long Used);

    private static async Task<bool> HasStat1Async(DbaSession session, DbConnection conn, string q, CancellationToken ct) =>
        await FirstAsync(session, conn, $"SELECT 1 FROM {q}.sqlite_master WHERE type = 'table' AND name = 'sqlite_stat1'", null, r => true, ct);

    private static async Task<List<DbaNode>> TablesAsync(DbaSession session, DbConnection conn, string schema, DbaTreeChildrenRequest request, List<DbaUnavailable> missing, CancellationToken ct, string? only = null)
    {
        var q = session.Dialect.EscapeIdentifier(schema);
        var stat1 = await HasStat1Async(session, conn, q, ct);
        var sizes = await SizesAsync(session, conn, schema, missing, ct);
        var rows = stat1 ? $"(SELECT MAX(CAST(s1.stat AS INTEGER)) FROM {q}.sqlite_stat1 s1 WHERE s1.tbl = m.name)" : "NULL";
        var sql = $"""
            WITH {sizes.Cte},
            objs AS (SELECT o.tbl_name, o.type, o.name, sz.reserved, sz.used FROM {q}.sqlite_master o LEFT JOIN sz ON sz.name = o.name WHERE o.type IN ('table', 'index'))
            SELECT m.name,
                   {rows},
                   (SELECT SUM(reserved) FROM objs WHERE objs.tbl_name = m.name) AS total_reserved,
                   (SELECT SUM(used) FROM objs WHERE objs.tbl_name = m.name),
                   (SELECT SUM(used) FROM objs WHERE objs.tbl_name = m.name AND objs.type = 'table'),
                   (SELECT SUM(used) FROM objs WHERE objs.tbl_name = m.name AND objs.type = 'index'),
                   (SELECT COUNT(*) FROM {q}.sqlite_master i WHERE i.type = 'index' AND i.tbl_name = m.name),
                   m.sql LIKE '%WITHOUT ROWID%'
              FROM {q}.sqlite_master m
             WHERE m.type = 'table' AND m.name NOT LIKE 'sqlite\_%' ESCAPE '\' AND (@only IS NULL OR m.name = @only)
             ORDER BY total_reserved DESC, m.name
             LIMIT @lim OFFSET @off
            """;
        var nodes = await ReadAsync(session, conn, sql, cmd =>
        {
            DbaSession.Param(cmd, "@s", schema);
            DbaSession.Param(cmd, "@only", only);
            sizes.Bind(cmd);
            Paging(cmd, request);
        }, r => Node(
            DbaNodeRefCodec.For(Engine).Name(S, schema).Name(T, r.StrOr(0, "")).Ref(DbaNodeKinds.Table),
            r.StrOr(0, ""),
            r.LongOr(6, 0) > 0,
            new DbaNodeMetrics(
                Rows: r.Long(1), RowsEstimated: true,
                ReservedBytes: r.Long(2), UsedBytes: r.Long(3), DataBytes: r.Long(4), IndexBytes: r.Long(5) ?? (r.Long(4) is null ? null : 0)),
            Badges((r.Bool(7), "without-rowid"), (stat1 && r.Long(1) is null, "never-analyzed"))), ct);
        return await CountSmallTablesAsync(session, conn, q, nodes, missing, ct);
    }

    /// <summary>
    /// Tables with no estimate whose btree is at most <see cref="SmallTableBytes"/> get an exact
    /// count (a quick scan of a few pages); the rest keep no number and the level says ANALYZE
    /// would give one. The table name comes from the catalog row and is quoted by the dialect.
    /// </summary>
    private static async Task<List<DbaNode>> CountSmallTablesAsync(DbaSession session, DbConnection conn, string q, List<DbaNode> nodes, List<DbaUnavailable> missing, CancellationToken ct)
    {
        var anyUnknown = false;
        for (var i = 0; i < nodes.Count; i++)
        {
            var m = nodes[i].Metrics;
            if (m.Rows is not null)
                continue;
            if (m.DataBytes is not { } bytes || bytes > SmallTableBytes)
            {
                anyUnknown = true;
                continue;
            }
            var count = await FirstAsync(session, conn, $"SELECT COUNT(*) FROM {q}.{session.Dialect.EscapeIdentifier(nodes[i].Name)}", null, r => r.Long(0), ct);
            if (count is null)
                anyUnknown = true;
            else
                nodes[i] = nodes[i] with { Metrics = m with { Rows = count, RowsEstimated = false } };
        }
        if (anyUnknown)
            missing.Add(new DbaUnavailable(DbaReasonCode.FeatureOff, NoStatsSentence, "ANALYZE;", DbaFeatures.Tree));
        return nodes;
    }

    private static async Task<List<DbaNode>> IndexesAsync(DbaSession session, DbConnection conn, string schema, string table, DbaTreeChildrenRequest request, List<DbaUnavailable> missing, CancellationToken ct)
    {
        var q = session.Dialect.EscapeIdentifier(schema);
        var stat1 = await HasStat1Async(session, conn, q, ct);
        var sizes = await SizesAsync(session, conn, schema, missing, ct);
        var rows = stat1 ? $"(SELECT MAX(CAST(s1.stat AS INTEGER)) FROM {q}.sqlite_stat1 s1 WHERE s1.tbl = m.tbl_name AND s1.idx = m.name)" : "NULL";
        var sql = $"""
            WITH {sizes.Cte}
            SELECT m.name, {rows}, sz.reserved, sz.used, il."unique", il.origin, il.partial, m.sql IS NULL
              FROM {q}.sqlite_master m
              LEFT JOIN pragma_index_list(@t, @s) il ON il.name = m.name
              LEFT JOIN sz ON sz.name = m.name
             WHERE m.type = 'index' AND m.tbl_name = @t
             ORDER BY m.name
             LIMIT @lim OFFSET @off
            """;
        return await ReadAsync(session, conn, sql, cmd =>
        {
            DbaSession.Param(cmd, "@s", schema);
            DbaSession.Param(cmd, "@t", table);
            sizes.Bind(cmd);
            Paging(cmd, request);
        }, r => Node(
            DbaNodeRefCodec.For(Engine).Name(S, schema).Name(T, table).Name(I, r.StrOr(0, "")).Ref(DbaNodeKinds.Index),
            r.StrOr(0, ""),
            false,
            new DbaNodeMetrics(Rows: r.Long(1), RowsEstimated: true, ReservedBytes: r.Long(2), UsedBytes: r.Long(3)),
            Badges((r.Bool(4), "unique"), (r.Str(5) == "pk", "primary-key"), (r.Bool(6), "partial"), (r.Bool(7), "automatic"))), ct);
    }

    /// <summary>The schema named by the ref, as <c>pragma_database_list</c> returns it, or the lookup miss.</summary>
    private static async Task<string> ResolveSchemaAsync(DbaSession session, DbConnection conn, DbaNodeRef node, DbaNodeId id, CancellationToken ct)
    {
        var wanted = id.Name(S);
        var found = await FirstAsync(session, conn, "SELECT name FROM pragma_database_list WHERE name = @s",
            cmd => DbaSession.Param(cmd, "@s", wanted), r => r.Str(0), ct);
        return found ?? throw Gone(node, nameof(SqliteCatalog));
    }

    private static async Task<string> ResolveObjectAsync(DbaSession session, DbConnection conn, string schema, string type, string name, DbaNodeRef node, CancellationToken ct)
    {
        var q = session.Dialect.EscapeIdentifier(schema);
        var found = await FirstAsync(session, conn, $"SELECT name FROM {q}.sqlite_master WHERE type = @type AND name = @n",
            cmd =>
            {
                DbaSession.Param(cmd, "@type", type);
                DbaSession.Param(cmd, "@n", name);
            }, r => r.Str(0), ct);
        return found ?? throw Gone(node, nameof(SqliteCatalog));
    }

    public async Task<DbaSection<DbaNodeDetail>> NodeDetailAsync(DbaSession session, DbaNodeRequest request, CancellationToken ct)
    {
        var node = request.Node;
        var id = DbaNodeRefCodec.Parse(node, Engine);
        await using var conn = await session.OpenAsync(ct);
        switch (node.Kind)
        {
            case DbaNodeKinds.Server:
            {
                var options = await ReadAsync(session, conn, "SELECT compile_options FROM pragma_compile_options", null, r => r.StrOr(0, ""), ct);
                return DbaSection<DbaNodeDetail>.Ok(new DbaNodeDetail(
                [
                    Prop("Engine", "SQLite " + session.Capabilities.Version),
                    Prop("dbstat", session.Capabilities.Has(DbaCapabilityFlags.DbStat) ? "available" : "not built in"),
                    Prop("Compile options", string.Join(", ", options.Take(40))),
                ], null, null, DatabaseColumns));
            }
            case DbaNodeKinds.Database:
            {
                var schema = await ResolveSchemaAsync(session, conn, node, id, ct);
                var file = await FirstAsync(session, conn, "SELECT file FROM pragma_database_list WHERE name = @s",
                    cmd => DbaSession.Param(cmd, "@s", schema), r => r.Str(0), ct);
                var pages = await PagesAsync(session, conn, schema, ct);
                var props = new List<DbaProperty>
                {
                    Prop("File", string.IsNullOrEmpty(file) ? "(in memory)" : file),
                    Prop("Page size", pages.PageSize, DbaUnit.Bytes),
                    Prop("Pages", pages.PageCount, DbaUnit.Count),
                    Prop("File size", pages.PageCount * pages.PageSize, DbaUnit.Bytes),
                    Prop("Free pages", pages.Freelist, DbaUnit.Count),
                    Prop("Free space", pages.Freelist * pages.PageSize, DbaUnit.Bytes),
                    Prop("Journal mode", pages.JournalMode),
                    Prop("Auto-vacuum", pages.AutoVacuum),
                    Prop("Tables", pages.Tables, DbaUnit.Count),
                };
                // The path is the one pragma_database_list returned, never the client's.
                if (!string.IsNullOrEmpty(file) && File.Exists(file + "-wal"))
                    props.Add(Prop("WAL file", new FileInfo(file + "-wal").Length, DbaUnit.Bytes));
                return DbaSection<DbaNodeDetail>.Ok(new DbaNodeDetail(props, null, null, TableColumns));
            }
            case DbaNodeKinds.Table:
            {
                var schema = await ResolveSchemaAsync(session, conn, node, id, ct);
                var table = await ResolveObjectAsync(session, conn, schema, "table", id.Name(T), node, ct);
                var q = session.Dialect.EscapeIdentifier(schema);
                var sql = await FirstAsync(session, conn, $"SELECT sql FROM {q}.sqlite_master WHERE type = 'table' AND name = @t",
                    cmd => DbaSession.Param(cmd, "@t", table), r => r.Str(0), ct);
                var columns = await FirstAsync(session, conn, "SELECT COUNT(*) FROM pragma_table_xinfo(@t, @s)", cmd =>
                {
                    DbaSession.Param(cmd, "@t", table);
                    DbaSession.Param(cmd, "@s", schema);
                }, r => r.LongOr(0, 0), ct);
                var page = await TablesAsync(session, conn, schema, new DbaTreeChildrenRequest(null, 0, 1), [], ct, table);
                var m = page.FirstOrDefault()?.Metrics ?? new DbaNodeMetrics();
                return DbaSection<DbaNodeDetail>.Ok(new DbaNodeDetail(
                [
                    Prop("Database", schema),
                    Prop("Rows (estimate)", m.Rows, DbaUnit.Count),
                    Prop("Reserved", m.ReservedBytes, DbaUnit.Bytes),
                    Prop("Used", m.UsedBytes, DbaUnit.Bytes),
                    Prop("Table data", m.DataBytes, DbaUnit.Bytes),
                    Prop("Indexes", m.IndexBytes, DbaUnit.Bytes),
                    Prop("Columns", columns, DbaUnit.Count),
                    Prop("WITHOUT ROWID", sql?.Contains("WITHOUT ROWID", StringComparison.OrdinalIgnoreCase) ?? false),
                ], sql, new DbaTableName(schema, table), IndexColumns));
            }
            case DbaNodeKinds.Index:
            {
                var schema = await ResolveSchemaAsync(session, conn, node, id, ct);
                var index = await ResolveObjectAsync(session, conn, schema, "index", id.Name(I), node, ct);
                var q = session.Dialect.EscapeIdentifier(schema);
                var (table, sql) = await FirstAsync(session, conn, $"SELECT tbl_name, sql FROM {q}.sqlite_master WHERE type = 'index' AND name = @i",
                    cmd => DbaSession.Param(cmd, "@i", index), r => (r.StrOr(0, ""), r.Str(1)), ct);
                var cols = await ReadAsync(session, conn, "SELECT name, \"desc\", key FROM pragma_index_xinfo(@i, @s) ORDER BY seqno", cmd =>
                {
                    DbaSession.Param(cmd, "@i", index);
                    DbaSession.Param(cmd, "@s", schema);
                }, r => (Name: r.Str(0) ?? "(rowid)", Desc: r.Bool(1), Key: r.Bool(2)), ct);
                return DbaSection<DbaNodeDetail>.Ok(new DbaNodeDetail(
                [
                    Prop("Table", table),
                    Prop("Key columns", string.Join(", ", cols.Where(c => c.Key).Select(c => c.Desc ? c.Name + " DESC" : c.Name))),
                    Prop("Also stored", string.Join(", ", cols.Where(c => !c.Key).Select(c => c.Name))),
                    Prop("Created by", sql is null ? "a constraint (automatic index)" : "CREATE INDEX"),
                ], sql, null, []));
            }
            default:
                throw Unsupported();
        }
    }

    public async Task<DbaSection<DbaExactCountResponse>> ExactCountAsync(DbaSession session, DbaNodeRequest request, CancellationToken ct)
    {
        if (request.Node.Kind != DbaNodeKinds.Table)
            throw new ArgumentException(NotATableMessage);
        var id = DbaNodeRefCodec.Parse(request.Node, Engine);
        await using var conn = await session.OpenAsync(ct);
        var schema = await ResolveSchemaAsync(session, conn, request.Node, id, ct);
        var table = await ResolveObjectAsync(session, conn, schema, "table", id.Name(T), request.Node, ct);
        var d = session.Dialect;
        return await CountAsync(session, conn, $"SELECT COUNT(*) FROM {d.EscapeIdentifier(schema)}.{d.EscapeIdentifier(table)}", null, ct);
    }

    public async Task<DbaSection<DbaSpace>> SpaceAsync(DbaSession session, DbaSpaceRequest request, CancellationToken ct)
    {
        await using var conn = await session.OpenAsync(ct);
        string schema;
        string? onlyTable = null;
        if (request.Root is null)
        {
            schema = "main";
        }
        else
        {
            var id = DbaNodeRefCodec.Parse(request.Root, Engine);
            schema = await ResolveSchemaAsync(session, conn, request.Root, id, ct);
            if (request.Root.Kind == DbaNodeKinds.Table)
                onlyTable = await ResolveObjectAsync(session, conn, schema, "table", id.Name(T), request.Root, ct);
            else if (request.Root.Kind != DbaNodeKinds.Database)
                throw Unsupported();
        }

        var missing = new List<DbaUnavailable>();
        var sizes = await SizesAsync(session, conn, schema, missing, ct);
        if (sizes.Json is null && sizes.Cte != DbStatCte)
            return DbaSection<DbaSpace>.Missing(missing[0]);

        var q = session.Dialect.EscapeIdentifier(schema);
        var dbRef = DbaNodeRefCodec.For(Engine).Name(S, schema).Ref(DbaNodeKinds.Database);
        var builder = onlyTable is null
            ? new DbaSpaceBuilder(schema, DbaSpaceKinds.Database, dbRef)
            : new DbaSpaceBuilder(onlyTable, DbaSpaceKinds.Table, DbaNodeRefCodec.For(Engine).Name(S, schema).Name(T, onlyTable).Ref(DbaNodeKinds.Table));
        var leaves = await ReadAsync(session, conn, $"""
            WITH {sizes.Cte}
            SELECT o.tbl_name, o.type, o.name, sz.reserved, sz.used
              FROM sz
              JOIN {q}.sqlite_master o ON o.name = sz.name
             WHERE o.type IN ('table', 'index') AND o.tbl_name NOT LIKE 'sqlite\_%' ESCAPE '\'
               AND (@t IS NULL OR o.tbl_name = @t)
             ORDER BY sz.reserved DESC
             LIMIT @cap
            """, cmd =>
        {
            DbaSession.Param(cmd, "@s", schema);
            DbaSession.Param(cmd, "@t", onlyTable);
            sizes.Bind(cmd);
            DbaSession.Param(cmd, "@cap", DbaSpaceKinds.MaxLeaves + 1);
        }, r => (Table: r.StrOr(0, ""), Type: r.StrOr(1, ""), Name: r.StrOr(2, ""), Reserved: r.LongOr(3, 0), Used: r.LongOr(4, 0)), ct);

        if (leaves.Count > DbaSpaceKinds.MaxLeaves)
        {
            leaves.RemoveAt(leaves.Count - 1);
            missing.Add(DbaSpaceKinds.Truncated(DbaFeatures.Space));
        }
        foreach (var leaf in leaves)
        {
            var tableRef = DbaNodeRefCodec.For(Engine).Name(S, schema).Name(T, leaf.Table).Ref(DbaNodeKinds.Table);
            var step = leaf.Type == "table"
                ? new DbaSpaceStep("table data", DbaSpaceKinds.Data, null)
                : new DbaSpaceStep(leaf.Name, DbaSpaceKinds.Index, DbaNodeRefCodec.For(Engine).Name(S, schema).Name(T, leaf.Table).Name(I, leaf.Name).Ref(DbaNodeKinds.Index));
            DbaSpaceStep[] path = onlyTable is null ? [new(leaf.Table, DbaSpaceKinds.Table, tableRef), step] : [step];
            builder.Add(path, leaf.Reserved, leaf.Used);
        }
        if (onlyTable is null)
        {
            var pages = await PagesAsync(session, conn, schema, ct);
            if (pages.Freelist > 0)
                builder.Add([new DbaSpaceStep("free pages", DbaSpaceKinds.Free, null)], pages.Freelist * pages.PageSize, 0);
        }
        return DbaSection<DbaSpace>.PartialOf(new DbaSpace(builder.Build(request.Depth)), missing);
    }
}
