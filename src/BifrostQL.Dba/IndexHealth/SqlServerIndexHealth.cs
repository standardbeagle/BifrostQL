using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.IndexHealth;

/// <summary>
/// SQL Server index health (spec 1.1, 2b): <c>sys.dm_db_index_physical_stats</c> in the asked
/// mode (LIMITED, SAMPLED, DETAILED) for fragmentation and page density per index and partition,
/// <c>sys.dm_db_index_usage_stats</c> for seeks, scans, lookups and updates since the instance
/// started, and the key lists from <c>sys.index_columns</c> for overlap. A scope in another
/// database opens a connection to it by the name <c>sys.databases</c> gives for its id.
/// </summary>
public sealed class SqlServerIndexHealth : IndexHealthBase<SqlServerIndexHealth.Scope>
{
    public sealed record Scope(string? Database, long? SchemaId, long? ObjectId, long? IndexId) : IndexHealthScope(Database);

    internal static readonly IndexHealthStyle HealthStyle = new(
        LightAction: "reorganize",
        HeavyAction: "rebuild",
        TableAction: "rebuild",
        IndexActions: ["rebuild", "reorganize", "update-statistics"],
        TableActions: ["rebuild", "update-statistics"],
        FragmentationEstimated: false,
        WritesEstimated: false,
        HasSeeks: true,
        HasLookups: true,
        SupportsInclude: true);

    protected override IndexHealthStyle Style => HealthStyle;

    internal const string DatabaseSql = """
        SELECT name, CASE WHEN database_id = DB_ID() THEN 1 ELSE 0 END
          FROM sys.databases
         WHERE database_id = @d AND HAS_DBACCESS(name) = 1 AND state_desc = N'ONLINE'
        """;

    internal const string ScopeSql = """
        SELECT
          CASE WHEN @s IS NULL OR EXISTS (SELECT 1 FROM sys.schemas WHERE schema_id = @s) THEN 1 ELSE 0 END,
          CASE WHEN @o IS NULL OR EXISTS (SELECT 1 FROM sys.objects WHERE object_id = @o AND is_ms_shipped = 0) THEN 1 ELSE 0 END,
          CASE WHEN @i IS NULL OR EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = @o AND index_id = @i) THEN 1 ELSE 0 END
        """;

    internal const string IndexesSql = """
        SELECT DB_ID(), s.name, o.name, o.object_id, i.index_id, i.name, i.type_desc, i.type,
               i.is_unique, i.is_primary_key, i.is_unique_constraint, i.is_disabled, i.filter_definition
          FROM sys.indexes i
          JOIN sys.objects o ON o.object_id = i.object_id
          JOIN sys.schemas s ON s.schema_id = o.schema_id
         WHERE o.type IN ('U', 'V') AND o.is_ms_shipped = 0
           AND (@s IS NULL OR o.schema_id = @s)
           AND (@o IS NULL OR o.object_id = @o)
           AND (@i IS NULL OR i.index_id = @i)
           AND (o.type = 'U' OR i.index_id > 0)
         ORDER BY s.name, o.name, i.index_id
        """;

    internal const string ColumnsSql = """
        SELECT ic.object_id, ic.index_id, c.name, ic.key_ordinal, ic.is_descending_key, ic.is_included_column
          FROM sys.index_columns ic
          JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
          JOIN sys.objects o ON o.object_id = ic.object_id
         WHERE o.is_ms_shipped = 0
           AND (ic.key_ordinal > 0 OR ic.is_included_column = 1)
           AND (@s IS NULL OR o.schema_id = @s)
           AND (@o IS NULL OR o.object_id = @o)
           AND (@i IS NULL OR ic.index_id = @i)
         ORDER BY ic.object_id, ic.index_id, ic.is_included_column, ic.key_ordinal, ic.index_column_id
        """;

    // Leaf level, in-row data only: LIMITED returns that one row per partition; SAMPLED and
    // DETAILED add the upper levels and LOB/overflow units, which the fragmentation of a scan
    // does not depend on. The cap is in the query, with a sentinel row past it.
    internal const string PhysicalSql = """
        SELECT ps.object_id, ps.index_id, ps.partition_number, ps.avg_fragmentation_in_percent,
               ps.avg_page_space_used_in_percent, ps.page_count, ps.record_count, ps.ghost_record_count,
               (SELECT COUNT(*) FROM sys.partitions p WHERE p.object_id = ps.object_id AND p.index_id = ps.index_id)
          FROM sys.dm_db_index_physical_stats(DB_ID(), @o, @i, NULL, @mode) ps
          JOIN sys.objects o ON o.object_id = ps.object_id
         WHERE o.is_ms_shipped = 0 AND ps.index_level = 0 AND ps.alloc_unit_type_desc = N'IN_ROW_DATA'
           AND (@s IS NULL OR o.schema_id = @s)
         ORDER BY ps.page_count DESC, ps.object_id, ps.index_id, ps.partition_number
        OFFSET 0 ROWS FETCH NEXT @cap ROWS ONLY
        """;

    internal const string UsageSql = """
        SELECT i.object_id, i.index_id, ISNULL(us.user_seeks, 0), ISNULL(us.user_scans, 0), ISNULL(us.user_lookups, 0),
               ISNULL(us.user_updates, 0),
               DATEADD(second, DATEDIFF(second, GETDATE(), GETUTCDATE()),
                 (SELECT MAX(v) FROM (VALUES (us.last_user_seek), (us.last_user_scan), (us.last_user_lookup)) x(v)))
          FROM sys.indexes i
          JOIN sys.objects o ON o.object_id = i.object_id
          LEFT JOIN sys.dm_db_index_usage_stats us
                 ON us.database_id = DB_ID() AND us.object_id = i.object_id AND us.index_id = i.index_id
         WHERE o.type = 'U' AND o.is_ms_shipped = 0
           AND (@s IS NULL OR o.schema_id = @s)
           AND (@o IS NULL OR o.object_id = @o)
           AND (@i IS NULL OR i.index_id = @i)
         ORDER BY ISNULL(us.user_seeks, 0) + ISNULL(us.user_scans, 0) + ISNULL(us.user_lookups, 0), i.object_id, i.index_id
        OFFSET 0 ROWS FETCH NEXT @cap ROWS ONLY
        """;

    // Server-local times, turned to UTC on the server so the client's zone never enters.
    internal const string StartTimeSql =
        "SELECT DATEADD(second, DATEDIFF(second, GETDATE(), GETUTCDATE()), sqlserver_start_time) FROM sys.dm_os_sys_info";

    /// <summary>The physical-stats mode argument, a constant per scan mode.</summary>
    internal static string ModeName(DbaScanMode mode) => mode switch
    {
        DbaScanMode.Sampled => "SAMPLED",
        DbaScanMode.Detailed => "DETAILED",
        _ => "LIMITED",
    };

    protected override async Task<Scope> ResolveScopeAsync(DbaSession session, DbaNodeId? id, CancellationToken ct)
    {
        if (id is null)
            return new Scope(null, null, null, null);
        string? database = null;
        if (id.TryNumber('d', out var dbId))
        {
            await using var conn = await session.OpenAsync(ct);
            await using var cmd = session.Command(conn, DatabaseSql);
            Long(cmd, "@d", dbId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct))
                throw Missing(id);
            database = r.GetInt32(1) == 1 ? null : r.GetString(0);
        }
        long? schema = id.TryNumber('s', out var s) ? s : null;
        long? obj = id.TryNumber('o', out var o) ? o : null;
        long? index = id.TryNumber('i', out var i) ? i : null;
        if (index is not null && obj is null)
            throw DbaNodeRefCodec.Invalid();
        if (schema is not null || obj is not null)
        {
            await using var conn = await session.OpenAsync(database, ct);
            await using var cmd = session.Command(conn, ScopeSql);
            Long(cmd, "@s", schema);
            Long(cmd, "@o", obj);
            Long(cmd, "@i", index);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            if (r.GetInt32(0) == 0 || r.GetInt32(1) == 0 || r.GetInt32(2) == 0)
                throw Missing(id);
        }
        return new Scope(database, schema, obj, index);
    }

    private static void Bind(DbCommand cmd, Scope scope)
    {
        Long(cmd, "@s", scope.SchemaId);
        Long(cmd, "@o", scope.ObjectId);
        Long(cmd, "@i", scope.IndexId);
    }

    protected override async Task<IReadOnlyList<IndexInfo>> IndexesAsync(DbaSession session, DbConnection conn, Scope scope, CancellationToken ct)
    {
        var columns = new Dictionary<(long, long), (List<IndexKeyColumn> Keys, List<string> Includes)>();
        await using (var cmd = session.Command(conn, ColumnsSql))
        {
            Bind(cmd, scope);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var key = (GetLong(r, 0)!.Value, GetLong(r, 1)!.Value);
                if (!columns.TryGetValue(key, out var entry))
                    columns[key] = entry = ([], []);
                if (GetBool(r, 5))
                    entry.Includes.Add(r.GetString(2));
                else
                    entry.Keys.Add(new IndexKeyColumn(r.GetString(2), GetBool(r, 4)));
            }
        }

        var list = new List<IndexInfo>();
        await using (var cmd = session.Command(conn, IndexesSql))
        {
            Bind(cmd, scope);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var dbId = GetLong(r, 0)!.Value;
                var objectId = GetLong(r, 3)!.Value;
                var indexId = GetLong(r, 4)!.Value;
                var type = Convert.ToInt32(r.GetValue(7), System.Globalization.CultureInfo.InvariantCulture);
                columns.TryGetValue((objectId, indexId), out var cols);
                var tableRef = DbaNodeRefCodec.For(BifrostDbProvider.SqlServer).Number('d', dbId).Number('o', objectId).Ref(DbaNodeKinds.Table);
                var indexRef = DbaNodeRefCodec.For(BifrostDbProvider.SqlServer).Number('d', dbId).Number('o', objectId).Number('i', indexId).Ref(DbaNodeKinds.Index);
                var primary = GetBool(r, 9);
                list.Add(new IndexInfo(
                    indexRef, tableRef, r.GetString(1), r.GetString(2),
                    GetString(r, 5) ?? "(heap)",
                    r.GetString(6),
                    cols.Keys ?? [],
                    cols.Includes ?? [],
                    [],
                    GetString(r, 12),
                    Unique: GetBool(r, 8),
                    Primary: primary,
                    ConstraintBacking: primary || GetBool(r, 10),
                    CoversAllColumns: type == 1,
                    Comparable: type is 1 or 2,
                    IsTable: type == 0,
                    Disabled: GetBool(r, 11)));
            }
        }
        return list;
    }

    protected override async Task<DbaSection<IReadOnlyList<IndexPhysical>>> PhysicalAsync(
        DbaSession session, DbConnection conn, Scope scope, IReadOnlyList<IndexInfo> indexes, DbaScanMode mode, CancellationToken ct)
    {
        var byId = ById(indexes);
        var rows = new List<IndexPhysical>();
        await using var cmd = session.Command(conn, PhysicalSql);
        Bind(cmd, scope);
        Text(cmd, "@mode", ModeName(mode));
        Long(cmd, "@cap", IndexHealthAssembler.RowCap + 1);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            if (!byId.TryGetValue((GetLong(r, 0)!.Value, GetLong(r, 1)!.Value), out var index))
                continue;
            var partition = (int)GetLong(r, 2)!.Value;
            var partitions = GetLong(r, 8) ?? 1;
            var pages = GetLong(r, 5);
            var records = GetLong(r, 6);
            var ghosts = GetLong(r, 7);
            var rowRef = partitions > 1
                ? new DbaNodeRef(DbaNodeKinds.Partition, index.Ref.Id + ":p" + partition.ToString(System.Globalization.CultureInfo.InvariantCulture))
                : index.Ref;
            rows.Add(new IndexPhysical(
                index, rowRef, partitions > 1 ? partition : null,
                pages * 8192, pages,
                GetDouble(r, 3), GetDouble(r, 4),
                records is null || ghosts is null ? null : Percent(ghosts, records + ghosts),
                "measured"));
        }
        var missing = new List<DbaUnavailable>();
        if (mode == DbaScanMode.Quick)
            missing.Add(new DbaUnavailable(DbaReasonCode.NotApplicable,
                "Quick mode (LIMITED) does not read leaf pages, so page density and ghost rows are blank; Sampled measures them.", null, DbaFeatures.IndexHealth));
        return DbaSection<IReadOnlyList<IndexPhysical>>.PartialOf(rows, missing);
    }

    protected override async Task<DbaSection<UsageResult>> UsageAsync(
        DbaSession session, DbConnection conn, Scope scope, IReadOnlyList<IndexInfo> indexes, CancellationToken ct)
    {
        var byId = ById(indexes);
        var rows = new List<IndexUsage>();
        await using (var cmd = session.Command(conn, UsageSql))
        {
            Bind(cmd, scope);
            Long(cmd, "@cap", IndexHealthAssembler.RowCap + 1);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (!byId.TryGetValue((GetLong(r, 0)!.Value, GetLong(r, 1)!.Value), out var index))
                    continue;
                rows.Add(new IndexUsage(index, GetLong(r, 2), GetLong(r, 3), GetLong(r, 4), GetLong(r, 5),
                    IndexHealthAssembler.Iso(r.IsDBNull(6) ? (DateTime?)null : r.GetDateTime(6))));
            }
        }

        DateTimeOffset? since = null;
        if (!session.Capabilities.Has(DbaCapabilityFlags.AzureSqlDatabase))
        {
            await using var cmd = session.Command(conn, StartTimeSql);
            if (await cmd.ExecuteScalarAsync(ct) is DateTime start)
                since = new DateTimeOffset(DateTime.SpecifyKind(start, DateTimeKind.Utc));
        }
        return DbaSection<UsageResult>.Ok(new UsageResult(rows, since));
    }

    private static Dictionary<(long, long), IndexInfo> ById(IReadOnlyList<IndexInfo> indexes)
    {
        var map = new Dictionary<(long, long), IndexInfo>();
        foreach (var index in indexes)
        {
            var id = DbaNodeRefCodec.Parse(index.Ref.Id, BifrostDbProvider.SqlServer);
            map[(id.Number('o'), id.Number('i'))] = index;
        }
        return map;
    }
}
