using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Probe;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;
using static BifrostQL.Dba.Catalog.DbaCatalogKit;

namespace BifrostQL.Dba.Catalog;

/// <summary>
/// SQL Server (spec 1.1, 2a): server → databases → {filegroups → files, log files} | schemas →
/// tables → indexes → partitions, with allocation units as detail rows. Sizes and exact row counts
/// come from <c>sys.dm_db_partition_stats</c>; without VIEW DATABASE STATE the same queries run on
/// <c>sys.partitions</c> (rows only) and the section says why sizes are missing. A database is
/// read on its own connection (Initial Catalog = the name <c>sys.databases</c> returns for the
/// ref's id, after HAS_DBACCESS and ONLINE), so every catalog query is constant text with
/// parameters; only catalog-returned names are quoted into the COUNT and DDL text.
/// </summary>
public sealed class SqlServerCatalog : IDbaCatalog
{
    private const BifrostDbProvider Engine = BifrostDbProvider.SqlServer;
    private const char D = 'd', S = 's', O = 'o', I = 'i', P = 'p', F = 'f', G = 'g';

    public const string NoAccessReason = "Your login has no access to this database.";
    public const string SizesNeedStateSentence = "Sizes need VIEW DATABASE STATE; row counts still show.";
    public const string LastUsedSentence = "Last used needs VIEW SERVER STATE.";
    public const string DatabaseSizesSentence = "Database sizes need VIEW ANY DEFINITION.";

    private static readonly DbaColumnSpec[] ServerColumns = [ColReserved, ColData];
    private static readonly DbaColumnSpec[] DatabaseColumns = [ColRows, ColReserved, ColUsed, ColFree];
    private static readonly DbaColumnSpec[] FileColumns = [ColReserved, ColUsed, ColFree];
    private static readonly DbaColumnSpec[] TableColumns = [ColRows, ColReserved, ColUsed, ColData, ColIndex, ColCompression, ColLastUsed];
    private static readonly DbaColumnSpec[] IndexColumns = [ColRows, ColReserved, ColUsed, ColCompression, ColLastUsed];
    private static readonly DbaColumnSpec[] PartitionColumns = [ColRows, ColReserved, ColUsed, ColCompression];

    // The partition-level size source, and its rows-only fallback for a login without VIEW
    // DATABASE STATE. Both are constants; a query picks one by text substitution.
    private const string StatsSource = """
        (SELECT partition_id, object_id, index_id, partition_number, row_count,
                reserved_page_count, used_page_count, in_row_data_page_count, lob_used_page_count, row_overflow_used_page_count
           FROM sys.dm_db_partition_stats)
        """;
    private const string RowsOnlySource = """
        (SELECT partition_id, object_id, index_id, partition_number, rows AS row_count,
                CAST(NULL AS bigint) AS reserved_page_count, CAST(NULL AS bigint) AS used_page_count,
                CAST(NULL AS bigint) AS in_row_data_page_count, CAST(NULL AS bigint) AS lob_used_page_count,
                CAST(NULL AS bigint) AS row_overflow_used_page_count
           FROM sys.partitions)
        """;

    // ---- SQL ---------------------------------------------------------------------------

    private const string ServerSql = """
        SELECT CAST(SERVERPROPERTY('ServerName') AS nvarchar(256)),
               (SELECT SUM(CAST(size AS bigint)) * 8192 FROM sys.master_files),
               (SELECT SUM(CASE WHEN type = 0 THEN CAST(size AS bigint) END) * 8192 FROM sys.master_files)
        """;

    private const string DatabasesSql = """
        SELECT d.database_id, d.name, d.state_desc, ISNULL(HAS_DBACCESS(d.name), 0), d.is_read_only,
               f.data_bytes, f.log_bytes, CASE WHEN d.database_id = DB_ID() THEN 1 ELSE 0 END
          FROM sys.databases d
          LEFT JOIN (SELECT database_id,
                            SUM(CASE WHEN type = 0 THEN CAST(size AS bigint) END) * 8192 AS data_bytes,
                            SUM(CASE WHEN type = 1 THEN CAST(size AS bigint) END) * 8192 AS log_bytes
                       FROM sys.master_files GROUP BY database_id) f ON f.database_id = d.database_id
         ORDER BY CASE WHEN d.database_id = DB_ID() THEN 0 WHEN d.database_id <= 4 THEN 2 ELSE 1 END, d.name
        OFFSET @off ROWS FETCH NEXT @lim ROWS ONLY
        """;

    private const string ResolveDatabaseSql =
        "SELECT name, state_desc, ISNULL(HAS_DBACCESS(name), 0), CASE WHEN database_id = DB_ID() THEN 1 ELSE 0 END FROM sys.databases WHERE database_id = @d";

    // Filegroups (grp 0), log files (grp 1) and schemas that own user tables (grp 2), one page.
    private const string DatabaseChildrenSql = """
        SELECT grp, id, name, kind, reserved, used, is_default FROM (
            SELECT 0 AS grp, ds.data_space_id AS id, ds.name, ds.type_desc AS kind,
                   SUM(CAST(f.size AS bigint)) * 8192 AS reserved,
                   SUM(CAST(FILEPROPERTY(f.name, 'SpaceUsed') AS bigint)) * 8192 AS used,
                   CAST(ds.is_default AS int) AS is_default
              FROM sys.data_spaces ds
              LEFT JOIN sys.database_files f ON f.data_space_id = ds.data_space_id
             WHERE ds.type IN ('FG', 'FD', 'FX')
             GROUP BY ds.data_space_id, ds.name, ds.type_desc, ds.is_default
            UNION ALL
            SELECT 1, f.file_id, f.name, f.type_desc, CAST(f.size AS bigint) * 8192,
                   CAST(FILEPROPERTY(f.name, 'SpaceUsed') AS bigint) * 8192, 0
              FROM sys.database_files f WHERE f.type = 1
            UNION ALL
            SELECT 2, s.schema_id, s.name, 'SCHEMA', NULL, NULL, 0
              FROM sys.schemas s
             WHERE EXISTS (SELECT 1 FROM sys.tables t WHERE t.schema_id = s.schema_id AND t.is_ms_shipped = 0)
        ) u
        ORDER BY grp, name
        OFFSET @off ROWS FETCH NEXT @lim ROWS ONLY
        """;

    private const string SchemaStatsSql = """
        SELECT t.schema_id,
               SUM(CASE WHEN ps.index_id < 2 THEN ps.row_count ELSE 0 END),
               SUM(ps.reserved_page_count) * 8192,
               SUM(ps.used_page_count) * 8192
          FROM sys.tables t JOIN {stats} ps ON ps.object_id = t.object_id
         WHERE t.is_ms_shipped = 0
         GROUP BY t.schema_id
        """;

    private const string FilesSql = """
        SELECT f.file_id, f.name, CAST(f.size AS bigint) * 8192, CAST(FILEPROPERTY(f.name, 'SpaceUsed') AS bigint) * 8192, f.state_desc
          FROM sys.database_files f
         WHERE f.data_space_id = @g
         ORDER BY f.file_id
        OFFSET @off ROWS FETCH NEXT @lim ROWS ONLY
        """;

    private const string TablesSql = """
        SELECT t.object_id, t.name, st.rows, st.reserved, st.used, st.data_used, st.index_used, st.parts,
               CASE WHEN EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = t.object_id AND i.index_id = 0) THEN 1 ELSE 0 END,
               CASE WHEN EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = t.object_id AND i.type IN (5, 6)) THEN 1 ELSE 0 END,
               (SELECT TOP (1) p.data_compression_desc FROM sys.partitions p WHERE p.object_id = t.object_id AND p.index_id < 2 ORDER BY p.partition_number),
               CASE WHEN EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = t.object_id AND i.index_id > 0) THEN 1 ELSE 0 END
          FROM sys.tables t
         OUTER APPLY (
            SELECT SUM(CASE WHEN ps.index_id < 2 THEN ps.row_count END) AS rows,
                   SUM(ps.reserved_page_count) * 8192 AS reserved,
                   SUM(ps.used_page_count) * 8192 AS used,
                   SUM(CASE WHEN ps.index_id < 2 THEN ps.used_page_count END) * 8192 AS data_used,
                   SUM(CASE WHEN ps.index_id > 1 THEN ps.used_page_count ELSE 0 END) * 8192 AS index_used,
                   SUM(CASE WHEN ps.index_id < 2 THEN 1 ELSE 0 END) AS parts
              FROM {stats} ps WHERE ps.object_id = t.object_id) st
         WHERE t.schema_id = @s AND t.is_ms_shipped = 0 AND (@o IS NULL OR t.object_id = @o)
         ORDER BY st.reserved DESC, st.rows DESC, t.name
        OFFSET @off ROWS FETCH NEXT @lim ROWS ONLY
        """;

    private const string IndexesSql = """
        SELECT i.index_id, i.name, i.type_desc, i.is_unique, i.is_primary_key, i.is_disabled, i.has_filter,
               st.rows, st.reserved, st.used, st.parts,
               (SELECT TOP (1) p.data_compression_desc FROM sys.partitions p WHERE p.object_id = i.object_id AND p.index_id = i.index_id ORDER BY p.partition_number),
               i.is_unique_constraint
          FROM sys.indexes i
         OUTER APPLY (
            SELECT SUM(ps.row_count) AS rows, SUM(ps.reserved_page_count) * 8192 AS reserved,
                   SUM(ps.used_page_count) * 8192 AS used, COUNT(*) AS parts
              FROM {stats} ps WHERE ps.object_id = i.object_id AND ps.index_id = i.index_id) st
         WHERE i.object_id = @o AND i.is_hypothetical = 0 AND (@i IS NULL OR i.index_id = @i)
         ORDER BY i.index_id
        OFFSET @off ROWS FETCH NEXT @lim ROWS ONLY
        """;

    // A partition's range: RANGE RIGHT holds [boundary(n-1), boundary(n)), RANGE LEFT holds (boundary(n-1), boundary(n)].
    private const string PartitionsSql = """
        SELECT ps.partition_number, ps.row_count, ps.reserved_page_count * 8192, ps.used_page_count * 8192,
               p.data_compression_desc, fg.name, pf.boundary_value_on_right,
               CONVERT(nvarchar(200), lo.value, 121), CONVERT(nvarchar(200), hi.value, 121)
          FROM {stats} ps
          JOIN sys.partitions p ON p.partition_id = ps.partition_id
          JOIN sys.indexes i ON i.object_id = ps.object_id AND i.index_id = ps.index_id
          LEFT JOIN sys.partition_schemes sch ON sch.data_space_id = i.data_space_id
          LEFT JOIN sys.partition_functions pf ON pf.function_id = sch.function_id
          LEFT JOIN sys.destination_data_spaces dds ON dds.partition_scheme_id = sch.data_space_id AND dds.destination_id = ps.partition_number
          LEFT JOIN sys.filegroups fg ON fg.data_space_id = COALESCE(dds.data_space_id, i.data_space_id)
          LEFT JOIN sys.partition_range_values lo ON lo.function_id = pf.function_id AND lo.boundary_id = ps.partition_number - 1
          LEFT JOIN sys.partition_range_values hi ON hi.function_id = pf.function_id AND hi.boundary_id = ps.partition_number
         WHERE ps.object_id = @o AND ps.index_id = @i AND (@p IS NULL OR ps.partition_number = @p)
         ORDER BY ps.partition_number
        OFFSET @off ROWS FETCH NEXT @lim ROWS ONLY
        """;

    private const string UsageByTableSql = """
        SELECT object_id, MAX(v.t)
          FROM sys.dm_db_index_usage_stats u
         CROSS APPLY (VALUES (u.last_user_seek), (u.last_user_scan), (u.last_user_lookup)) v(t)
         WHERE u.database_id = DB_ID()
         GROUP BY u.object_id
        """;

    private const string UsageByIndexSql = """
        SELECT u.index_id, u.user_seeks, u.user_scans, u.user_lookups, u.user_updates,
               (SELECT MAX(t) FROM (VALUES (u.last_user_seek), (u.last_user_scan), (u.last_user_lookup)) v(t))
          FROM sys.dm_db_index_usage_stats u
         WHERE u.database_id = DB_ID() AND u.object_id = @o
        """;

    private const string ResolveObjectSql = """
        SELECT s.schema_id, s.name, o.name FROM sys.tables o JOIN sys.schemas s ON s.schema_id = o.schema_id WHERE o.object_id = @o
        """;

    // ---- tree --------------------------------------------------------------------------

    public async Task<DbaSection<DbaTreePage>> TreeChildrenAsync(DbaSession session, DbaTreeChildrenRequest request, CancellationToken ct)
    {
        var missing = new List<DbaUnavailable>();
        if (request.Parent is null)
        {
            await using var conn = await session.OpenAsync(ct);
            var server = await FirstAsync(session, conn, ServerSql, null, r => (Name: r.StrOr(0, "SQL Server"), Total: r.Long(1), Data: r.Long(2)), ct);
            var edition = session.Capabilities.Edition;
            var node = Node(new DbaNodeRef(DbaNodeKinds.Server, DbaNodeRefCodec.For(Engine).Build()), server.Name, true,
                new DbaNodeMetrics(ReservedBytes: server.Total, DataBytes: server.Data),
                edition is null ? null : [edition]);
            return DbaSection<DbaTreePage>.Ok(Page([node], request, ServerColumns));
        }

        var parent = request.Parent;
        var id = DbaNodeRefCodec.Parse(parent, Engine);
        if (parent.Kind == DbaNodeKinds.Server)
        {
            await using var conn = await session.OpenAsync(ct);
            var dbs = await ReadAsync(session, conn, DatabasesSql, cmd => Paging(cmd, request), DatabaseRow, ct);
            if (dbs.Count > 0 && dbs.All(n => n.Metrics.ReservedBytes is null))
                missing.Add(new DbaUnavailable(DbaReasonCode.Permission, DatabaseSizesSentence, "GRANT VIEW ANY DEFINITION TO <your login>;", DbaFeatures.Space));
            return Section(Page(dbs, request, DatabaseColumns), missing);
        }

        var db = await ResolveDatabaseAsync(session, parent, id, ct);
        if (db.Unavailable is not null)
            return DbaSection<DbaTreePage>.Missing(db.Unavailable);
        await using var dbConn = await session.OpenAsync(db.Name, ct);
        var dbId = id.Number(D);
        switch (parent.Kind)
        {
            case DbaNodeKinds.Database:
                return Section(Page(await DatabaseChildrenAsync(session, dbConn, dbId, request, missing, ct), request, DatabaseColumns), missing);
            case DbaNodeKinds.Filegroup:
            {
                var g = id.Number(G);
                var files = await ReadAsync(session, dbConn, FilesSql, cmd =>
                {
                    DbaSession.Param(cmd, "@g", (int)g);
                    Paging(cmd, request);
                }, r => Node(
                    DbaNodeRefCodec.For(Engine).Number(D, dbId).Number(G, g).Number(F, r.LongOr(0, 0)).Ref(DbaNodeKinds.File),
                    r.StrOr(1, ""), false, FileMetrics(r.Long(2), r.Long(3)),
                    Badges((r.Str(4) is { } st && st != "ONLINE", "offline"))), ct);
                return Section(Page(files, request, FileColumns), missing);
            }
            case DbaNodeKinds.Schema:
            {
                var s = id.Number(S);
                var usage = await UsageByTableAsync(session, dbConn, missing, ct);
                var tables = await WithStatsAsync(session, dbConn, TablesSql, cmd =>
                {
                    DbaSession.Param(cmd, "@s", (int)s);
                    DbaSession.Param(cmd, "@o", null);
                    Paging(cmd, request);
                }, r => TableNode(dbId, s, r, usage), missing, ct);
                return Section(Page(tables, request, TableColumns), missing);
            }
            case DbaNodeKinds.Table:
            {
                var (schemaId, _, _) = await ResolveObjectAsync(session, dbConn, parent, id.Number(O), ct);
                var o = id.Number(O);
                var usage = await UsageByIndexAsync(session, dbConn, o, missing, ct);
                var indexes = await WithStatsAsync(session, dbConn, IndexesSql, cmd =>
                {
                    DbaSession.Param(cmd, "@o", (int)o);
                    DbaSession.Param(cmd, "@i", null);
                    Paging(cmd, request);
                }, r => IndexNode(dbId, o, r, usage), missing, ct);
                _ = schemaId;
                return Section(Page(indexes, request, IndexColumns), missing);
            }
            case DbaNodeKinds.Index:
            {
                var o = id.Number(O);
                await ResolveObjectAsync(session, dbConn, parent, o, ct);
                var i = id.Number(I);
                var parts = await WithStatsAsync(session, dbConn, PartitionsSql, cmd =>
                {
                    DbaSession.Param(cmd, "@o", (int)o);
                    DbaSession.Param(cmd, "@i", (int)i);
                    DbaSession.Param(cmd, "@p", null);
                    Paging(cmd, request);
                }, r => PartitionNode(dbId, o, i, r), missing, ct);
                return Section(Page(parts, request, PartitionColumns), missing);
            }
            default:
                throw Unsupported();
        }
    }

    private static DbaNode DatabaseRow(Row r)
    {
        var id = r.LongOr(0, 0);
        var name = r.StrOr(1, "");
        var state = r.StrOr(2, "ONLINE");
        var access = r.Bool(3);
        var online = string.Equals(state, "ONLINE", StringComparison.OrdinalIgnoreCase);
        var data = r.Long(5);
        var log = r.Long(6);
        string? disabled = !online ? $"This database is {state.ToLowerInvariant()}." : !access ? NoAccessReason : null;
        return Node(
            DbaNodeRefCodec.For(Engine).Number(D, id).Ref(DbaNodeKinds.Database),
            name, disabled is null,
            new DbaNodeMetrics(ReservedBytes: data is null && log is null ? null : (data ?? 0) + (log ?? 0), DataBytes: data),
            Badges((r.Bool(7), "current"), (id <= 4, "system"), (r.Bool(4), "read-only")),
            disabled);
    }

    private static async Task<List<DbaNode>> DatabaseChildrenAsync(DbaSession session, DbConnection conn, long dbId, DbaTreeChildrenRequest request, List<DbaUnavailable> missing, CancellationToken ct)
    {
        var rows = await ReadAsync(session, conn, DatabaseChildrenSql, cmd => Paging(cmd, request),
            r => (Grp: r.LongOr(0, 0), Id: r.LongOr(1, 0), Name: r.StrOr(2, ""), Kind: r.StrOr(3, ""), Reserved: r.Long(4), Used: r.Long(5), Default: r.Bool(6)), ct);
        Dictionary<long, (long? Rows, long? Reserved, long? Used)> stats = [];
        if (rows.Any(r => r.Grp == 2))
        {
            var list = await WithStatsAsync(session, conn, SchemaStatsSql, null,
                r => (Id: r.LongOr(0, 0), Rows: r.Long(1), Reserved: r.Long(2), Used: r.Long(3)), missing, ct);
            stats = list.ToDictionary(x => x.Id, x => (x.Rows, x.Reserved, x.Used));
        }
        return rows.Select(r => r.Grp switch
        {
            0 => Node(DbaNodeRefCodec.For(Engine).Number(D, dbId).Number(G, r.Id).Ref(DbaNodeKinds.Filegroup), r.Name, true,
                FileMetrics(r.Reserved, r.Used), Badges((r.Default, "default"), (r.Kind != "ROWS_FILEGROUP", r.Kind.ToLowerInvariant().Replace('_', '-')))),
            1 => Node(DbaNodeRefCodec.For(Engine).Number(D, dbId).Number(F, r.Id).Ref(DbaNodeKinds.File), r.Name, false,
                FileMetrics(r.Reserved, r.Used), ["log"]),
            _ => Node(DbaNodeRefCodec.For(Engine).Number(D, dbId).Number(S, r.Id).Ref(DbaNodeKinds.Schema), r.Name, true,
                stats.TryGetValue(r.Id, out var s)
                    ? new DbaNodeMetrics(Rows: s.Rows, ReservedBytes: s.Reserved, UsedBytes: s.Used, FreeBytes: s.Reserved - s.Used)
                    : new DbaNodeMetrics()),
        }).ToList();
    }

    private static DbaNodeMetrics FileMetrics(long? reserved, long? used) =>
        new(ReservedBytes: reserved, UsedBytes: used, FreeBytes: reserved is { } r && used is { } u ? r - u : null);

    private static DbaNode TableNode(long dbId, long schemaId, Row r, IReadOnlyDictionary<long, DateTime?> usage)
    {
        var o = r.LongOr(0, 0);
        var parts = r.LongOr(7, 1);
        return Node(
            DbaNodeRefCodec.For(Engine).Number(D, dbId).Number(S, schemaId).Number(O, o).Ref(DbaNodeKinds.Table),
            r.StrOr(1, ""), r.Bool(11) || r.Bool(8),
            new DbaNodeMetrics(
                Rows: r.Long(2), ReservedBytes: r.Long(3), UsedBytes: r.Long(4), DataBytes: r.Long(5), IndexBytes: r.Long(6),
                FreeBytes: r.Long(3) - r.Long(4), Compression: Compression(r.Str(10)),
                LastUsed: usage.TryGetValue(o, out var t) ? Iso(t) : null),
            Badges((r.Bool(8), "heap"), (r.Bool(9), "columnstore"), (parts > 1, "partitioned")));
    }

    private static DbaNode IndexNode(long dbId, long objectId, Row r, IReadOnlyDictionary<long, IndexUsage>? usage)
    {
        var i = r.LongOr(0, 0);
        var type = r.StrOr(2, "");
        var pk = r.Bool(4);
        var unique = r.Bool(3);
        var constraint = pk || r.Bool(12);
        var used = usage is not null && usage.TryGetValue(i, out var u) ? u : null;
        var unused = usage is not null && i > 1 && !constraint && (used is null || used.Reads == 0);
        return Node(
            DbaNodeRefCodec.For(Engine).Number(D, dbId).Number(O, objectId).Number(I, i).Ref(DbaNodeKinds.Index),
            r.Str(1) ?? "Heap",
            r.LongOr(10, 1) > 1,
            new DbaNodeMetrics(Rows: r.Long(7), ReservedBytes: r.Long(8), UsedBytes: r.Long(9), FreeBytes: r.Long(8) - r.Long(9),
                Compression: Compression(r.Str(11)), LastUsed: Iso(used?.Last)),
            Badges(
                (i == 0, "heap"), (i == 1 && type.Contains("CLUSTERED", StringComparison.Ordinal) && !type.Contains("COLUMNSTORE", StringComparison.Ordinal), "clustered"),
                (type.Contains("COLUMNSTORE", StringComparison.Ordinal), "columnstore"),
                (pk, "primary-key"), (unique && !pk, "unique"), (r.Bool(5), "disabled"), (r.Bool(6), "filtered"),
                (r.LongOr(10, 1) > 1, "partitioned"), (unused, "unused")));
    }

    private static DbaNode PartitionNode(long dbId, long objectId, long indexId, Row r)
    {
        var n = r.LongOr(0, 0);
        return Node(
            DbaNodeRefCodec.For(Engine).Number(D, dbId).Number(O, objectId).Number(I, indexId).Number(P, n).Ref(DbaNodeKinds.Partition),
            PartitionName(n, r.Bool(6), r.Str(7), r.Str(8)),
            false,
            new DbaNodeMetrics(Rows: r.Long(1), ReservedBytes: r.Long(2), UsedBytes: r.Long(3), FreeBytes: r.Long(2) - r.Long(3), Compression: Compression(r.Str(4))),
            r.Str(5) is { } fg ? ["filegroup " + fg] : null);
    }

    /// <summary>"3 · 1000 ≤ key &lt; 2000" (RANGE RIGHT) or "3 · 1000 &lt; key ≤ 2000" (RANGE LEFT).</summary>
    internal static string PartitionName(long number, bool rangeRight, string? low, string? high)
    {
        var n = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (low is null && high is null)
            return n;
        var (lowOp, highOp) = rangeRight ? ("≤", "<") : ("<", "≤");
        var range = (low, high) switch
        {
            (null, { } h) => $"key {highOp} {h}",
            ({ } l, null) => $"{l} {lowOp} key",
            _ => $"{low} {lowOp} key {highOp} {high}",
        };
        return $"{n} · {range}";
    }

    private static string? Compression(string? desc) => desc is null or "NONE" ? null : desc.ToLowerInvariant();

    private sealed record IndexUsage(long Seeks, long Scans, long Lookups, long Updates, DateTime? Last)
    {
        public long Reads => Seeks + Scans + Lookups;
    }

    private static async Task<IReadOnlyDictionary<long, DateTime?>> UsageByTableAsync(DbaSession session, DbConnection conn, List<DbaUnavailable> missing, CancellationToken ct)
    {
        if (!session.Capabilities.Has(DbaCapabilityFlags.ViewServerState))
        {
            missing.Add(new DbaUnavailable(DbaReasonCode.Permission, LastUsedSentence, SqlServerProbe.ViewServerStateRemedy, DbaFeatures.IndexUsage));
            return new Dictionary<long, DateTime?>();
        }
        var rows = await TryReadAsync(session, conn, UsageByTableSql, null, r => (Id: r.LongOr(0, 0), Last: r.Time(1)),
            missing, LastUsedSentence, SqlServerProbe.ViewServerStateRemedy, ct);
        return rows?.ToDictionary(x => x.Id, x => x.Last) ?? new Dictionary<long, DateTime?>();
    }

    private static async Task<IReadOnlyDictionary<long, IndexUsage>?> UsageByIndexAsync(DbaSession session, DbConnection conn, long objectId, List<DbaUnavailable> missing, CancellationToken ct)
    {
        if (!session.Capabilities.Has(DbaCapabilityFlags.ViewServerState))
        {
            missing.Add(new DbaUnavailable(DbaReasonCode.Permission, LastUsedSentence, SqlServerProbe.ViewServerStateRemedy, DbaFeatures.IndexUsage));
            return null;
        }
        var rows = await TryReadAsync(session, conn, UsageByIndexSql, cmd => DbaSession.Param(cmd, "@o", (int)objectId),
            r => (Id: r.LongOr(0, 0), U: new IndexUsage(r.LongOr(1, 0), r.LongOr(2, 0), r.LongOr(3, 0), r.LongOr(4, 0), r.Time(5))),
            missing, LastUsedSentence, SqlServerProbe.ViewServerStateRemedy, ct);
        return rows?.ToDictionary(x => x.Id, x => x.U);
    }

    /// <summary>
    /// Runs a {stats} query on <c>sys.dm_db_partition_stats</c>; a login without VIEW DATABASE
    /// STATE gets the same query on <c>sys.partitions</c> (rows, no sizes) and a partial note.
    /// </summary>
    private static async Task<List<T>> WithStatsAsync<T>(DbaSession session, DbConnection conn, string template, Action<DbCommand>? bind, Func<Row, T> map, List<DbaUnavailable> missing, CancellationToken ct)
    {
        var full = await TryReadAsync(session, conn, template.Replace("{stats}", StatsSource, StringComparison.Ordinal), bind, map,
            missing, SizesNeedStateSentence, SqlServerProbe.ViewDatabaseStateRemedy, ct);
        return full ?? await ReadAsync(session, conn, template.Replace("{stats}", RowsOnlySource, StringComparison.Ordinal), bind, map, ct);
    }

    private sealed record Db(string Name, bool Current, DbaUnavailable? Unavailable);

    /// <summary>The database a ref names: its catalog name, or why it cannot be opened; a missing id is the lookup miss.</summary>
    private static async Task<Db> ResolveDatabaseAsync(DbaSession session, DbaNodeRef node, DbaNodeId id, CancellationToken ct)
    {
        await using var conn = await session.OpenAsync(ct);
        var row = await FirstAsync(session, conn, ResolveDatabaseSql, cmd => DbaSession.Param(cmd, "@d", (int)id.Number(D)),
            r => (Name: r.StrOr(0, ""), State: r.StrOr(1, "ONLINE"), Access: r.Bool(2), Current: r.Bool(3)), ct);
        if (row.Name is null or "")
            throw Gone(node, nameof(SqlServerCatalog));
        if (!string.Equals(row.State, "ONLINE", StringComparison.OrdinalIgnoreCase))
            return new Db(row.Name, row.Current, new DbaUnavailable(DbaReasonCode.FeatureOff, $"This database is {row.State.ToLowerInvariant()}.", null, DbaFeatures.Tree));
        if (!row.Access)
            return new Db(row.Name, row.Current, new DbaUnavailable(DbaReasonCode.Permission, NoAccessReason, "CREATE USER <your login> FOR LOGIN <your login>;", DbaFeatures.Tree));
        return new Db(row.Name, row.Current, null);
    }

    private static async Task<(long SchemaId, string Schema, string Table)> ResolveObjectAsync(DbaSession session, DbConnection conn, DbaNodeRef node, long objectId, CancellationToken ct)
    {
        var row = await FirstAsync(session, conn, ResolveObjectSql, cmd => DbaSession.Param(cmd, "@o", (int)objectId),
            r => (r.LongOr(0, 0), r.StrOr(1, ""), r.StrOr(2, "")), ct);
        return row.Item2 is null or "" ? throw Gone(node, nameof(SqlServerCatalog)) : row;
    }

    // ---- node detail -------------------------------------------------------------------

    private const string ServerDetailSql = """
        SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)), CAST(SERVERPROPERTY('ProductLevel') AS nvarchar(128)),
               CAST(SERVERPROPERTY('Edition') AS nvarchar(128)), CAST(SERVERPROPERTY('Collation') AS nvarchar(128)),
               (SELECT COUNT(*) FROM sys.databases)
        """;

    private const string DatabaseDetailSql = """
        SELECT d.state_desc, d.recovery_model_desc, d.compatibility_level, d.collation_name, d.create_date, d.is_read_only,
               d.is_query_store_on, d.snapshot_isolation_state_desc, d.is_read_committed_snapshot_on, d.page_verify_option_desc,
               (SELECT SUM(CASE WHEN type = 0 THEN CAST(size AS bigint) END) * 8192 FROM sys.master_files m WHERE m.database_id = d.database_id),
               (SELECT SUM(CASE WHEN type = 1 THEN CAST(size AS bigint) END) * 8192 FROM sys.master_files m WHERE m.database_id = d.database_id)
          FROM sys.databases d WHERE d.database_id = @d
        """;

    private const string FilegroupDetailSql = """
        SELECT ds.name, ds.type_desc, ds.is_default, fg.is_read_only, COUNT(f.file_id),
               SUM(CAST(f.size AS bigint)) * 8192, SUM(CAST(FILEPROPERTY(f.name, 'SpaceUsed') AS bigint)) * 8192
          FROM sys.data_spaces ds
          LEFT JOIN sys.filegroups fg ON fg.data_space_id = ds.data_space_id
          LEFT JOIN sys.database_files f ON f.data_space_id = ds.data_space_id
         WHERE ds.data_space_id = @g
         GROUP BY ds.name, ds.type_desc, ds.is_default, fg.is_read_only
        """;

    private const string FileDetailSql = """
        SELECT f.name, f.type_desc, f.physical_name, CAST(f.size AS bigint) * 8192, CAST(FILEPROPERTY(f.name, 'SpaceUsed') AS bigint) * 8192,
               f.max_size, f.growth, f.is_percent_growth, f.state_desc, ds.name
          FROM sys.database_files f LEFT JOIN sys.data_spaces ds ON ds.data_space_id = f.data_space_id
         WHERE f.file_id = @f
        """;

    private const string SchemaDetailSql = """
        SELECT s.name, p.name, (SELECT COUNT(*) FROM sys.tables t WHERE t.schema_id = s.schema_id AND t.is_ms_shipped = 0)
          FROM sys.schemas s LEFT JOIN sys.database_principals p ON p.principal_id = s.principal_id
         WHERE s.schema_id = @s
        """;

    private const string TableDetailSql = """
        SELECT t.create_date, t.modify_date, t.lock_escalation_desc, t.temporal_type_desc,
               (SELECT COUNT(*) FROM sys.indexes i WHERE i.object_id = t.object_id AND i.index_id > 1 AND i.is_hypothetical = 0),
               (SELECT COUNT(*) FROM sys.columns c WHERE c.object_id = t.object_id),
               (SELECT ds.name FROM sys.indexes i JOIN sys.data_spaces ds ON ds.data_space_id = i.data_space_id WHERE i.object_id = t.object_id AND i.index_id < 2)
          FROM sys.tables t WHERE t.object_id = @o
        """;

    private const string IndexDetailSql = """
        SELECT i.name, i.type_desc, i.is_unique, i.is_primary_key, i.is_unique_constraint, i.fill_factor, i.has_filter, i.filter_definition,
               i.is_disabled, i.allow_page_locks, ds.name, i.is_padded
          FROM sys.indexes i LEFT JOIN sys.data_spaces ds ON ds.data_space_id = i.data_space_id
         WHERE i.object_id = @o AND i.index_id = @i
        """;

    private const string IndexColumnsSql = """
        SELECT c.name, ic.is_descending_key, ic.is_included_column, ic.key_ordinal
          FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
         WHERE ic.object_id = @o AND ic.index_id = @i
         ORDER BY ic.is_included_column, ic.key_ordinal, ic.index_column_id
        """;

    private const string AllocationUnitsSql = """
        SELECT au.type_desc, CAST(au.total_pages AS bigint) * 8192, CAST(au.used_pages AS bigint) * 8192, CAST(au.data_pages AS bigint) * 8192
          FROM sys.partitions p JOIN sys.allocation_units au ON au.container_id = CASE WHEN au.type = 2 THEN p.partition_id ELSE p.hobt_id END
         WHERE p.object_id = @o AND p.index_id = @i AND p.partition_number = @p
         ORDER BY au.type
        """;

    public async Task<DbaSection<DbaNodeDetail>> NodeDetailAsync(DbaSession session, DbaNodeRequest request, CancellationToken ct)
    {
        var node = request.Node;
        var id = DbaNodeRefCodec.Parse(node, Engine);
        var missing = new List<DbaUnavailable>();
        if (node.Kind == DbaNodeKinds.Server)
        {
            await using var conn = await session.OpenAsync(ct);
            var s = await FirstAsync(session, conn, ServerDetailSql, null, r => (V: r.Str(0), L: r.Str(1), E: r.Str(2), C: r.Str(3), N: r.Long(4)), ct);
            var props = new List<DbaProperty>
            {
                Prop("Version", s.V), Prop("Level", s.L), Prop("Edition", s.E), Prop("Collation", s.C), Prop("Databases", s.N, DbaUnit.Count),
            };
            var start = await TryReadAsync(session, conn, "SELECT sqlserver_start_time, cpu_count, physical_memory_kb FROM sys.dm_os_sys_info", null,
                r => (Start: r.Time(0), Cpu: r.Long(1), Mem: r.Long(2)), missing, "Uptime needs VIEW SERVER STATE.", SqlServerProbe.ViewServerStateRemedy, ct);
            if (start is { Count: > 0 })
            {
                props.Add(Prop("Started", Iso(start[0].Start), DbaUnit.Time));
                props.Add(Prop("CPUs", start[0].Cpu, DbaUnit.Count));
                props.Add(Prop("Memory", start[0].Mem * 1024, DbaUnit.Bytes));
            }
            return DbaSection<DbaNodeDetail>.PartialOf(new DbaNodeDetail(props, null, null, DatabaseColumns), Distinct(missing));
        }

        var db = await ResolveDatabaseAsync(session, node, id, ct);
        var dbId = id.Number(D);
        if (node.Kind == DbaNodeKinds.Database)
        {
            await using var conn = await session.OpenAsync(ct);
            var d = await FirstAsync(session, conn, DatabaseDetailSql, cmd => DbaSession.Param(cmd, "@d", (int)dbId), r => new[]
            {
                Prop("State", r.Str(0)), Prop("Recovery model", r.Str(1)?.ToLowerInvariant()), Prop("Compatibility level", r.Long(2), DbaUnit.Count),
                Prop("Collation", r.Str(3)), Prop("Created", r.IsoTime(4), DbaUnit.Time), Prop("Read-only", r.Bool(5)),
                Prop("Query Store", r.Bool(6) ? "on" : "off"), Prop("Snapshot isolation", r.Str(7)?.ToLowerInvariant()),
                Prop("Read committed snapshot", r.Bool(8)), Prop("Page verify", r.Str(9)?.ToLowerInvariant()),
                Prop("Data files", r.Long(10), DbaUnit.Bytes), Prop("Log files", r.Long(11), DbaUnit.Bytes),
            }, ct);
            var props = d?.ToList() ?? [];
            if (db.Unavailable is not null)
                props.Insert(0, Prop("Access", db.Unavailable.Sentence));
            return DbaSection<DbaNodeDetail>.Ok(new DbaNodeDetail(props, null, null, DatabaseColumns));
        }
        if (db.Unavailable is not null)
            return DbaSection<DbaNodeDetail>.Missing(db.Unavailable);

        await using var dbConn = await session.OpenAsync(db.Name, ct);
        switch (node.Kind)
        {
            case DbaNodeKinds.Filegroup:
            {
                var props = await FirstAsync(session, dbConn, FilegroupDetailSql, cmd => DbaSession.Param(cmd, "@g", (int)id.Number(G)), r => new[]
                {
                    Prop("Filegroup", r.Str(0)), Prop("Type", r.Str(1)?.ToLowerInvariant().Replace('_', ' ')), Prop("Default", r.Bool(2)),
                    Prop("Read-only", r.Bool(3)), Prop("Files", r.Long(4), DbaUnit.Count), Prop("Size", r.Long(5), DbaUnit.Bytes),
                    Prop("Used", r.Long(6), DbaUnit.Bytes), Prop("Free", r.Long(5) - r.Long(6), DbaUnit.Bytes),
                }, ct) ?? throw Gone(node, nameof(SqlServerCatalog));
                return DbaSection<DbaNodeDetail>.Ok(new DbaNodeDetail(props, null, null, FileColumns));
            }
            case DbaNodeKinds.File:
            {
                var props = await FirstAsync(session, dbConn, FileDetailSql, cmd => DbaSession.Param(cmd, "@f", (int)id.Number(F)), r => new[]
                {
                    Prop("File", r.Str(0)), Prop("Type", r.Str(1)?.ToLowerInvariant()), Prop("Path", r.Str(2)),
                    Prop("Size", r.Long(3), DbaUnit.Bytes), Prop("Used", r.Long(4), DbaUnit.Bytes), Prop("Free", r.Long(3) - r.Long(4), DbaUnit.Bytes),
                    Prop("Max size", r.Long(5) is -1 or null ? "unlimited" : Bytes(r.Long(5) * 8192)),
                    Prop("Growth", r.Bool(7) ? $"{r.Long(6)} %" : Bytes(r.Long(6) * 8192)),
                    Prop("State", r.Str(8)?.ToLowerInvariant()), Prop("Filegroup", r.Str(9) ?? "(log)"),
                }, ct) ?? throw Gone(node, nameof(SqlServerCatalog));
                return DbaSection<DbaNodeDetail>.Ok(new DbaNodeDetail(props, null, null, []));
            }
            case DbaNodeKinds.Schema:
            {
                var s = await FirstAsync(session, dbConn, SchemaDetailSql, cmd => DbaSession.Param(cmd, "@s", (int)id.Number(S)),
                    r => (Name: r.Str(0), Owner: r.Str(1), Tables: r.Long(2)), ct);
                if (s.Name is null)
                    throw Gone(node, nameof(SqlServerCatalog));
                var stats = await WithStatsAsync(session, dbConn, SchemaStatsSql, null, r => (Id: r.LongOr(0, 0), Rows: r.Long(1), Reserved: r.Long(2), Used: r.Long(3)), missing, ct);
                var mine = stats.FirstOrDefault(x => x.Id == id.Number(S));
                return DbaSection<DbaNodeDetail>.PartialOf(new DbaNodeDetail(
                [
                    Prop("Database", db.Name), Prop("Owner", s.Owner), Prop("Tables", s.Tables, DbaUnit.Count),
                    Prop("Rows", mine.Rows, DbaUnit.Count), Prop("Reserved", mine.Reserved, DbaUnit.Bytes), Prop("Used", mine.Used, DbaUnit.Bytes),
                ], null, null, TableColumns), Distinct(missing));
            }
            case DbaNodeKinds.Table:
            {
                var o = id.Number(O);
                var (schemaId, schema, table) = await ResolveObjectAsync(session, dbConn, node, o, ct);
                var usage = await UsageByTableAsync(session, dbConn, missing, ct);
                var t = (await WithStatsAsync(session, dbConn, TablesSql, cmd =>
                {
                    DbaSession.Param(cmd, "@s", (int)schemaId);
                    DbaSession.Param(cmd, "@o", (int)o);
                    DbaSession.Param(cmd, "@off", 0);
                    DbaSession.Param(cmd, "@lim", 1);
                }, r => TableNode(dbId, schemaId, r, usage), missing, ct)).FirstOrDefault() ?? throw Gone(node, nameof(SqlServerCatalog));
                var extra = await FirstAsync(session, dbConn, TableDetailSql, cmd => DbaSession.Param(cmd, "@o", (int)o), r => new[]
                {
                    Prop("Created", r.IsoTime(0), DbaUnit.Time), Prop("Modified", r.IsoTime(1), DbaUnit.Time),
                    Prop("Lock escalation", r.Str(2)?.ToLowerInvariant()), Prop("Temporal", r.Str(3) is "NON_TEMPORAL_TABLE" or null ? "no" : r.Str(3)!.ToLowerInvariant().Replace('_', ' ')),
                    Prop("Nonclustered indexes", r.Long(4), DbaUnit.Count), Prop("Columns", r.Long(5), DbaUnit.Count), Prop("Stored on", r.Str(6)),
                }, ct) ?? [];
                var m = t.Metrics;
                var props = new List<DbaProperty>
                {
                    Prop("Table", $"{schema}.{table}"), Prop("Database", db.Name),
                    Prop("Rows", m.Rows, DbaUnit.Count), Prop("Reserved", m.ReservedBytes, DbaUnit.Bytes), Prop("Used", m.UsedBytes, DbaUnit.Bytes),
                    Prop("Data", m.DataBytes, DbaUnit.Bytes), Prop("Indexes", m.IndexBytes, DbaUnit.Bytes), Prop("Unused", m.FreeBytes, DbaUnit.Bytes),
                    Prop("Compression", m.Compression ?? "none"), Prop("Last used", m.LastUsed, DbaUnit.Time),
                    Prop("Structure", t.Badges.Contains("heap") ? "heap" : t.Badges.Contains("columnstore") ? "columnstore" : "clustered index"),
                };
                props.AddRange(extra);
                return DbaSection<DbaNodeDetail>.PartialOf(new DbaNodeDetail(props, null, db.Current ? new DbaTableName(schema, table) : null, IndexColumns), Distinct(missing));
            }
            case DbaNodeKinds.Index:
            case DbaNodeKinds.Partition:
            {
                var o = id.Number(O);
                var i = id.Number(I);
                var (_, schema, table) = await ResolveObjectAsync(session, dbConn, node, o, ct);
                var ix = await FirstAsync(session, dbConn, IndexDetailSql, cmd =>
                {
                    DbaSession.Param(cmd, "@o", (int)o);
                    DbaSession.Param(cmd, "@i", (int)i);
                }, r => (Name: r.Str(0), Type: r.StrOr(1, ""), Unique: r.Bool(2), Pk: r.Bool(3), Uq: r.Bool(4), Fill: r.Long(5), HasFilter: r.Bool(6),
                    Filter: r.Str(7), Disabled: r.Bool(8), PageLocks: r.Bool(9), Space: r.Str(10), Padded: r.Bool(11)), ct);
                if (ix.Type is null or "")
                    throw Gone(node, nameof(SqlServerCatalog));
                if (node.Kind == DbaNodeKinds.Partition)
                    return await PartitionDetailAsync(session, dbConn, node, dbId, o, i, id.Number(P), $"{schema}.{table}", ix.Name ?? "Heap", missing, ct);

                var cols = await ReadAsync(session, dbConn, IndexColumnsSql, cmd =>
                {
                    DbaSession.Param(cmd, "@o", (int)o);
                    DbaSession.Param(cmd, "@i", (int)i);
                }, r => (Name: r.StrOr(0, ""), Desc: r.Bool(1), Included: r.Bool(2), Ordinal: r.LongOr(3, 0)), ct);
                var usage = await UsageByIndexAsync(session, dbConn, o, missing, ct);
                var u = usage is not null && usage.TryGetValue(i, out var found) ? found : null;
                var keys = cols.Where(c => !c.Included && c.Ordinal > 0).ToList();
                var includes = cols.Where(c => c.Included).ToList();
                var props = new List<DbaProperty>
                {
                    Prop("Table", $"{schema}.{table}"), Prop("Type", ix.Type.ToLowerInvariant().Replace('_', ' ')),
                    Prop("Key columns", string.Join(", ", keys.Select(c => c.Desc ? c.Name + " DESC" : c.Name))),
                    Prop("Included columns", includes.Count == 0 ? "none" : string.Join(", ", includes.Select(c => c.Name))),
                    Prop("Unique", ix.Unique), Prop("Primary key", ix.Pk), Prop("Disabled", ix.Disabled),
                    Prop("Fill factor", ix.Fill is null or 0 ? "100 (default)" : ix.Fill.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    Prop("Filter", ix.HasFilter ? ix.Filter : "none"), Prop("Stored on", ix.Space),
                };
                if (usage is not null)
                {
                    props.Add(Prop("Seeks", u?.Seeks ?? 0, DbaUnit.Count));
                    props.Add(Prop("Scans", u?.Scans ?? 0, DbaUnit.Count));
                    props.Add(Prop("Lookups", u?.Lookups ?? 0, DbaUnit.Count));
                    props.Add(Prop("Updates", u?.Updates ?? 0, DbaUnit.Count));
                    props.Add(Prop("Last read", Iso(u?.Last), DbaUnit.Time));
                }
                var ddl = i == 0 ? null : IndexDdl(session, schema, table, ix.Name ?? "", ix.Type, ix.Unique, ix.Pk, ix.Uq,
                    keys.Select(c => (c.Name, c.Desc)).ToList(), includes.Select(c => c.Name).ToList(), ix.HasFilter ? ix.Filter : null);
                return DbaSection<DbaNodeDetail>.PartialOf(new DbaNodeDetail(props, ddl, null, PartitionColumns), Distinct(missing));
            }
            default:
                throw Unsupported();
        }
    }

    private static async Task<DbaSection<DbaNodeDetail>> PartitionDetailAsync(
        DbaSession session, DbConnection conn, DbaNodeRef node, long dbId, long o, long i, long p, string table, string index, List<DbaUnavailable> missing, CancellationToken ct)
    {
        var part = (await WithStatsAsync(session, conn, PartitionsSql, cmd =>
        {
            DbaSession.Param(cmd, "@o", (int)o);
            DbaSession.Param(cmd, "@i", (int)i);
            DbaSession.Param(cmd, "@p", (int)p);
            DbaSession.Param(cmd, "@off", 0);
            DbaSession.Param(cmd, "@lim", 1);
        }, r => (Node: PartitionNode(dbId, o, i, r), Filegroup: r.Str(5)), missing, ct)).FirstOrDefault();
        if (part.Node is null)
            throw Gone(node, nameof(SqlServerCatalog));
        var props = new List<DbaProperty>
        {
            Prop("Table", table), Prop("Index", index), Prop("Partition", part.Node.Name),
            Prop("Rows", part.Node.Metrics.Rows, DbaUnit.Count), Prop("Reserved", part.Node.Metrics.ReservedBytes, DbaUnit.Bytes),
            Prop("Used", part.Node.Metrics.UsedBytes, DbaUnit.Bytes), Prop("Compression", part.Node.Metrics.Compression ?? "none"),
            Prop("Filegroup", part.Filegroup),
        };
        var units = await ReadAsync(session, conn, AllocationUnitsSql, cmd =>
        {
            DbaSession.Param(cmd, "@o", (int)o);
            DbaSession.Param(cmd, "@i", (int)i);
            DbaSession.Param(cmd, "@p", (int)p);
        }, r => Prop($"{r.StrOr(0, "").ToLowerInvariant().Replace('_', ' ')} pages", $"{Bytes(r.Long(1))} total, {Bytes(r.Long(2))} used, {Bytes(r.Long(3))} data"), ct);
        props.AddRange(units);
        return DbaSection<DbaNodeDetail>.PartialOf(new DbaNodeDetail(props, null, null, []), Distinct(missing));
    }

    /// <summary>The index's definition, for reading and copying (never executed): catalog names, dialect-quoted.</summary>
    internal static string IndexDdl(DbaSession session, string schema, string table, string name, string type, bool unique, bool pk, bool uniqueConstraint,
        IReadOnlyList<(string Name, bool Desc)> keys, IReadOnlyList<string> includes, string? filter)
    {
        var d = session.Dialect;
        var target = $"{d.EscapeIdentifier(schema)}.{d.EscapeIdentifier(table)}";
        var keyList = string.Join(", ", keys.Select(k => d.EscapeIdentifier(k.Name) + (k.Desc ? " DESC" : " ASC")));
        var clustered = type.StartsWith("CLUSTERED", StringComparison.Ordinal) ? "CLUSTERED" : "NONCLUSTERED";
        if (pk || uniqueConstraint)
            return $"ALTER TABLE {target} ADD CONSTRAINT {d.EscapeIdentifier(name)} {(pk ? "PRIMARY KEY" : "UNIQUE")} {clustered} ({keyList});";
        if (type.Contains("COLUMNSTORE", StringComparison.Ordinal))
            return clustered == "CLUSTERED"
                ? $"CREATE CLUSTERED COLUMNSTORE INDEX {d.EscapeIdentifier(name)} ON {target};"
                : $"CREATE NONCLUSTERED COLUMNSTORE INDEX {d.EscapeIdentifier(name)} ON {target} ({string.Join(", ", includes.Concat(keys.Select(k => k.Name)).Select(d.EscapeIdentifier))});";
        var sql = $"CREATE {(unique ? "UNIQUE " : "")}{clustered} INDEX {d.EscapeIdentifier(name)} ON {target} ({keyList})";
        if (includes.Count > 0)
            sql += $" INCLUDE ({string.Join(", ", includes.Select(d.EscapeIdentifier))})";
        if (filter is not null)
            sql += $" WHERE {filter}";
        return sql + ";";
    }

    // ---- exact count -------------------------------------------------------------------

    private const string PartitionFunctionSql = """
        SELECT pf.name, c.name
          FROM sys.indexes i
          JOIN sys.partition_schemes ps ON ps.data_space_id = i.data_space_id
          JOIN sys.partition_functions pf ON pf.function_id = ps.function_id
          JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.partition_ordinal = 1
          JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
         WHERE i.object_id = @o AND i.index_id = @i
        """;

    public async Task<DbaSection<DbaExactCountResponse>> ExactCountAsync(DbaSession session, DbaNodeRequest request, CancellationToken ct)
    {
        var node = request.Node;
        if (node.Kind is not (DbaNodeKinds.Table or DbaNodeKinds.Partition))
            throw new ArgumentException(NotATableMessage);
        var id = DbaNodeRefCodec.Parse(node, Engine);
        var db = await ResolveDatabaseAsync(session, node, id, ct);
        if (db.Unavailable is not null)
            return DbaSection<DbaExactCountResponse>.Missing(db.Unavailable);
        await using var conn = await session.OpenAsync(db.Name, ct);
        var o = id.Number(O);
        var (_, schema, table) = await ResolveObjectAsync(session, conn, node, o, ct);
        var d = session.Dialect;
        var from = $"{d.EscapeIdentifier(schema)}.{d.EscapeIdentifier(table)}";
        if (node.Kind == DbaNodeKinds.Table)
            return await CountAsync(session, conn, $"SELECT COUNT_BIG(*) FROM {from}", null, ct);

        var i = id.Number(I);
        var fn = await FirstAsync(session, conn, PartitionFunctionSql, cmd =>
        {
            DbaSession.Param(cmd, "@o", (int)o);
            DbaSession.Param(cmd, "@i", (int)i);
        }, r => (Fn: r.Str(0), Col: r.Str(1)), ct);
        if (fn.Fn is null || fn.Col is null)
            throw Gone(node, nameof(SqlServerCatalog));
        return await CountAsync(session, conn,
            $"SELECT COUNT_BIG(*) FROM {from} WHERE $PARTITION.{d.EscapeIdentifier(fn.Fn)}({d.EscapeIdentifier(fn.Col)}) = @p",
            cmd => DbaSession.Param(cmd, "@p", (int)id.Number(P)), ct);
    }

    // ---- space -------------------------------------------------------------------------

    private const string SpaceSql = """
        SELECT TOP (@cap) s.schema_id, s.name, t.object_id, t.name, i.index_id, i.name, ps.partition_number,
               ps.reserved_page_count * 8192, ps.used_page_count * 8192,
               COUNT(*) OVER (PARTITION BY ps.object_id, ps.index_id)
          FROM sys.dm_db_partition_stats ps
          JOIN sys.tables t ON t.object_id = ps.object_id
          JOIN sys.schemas s ON s.schema_id = t.schema_id
          JOIN sys.indexes i ON i.object_id = ps.object_id AND i.index_id = ps.index_id
         WHERE t.is_ms_shipped = 0 AND (@s IS NULL OR t.schema_id = @s) AND (@o IS NULL OR t.object_id = @o)
         ORDER BY ps.reserved_page_count DESC
        """;

    public async Task<DbaSection<DbaSpace>> SpaceAsync(DbaSession session, DbaSpaceRequest request, CancellationToken ct)
    {
        long dbId;
        string dbName;
        long? schemaId = null, objectId = null;
        string rootName, rootKind;
        DbaNodeRef? rootRef;
        if (request.Root is null)
        {
            await using var conn = await session.OpenAsync(ct);
            (dbId, dbName) = await FirstAsync(session, conn, "SELECT CAST(DB_ID() AS bigint), DB_NAME()", null, r => (r.LongOr(0, 0), r.StrOr(1, "")), ct);
            rootName = dbName;
            rootKind = DbaSpaceKinds.Database;
            rootRef = DbaNodeRefCodec.For(Engine).Number(D, dbId).Ref(DbaNodeKinds.Database);
        }
        else
        {
            var id = DbaNodeRefCodec.Parse(request.Root, Engine);
            var db = await ResolveDatabaseAsync(session, request.Root, id, ct);
            if (db.Unavailable is not null)
                return DbaSection<DbaSpace>.Missing(db.Unavailable);
            dbId = id.Number(D);
            dbName = db.Name;
            rootRef = request.Root;
            switch (request.Root.Kind)
            {
                case DbaNodeKinds.Database:
                    rootName = dbName;
                    rootKind = DbaSpaceKinds.Database;
                    break;
                case DbaNodeKinds.Schema:
                {
                    await using var conn = await session.OpenAsync(dbName, ct);
                    schemaId = id.Number(S);
                    var sid = schemaId.Value;
                    rootName = await FirstAsync(session, conn, "SELECT name FROM sys.schemas WHERE schema_id = @s",
                        cmd => DbaSession.Param(cmd, "@s", (int)sid), r => r.Str(0), ct) ?? throw Gone(request.Root, nameof(SqlServerCatalog));
                    rootKind = DbaSpaceKinds.Schema;
                    break;
                }
                case DbaNodeKinds.Table:
                {
                    await using var conn = await session.OpenAsync(dbName, ct);
                    objectId = id.Number(O);
                    var (_, schema, table) = await ResolveObjectAsync(session, conn, request.Root, objectId.Value, ct);
                    rootName = $"{schema}.{table}";
                    rootKind = DbaSpaceKinds.Table;
                    break;
                }
                default:
                    throw Unsupported();
            }
        }

        await using var dbConn = await session.OpenAsync(dbName, ct);
        var missing = new List<DbaUnavailable>();
        var leaves = await TryReadAsync(session, dbConn, SpaceSql, cmd =>
        {
            DbaSession.Param(cmd, "@cap", DbaSpaceKinds.MaxLeaves + 1);
            DbaSession.Param(cmd, "@s", schemaId is { } s ? (int)s : null);
            DbaSession.Param(cmd, "@o", objectId is { } o ? (int)o : null);
        }, r => (SchemaId: r.LongOr(0, 0), Schema: r.StrOr(1, ""), ObjectId: r.LongOr(2, 0), Table: r.StrOr(3, ""), IndexId: r.LongOr(4, 0),
            Index: r.Str(5), Partition: r.LongOr(6, 1), Reserved: r.LongOr(7, 0), Used: r.LongOr(8, 0), Parts: r.LongOr(9, 1)),
            missing, "The space map needs VIEW DATABASE STATE.", SqlServerProbe.ViewDatabaseStateRemedy, ct);
        if (leaves is null)
            return DbaSection<DbaSpace>.Missing(missing[0] with { Feature = DbaFeatures.Space });
        if (leaves.Count > DbaSpaceKinds.MaxLeaves)
        {
            leaves.RemoveAt(leaves.Count - 1);
            missing.Add(DbaSpaceKinds.Truncated(DbaFeatures.Space));
        }

        var builder = new DbaSpaceBuilder(rootName, rootKind, rootRef);
        foreach (var leaf in leaves)
        {
            var path = new List<DbaSpaceStep>(4);
            if (schemaId is null && objectId is null)
                path.Add(new(leaf.Schema, DbaSpaceKinds.Schema, DbaNodeRefCodec.For(Engine).Number(D, dbId).Number(S, leaf.SchemaId).Ref(DbaNodeKinds.Schema)));
            if (objectId is null)
                path.Add(new(leaf.Table, DbaSpaceKinds.Table, DbaNodeRefCodec.For(Engine).Number(D, dbId).Number(S, leaf.SchemaId).Number(O, leaf.ObjectId).Ref(DbaNodeKinds.Table)));
            var indexRef = DbaNodeRefCodec.For(Engine).Number(D, dbId).Number(O, leaf.ObjectId).Number(I, leaf.IndexId).Ref(DbaNodeKinds.Index);
            path.Add(new(leaf.Index ?? "Heap", leaf.IndexId < 2 ? DbaSpaceKinds.Data : DbaSpaceKinds.Index, indexRef));
            if (leaf.Parts > 1)
                path.Add(new(leaf.Partition.ToString(System.Globalization.CultureInfo.InvariantCulture), DbaSpaceKinds.Partition,
                    DbaNodeRefCodec.For(Engine).Number(D, dbId).Number(O, leaf.ObjectId).Number(I, leaf.IndexId).Number(P, leaf.Partition).Ref(DbaNodeKinds.Partition)));
            builder.Add(path, leaf.Reserved, leaf.Used);
        }
        return DbaSection<DbaSpace>.PartialOf(new DbaSpace(builder.Build(request.Depth)), Distinct(missing));
    }
}
