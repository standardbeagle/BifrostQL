using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;
using static BifrostQL.Dba.Catalog.DbaCatalogKit;

namespace BifrostQL.Dba.Catalog;

/// <summary>
/// MySQL 8 (spec 1.3, 2a): server → {databases (schemas) | shared InnoDB tablespaces} → tables →
/// {indexes, partitions}. Rows are <c>TABLES.TABLE_ROWS</c> estimates; table sizes are
/// DATA_LENGTH / INDEX_LENGTH / DATA_FREE (the session sets <c>information_schema_stats_expiry =
/// 0</c>, so they are current); per-index sizes come from <c>mysql.innodb_index_stats</c> when the
/// login may read it. A table's own file-per-table tablespace shows in its detail. Names are
/// parameters everywhere except the exact count, which quotes the catalog's names.
/// </summary>
public sealed class MySqlCatalog : IDbaCatalog
{
    private const BifrostDbProvider Engine = BifrostDbProvider.MySql;
    private const char S = 's', T = 't', I = 'i', P = 'p', F = 'f';

    public const string IndexSizesSentence = "Per-index sizes need SELECT on mysql.innodb_index_stats; table totals still show.";
    public const string TablespacesSentence = "Tablespaces and files need the PROCESS privilege.";

    private static readonly DbaColumnSpec[] DatabaseColumns = [ColRowsEstimated, ColReserved, ColUsed, ColFree];
    private static readonly DbaColumnSpec[] TableColumns = [ColRowsEstimated, ColReserved, ColData, ColIndex, ColFree];
    private static readonly DbaColumnSpec[] IndexColumns = [ColRowsEstimated, ColReserved, ColData, ColIndex, ColFree];

    private const string ServerSql = """
        SELECT VERSION(), @@version_comment,
               (SELECT SUM(DATA_LENGTH + INDEX_LENGTH + DATA_FREE) FROM information_schema.TABLES WHERE TABLE_TYPE = 'BASE TABLE')
        """;

    private const string SystemSchemas = "('information_schema', 'performance_schema', 'sys')";

    private const string DatabasesSql = $"""
        SELECT s.SCHEMA_NAME,
               SUM(t.DATA_LENGTH + t.INDEX_LENGTH + t.DATA_FREE), SUM(t.DATA_LENGTH + t.INDEX_LENGTH), SUM(t.TABLE_ROWS), SUM(t.DATA_FREE),
               COUNT(t.TABLE_NAME), s.SCHEMA_NAME = DATABASE()
          FROM information_schema.SCHEMATA s
          LEFT JOIN information_schema.TABLES t ON t.TABLE_SCHEMA = s.SCHEMA_NAME AND t.TABLE_TYPE = 'BASE TABLE'
         WHERE s.SCHEMA_NAME NOT IN {SystemSchemas} AND (@s IS NULL OR s.SCHEMA_NAME = @s)
         GROUP BY s.SCHEMA_NAME
         ORDER BY s.SCHEMA_NAME = DATABASE() DESC, s.SCHEMA_NAME
         LIMIT @lim OFFSET @off
        """;

    private const string DatabaseCountSql = $"SELECT COUNT(*) FROM information_schema.SCHEMATA WHERE SCHEMA_NAME NOT IN {SystemSchemas}";

    private const string TablespacesSql = """
        SELECT NAME, SPACE_TYPE, FILE_SIZE, ALLOCATED_SIZE
          FROM information_schema.INNODB_TABLESPACES
         WHERE SPACE_TYPE <> 'Single' AND (@f IS NULL OR NAME = @f)
         ORDER BY NAME
         LIMIT @lim OFFSET @off
        """;

    private const string TablesSql = """
        SELECT t.TABLE_NAME, t.TABLE_ROWS, t.DATA_LENGTH, t.INDEX_LENGTH, t.DATA_FREE, t.ENGINE, t.CREATE_OPTIONS,
               (SELECT COUNT(DISTINCT st.INDEX_NAME) FROM information_schema.STATISTICS st WHERE st.TABLE_SCHEMA = t.TABLE_SCHEMA AND st.TABLE_NAME = t.TABLE_NAME)
          FROM information_schema.TABLES t
         WHERE t.TABLE_SCHEMA = @s AND t.TABLE_TYPE = 'BASE TABLE' AND (@t IS NULL OR t.TABLE_NAME = @t)
         ORDER BY t.DATA_LENGTH + t.INDEX_LENGTH + t.DATA_FREE DESC, t.TABLE_NAME
         LIMIT @lim OFFSET @off
        """;

    private const string IndexesSql = """
        SELECT st.INDEX_NAME, MIN(st.NON_UNIQUE), MAX(st.INDEX_TYPE), MAX(st.IS_VISIBLE), MAX(st.CARDINALITY),
               GROUP_CONCAT(COALESCE(st.COLUMN_NAME, CONCAT('(', st.EXPRESSION, ')')) ORDER BY st.SEQ_IN_INDEX SEPARATOR ', ')
          FROM information_schema.STATISTICS st
         WHERE st.TABLE_SCHEMA = @s AND st.TABLE_NAME = @t AND (@i IS NULL OR st.INDEX_NAME = @i)
         GROUP BY st.INDEX_NAME
         ORDER BY st.INDEX_NAME = 'PRIMARY' DESC, st.INDEX_NAME
         LIMIT @lim OFFSET @off
        """;

    private const string IndexCountSql =
        "SELECT COUNT(DISTINCT INDEX_NAME) FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = @s AND TABLE_NAME = @t";

    // A partitioned table's index stats rows are named <table>#p#<partition> (any case of P).
    private const string IndexSizesSql = """
        SELECT index_name, SUM(stat_value) * @@innodb_page_size
          FROM mysql.innodb_index_stats
         WHERE database_name = @s AND stat_name = 'size'
           AND (table_name = @t OR LOWER(LEFT(table_name, CHAR_LENGTH(@t) + 3)) = LOWER(CONCAT(@t, '#p#')))
         GROUP BY index_name
        """;

    private const string IndexUsageSql = """
        SELECT INDEX_NAME, COUNT_READ FROM performance_schema.table_io_waits_summary_by_index_usage
         WHERE OBJECT_SCHEMA = @s AND OBJECT_NAME = @t AND INDEX_NAME IS NOT NULL
        """;

    private const string PartitionsSql = """
        SELECT PARTITION_NAME, SUBPARTITION_NAME, PARTITION_METHOD, PARTITION_DESCRIPTION, TABLE_ROWS, DATA_LENGTH, INDEX_LENGTH, DATA_FREE,
               PARTITION_EXPRESSION, PARTITION_COMMENT
          FROM information_schema.PARTITIONS
         WHERE TABLE_SCHEMA = @s AND TABLE_NAME = @t AND PARTITION_NAME IS NOT NULL AND (@p IS NULL OR PARTITION_NAME = @p)
         ORDER BY PARTITION_ORDINAL_POSITION, SUBPARTITION_ORDINAL_POSITION
         LIMIT @lim OFFSET @off
        """;

    // ---- tree --------------------------------------------------------------------------

    public async Task<DbaSection<DbaTreePage>> TreeChildrenAsync(DbaSession session, DbaTreeChildrenRequest request, CancellationToken ct)
    {
        var missing = new List<DbaUnavailable>();
        await using var conn = await session.OpenAsync(ct);
        if (request.Parent is null)
        {
            var server = await FirstAsync(session, conn, ServerSql, null, r => (Version: r.StrOr(0, ""), Comment: r.Str(1), Total: r.Long(2)), ct);
            return DbaSection<DbaTreePage>.Ok(Page(
                [Node(new DbaNodeRef(DbaNodeKinds.Server, DbaNodeRefCodec.For(Engine).Build()), "MySQL " + server.Version, true,
                    new DbaNodeMetrics(ReservedBytes: server.Total), server.Comment is null ? null : [server.Comment])],
                request, DatabaseColumns));
        }

        var parent = request.Parent;
        var id = DbaNodeRefCodec.Parse(parent, Engine);
        switch (parent.Kind)
        {
            case DbaNodeKinds.Server:
            {
                var nodes = await DatabasesAsync(session, conn, null, request, ct);
                if (nodes.Count <= request.Limit)
                {
                    // Shared tablespaces after the databases, on the page where the databases run out.
                    var dbCount = await FirstAsync(session, conn, DatabaseCountSql, null, r => r.LongOr(0, 0), ct);
                    var off = (int)Math.Max(0, request.Offset - dbCount);
                    var room = request.Limit - nodes.Count;
                    var spaces = await TryReadAsync(session, conn, TablespacesSql, cmd =>
                    {
                        DbaSession.Param(cmd, "@f", null);
                        DbaSession.Param(cmd, "@off", off);
                        DbaSession.Param(cmd, "@lim", Math.Max(1, room) + 1);
                    }, TablespaceNode, missing, TablespacesSentence, "GRANT PROCESS ON *.* TO <your login>;", ct);
                    if (spaces is not null)
                        nodes.AddRange(room <= 0 ? spaces.Take(1) : spaces);
                }
                return Section(Page(nodes, request, DatabaseColumns), missing);
            }
            case DbaNodeKinds.Database:
            {
                var schema = await ResolveSchemaAsync(session, conn, parent, id.Name(S), ct);
                var tables = await TablesAsync(session, conn, schema, null, request, ct);
                return Section(Page(tables, request, TableColumns), missing);
            }
            case DbaNodeKinds.Table:
            {
                var (schema, table, partitioned) = await ResolveTableAsync(session, conn, parent, id, ct);
                var indexes = await IndexesAsync(session, conn, schema, table, null, request, missing, ct);
                var nodes = new List<DbaNode>(indexes);
                if (partitioned && indexes.Count <= request.Limit)
                {
                    var indexCount = await FirstAsync(session, conn, IndexCountSql, cmd =>
                    {
                        DbaSession.Param(cmd, "@s", schema);
                        DbaSession.Param(cmd, "@t", table);
                    }, r => r.LongOr(0, 0), ct);
                    var room = request.Limit - indexes.Count;
                    var parts = await PartitionsAsync(session, conn, schema, table, null,
                        new DbaTreeChildrenRequest(parent, (int)Math.Max(0, request.Offset - indexCount), Math.Max(1, room)), ct);
                    nodes.AddRange(room <= 0 ? parts.Take(1) : parts);
                }
                return Section(Page(nodes, request, IndexColumns), missing);
            }
            default:
                throw Unsupported();
        }
    }

    private static DbaNode TablespaceNode(Row r) => Node(
        DbaNodeRefCodec.For(Engine).Name(F, r.StrOr(0, "")).Ref(DbaNodeKinds.Tablespace),
        r.StrOr(0, ""), false,
        new DbaNodeMetrics(ReservedBytes: r.Long(2), UsedBytes: r.Long(3)),
        r.Str(1) is { } type ? [type.ToLowerInvariant()] : null);

    private static Task<List<DbaNode>> DatabasesAsync(DbaSession session, DbConnection conn, string? only, DbaTreeChildrenRequest request, CancellationToken ct) =>
        ReadAsync(session, conn, DatabasesSql, cmd =>
        {
            DbaSession.Param(cmd, "@s", only);
            Paging(cmd, request);
        }, r => Node(
            DbaNodeRefCodec.For(Engine).Name(S, r.StrOr(0, "")).Ref(DbaNodeKinds.Database),
            r.StrOr(0, ""), r.LongOr(5, 0) > 0,
            new DbaNodeMetrics(Rows: r.Long(3), RowsEstimated: true, ReservedBytes: r.Long(1), UsedBytes: r.Long(2), FreeBytes: r.Long(4)),
            Badges((r.Bool(6), "current"), (r.Str(0) == "mysql", "system"))), ct);

    private static Task<List<DbaNode>> TablesAsync(DbaSession session, DbConnection conn, string schema, string? only, DbaTreeChildrenRequest request, CancellationToken ct) =>
        ReadAsync(session, conn, TablesSql, cmd =>
        {
            DbaSession.Param(cmd, "@s", schema);
            DbaSession.Param(cmd, "@t", only);
            Paging(cmd, request);
        }, r =>
        {
            var data = r.Long(2);
            var index = r.Long(3);
            var free = r.Long(4);
            var options = r.Str(6) ?? "";
            var engine = r.Str(5);
            return Node(
                DbaNodeRefCodec.For(Engine).Name(S, schema).Name(T, r.StrOr(0, "")).Ref(DbaNodeKinds.Table),
                r.StrOr(0, ""), r.LongOr(7, 0) > 0 || options.Contains("partitioned", StringComparison.OrdinalIgnoreCase),
                new DbaNodeMetrics(Rows: r.Long(1), RowsEstimated: true, ReservedBytes: (data ?? 0) + (index ?? 0) + (free ?? 0),
                    UsedBytes: (data ?? 0) + (index ?? 0), DataBytes: data, IndexBytes: index, FreeBytes: free),
                Badges((options.Contains("partitioned", StringComparison.OrdinalIgnoreCase), "partitioned"),
                    (engine is not null && !engine.Equals("InnoDB", StringComparison.OrdinalIgnoreCase), engine?.ToLowerInvariant() ?? "")));
        }, ct);

    private static async Task<List<DbaNode>> IndexesAsync(DbaSession session, DbConnection conn, string schema, string table, string? only,
        DbaTreeChildrenRequest request, List<DbaUnavailable> missing, CancellationToken ct)
    {
        void Bind(DbCommand cmd)
        {
            DbaSession.Param(cmd, "@s", schema);
            DbaSession.Param(cmd, "@t", table);
        }
        var sizes = (await TryReadAsync(session, conn, IndexSizesSql, Bind, r => (Name: r.StrOr(0, ""), Bytes: r.LongOr(1, 0)),
            missing, IndexSizesSentence, "GRANT SELECT ON mysql.innodb_index_stats TO <your login>;", ct))
            ?.ToDictionary(x => x.Name, x => x.Bytes, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, long>? reads = null;
        if (session.Capabilities.Has(DbaCapabilityFlags.PerformanceSchema))
            reads = (await TryReadAsync(session, conn, IndexUsageSql, Bind, r => (Name: r.StrOr(0, ""), Reads: r.LongOr(1, 0)),
                missing, "Index usage needs SELECT on performance_schema.", null, ct))
                ?.ToDictionary(x => x.Name, x => x.Reads, StringComparer.OrdinalIgnoreCase);
        return await ReadAsync(session, conn, IndexesSql, cmd =>
        {
            Bind(cmd);
            DbaSession.Param(cmd, "@i", only);
            Paging(cmd, request);
        }, r =>
        {
            var name = r.StrOr(0, "");
            var primary = name == "PRIMARY";
            var unique = r.LongOr(1, 1) == 0;
            long? bytes = sizes is not null && sizes.TryGetValue(name, out var b) ? b : null;
            var unused = reads is not null && !primary && !unique && (!reads.TryGetValue(name, out var n) || n == 0);
            return Node(
                DbaNodeRefCodec.For(Engine).Name(S, schema).Name(T, table).Name(I, name).Ref(DbaNodeKinds.Index),
                name, false,
                new DbaNodeMetrics(Rows: r.Long(4), RowsEstimated: true, ReservedBytes: bytes, UsedBytes: bytes),
                Badges((primary, "clustered"), (primary, "primary-key"), (unique && !primary, "unique"),
                    (r.Str(3) == "NO", "invisible"), (r.Str(2) is { } type && type != "BTREE", r.Str(2)?.ToLowerInvariant() ?? ""), (unused, "unused")));
        }, ct);
    }

    private static Task<List<DbaNode>> PartitionsAsync(DbaSession session, DbConnection conn, string schema, string table, string? only, DbaTreeChildrenRequest request, CancellationToken ct) =>
        ReadAsync(session, conn, PartitionsSql, cmd =>
        {
            DbaSession.Param(cmd, "@s", schema);
            DbaSession.Param(cmd, "@t", table);
            DbaSession.Param(cmd, "@p", only);
            Paging(cmd, request);
        }, r =>
        {
            var name = r.StrOr(0, "");
            var data = r.Long(5);
            var index = r.Long(6);
            var free = r.Long(7);
            return Node(
                DbaNodeRefCodec.For(Engine).Name(S, schema).Name(T, table).Name(P, name).Ref(DbaNodeKinds.Partition),
                PartitionName(name, r.Str(2), r.Str(3)), false,
                new DbaNodeMetrics(Rows: r.Long(4), RowsEstimated: true, ReservedBytes: (data ?? 0) + (index ?? 0) + (free ?? 0),
                    UsedBytes: (data ?? 0) + (index ?? 0), DataBytes: data, IndexBytes: index, FreeBytes: free),
                r.Str(1) is { } sub ? ["subpartition " + sub] : null);
        }, ct);

    /// <summary>"p1 · &lt; 1000" (RANGE), "p2 · in (3, 4)" (LIST), "p3" (HASH, KEY).</summary>
    internal static string PartitionName(string name, string? method, string? description)
    {
        if (string.IsNullOrEmpty(description))
            return name;
        if (method?.StartsWith("RANGE", StringComparison.OrdinalIgnoreCase) == true)
            return description.Equals("MAXVALUE", StringComparison.OrdinalIgnoreCase) ? $"{name} · the rest" : $"{name} · < {description}";
        if (method?.StartsWith("LIST", StringComparison.OrdinalIgnoreCase) == true)
            return $"{name} · in ({description})";
        return name;
    }

    private static async Task<string> ResolveSchemaAsync(DbaSession session, DbConnection conn, DbaNodeRef node, string schema, CancellationToken ct) =>
        await FirstAsync(session, conn, "SELECT SCHEMA_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = @s",
            cmd => DbaSession.Param(cmd, "@s", schema), r => r.Str(0), ct) ?? throw Gone(node, nameof(MySqlCatalog));

    private static async Task<(string Schema, string Table, bool Partitioned)> ResolveTableAsync(DbaSession session, DbConnection conn, DbaNodeRef node, DbaNodeId id, CancellationToken ct)
    {
        var row = await FirstAsync(session, conn,
            "SELECT TABLE_SCHEMA, TABLE_NAME, CREATE_OPTIONS FROM information_schema.TABLES WHERE TABLE_SCHEMA = @s AND TABLE_NAME = @t AND TABLE_TYPE = 'BASE TABLE'",
            cmd =>
            {
                DbaSession.Param(cmd, "@s", id.Name(S));
                DbaSession.Param(cmd, "@t", id.Name(T));
            }, r => (r.StrOr(0, ""), r.StrOr(1, ""), (r.Str(2) ?? "").Contains("partitioned", StringComparison.OrdinalIgnoreCase)), ct);
        return row.Item1 is null or "" ? throw Gone(node, nameof(MySqlCatalog)) : row;
    }

    // ---- node detail -------------------------------------------------------------------

    public async Task<DbaSection<DbaNodeDetail>> NodeDetailAsync(DbaSession session, DbaNodeRequest request, CancellationToken ct)
    {
        var node = request.Node;
        var id = DbaNodeRefCodec.Parse(node, Engine);
        var missing = new List<DbaUnavailable>();
        await using var conn = await session.OpenAsync(ct);
        switch (node.Kind)
        {
            case DbaNodeKinds.Server:
            {
                var props = await FirstAsync(session, conn, """
                    SELECT VERSION(), @@version_comment, @@innodb_page_size, @@innodb_buffer_pool_size, @@innodb_file_per_table, @@performance_schema,
                           @@datadir, @@max_connections, @@read_only
                    """, null, r => new List<DbaProperty>
                {
                    Prop("Version", r.Str(0)), Prop("Distribution", r.Str(1)), Prop("InnoDB page size", r.Long(2), DbaUnit.Bytes),
                    Prop("Buffer pool", r.Long(3), DbaUnit.Bytes), Prop("File per table", r.Bool(4)), Prop("performance_schema", r.Bool(5) ? "on" : "off"),
                    Prop("Data directory", r.Str(6)), Prop("Max connections", r.Long(7), DbaUnit.Count), Prop("Read-only", r.Bool(8)),
                }, ct) ?? [];
                var uptime = await TryReadAsync(session, conn, "SELECT VARIABLE_VALUE FROM performance_schema.global_status WHERE VARIABLE_NAME = 'Uptime'", null,
                    r => r.Long(0), missing, "Uptime needs performance_schema.", null, ct);
                if (uptime is { Count: > 0 } && uptime[0] is { } secs)
                    props.Add(Prop("Started", Iso(DateTime.UtcNow.AddSeconds(-secs)), DbaUnit.Time));
                return DbaSection<DbaNodeDetail>.PartialOf(new DbaNodeDetail(props, null, null, DatabaseColumns), Distinct(missing));
            }
            case DbaNodeKinds.Tablespace:
            {
                var name = id.Name(F);
                var spaces = await TryReadAsync(session, conn, TablespacesSql, cmd =>
                {
                    DbaSession.Param(cmd, "@f", name);
                    DbaSession.Param(cmd, "@off", 0);
                    DbaSession.Param(cmd, "@lim", 1);
                }, r => (Type: r.Str(1), Size: r.Long(2), Allocated: r.Long(3)), missing, TablespacesSentence, "GRANT PROCESS ON *.* TO <your login>;", ct);
                if (spaces is null)
                    return DbaSection<DbaNodeDetail>.Missing(missing[0]);
                if (spaces.Count == 0)
                    throw Gone(node, nameof(MySqlCatalog));
                var props = new List<DbaProperty>
                {
                    Prop("Tablespace", name), Prop("Type", spaces[0].Type?.ToLowerInvariant()), Prop("File size", spaces[0].Size, DbaUnit.Bytes),
                    Prop("Allocated", spaces[0].Allocated, DbaUnit.Bytes),
                };
                var files = await TryReadAsync(session, conn, """
                    SELECT FILE_NAME, TOTAL_EXTENTS * EXTENT_SIZE, FREE_EXTENTS * EXTENT_SIZE, AUTOEXTEND_SIZE
                      FROM information_schema.FILES WHERE TABLESPACE_NAME = @f ORDER BY FILE_NAME LIMIT 50
                    """, cmd => DbaSession.Param(cmd, "@f", name),
                    r => Prop("File " + r.StrOr(0, ""), $"{Bytes(r.Long(1))} total, {Bytes(r.Long(2))} free"), missing, TablespacesSentence, null, ct);
                if (files is not null)
                    props.AddRange(files);
                return DbaSection<DbaNodeDetail>.PartialOf(new DbaNodeDetail(props, null, null, []), Distinct(missing));
            }
            case DbaNodeKinds.Database:
            {
                var schema = await ResolveSchemaAsync(session, conn, node, id.Name(S), ct);
                var props = await FirstAsync(session, conn, """
                    SELECT s.DEFAULT_CHARACTER_SET_NAME, s.DEFAULT_COLLATION_NAME,
                           (SELECT COUNT(*) FROM information_schema.TABLES t WHERE t.TABLE_SCHEMA = s.SCHEMA_NAME AND t.TABLE_TYPE = 'BASE TABLE'),
                           (SELECT COUNT(*) FROM information_schema.TABLES t WHERE t.TABLE_SCHEMA = s.SCHEMA_NAME AND t.TABLE_TYPE = 'VIEW'),
                           (SELECT SUM(DATA_LENGTH) FROM information_schema.TABLES t WHERE t.TABLE_SCHEMA = s.SCHEMA_NAME),
                           (SELECT SUM(INDEX_LENGTH) FROM information_schema.TABLES t WHERE t.TABLE_SCHEMA = s.SCHEMA_NAME),
                           (SELECT SUM(DATA_FREE) FROM information_schema.TABLES t WHERE t.TABLE_SCHEMA = s.SCHEMA_NAME)
                      FROM information_schema.SCHEMATA s WHERE s.SCHEMA_NAME = @s
                    """, cmd => DbaSession.Param(cmd, "@s", schema), r => new[]
                {
                    Prop("Database", schema), Prop("Character set", r.Str(0)), Prop("Collation", r.Str(1)), Prop("Tables", r.Long(2), DbaUnit.Count),
                    Prop("Views", r.Long(3), DbaUnit.Count), Prop("Data", r.Long(4), DbaUnit.Bytes), Prop("Indexes", r.Long(5), DbaUnit.Bytes),
                    Prop("Free", r.Long(6), DbaUnit.Bytes),
                }, ct) ?? [];
                return DbaSection<DbaNodeDetail>.Ok(new DbaNodeDetail(props, null, null, TableColumns));
            }
            case DbaNodeKinds.Table:
            {
                var (schema, table, partitioned) = await ResolveTableAsync(session, conn, node, id, ct);
                var props = await FirstAsync(session, conn, """
                    SELECT ENGINE, ROW_FORMAT, TABLE_ROWS, AVG_ROW_LENGTH, DATA_LENGTH, INDEX_LENGTH, DATA_FREE, AUTO_INCREMENT,
                           CREATE_TIME, UPDATE_TIME, TABLE_COLLATION, CREATE_OPTIONS, TABLE_SCHEMA = DATABASE()
                      FROM information_schema.TABLES WHERE TABLE_SCHEMA = @s AND TABLE_NAME = @t
                    """, cmd =>
                {
                    DbaSession.Param(cmd, "@s", schema);
                    DbaSession.Param(cmd, "@t", table);
                }, r => (Current: r.Bool(12), Props: new List<DbaProperty>
                {
                    Prop("Table", $"{schema}.{table}"), Prop("Engine", r.Str(0)), Prop("Row format", r.Str(1)?.ToLowerInvariant()),
                    Prop("Rows (estimate)", r.Long(2), DbaUnit.Count), Prop("Average row", r.Long(3), DbaUnit.Bytes),
                    Prop("Data", r.Long(4), DbaUnit.Bytes), Prop("Indexes", r.Long(5), DbaUnit.Bytes), Prop("Free", r.Long(6), DbaUnit.Bytes),
                    Prop("Next auto-increment", r.Long(7), DbaUnit.Count), Prop("Created", r.IsoTime(8), DbaUnit.Time),
                    Prop("Updated", r.IsoTime(9), DbaUnit.Time), Prop("Collation", r.Str(10)),
                    Prop("Options", string.IsNullOrEmpty(r.Str(11)) ? "none" : r.Str(11)),
                }), ct);
                if (props.Props is null)
                    throw Gone(node, nameof(MySqlCatalog));
                if (!partitioned)
                {
                    // The file-per-table tablespace, named <schema>/<table> by InnoDB.
                    var file = await TryReadAsync(session, conn, """
                        SELECT FILE_SIZE, ALLOCATED_SIZE, ROW_FORMAT FROM information_schema.INNODB_TABLESPACES WHERE NAME = CONCAT(@s, '/', @t)
                        """, cmd =>
                    {
                        DbaSession.Param(cmd, "@s", schema);
                        DbaSession.Param(cmd, "@t", table);
                    }, r => (Size: r.Long(0), Allocated: r.Long(1)), missing, TablespacesSentence, "GRANT PROCESS ON *.* TO <your login>;", ct);
                    if (file is { Count: > 0 })
                    {
                        props.Props.Add(Prop("Tablespace file", file[0].Size, DbaUnit.Bytes));
                        props.Props.Add(Prop("Allocated on disk", file[0].Allocated, DbaUnit.Bytes));
                    }
                }
                return DbaSection<DbaNodeDetail>.PartialOf(
                    new DbaNodeDetail(props.Props, null, props.Current ? new DbaTableName(schema, table) : null, IndexColumns), Distinct(missing));
            }
            case DbaNodeKinds.Index:
            {
                var (schema, table, _) = await ResolveTableAsync(session, conn, node, id, ct);
                var name = id.Name(I);
                var cols = await ReadAsync(session, conn, """
                    SELECT COLUMN_NAME, EXPRESSION, COLLATION, SUB_PART, NON_UNIQUE, INDEX_TYPE, IS_VISIBLE, CARDINALITY
                      FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = @s AND TABLE_NAME = @t AND INDEX_NAME = @i ORDER BY SEQ_IN_INDEX
                    """, cmd =>
                {
                    DbaSession.Param(cmd, "@s", schema);
                    DbaSession.Param(cmd, "@t", table);
                    DbaSession.Param(cmd, "@i", name);
                }, r => (Column: r.Str(0), Expr: r.Str(1), Desc: r.Str(2) == "D", Sub: r.Long(3), NonUnique: r.LongOr(4, 1), Type: r.Str(5), Visible: r.Str(6), Card: r.Long(7)), ct);
                if (cols.Count == 0)
                    throw Gone(node, nameof(MySqlCatalog));
                var page = await IndexesAsync(session, conn, schema, table, name, new DbaTreeChildrenRequest(null, 0, 1), missing, ct);
                var first = cols[0];
                var d = session.Dialect;
                var parts = cols.Select(c => (c.Column is null ? $"({c.Expr})" : d.EscapeIdentifier(c.Column))
                    + (c.Sub is { } sub ? $"({sub.ToString(System.Globalization.CultureInfo.InvariantCulture)})" : "") + (c.Desc ? " DESC" : "")).ToList();
                var target = $"{d.EscapeIdentifier(schema)}.{d.EscapeIdentifier(table)}";
                var ddl = name == "PRIMARY"
                    ? $"ALTER TABLE {target} ADD PRIMARY KEY ({string.Join(", ", parts)});"
                    : $"CREATE {(first.NonUnique == 0 ? "UNIQUE " : first.Type == "FULLTEXT" ? "FULLTEXT " : first.Type == "SPATIAL" ? "SPATIAL " : "")}INDEX {d.EscapeIdentifier(name)} ON {target} ({string.Join(", ", parts)}){(first.Visible == "NO" ? " INVISIBLE" : "")};";
                var props = new List<DbaProperty>
                {
                    Prop("Table", $"{schema}.{table}"), Prop("Type", first.Type?.ToLowerInvariant()), Prop("Unique", first.NonUnique == 0),
                    Prop("Visible", first.Visible != "NO"), Prop("Columns", string.Join(", ", cols.Select(c => c.Column ?? $"({c.Expr})"))),
                    Prop("Cardinality (estimate)", cols[^1].Card, DbaUnit.Count),
                    Prop("Size", page.FirstOrDefault()?.Metrics.ReservedBytes, DbaUnit.Bytes),
                    Prop("Clustered", name == "PRIMARY" ? "yes: the table's rows" : "no: secondary entries carry the primary key"),
                };
                return DbaSection<DbaNodeDetail>.PartialOf(new DbaNodeDetail(props, ddl, null, []), Distinct(missing));
            }
            case DbaNodeKinds.Partition:
            {
                var (schema, table, _) = await ResolveTableAsync(session, conn, node, id, ct);
                var name = id.Name(P);
                var row = await FirstAsync(session, conn, PartitionsSql, cmd =>
                {
                    DbaSession.Param(cmd, "@s", schema);
                    DbaSession.Param(cmd, "@t", table);
                    DbaSession.Param(cmd, "@p", name);
                    DbaSession.Param(cmd, "@off", 0);
                    DbaSession.Param(cmd, "@lim", 1);
                }, r => new List<DbaProperty>
                {
                    Prop("Table", $"{schema}.{table}"), Prop("Partition", r.Str(0)), Prop("Method", r.Str(2)), Prop("Expression", r.Str(8)),
                    Prop("Values", r.Str(3)), Prop("Rows (estimate)", r.Long(4), DbaUnit.Count), Prop("Data", r.Long(5), DbaUnit.Bytes),
                    Prop("Indexes", r.Long(6), DbaUnit.Bytes), Prop("Free", r.Long(7), DbaUnit.Bytes),
                }, ct) ?? throw Gone(node, nameof(MySqlCatalog));
                return DbaSection<DbaNodeDetail>.Ok(new DbaNodeDetail(row, null, null, []));
            }
            default:
                throw Unsupported();
        }
    }

    // ---- exact count -------------------------------------------------------------------

    public async Task<DbaSection<DbaExactCountResponse>> ExactCountAsync(DbaSession session, DbaNodeRequest request, CancellationToken ct)
    {
        var node = request.Node;
        if (node.Kind is not (DbaNodeKinds.Table or DbaNodeKinds.Partition))
            throw new ArgumentException(NotATableMessage);
        var id = DbaNodeRefCodec.Parse(node, Engine);
        await using var conn = await session.OpenAsync(ct);
        var (schema, table, _) = await ResolveTableAsync(session, conn, node, id, ct);
        var d = session.Dialect;
        var from = $"{d.EscapeIdentifier(schema)}.{d.EscapeIdentifier(table)}";
        if (node.Kind == DbaNodeKinds.Table)
            return await CountAsync(session, conn, $"SELECT COUNT(*) FROM {from}", null, ct);
        var part = await FirstAsync(session, conn, PartitionsSql, cmd =>
        {
            DbaSession.Param(cmd, "@s", schema);
            DbaSession.Param(cmd, "@t", table);
            DbaSession.Param(cmd, "@p", id.Name(P));
            DbaSession.Param(cmd, "@off", 0);
            DbaSession.Param(cmd, "@lim", 1);
        }, r => r.Str(0), ct) ?? throw Gone(node, nameof(MySqlCatalog));
        return await CountAsync(session, conn, $"SELECT COUNT(*) FROM {from} PARTITION ({d.EscapeIdentifier(part)})", null, ct);
    }

    // ---- space -------------------------------------------------------------------------

    private const string SpaceSql = """
        SELECT p.TABLE_SCHEMA, p.TABLE_NAME, p.PARTITION_NAME, p.DATA_LENGTH, p.INDEX_LENGTH, p.DATA_FREE
          FROM information_schema.PARTITIONS p
          JOIN information_schema.TABLES t ON t.TABLE_SCHEMA = p.TABLE_SCHEMA AND t.TABLE_NAME = p.TABLE_NAME AND t.TABLE_TYPE = 'BASE TABLE'
         WHERE p.TABLE_SCHEMA = @s AND (@t IS NULL OR p.TABLE_NAME = @t)
         ORDER BY p.DATA_LENGTH + p.INDEX_LENGTH + p.DATA_FREE DESC
         LIMIT @cap
        """;

    private const string SpaceIndexSql = """
        SELECT table_name, index_name, SUM(stat_value) * @@innodb_page_size
          FROM mysql.innodb_index_stats
         WHERE database_name = @s AND stat_name = 'size' AND index_name <> 'PRIMARY' AND (@t IS NULL OR table_name = @t)
         GROUP BY table_name, index_name
        """;

    public async Task<DbaSection<DbaSpace>> SpaceAsync(DbaSession session, DbaSpaceRequest request, CancellationToken ct)
    {
        await using var conn = await session.OpenAsync(ct);
        string schema;
        string? table = null;
        if (request.Root is null)
        {
            schema = await FirstAsync(session, conn, "SELECT DATABASE()", null, r => r.Str(0), ct)
                ?? throw new ArgumentException("This connection has no current database; choose one in the tree.");
        }
        else
        {
            var id = DbaNodeRefCodec.Parse(request.Root, Engine);
            switch (request.Root.Kind)
            {
                case DbaNodeKinds.Database:
                    schema = await ResolveSchemaAsync(session, conn, request.Root, id.Name(S), ct);
                    break;
                case DbaNodeKinds.Table:
                    (schema, table, _) = await ResolveTableAsync(session, conn, request.Root, id, ct);
                    break;
                default:
                    throw Unsupported();
            }
        }

        var missing = new List<DbaUnavailable>();
        var leaves = await ReadAsync(session, conn, SpaceSql, cmd =>
        {
            DbaSession.Param(cmd, "@s", schema);
            DbaSession.Param(cmd, "@t", table);
            DbaSession.Param(cmd, "@cap", DbaSpaceKinds.MaxLeaves + 1);
        }, r => (Table: r.StrOr(1, ""), Part: r.Str(2), Data: r.LongOr(3, 0), Index: r.LongOr(4, 0), Free: r.LongOr(5, 0)), ct);
        if (leaves.Count > DbaSpaceKinds.MaxLeaves)
        {
            leaves.RemoveAt(leaves.Count - 1);
            missing.Add(DbaSpaceKinds.Truncated(DbaFeatures.Space));
        }
        var indexSizes = (await TryReadAsync(session, conn, SpaceIndexSql, cmd =>
        {
            DbaSession.Param(cmd, "@s", schema);
            DbaSession.Param(cmd, "@t", table);
        }, r => (Table: r.StrOr(0, ""), Index: r.StrOr(1, ""), Bytes: r.LongOr(2, 0)), missing, IndexSizesSentence,
            "GRANT SELECT ON mysql.innodb_index_stats TO <your login>;", ct))
            ?.GroupBy(x => x.Table, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var builder = table is null
            ? new DbaSpaceBuilder(schema, DbaSpaceKinds.Database, DbaNodeRefCodec.For(Engine).Name(S, schema).Ref(DbaNodeKinds.Database))
            : new DbaSpaceBuilder($"{schema}.{table}", DbaSpaceKinds.Table, DbaNodeRefCodec.For(Engine).Name(S, schema).Name(T, table).Ref(DbaNodeKinds.Table));
        foreach (var leaf in leaves)
        {
            var prefix = new List<DbaSpaceStep>(3);
            if (table is null)
                prefix.Add(new(leaf.Table, DbaSpaceKinds.Table, DbaNodeRefCodec.For(Engine).Name(S, schema).Name(T, leaf.Table).Ref(DbaNodeKinds.Table)));
            if (leaf.Part is { } part)
            {
                prefix.Add(new(part, DbaSpaceKinds.Partition, DbaNodeRefCodec.For(Engine).Name(S, schema).Name(T, leaf.Table).Name(P, part).Ref(DbaNodeKinds.Partition)));
                builder.Add([.. prefix, new("data", DbaSpaceKinds.Data, null)], leaf.Data + leaf.Free, leaf.Data);
                builder.Add([.. prefix, new("secondary indexes", DbaSpaceKinds.Index, null)], leaf.Index, leaf.Index);
                continue;
            }
            var primaryRef = DbaNodeRefCodec.For(Engine).Name(S, schema).Name(T, leaf.Table).Name(I, "PRIMARY").Ref(DbaNodeKinds.Index);
            builder.Add([.. prefix, new("PRIMARY (rows)", DbaSpaceKinds.Data, primaryRef)], leaf.Data + leaf.Free, leaf.Data);
            if (indexSizes is not null && indexSizes.TryGetValue(leaf.Table, out var ixs) && ixs.Count > 0)
            {
                foreach (var ix in ixs)
                    builder.Add([.. prefix, new(ix.Index, DbaSpaceKinds.Index,
                        DbaNodeRefCodec.For(Engine).Name(S, schema).Name(T, leaf.Table).Name(I, ix.Index).Ref(DbaNodeKinds.Index))], ix.Bytes, ix.Bytes);
            }
            else if (leaf.Index > 0)
            {
                builder.Add([.. prefix, new("secondary indexes", DbaSpaceKinds.Index, null)], leaf.Index, leaf.Index);
            }
        }
        return DbaSection<DbaSpace>.PartialOf(new DbaSpace(builder.Build(request.Depth)), Distinct(missing));
    }
}
