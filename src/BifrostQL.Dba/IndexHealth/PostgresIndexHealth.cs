using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.IndexHealth;

/// <summary>
/// PostgreSQL index health (spec 1.2, 2b). Quick mode estimates each b-tree's leaf density from
/// <c>pg_class</c> and the column widths in <c>pg_stats</c> (labelled estimated). Sampled and
/// Detailed measure it with the <c>pgstattuple</c> extension's <c>pgstatindex</c> (leaf density
/// and leaf fragmentation); Detailed adds <c>pgstattuple</c>'s dead-tuple share. Without the
/// extension, or without the right to run it, the estimate stays and the section says why.
/// Usage is <c>pg_stat_user_indexes.idx_scan</c>; Postgres keeps no per-index write counter, so
/// writes are the table's non-HOT row changes, labelled as such.
/// </summary>
public sealed class PostgresIndexHealth : IndexHealthBase<PostgresIndexHealth.Scope>
{
    public sealed record Scope(string? Database, long? NamespaceId, long? RelationId, long? IndexId) : IndexHealthScope(Database);

    internal static readonly IndexHealthStyle HealthStyle = new(
        LightAction: null,
        HeavyAction: "reindex",
        TableAction: null,
        IndexActions: ["reindex", "vacuum", "analyze"],
        TableActions: ["vacuum", "analyze", "reindex"],
        FragmentationEstimated: false,
        WritesEstimated: true,
        HasSeeks: false,
        HasLookups: false,
        SupportsInclude: true,
        ScansLabel: "Index scans",
        GhostLabel: "Dead rows");

    protected override IndexHealthStyle Style => HealthStyle;

    public const string PgStatTupleRemedy = "CREATE EXTENSION pgstattuple;";
    public const string EstimatedSentence = "Page density is estimated from table statistics; install pgstattuple and scan in Sampled mode to measure it.";
    public const string QuickSentence = "Quick mode estimates page density; Sampled measures density and fragmentation with pgstattuple.";
    public const string ScanPermissionSentence = "Measuring density needs the pg_stat_scan_tables role; the estimate is shown instead.";
    public const string ScanPermissionRemedy = "GRANT pg_stat_scan_tables TO <your login>;";

    internal const string DatabaseSql = """
        SELECT datname, datname = current_database()
          FROM pg_database
         WHERE oid = @d::bigint::oid AND datallowconn AND has_database_privilege(oid, 'CONNECT')
        """;

    internal const string ScopeSql = """
        SELECT
          @n::bigint IS NULL OR EXISTS (SELECT 1 FROM pg_namespace WHERE oid = @n::bigint::oid),
          @r::bigint IS NULL OR EXISTS (SELECT 1 FROM pg_class WHERE oid = @r::bigint::oid AND relkind IN ('r', 'p', 'm')),
          @i::bigint IS NULL OR EXISTS (SELECT 1 FROM pg_index WHERE indexrelid = @i::bigint::oid AND indrelid = @r::bigint::oid)
        """;

    private const string ScopeFilter = """
           AND n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname NOT LIKE 'pg\_toast%' AND n.nspname NOT LIKE 'pg\_temp%'
           AND (@n::bigint IS NULL OR n.oid = @n::bigint::oid)
           AND (@r::bigint IS NULL OR t.oid = @r::bigint::oid)
           AND (@i::bigint IS NULL OR c.oid = @i::bigint::oid)
        """;

    internal const string IndexesSql = """
        SELECT (SELECT oid FROM pg_database WHERE datname = current_database())::bigint,
               n.nspname, t.relname, t.oid::bigint, c.oid::bigint, c.relname, am.amname,
               i.indisunique, i.indisprimary, i.indisvalid, i.indnkeyatts,
               ARRAY(SELECT pg_get_indexdef(i.indexrelid, k, true) FROM generate_series(1, i.indnatts) k ORDER BY k),
               ARRAY(SELECT (i.indoption[k - 1] & 1) = 1 FROM generate_series(1, i.indnkeyatts) k ORDER BY k),
               pg_get_expr(i.indpred, i.indrelid, true),
               EXISTS (SELECT 1 FROM pg_constraint con WHERE con.conindid = c.oid AND con.contype IN ('p', 'u', 'x'))
          FROM pg_index i
          JOIN pg_class c ON c.oid = i.indexrelid
          JOIN pg_class t ON t.oid = i.indrelid
          JOIN pg_namespace n ON n.oid = t.relnamespace
          JOIN pg_am am ON am.oid = c.relam
         WHERE t.relkind IN ('r', 'p', 'm')
        """ + ScopeFilter + """
         ORDER BY n.nspname, t.relname, c.relname
        """;

    // The estimate: a b-tree leaf tuple is an 8-byte header plus its columns (MAXALIGNed to 8)
    // plus a 4-byte line pointer; usable page space is the block less header and special area.
    internal const string EstimateSql = """
        SELECT c.oid::bigint, pg_relation_size(c.oid), current_setting('block_size')::int, c.reltuples::float8,
               (SELECT sum(s.avg_width)
                  FROM pg_attribute a
                  JOIN pg_stats s ON s.schemaname = n.nspname AND s.tablename = t.relname AND s.attname = a.attname
                 WHERE a.attrelid = t.oid AND a.attnum = ANY (i.indkey::int2[]))::float8,
               0 = ANY (i.indkey::int2[]),
               CASE WHEN coalesce(st.n_live_tup, 0) + coalesce(st.n_dead_tup, 0) > 0
                    THEN 100.0 * st.n_dead_tup / (st.n_live_tup + st.n_dead_tup) END::float8,
               am.amname = 'btree'
          FROM pg_index i
          JOIN pg_class c ON c.oid = i.indexrelid
          JOIN pg_class t ON t.oid = i.indrelid
          JOIN pg_namespace n ON n.oid = t.relnamespace
          JOIN pg_am am ON am.oid = c.relam
          LEFT JOIN pg_stat_user_tables st ON st.relid = t.oid
         WHERE c.relkind = 'i'
        """ + ScopeFilter + """
         ORDER BY pg_relation_size(c.oid) DESC, c.oid
         LIMIT @cap
        """;

    // pgstatindex reads the whole index; only valid, permanent b-trees with storage qualify.
    internal const string MeasureSql = """
        SELECT c.oid::bigint, s.avg_leaf_density::float8, s.leaf_fragmentation::float8
          FROM pg_index i
          JOIN pg_class c ON c.oid = i.indexrelid
          JOIN pg_class t ON t.oid = i.indrelid
          JOIN pg_namespace n ON n.oid = t.relnamespace
          JOIN pg_am am ON am.oid = c.relam
          CROSS JOIN LATERAL pgstatindex(c.oid::regclass) s
         WHERE c.relkind = 'i' AND am.amname = 'btree' AND i.indisvalid AND c.relpersistence <> 't'
        """ + ScopeFilter + """
         ORDER BY c.oid
         LIMIT @cap
        """;

    internal const string DeadSql = """
        SELECT c.oid::bigint, s.dead_tuple_percent::float8
          FROM pg_index i
          JOIN pg_class c ON c.oid = i.indexrelid
          JOIN pg_class t ON t.oid = i.indrelid
          JOIN pg_namespace n ON n.oid = t.relnamespace
          JOIN pg_am am ON am.oid = c.relam
          CROSS JOIN LATERAL pgstattuple(c.oid::regclass) s
         WHERE c.relkind = 'i' AND am.amname = 'btree' AND i.indisvalid AND c.relpersistence <> 't'
        """ + ScopeFilter + """
         ORDER BY c.oid
         LIMIT @cap
        """;

    private const string UsageSelect = """
        SELECT ui.indexrelid::bigint, ui.idx_scan,
               coalesce(ut.n_tup_ins, 0) + coalesce(ut.n_tup_upd, 0) - coalesce(ut.n_tup_hot_upd, 0) + coalesce(ut.n_tup_del, 0),
        """;

    private const string UsageFrom = """
          FROM pg_stat_user_indexes ui
          JOIN pg_stat_user_tables ut ON ut.relid = ui.relid
          JOIN pg_class c ON c.oid = ui.indexrelid
          JOIN pg_class t ON t.oid = ui.relid
          JOIN pg_namespace n ON n.oid = t.relnamespace
         WHERE true
        """ + ScopeFilter + """
         ORDER BY ui.idx_scan, ui.indexrelid
         LIMIT @cap
        """;

    /// <summary>16+: <c>last_idx_scan</c> says when an index was last read.</summary>
    internal const string Usage16Sql = UsageSelect + " ui.last_idx_scan AT TIME ZONE 'UTC'\n" + UsageFrom;

    internal const string UsageSql = UsageSelect + " NULL::timestamp\n" + UsageFrom;

    internal const string ResetSql = "SELECT stats_reset AT TIME ZONE 'UTC' FROM pg_stat_database WHERE datname = current_database()";

    protected override async Task<Scope> ResolveScopeAsync(DbaSession session, DbaNodeId? id, CancellationToken ct)
    {
        if (id is null)
            return new Scope(null, null, null, null);
        string? database = null;
        if (id.TryNumber('d', out var dbOid))
        {
            await using var conn = await session.OpenAsync(ct);
            await using var cmd = session.Command(conn, DatabaseSql);
            Long(cmd, "@d", dbOid);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct))
                throw Missing(id);
            database = r.GetBoolean(1) ? null : r.GetString(0);
        }
        long? nsp = id.TryNumber('n', out var n) ? n : null;
        long? rel = id.TryNumber('r', out var rr) ? rr : null;
        long? index = id.TryNumber('i', out var i) ? i : null;
        if (index is not null && rel is null)
            throw DbaNodeRefCodec.Invalid();
        if (nsp is not null || rel is not null)
        {
            await using var conn = await session.OpenAsync(database, ct);
            await using var cmd = session.Command(conn, ScopeSql);
            Bind(cmd, new Scope(null, nsp, rel, index));
            await using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            if (!r.GetBoolean(0) || !r.GetBoolean(1) || !r.GetBoolean(2))
                throw Missing(id);
        }
        return new Scope(database, nsp, rel, index);
    }

    private static void Bind(DbCommand cmd, Scope scope)
    {
        Long(cmd, "@n", scope.NamespaceId);
        Long(cmd, "@r", scope.RelationId);
        Long(cmd, "@i", scope.IndexId);
    }

    protected override async Task<IReadOnlyList<IndexInfo>> IndexesAsync(DbaSession session, DbConnection conn, Scope scope, CancellationToken ct)
    {
        var list = new List<IndexInfo>();
        await using var cmd = session.Command(conn, IndexesSql);
        Bind(cmd, scope);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var dbOid = r.GetInt64(0);
            var tableOid = r.GetInt64(3);
            var indexOid = r.GetInt64(4);
            var keyCount = Convert.ToInt32(r.GetValue(10), System.Globalization.CultureInfo.InvariantCulture);
            var columns = r.GetFieldValue<string[]>(11);
            var descending = r.GetFieldValue<bool[]>(12);
            var keys = columns.Take(keyCount).Select((c, k) => new IndexKeyColumn(c, k < descending.Length && descending[k])).ToList();
            var includes = columns.Skip(keyCount).ToList();
            var amName = r.GetString(6);
            var primary = r.GetBoolean(8);
            var tableRef = DbaNodeRefCodec.For(BifrostDbProvider.PostgreSql).Number('d', dbOid).Number('r', tableOid).Ref(DbaNodeKinds.Table);
            var indexRef = DbaNodeRefCodec.For(BifrostDbProvider.PostgreSql).Number('d', dbOid).Number('r', tableOid).Number('i', indexOid).Ref(DbaNodeKinds.Index);
            list.Add(new IndexInfo(
                indexRef, tableRef, r.GetString(1), r.GetString(2), r.GetString(5), amName,
                keys, includes, [],
                IndexOverlap.NormalizeFilter(GetString(r, 13)),
                Unique: r.GetBoolean(7),
                Primary: primary,
                ConstraintBacking: primary || r.GetBoolean(14),
                CoversAllColumns: false,
                Comparable: amName == "btree",
                Invalid: !r.GetBoolean(9)));
        }
        return list;
    }

    protected override async Task<DbaSection<IReadOnlyList<IndexPhysical>>> PhysicalAsync(
        DbaSession session, DbConnection conn, Scope scope, IReadOnlyList<IndexInfo> indexes, DbaScanMode mode, CancellationToken ct)
    {
        var byOid = indexes.ToDictionary(i => DbaNodeRefCodec.Parse(i.Ref.Id, BifrostDbProvider.PostgreSql).Number('i'));
        var estimates = new List<(IndexInfo Index, long Bytes, long Pages, double? Density, double? Dead)>();
        await using (var cmd = session.Command(conn, EstimateSql))
        {
            Bind(cmd, scope);
            Long(cmd, "@cap", IndexHealthAssembler.RowCap + 1);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (!byOid.TryGetValue(r.GetInt64(0), out var index))
                    continue;
                var bytes = r.GetInt64(1);
                var block = r.GetInt32(2);
                var pages = block > 0 ? bytes / block : 0;
                var density = r.GetBoolean(7) && !r.GetBoolean(5)
                    ? EstimateDensity(GetDouble(r, 3), GetDouble(r, 4), pages, block)
                    : null;
                estimates.Add((index, bytes, pages, density, GetDouble(r, 6)));
            }
        }

        var measured = new Dictionary<long, (double? Density, double? Fragmentation)>();
        var dead = new Dictionary<long, double?>();
        var notes = new List<DbaUnavailable>();
        if (mode == DbaScanMode.Quick)
        {
            notes.Add(new DbaUnavailable(DbaReasonCode.NotApplicable, QuickSentence, null, DbaFeatures.IndexHealth));
        }
        else if (!session.Capabilities.Has(DbaCapabilityFlags.PgStatTuple))
        {
            notes.Add(new DbaUnavailable(DbaReasonCode.ExtensionMissing, EstimatedSentence, PgStatTupleRemedy, DbaFeatures.IndexHealth));
        }
        else
        {
            try
            {
                await ReadAsync(session, conn, MeasureSql, scope, ct, r => measured[r.GetInt64(0)] = (GetDouble(r, 1), GetDouble(r, 2)));
                if (mode == DbaScanMode.Detailed)
                    await ReadAsync(session, conn, DeadSql, scope, ct, r => dead[r.GetInt64(0)] = GetDouble(r, 1));
            }
            catch (DbException ex) when (DbaErrorClassifier.TryUnavailable(ex, BifrostDbProvider.PostgreSql, DbaFeatures.IndexHealth, out var why))
            {
                notes.Add(why.Code == DbaReasonCode.Permission
                    ? new DbaUnavailable(DbaReasonCode.Permission, ScanPermissionSentence, ScanPermissionRemedy, DbaFeatures.IndexHealth)
                    : new DbaUnavailable(DbaReasonCode.ExtensionMissing, EstimatedSentence, PgStatTupleRemedy, DbaFeatures.IndexHealth));
            }
        }

        var rows = estimates.Select(e =>
        {
            var oid = DbaNodeRefCodec.Parse(e.Index.Ref.Id, BifrostDbProvider.PostgreSql).Number('i');
            if (measured.TryGetValue(oid, out var m))
            {
                return new IndexPhysical(e.Index, e.Index.Ref, null, e.Bytes, e.Pages, m.Fragmentation, m.Density,
                    dead.TryGetValue(oid, out var d) ? d : e.Dead, "measured");
            }
            return new IndexPhysical(e.Index, e.Index.Ref, null, e.Bytes, e.Pages, null, e.Density, e.Dead, "estimated");
        }).ToList();
        return DbaSection<IReadOnlyList<IndexPhysical>>.PartialOf(rows, notes);
    }

    /// <summary>
    /// The leaf density a b-tree of <paramref name="tuples"/> entries of <paramref name="width"/>
    /// data bytes would have in <paramref name="pages"/> pages: the share of the leaf space its
    /// tuples fill. Null when the table was never analyzed or the index is empty.
    /// </summary>
    internal static double? EstimateDensity(double? tuples, double? width, long pages, int blockSize)
    {
        if (tuples is null or < 0 || width is null || pages < 2 || blockSize <= 0)
            return null;
        const int indexTupleHeader = 8, linePointer = 4, pageHeader = 24, btreeSpecial = 16;
        var data = Math.Ceiling(width.Value / 8.0) * 8;
        var tupleBytes = indexTupleHeader + data + linePointer;
        var leafPages = pages - 1; // the metapage
        var usable = (double)(blockSize - pageHeader - btreeSpecial);
        var density = 100.0 * tuples.Value * tupleBytes / (leafPages * usable);
        return Math.Min(100, density);
    }

    protected override async Task<DbaSection<UsageResult>> UsageAsync(
        DbaSession session, DbConnection conn, Scope scope, IReadOnlyList<IndexInfo> indexes, CancellationToken ct)
    {
        var byOid = indexes.ToDictionary(i => DbaNodeRefCodec.Parse(i.Ref.Id, BifrostDbProvider.PostgreSql).Number('i'));
        var rows = new List<IndexUsage>();
        var sql = session.Capabilities.MajorVersion >= 16 ? Usage16Sql : UsageSql;
        await using (var cmd = session.Command(conn, sql))
        {
            Bind(cmd, scope);
            Long(cmd, "@cap", IndexHealthAssembler.RowCap + 1);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (!byOid.TryGetValue(r.GetInt64(0), out var index))
                    continue;
                rows.Add(new IndexUsage(index, null, GetLong(r, 1), null, GetLong(r, 2),
                    IndexHealthAssembler.Iso(r.IsDBNull(3) ? (DateTime?)null : r.GetDateTime(3))));
            }
        }
        DateTimeOffset? since = null;
        await using (var cmd = session.Command(conn, ResetSql))
        {
            if (await cmd.ExecuteScalarAsync(ct) is DateTime reset)
                since = new DateTimeOffset(DateTime.SpecifyKind(reset, DateTimeKind.Utc));
        }
        return DbaSection<UsageResult>.Ok(new UsageResult(rows, since));
    }

    private static async Task ReadAsync(DbaSession session, DbConnection conn, string sql, Scope scope, CancellationToken ct, Action<DbDataReader> row)
    {
        await using var cmd = session.Command(conn, sql);
        Bind(cmd, scope);
        Long(cmd, "@cap", IndexHealthAssembler.RowCap + 1);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            row(r);
    }
}
