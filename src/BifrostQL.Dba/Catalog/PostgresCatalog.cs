using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;
using static BifrostQL.Dba.Catalog.DbaCatalogKit;

namespace BifrostQL.Dba.Catalog;

/// <summary>
/// PostgreSQL (spec 1.2, 2a): cluster → databases → {tablespaces → relation files} | schemas →
/// tables (a partitioned parent nests its partitions) → indexes (a partitioned index nests its
/// per-partition indexes). Rows are <c>reltuples</c> estimates ("never analyzed" when -1); sizes
/// are the relation size functions, summed over the partition tree for a partitioned parent.
/// Another database is read on its own connection whose Database is the <c>datname</c> looked up
/// by the ref's oid; every query is constant text with parameters, and only catalog names are
/// quoted into the exact count.
/// </summary>
public sealed class PostgresCatalog : IDbaCatalog
{
    private const BifrostDbProvider Engine = BifrostDbProvider.PostgreSql;
    private const char D = 'd', N = 'n', R = 'r', T = 't', I = 'i';

    /// <summary>
    /// A parameter; an object id (<see cref="uint"/>) goes as the <c>oid</c> type, which Npgsql
    /// does not infer from a CLR <see cref="uint"/>.
    /// </summary>
    internal static void Param(DbCommand cmd, string name, object? value)
    {
        if (value is uint oid)
        {
            cmd.Parameters.Add(new Npgsql.NpgsqlParameter(name, NpgsqlTypes.NpgsqlDbType.Oid) { Value = oid });
            return;
        }
        DbaSession.Param(cmd, name, value);
    }

    public const string NoConnectReason = "Your login has no CONNECT permission on this database.";
    public const string NoConnectionsReason = "This database does not allow connections.";

    private static readonly DbaColumnSpec[] DatabaseColumns = [ColRowsEstimated, ColReserved];
    private static readonly DbaColumnSpec[] TableColumns = [ColRowsEstimated, ColReserved, ColData, ColIndex, ColLastUsed];
    private static readonly DbaColumnSpec[] IndexColumns = [ColRowsEstimated, ColReserved, ColLastUsed];
    private static readonly DbaColumnSpec[] FileColumns = [ColReserved];

    private const string ServerSql = """
        SELECT current_setting('server_version'),
               (SELECT SUM(pg_database_size(d.oid)) FROM pg_database d
                 WHERE NOT d.datistemplate AND d.datallowconn AND has_database_privilege(d.oid, 'CONNECT'))::bigint
        """;

    private const string DatabasesSql = """
        SELECT d.oid, d.datname, d.datallowconn, has_database_privilege(d.oid, 'CONNECT'),
               CASE WHEN d.datallowconn AND has_database_privilege(d.oid, 'CONNECT') THEN pg_database_size(d.oid) END,
               d.datname = current_database()
          FROM pg_database d
         WHERE NOT d.datistemplate
         ORDER BY d.datname = current_database() DESC, d.datname
         LIMIT @lim OFFSET @off
        """;

    private const string ResolveDatabaseSql = """
        SELECT datname, datallowconn, has_database_privilege(oid, 'CONNECT'), datname = current_database()
          FROM pg_database WHERE oid = @d AND NOT datistemplate
        """;

    // A tablespace's size is readable with CREATE on it, pg_read_all_stats, or when it is this database's default.
    private const string DatabaseChildrenSql = """
        SELECT grp, oid, name, reserved, rows FROM (
            SELECT 0 AS grp, t.oid, t.spcname AS name,
                   CASE WHEN has_tablespace_privilege(t.oid, 'CREATE')
                          OR pg_has_role(current_user, 'pg_read_all_stats', 'USAGE')
                          OR t.oid = (SELECT dattablespace FROM pg_database WHERE datname = current_database())
                        THEN pg_tablespace_size(t.oid) END AS reserved,
                   NULL::bigint AS rows
              FROM pg_tablespace t WHERE t.spcname <> 'pg_global'
            UNION ALL
            SELECT 1, n.oid, n.nspname,
                   (SELECT SUM(pg_total_relation_size(c.oid)) FROM pg_class c WHERE c.relnamespace = n.oid AND c.relkind IN ('r', 'm', 'f'))::bigint,
                   (SELECT SUM(GREATEST(c.reltuples, 0)) FROM pg_class c WHERE c.relnamespace = n.oid AND c.relkind IN ('r', 'm'))::bigint
              FROM pg_namespace n
             WHERE n.nspname NOT IN ('pg_catalog', 'information_schema', 'pg_toast')
               AND n.nspname NOT LIKE 'pg\_temp\_%' AND n.nspname NOT LIKE 'pg\_toast\_temp\_%'
               AND EXISTS (SELECT 1 FROM pg_class c WHERE c.relnamespace = n.oid AND c.relkind IN ('r', 'p', 'm', 'f'))
        ) u
        ORDER BY grp, name
        LIMIT @lim OFFSET @off
        """;

    private const string RelationFilesSql = """
        SELECT c.oid, n.nspname || '.' || c.relname, c.relkind,
               (pg_relation_size(c.oid, 'main') + pg_relation_size(c.oid, 'fsm') + pg_relation_size(c.oid, 'vm') + pg_relation_size(c.oid, 'init')) AS bytes
          FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
         WHERE c.relkind IN ('r', 'i', 'm', 't')
           AND n.nspname NOT IN ('pg_catalog', 'information_schema')
           AND (c.reltablespace = @t OR (c.reltablespace = 0 AND @t = (SELECT dattablespace FROM pg_database WHERE datname = current_database())))
         ORDER BY bytes DESC, 2
         LIMIT @lim OFFSET @off
        """;

    // {lastSeq}/{lastIdx}: last_seq_scan / last_idx_scan on PostgreSQL 16+, NULL before.
    private const string TablesSql = """
        SELECT c.oid, c.relname, c.relkind,
               CASE WHEN c.relkind = 'p' THEN (SELECT SUM(GREATEST(l.reltuples, 0)) FROM pg_partition_tree(c.oid) pt JOIN pg_class l ON l.oid = pt.relid WHERE pt.isleaf)
                    ELSE c.reltuples END::bigint AS rows,
               CASE WHEN c.relkind = 'p' THEN (SELECT SUM(pg_total_relation_size(pt.relid)) FROM pg_partition_tree(c.oid) pt WHERE pt.isleaf)
                    ELSE pg_total_relation_size(c.oid) END::bigint AS total,
               CASE WHEN c.relkind = 'p' THEN (SELECT SUM(pg_table_size(pt.relid)) FROM pg_partition_tree(c.oid) pt WHERE pt.isleaf)
                    ELSE pg_table_size(c.oid) END::bigint,
               CASE WHEN c.relkind = 'p' THEN (SELECT SUM(pg_indexes_size(pt.relid)) FROM pg_partition_tree(c.oid) pt WHERE pt.isleaf)
                    ELSE pg_indexes_size(c.oid) END::bigint,
               {lastUsed},
               c.relispartition, pg_get_expr(c.relpartbound, c.oid),
               EXISTS (SELECT 1 FROM pg_index x WHERE x.indrelid = c.oid) OR c.relkind = 'p'
          FROM pg_class c
          LEFT JOIN pg_stat_user_tables s ON s.relid = c.oid
         WHERE {where}
         ORDER BY total DESC NULLS LAST, c.relname
         LIMIT @lim OFFSET @off
        """;

    /// <summary>
    /// A table's or partition's detail. A partitioned table holds no rows or pages of its own,
    /// so its counts, sizes and statistics are its leaf partitions' summed, as the tree's row is
    /// (<see cref="TablesSql"/>); reading the parent's own showed 0 B / 0 rows beside the tree's
    /// 1.9 MB / 20,000.
    /// </summary>
    internal const string TableDetailSql = """
        SELECT pg_get_userbyid(c.relowner), COALESCE(t.spcname, '(database default)'), c.relpersistence::text,
               CASE WHEN c.relkind = 'p' AND a.analyzed THEN a.tuples WHEN c.relkind = 'p' THEN -1 ELSE c.reltuples END::bigint,
               a.live, a.dead, a.seq, a.idx, a.ins, a.upd, a.del, a.hot, a.vacuumed, a.analyzed_at,
               a.total, a.tbl, a.idxsize,
               pg_relation_filepath(c.oid), pg_get_expr(c.relpartbound, c.oid),
               CASE WHEN c.relkind = 'p' THEN pg_get_partkeydef(c.oid) END
          FROM pg_class c
          LEFT JOIN pg_tablespace t ON t.oid = c.reltablespace
          CROSS JOIN LATERAL (
              SELECT SUM(GREATEST(l.reltuples, 0)) AS tuples, bool_or(l.reltuples >= 0) AS analyzed,
                     SUM(s.n_live_tup) AS live, SUM(s.n_dead_tup) AS dead, SUM(s.seq_scan) AS seq, SUM(s.idx_scan) AS idx,
                     SUM(s.n_tup_ins) AS ins, SUM(s.n_tup_upd) AS upd, SUM(s.n_tup_del) AS del, SUM(s.n_tup_hot_upd) AS hot,
                     MAX(GREATEST(s.last_vacuum, s.last_autovacuum)) AS vacuumed, MAX(GREATEST(s.last_analyze, s.last_autoanalyze)) AS analyzed_at,
                     SUM(pg_total_relation_size(l.oid)) AS total, SUM(pg_table_size(l.oid)) AS tbl, SUM(pg_indexes_size(l.oid)) AS idxsize
                FROM pg_class l
                LEFT JOIN pg_stat_user_tables s ON s.relid = l.oid
               WHERE l.oid = ANY (CASE WHEN c.relkind = 'p'
                                       THEN ARRAY(SELECT pt.relid FROM pg_partition_tree(c.oid) pt WHERE pt.isleaf)
                                       ELSE ARRAY[c.oid] END)
          ) a
         WHERE c.oid = @r
        """;

    private const string TablesInSchema = "c.relnamespace = @n AND c.relkind IN ('r', 'p', 'm', 'f') AND NOT c.relispartition AND (@r::oid IS NULL OR c.oid = @r)";
    private const string PartitionsOf = "c.oid IN (SELECT inhrelid FROM pg_inherits WHERE inhparent = @r) AND (@p::oid IS NULL OR c.oid = @p)";

    private const string IndexesSql = """
        SELECT ic.oid, ic.relname, ic.relkind, x.indisunique, x.indisprimary, x.indisvalid, am.amname,
               CASE WHEN ic.relkind = 'I' THEN (SELECT SUM(pg_relation_size(pt.relid)) FROM pg_partition_tree(ic.oid) pt WHERE pt.isleaf)
                    ELSE pg_relation_size(ic.oid) END::bigint,
               ic.reltuples::bigint, su.idx_scan, {lastIdx},
               EXISTS (SELECT 1 FROM pg_inherits h WHERE h.inhparent = ic.oid), x.indpred IS NOT NULL, x.indrelid
          FROM pg_index x
          JOIN pg_class ic ON ic.oid = x.indexrelid
          JOIN pg_am am ON am.oid = ic.relam
          LEFT JOIN pg_stat_user_indexes su ON su.indexrelid = ic.oid
         WHERE {where}
         ORDER BY x.indisprimary DESC, ic.relname
         LIMIT @lim OFFSET @off
        """;

    private const string IndexesOfTable = "x.indrelid = @r AND (@i::oid IS NULL OR ic.oid = @i)";
    private const string IndexPartitionsOf = "ic.oid IN (SELECT inhrelid FROM pg_inherits WHERE inhparent = @i)";

    private string LastUsed(DbaSession session) => session.Capabilities.MajorVersion >= 16
        ? "GREATEST(s.last_seq_scan, s.last_idx_scan)" : "NULL::timestamptz";

    private string LastIdx(DbaSession session) => session.Capabilities.MajorVersion >= 16
        ? "su.last_idx_scan" : "NULL::timestamptz";

    // ---- tree --------------------------------------------------------------------------

    public async Task<DbaSection<DbaTreePage>> TreeChildrenAsync(DbaSession session, DbaTreeChildrenRequest request, CancellationToken ct)
    {
        var missing = new List<DbaUnavailable>();
        if (request.Parent is null)
        {
            await using var conn = await session.OpenAsync(ct);
            var (version, total) = await FirstAsync(session, conn, ServerSql, null, r => (r.StrOr(0, ""), r.Long(1)), ct);
            return DbaSection<DbaTreePage>.Ok(Page(
                [Node(new DbaNodeRef(DbaNodeKinds.Server, DbaNodeRefCodec.For(Engine).Build()), "PostgreSQL " + version, true, new DbaNodeMetrics(ReservedBytes: total))],
                request, DatabaseColumns));
        }

        var parent = request.Parent;
        var id = DbaNodeRefCodec.Parse(parent, Engine);
        if (parent.Kind == DbaNodeKinds.Server)
        {
            await using var conn = await session.OpenAsync(ct);
            var dbs = await ReadAsync(session, conn, DatabasesSql, cmd => Paging(cmd, request), r =>
            {
                var allow = r.Bool(2);
                var connect = r.Bool(3);
                var disabled = !allow ? NoConnectionsReason : !connect ? NoConnectReason : null;
                return Node(DbaNodeRefCodec.For(Engine).Number(D, r.LongOr(0, 0)).Ref(DbaNodeKinds.Database), r.StrOr(1, ""), disabled is null,
                    new DbaNodeMetrics(ReservedBytes: r.Long(4)), Badges((r.Bool(5), "current")), disabled);
            }, ct);
            return Section(Page(dbs, request, DatabaseColumns), missing);
        }

        var db = await ResolveDatabaseAsync(session, parent, id, ct);
        if (db.Unavailable is not null)
            return DbaSection<DbaTreePage>.Missing(db.Unavailable);
        await using var dbConn = await session.OpenAsync(db.Name, ct);
        var dbOid = id.Number(D);
        switch (parent.Kind)
        {
            case DbaNodeKinds.Database:
            {
                var nodes = await ReadAsync(session, dbConn, DatabaseChildrenSql, cmd => Paging(cmd, request), r => r.LongOr(0, 0) == 0
                    ? Node(DbaNodeRefCodec.For(Engine).Number(D, dbOid).Number(T, r.LongOr(1, 0)).Ref(DbaNodeKinds.Tablespace), r.StrOr(2, ""), true,
                        new DbaNodeMetrics(ReservedBytes: r.Long(3)))
                    : Node(DbaNodeRefCodec.For(Engine).Number(D, dbOid).Number(N, r.LongOr(1, 0)).Ref(DbaNodeKinds.Schema), r.StrOr(2, ""), true,
                        new DbaNodeMetrics(Rows: r.Long(4), RowsEstimated: true, ReservedBytes: r.Long(3))), ct);
                if (nodes.Any(n => n.Ref.Kind == DbaNodeKinds.Tablespace && n.Metrics.ReservedBytes is null))
                    missing.Add(new DbaUnavailable(DbaReasonCode.Permission, "Some tablespace sizes need CREATE on the tablespace or pg_read_all_stats.",
                        "GRANT pg_read_all_stats TO <your login>;", DbaFeatures.Space));
                return Section(Page(nodes, request, DatabaseColumns), missing);
            }
            case DbaNodeKinds.Tablespace:
            {
                var t = id.Number(T);
                var nodes = await ReadAsync(session, dbConn, RelationFilesSql, cmd =>
                {
                    Param(cmd, "@t", (uint)t);
                    Paging(cmd, request);
                }, r => Node(DbaNodeRefCodec.For(Engine).Number(D, dbOid).Number(T, t).Number(R, r.LongOr(0, 0)).Ref(DbaNodeKinds.File),
                    r.StrOr(1, ""), false, new DbaNodeMetrics(ReservedBytes: r.Long(3)), [RelKind(r.Str(2))]), ct);
                return Section(Page(nodes, request, FileColumns), missing);
            }
            case DbaNodeKinds.Schema:
            {
                var tables = await TablesAsync(session, dbConn, dbOid, TablesInSchema, cmd =>
                {
                    Param(cmd, "@n", (uint)id.Number(N));
                    Param(cmd, "@r", DBNull.Value);
                }, request, DbaNodeKinds.Table, ct);
                return Section(Page(tables, request, TableColumns), missing);
            }
            case DbaNodeKinds.Table or DbaNodeKinds.Partition when !id.Has(I):
            {
                var r = id.Number(R);
                var rel = await ResolveRelationAsync(session, dbConn, parent, r, ct);
                // Indexes first, then partitions; one page across both.
                var indexes = await IndexesAsync(session, dbConn, dbOid, IndexesOfTable, cmd =>
                {
                    Param(cmd, "@r", (uint)r);
                    Param(cmd, "@i", DBNull.Value);
                }, request, ct);
                var nodes = new List<DbaNode>(indexes);
                if (rel.Kind == "p" && indexes.Count <= request.Limit)
                {
                    var indexCount = await FirstAsync(session, dbConn, "SELECT COUNT(*) FROM pg_index WHERE indrelid = @r",
                        cmd => Param(cmd, "@r", (uint)r), x => x.LongOr(0, 0), ct);
                    var partOffset = (int)Math.Max(0, request.Offset - indexCount);
                    var partLimit = request.Limit - indexes.Count;
                    var parts = await TablesAsync(session, dbConn, dbOid, PartitionsOf, cmd =>
                    {
                        Param(cmd, "@r", (uint)r);
                        Param(cmd, "@p", DBNull.Value);
                    }, new DbaTreeChildrenRequest(parent, partOffset, Math.Max(1, partLimit)), DbaNodeKinds.Partition, ct);
                    nodes.AddRange(partLimit <= 0 ? parts.Take(1) : parts);
                }
                return Section(Page(nodes, request, TableColumns), missing);
            }
            case DbaNodeKinds.Index or DbaNodeKinds.Partition:
            {
                var i = id.Number(I);
                await ResolveRelationAsync(session, dbConn, parent, i, ct);
                var parts = await IndexesAsync(session, dbConn, dbOid, IndexPartitionsOf, cmd => Param(cmd, "@i", (uint)i), request, ct, asPartitions: true);
                return Section(Page(parts, request, IndexColumns), missing);
            }
            default:
                throw Unsupported();
        }
    }

    private static string RelKind(string? kind) => kind switch
    {
        "r" => "table", "i" => "index", "m" => "materialized-view", "t" => "toast", "p" => "partitioned", "f" => "foreign", "I" => "partitioned-index",
        _ => "relation",
    };

    private async Task<List<DbaNode>> TablesAsync(DbaSession session, DbConnection conn, long dbOid, string where, Action<DbCommand> bind,
        DbaTreeChildrenRequest request, string kind, CancellationToken ct)
    {
        var sql = TablesSql.Replace("{lastUsed}", LastUsed(session), StringComparison.Ordinal).Replace("{where}", where, StringComparison.Ordinal);
        return await ReadAsync(session, conn, sql, cmd =>
        {
            bind(cmd);
            Paging(cmd, request);
        }, r =>
        {
            var relkind = r.Str(2);
            var rows = r.Long(3);
            var bound = r.Str(9);
            var name = r.StrOr(1, "");
            return Node(DbaObjectRefs.PostgresTable(dbOid, r.LongOr(0, 0)).Ref(kind),
                kind == DbaNodeKinds.Partition && bound is not null ? $"{name} · {bound}" : name,
                r.Bool(10),
                new DbaNodeMetrics(Rows: rows is >= 0 ? rows : null, RowsEstimated: true, ReservedBytes: r.Long(4), UsedBytes: r.Long(4),
                    DataBytes: r.Long(5), IndexBytes: r.Long(6), LastUsed: r.IsoTime(7)),
                Badges((relkind == "p", "partitioned"), (relkind == "m", "materialized-view"), (relkind == "f", "foreign"),
                    (rows is < 0 && relkind != "p", "never-analyzed")));
        }, ct);
    }

    private async Task<List<DbaNode>> IndexesAsync(DbaSession session, DbConnection conn, long dbOid, string where, Action<DbCommand> bind,
        DbaTreeChildrenRequest request, CancellationToken ct, bool asPartitions = false)
    {
        var sql = IndexesSql.Replace("{lastIdx}", LastIdx(session), StringComparison.Ordinal).Replace("{where}", where, StringComparison.Ordinal);
        return await ReadAsync(session, conn, sql, cmd =>
        {
            bind(cmd);
            Paging(cmd, request);
        }, r =>
        {
            var relkind = r.Str(2);
            var scans = r.Long(9);
            var pk = r.Bool(4);
            var unique = r.Bool(3);
            var rows = r.Long(8);
            return Node(DbaObjectRefs.PostgresIndex(dbOid, r.LongOr(13, 0), r.LongOr(0, 0)).Ref(asPartitions ? DbaNodeKinds.Partition : DbaNodeKinds.Index),
                r.StrOr(1, ""), r.Bool(11),
                new DbaNodeMetrics(Rows: rows is >= 0 ? rows : null, RowsEstimated: true, ReservedBytes: r.Long(7), UsedBytes: r.Long(7), LastUsed: r.IsoTime(10)),
                Badges((pk, "primary-key"), (unique && !pk, "unique"), (!r.Bool(5), "invalid"), (relkind == "I", "partitioned"),
                    (r.Str(6) is { } am && am != "btree", r.Str(6) ?? ""), (r.Bool(12), "partial"),
                    (scans == 0 && !pk && !unique && relkind != "I", "unused")));
        }, ct);
    }

    private sealed record Db(string Name, bool Current, DbaUnavailable? Unavailable);

    private static async Task<Db> ResolveDatabaseAsync(DbaSession session, DbaNodeRef node, DbaNodeId id, CancellationToken ct)
    {
        await using var conn = await session.OpenAsync(ct);
        var row = await FirstAsync(session, conn, ResolveDatabaseSql, cmd => Param(cmd, "@d", (uint)id.Number(D)),
            r => (Name: r.StrOr(0, ""), Allow: r.Bool(1), Connect: r.Bool(2), Current: r.Bool(3)), ct);
        if (row.Name is null or "")
            throw Gone(node, nameof(PostgresCatalog));
        if (!row.Allow)
            return new Db(row.Name, row.Current, new DbaUnavailable(DbaReasonCode.FeatureOff, NoConnectionsReason, null, DbaFeatures.Tree));
        if (!row.Connect)
            return new Db(row.Name, row.Current, new DbaUnavailable(DbaReasonCode.Permission, NoConnectReason, "GRANT CONNECT ON DATABASE <database> TO <your login>;", DbaFeatures.Tree));
        return new Db(row.Name, row.Current, null);
    }

    private sealed record Rel(string Schema, string Name, string Kind);

    private static async Task<Rel> ResolveRelationAsync(DbaSession session, DbConnection conn, DbaNodeRef node, long oid, CancellationToken ct)
    {
        var rel = await FirstAsync(session, conn,
            "SELECT n.nspname, c.relname, c.relkind::text FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE c.oid = @r",
            cmd => Param(cmd, "@r", (uint)oid), r => new Rel(r.StrOr(0, ""), r.StrOr(1, ""), r.StrOr(2, "")), ct);
        return rel ?? throw Gone(node, nameof(PostgresCatalog));
    }

    // ---- node detail -------------------------------------------------------------------

    public async Task<DbaSection<DbaNodeDetail>> NodeDetailAsync(DbaSession session, DbaNodeRequest request, CancellationToken ct)
    {
        var node = request.Node;
        var id = DbaNodeRefCodec.Parse(node, Engine);
        if (node.Kind == DbaNodeKinds.Server)
        {
            await using var conn = await session.OpenAsync(ct);
            var props = await FirstAsync(session, conn, """
                SELECT version(), pg_postmaster_start_time(), current_setting('data_directory', true), current_setting('shared_buffers'),
                       current_setting('max_connections'), (SELECT COUNT(*) FROM pg_database WHERE NOT datistemplate)
                """, null, r => new[]
            {
                Prop("Version", r.Str(0)), Prop("Started", r.IsoTime(1), DbaUnit.Time), Prop("Data directory", r.Str(2) ?? "hidden (needs pg_read_all_settings)"),
                Prop("Shared buffers", r.Str(3)), Prop("Max connections", r.Str(4)), Prop("Databases", r.Long(5), DbaUnit.Count),
            }, ct);
            return DbaSection<DbaNodeDetail>.Ok(new DbaNodeDetail(props ?? [], null, null, DatabaseColumns));
        }

        var db = await ResolveDatabaseAsync(session, node, id, ct);
        if (node.Kind == DbaNodeKinds.Database)
        {
            await using var conn = await session.OpenAsync(ct);
            var props = await FirstAsync(session, conn, """
                SELECT d.datname, pg_get_userbyid(d.datdba), pg_encoding_to_char(d.encoding), d.datcollate, t.spcname, d.datconnlimit,
                       CASE WHEN has_database_privilege(d.oid, 'CONNECT') THEN pg_database_size(d.oid) END,
                       s.numbackends, s.xact_commit, s.xact_rollback, s.blks_hit, s.blks_read, s.stats_reset
                  FROM pg_database d
                  JOIN pg_tablespace t ON t.oid = d.dattablespace
                  LEFT JOIN pg_stat_database s ON s.datid = d.oid
                 WHERE d.oid = @d
                """, cmd => Param(cmd, "@d", (uint)id.Number(D)), r => new[]
            {
                Prop("Database", r.Str(0)), Prop("Owner", r.Str(1)), Prop("Encoding", r.Str(2)), Prop("Collation", r.Str(3)),
                Prop("Default tablespace", r.Str(4)), Prop("Connection limit", r.Long(5) is -1 ? "unlimited" : r.Str(5)),
                Prop("Size", r.Long(6), DbaUnit.Bytes), Prop("Connections now", r.Long(7), DbaUnit.Count),
                Prop("Commits", r.Long(8), DbaUnit.Count), Prop("Rollbacks", r.Long(9), DbaUnit.Count),
                Prop("Cache hit", r.Long(10) is { } hit && r.Long(11) is { } read && hit + read > 0
                    ? (100.0 * hit / (hit + read)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) : null, DbaUnit.Percent),
                Prop("Statistics since", r.IsoTime(12), DbaUnit.Time),
            }, ct);
            return DbaSection<DbaNodeDetail>.Ok(new DbaNodeDetail(props ?? [], null, null, TableColumns));
        }
        if (db.Unavailable is not null)
            return DbaSection<DbaNodeDetail>.Missing(db.Unavailable);
        await using var dbConn = await session.OpenAsync(db.Name, ct);
        var dbOid = id.Number(D);
        switch (node.Kind)
        {
            case DbaNodeKinds.Tablespace:
            {
                var props = await FirstAsync(session, dbConn, """
                    SELECT t.spcname, pg_get_userbyid(t.spcowner), pg_tablespace_location(t.oid),
                           CASE WHEN has_tablespace_privilege(t.oid, 'CREATE') OR pg_has_role(current_user, 'pg_read_all_stats', 'USAGE')
                                  OR t.oid = (SELECT dattablespace FROM pg_database WHERE datname = current_database())
                                THEN pg_tablespace_size(t.oid) END,
                           (SELECT COUNT(*) FROM pg_class c WHERE c.reltablespace = t.oid
                               OR (c.reltablespace = 0 AND t.oid = (SELECT dattablespace FROM pg_database WHERE datname = current_database())))
                      FROM pg_tablespace t WHERE t.oid = @t
                    """, cmd => Param(cmd, "@t", (uint)id.Number(T)), r => new[]
                {
                    Prop("Tablespace", r.Str(0)), Prop("Owner", r.Str(1)), Prop("Location", r.Str(2) is null or "" ? "(the data directory)" : r.Str(2)),
                    Prop("Size", r.Long(3), DbaUnit.Bytes), Prop("Relations in this database", r.Long(4), DbaUnit.Count),
                }, ct) ?? throw Gone(node, nameof(PostgresCatalog));
                return DbaSection<DbaNodeDetail>.Ok(new DbaNodeDetail(props, null, null, FileColumns));
            }
            case DbaNodeKinds.File:
            {
                var props = await FirstAsync(session, dbConn, """
                    SELECT n.nspname || '.' || c.relname, c.relkind::text, pg_relation_filepath(c.oid),
                           pg_relation_size(c.oid, 'main'), pg_relation_size(c.oid, 'fsm'), pg_relation_size(c.oid, 'vm'), pg_relation_size(c.oid, 'init'),
                           c.relpages::bigint, c.relpersistence::text
                      FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE c.oid = @r
                    """, cmd => Param(cmd, "@r", (uint)id.Number(R)), r => new[]
                {
                    Prop("Relation", r.Str(0)), Prop("Kind", RelKind(r.Str(1))), Prop("File", r.Str(2)),
                    Prop("Main fork", r.Long(3), DbaUnit.Bytes), Prop("Free space map", r.Long(4), DbaUnit.Bytes),
                    Prop("Visibility map", r.Long(5), DbaUnit.Bytes), Prop("Init fork", r.Long(6), DbaUnit.Bytes),
                    Prop("Pages (last analyze)", r.Long(7), DbaUnit.Count),
                    Prop("Persistence", r.Str(8) switch { "u" => "unlogged", "t" => "temporary", _ => "permanent" }),
                }, ct) ?? throw Gone(node, nameof(PostgresCatalog));
                return DbaSection<DbaNodeDetail>.Ok(new DbaNodeDetail(props, null, null, []));
            }
            case DbaNodeKinds.Schema:
            {
                var props = await FirstAsync(session, dbConn, """
                    SELECT n.nspname, pg_get_userbyid(n.nspowner),
                           (SELECT COUNT(*) FROM pg_class c WHERE c.relnamespace = n.oid AND c.relkind IN ('r', 'p') AND NOT c.relispartition),
                           (SELECT SUM(pg_total_relation_size(c.oid)) FROM pg_class c WHERE c.relnamespace = n.oid AND c.relkind IN ('r', 'm', 'f'))::bigint
                      FROM pg_namespace n WHERE n.oid = @n
                    """, cmd => Param(cmd, "@n", (uint)id.Number(N)), r => new[]
                {
                    Prop("Schema", r.Str(0)), Prop("Owner", r.Str(1)), Prop("Tables", r.Long(2), DbaUnit.Count), Prop("Size", r.Long(3), DbaUnit.Bytes),
                }, ct) ?? throw Gone(node, nameof(PostgresCatalog));
                return DbaSection<DbaNodeDetail>.Ok(new DbaNodeDetail(props, null, null, TableColumns));
            }
            case DbaNodeKinds.Table or DbaNodeKinds.Partition when !id.Has(I):
            {
                var r = id.Number(R);
                var rel = await ResolveRelationAsync(session, dbConn, node, r, ct);
                var props = await FirstAsync(session, dbConn, TableDetailSql, cmd => Param(cmd, "@r", (uint)r), x => new List<DbaProperty>
                {
                    Prop("Table", $"{rel.Schema}.{rel.Name}"), Prop("Kind", RelKind(rel.Kind)), Prop("Owner", x.Str(0)), Prop("Tablespace", x.Str(1)),
                    Prop("Persistence", x.Str(2) switch { "u" => "unlogged", "t" => "temporary", _ => "permanent" }),
                    Prop("Rows (estimate)", x.Long(3) is >= 0 ? x.Str(3) : "never analyzed", x.Long(3) is >= 0 ? DbaUnit.Count : null),
                    Prop("Live rows", x.Long(4), DbaUnit.Count), Prop("Dead rows", x.Long(5), DbaUnit.Count),
                    Prop("Sequential scans", x.Long(6), DbaUnit.Count), Prop("Index scans", x.Long(7), DbaUnit.Count),
                    Prop("Inserts", x.Long(8), DbaUnit.Count), Prop("Updates", x.Long(9), DbaUnit.Count), Prop("Deletes", x.Long(10), DbaUnit.Count),
                    Prop("HOT updates", x.Long(11), DbaUnit.Count), Prop("Last vacuum", x.IsoTime(12), DbaUnit.Time), Prop("Last analyze", x.IsoTime(13), DbaUnit.Time),
                    Prop("Total size", x.Long(14), DbaUnit.Bytes), Prop("Table + TOAST", x.Long(15), DbaUnit.Bytes), Prop("Indexes", x.Long(16), DbaUnit.Bytes),
                    Prop("File", x.Str(17)), Prop("Partition bound", x.Str(18)), Prop("Partition key", x.Str(19)),
                }, ct) ?? throw Gone(node, nameof(PostgresCatalog));
                props.RemoveAll(p => p.Value is null && p.Label.StartsWith("Partition", StringComparison.Ordinal));
                var open = db.Current && node.Kind == DbaNodeKinds.Table ? new DbaTableName(rel.Schema, rel.Name) : null;
                var ddl = await DbaTableDdl.TryAsync(async () => await DbaTableDdl.PostgresAsync(session, dbConn, r, rel.Schema, rel.Name, ct), nameof(PostgresCatalog));
                return DbaSection<DbaNodeDetail>.Ok(new DbaNodeDetail(props, ddl, open, IndexColumns));
            }
            case DbaNodeKinds.Index or DbaNodeKinds.Partition:
            {
                var i = id.Number(I);
                await ResolveRelationAsync(session, dbConn, node, i, ct);
                var (props, ddl) = await FirstAsync(session, dbConn, $"""
                    SELECT tn.nspname || '.' || tc.relname, am.amname, x.indisunique, x.indisprimary, x.indisvalid, x.indnatts, x.indnkeyatts,
                           pg_relation_size(ic.oid), su.idx_scan, su.idx_tup_read, su.idx_tup_fetch, {LastIdx(session)},
                           pg_get_indexdef(ic.oid), pg_get_expr(x.indpred, x.indrelid)
                      FROM pg_index x
                      JOIN pg_class ic ON ic.oid = x.indexrelid
                      JOIN pg_class tc ON tc.oid = x.indrelid JOIN pg_namespace tn ON tn.oid = tc.relnamespace
                      JOIN pg_am am ON am.oid = ic.relam
                      LEFT JOIN pg_stat_user_indexes su ON su.indexrelid = ic.oid
                     WHERE ic.oid = @i
                    """, cmd => Param(cmd, "@i", (uint)i), x => (new List<DbaProperty>
                {
                    Prop("Table", x.Str(0)), Prop("Method", x.Str(1)), Prop("Unique", x.Bool(2)), Prop("Primary key", x.Bool(3)),
                    Prop("Valid", x.Bool(4)), Prop("Key columns", x.Long(6), DbaUnit.Count), Prop("Included columns", x.Long(5) - x.Long(6), DbaUnit.Count),
                    Prop("Size", x.Long(7), DbaUnit.Bytes), Prop("Scans", x.Long(8), DbaUnit.Count), Prop("Entries read", x.Long(9), DbaUnit.Count),
                    Prop("Rows fetched", x.Long(10), DbaUnit.Count), Prop("Last scan", x.IsoTime(11), DbaUnit.Time),
                    Prop("Predicate", x.Str(13) ?? "none"),
                }, x.Str(12)), ct);
                if (props is null)
                    throw Gone(node, nameof(PostgresCatalog));
                return DbaSection<DbaNodeDetail>.Ok(new DbaNodeDetail(props, ddl is null ? null : ddl + ";", null, IndexColumns));
            }
            default:
                throw Unsupported();
        }
    }

    // ---- exact count -------------------------------------------------------------------

    public async Task<DbaSection<DbaExactCountResponse>> ExactCountAsync(DbaSession session, DbaNodeRequest request, CancellationToken ct)
    {
        var node = request.Node;
        var id = DbaNodeRefCodec.Parse(node, Engine);
        if (node.Kind is not (DbaNodeKinds.Table or DbaNodeKinds.Partition) || id.Has(I))
            throw new ArgumentException(NotATableMessage);
        var db = await ResolveDatabaseAsync(session, node, id, ct);
        if (db.Unavailable is not null)
            return DbaSection<DbaExactCountResponse>.Missing(db.Unavailable);
        await using var conn = await session.OpenAsync(db.Name, ct);
        var rel = await ResolveRelationAsync(session, conn, node, id.Number(R), ct);
        var d = session.Dialect;
        return await CountAsync(session, conn, $"SELECT count(*) FROM {d.EscapeIdentifier(rel.Schema)}.{d.EscapeIdentifier(rel.Name)}", null, ct);
    }

    // ---- space -------------------------------------------------------------------------

    // Every leaf relation (tables, materialized views, partitions) and its indexes, keyed by the
    // partition root so a partitioned table's children sum under it.
    private const string SpaceSql = """
        WITH rels AS (
            SELECT c.oid, c.relname, COALESCE(pg_partition_root(c.oid), c.oid) AS root
              FROM pg_class c
             WHERE c.relkind IN ('r', 'm')
               AND c.relnamespace NOT IN (SELECT oid FROM pg_namespace WHERE nspname IN ('pg_catalog', 'information_schema', 'pg_toast'))
        ), leaves AS (
            SELECT rels.root, CASE WHEN rels.oid <> rels.root THEN rels.oid END AS part, rels.relname AS part_name,
                   'data' AS kind, rels.oid AS leaf, 'table data' AS leaf_name, pg_table_size(rels.oid) AS bytes
              FROM rels
            UNION ALL
            SELECT rels.root, CASE WHEN rels.oid <> rels.root THEN rels.oid END, rels.relname,
                   'index', ic.oid, ic.relname, pg_relation_size(ic.oid)
              FROM rels JOIN pg_index x ON x.indrelid = rels.oid JOIN pg_class ic ON ic.oid = x.indexrelid
        )
        SELECT n.oid, n.nspname, r.oid, r.relname, l.part, l.part_name, l.kind, l.leaf, l.leaf_name, l.bytes
          FROM leaves l
          JOIN pg_class r ON r.oid = l.root
          JOIN pg_namespace n ON n.oid = r.relnamespace
         WHERE (@n::oid IS NULL OR n.oid = @n) AND (@r::oid IS NULL OR r.oid = @r)
         ORDER BY l.bytes DESC
         LIMIT @cap
        """;

    public async Task<DbaSection<DbaSpace>> SpaceAsync(DbaSession session, DbaSpaceRequest request, CancellationToken ct)
    {
        long dbOid;
        string dbName;
        object nsp = DBNull.Value, relation = DBNull.Value;
        string rootName, rootKind;
        DbaNodeRef? rootRef;
        if (request.Root is null)
        {
            await using var conn = await session.OpenAsync(ct);
            (dbOid, dbName) = await FirstAsync(session, conn, "SELECT oid::bigint, datname FROM pg_database WHERE datname = current_database()", null,
                r => (r.LongOr(0, 0), r.StrOr(1, "")), ct);
            rootName = dbName;
            rootKind = DbaSpaceKinds.Database;
            rootRef = DbaNodeRefCodec.For(Engine).Number(D, dbOid).Ref(DbaNodeKinds.Database);
        }
        else
        {
            var id = DbaNodeRefCodec.Parse(request.Root, Engine);
            var db = await ResolveDatabaseAsync(session, request.Root, id, ct);
            if (db.Unavailable is not null)
                return DbaSection<DbaSpace>.Missing(db.Unavailable);
            dbOid = id.Number(D);
            dbName = db.Name;
            rootRef = request.Root;
            await using var conn = await session.OpenAsync(dbName, ct);
            switch (request.Root.Kind)
            {
                case DbaNodeKinds.Database:
                    rootName = dbName;
                    rootKind = DbaSpaceKinds.Database;
                    break;
                case DbaNodeKinds.Schema:
                    nsp = (uint)id.Number(N);
                    rootName = await FirstAsync(session, conn, "SELECT nspname FROM pg_namespace WHERE oid = @n", cmd => Param(cmd, "@n", nsp),
                        r => r.Str(0), ct) ?? throw Gone(request.Root, nameof(PostgresCatalog));
                    rootKind = DbaSpaceKinds.Schema;
                    break;
                case DbaNodeKinds.Table when !id.Has(I):
                {
                    var rel = await ResolveRelationAsync(session, conn, request.Root, id.Number(R), ct);
                    relation = (uint)id.Number(R);
                    rootName = $"{rel.Schema}.{rel.Name}";
                    rootKind = DbaSpaceKinds.Table;
                    break;
                }
                default:
                    throw Unsupported();
            }
        }

        await using var dbConn = await session.OpenAsync(dbName, ct);
        var leaves = await ReadAsync(session, dbConn, SpaceSql, cmd =>
        {
            Param(cmd, "@n", nsp);
            Param(cmd, "@r", relation);
            Param(cmd, "@cap", DbaSpaceKinds.MaxLeaves + 1);
        }, r => (Nsp: r.LongOr(0, 0), Schema: r.StrOr(1, ""), Root: r.LongOr(2, 0), Table: r.StrOr(3, ""), Part: r.Long(4), PartName: r.StrOr(5, ""),
            Kind: r.StrOr(6, ""), Leaf: r.LongOr(7, 0), LeafName: r.StrOr(8, ""), Bytes: r.LongOr(9, 0)), ct);
        var missing = new List<DbaUnavailable>();
        if (leaves.Count > DbaSpaceKinds.MaxLeaves)
        {
            leaves.RemoveAt(leaves.Count - 1);
            missing.Add(DbaSpaceKinds.Truncated(DbaFeatures.Space));
        }
        var builder = new DbaSpaceBuilder(rootName, rootKind, rootRef);
        foreach (var leaf in leaves)
        {
            var path = new List<DbaSpaceStep>(4);
            if (nsp is DBNull && relation is DBNull)
                path.Add(new(leaf.Schema, DbaSpaceKinds.Schema, DbaNodeRefCodec.For(Engine).Number(D, dbOid).Number(N, leaf.Nsp).Ref(DbaNodeKinds.Schema)));
            if (relation is DBNull)
                path.Add(new(leaf.Table, DbaSpaceKinds.Table, DbaObjectRefs.PostgresTable(dbOid, leaf.Root).Ref(DbaNodeKinds.Table)));
            if (leaf.Part is { } part)
                path.Add(new(leaf.PartName, DbaSpaceKinds.Partition, DbaObjectRefs.PostgresTable(dbOid, part).Ref(DbaNodeKinds.Partition)));
            path.Add(leaf.Kind == "data"
                ? new(leaf.LeafName, DbaSpaceKinds.Data, null)
                : new(leaf.LeafName, DbaSpaceKinds.Index, DbaObjectRefs.PostgresIndex(dbOid, leaf.Part ?? leaf.Root, leaf.Leaf).Ref(DbaNodeKinds.Index)));
            builder.Add(path, leaf.Bytes, leaf.Bytes);
        }
        return DbaSection<DbaSpace>.PartialOf(new DbaSpace(builder.Build(request.Depth)), missing);
    }
}
