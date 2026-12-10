using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.IndexHealth;

/// <summary>
/// MySQL index health (spec 1.3, 2b). MySQL measures no fragmentation, so it is estimated from
/// the table's free space (<c>DATA_FREE</c> against its data, index and free bytes) and labelled
/// so; per-index size comes from <c>mysql.innodb_index_stats</c> (pages × page size) when the
/// account may read it. Usage is <c>performance_schema.table_io_waits_summary_by_index_usage</c>:
/// rows fetched through each index, and the table's row writes. InnoDB secondaries carry the
/// primary key, which the overlap rules count.
/// </summary>
public sealed class MySqlIndexHealth : IndexHealthBase<MySqlIndexHealth.Scope>
{
    public sealed record Scope(string Schema, string? Table, string? Index) : IndexHealthScope((string?)null);

    internal static readonly IndexHealthStyle HealthStyle = new(
        LightAction: null,
        HeavyAction: "optimize",
        TableAction: "optimize",
        IndexActions: ["optimize", "analyze"],
        TableActions: ["optimize", "analyze"],
        FragmentationEstimated: true,
        WritesEstimated: true,
        HasSeeks: false,
        HasLookups: false,
        SupportsInclude: false,
        ScansLabel: "Rows read");

    protected override IndexHealthStyle Style => HealthStyle;

    public const string IndexStatsRemedy = "GRANT SELECT ON mysql.innodb_index_stats TO <your account>;";
    public const string IndexStatsSentence = "Per-index sizes need SELECT on mysql.innodb_index_stats; the table totals still show.";

    internal const string CurrentSchemaSql = "SELECT DATABASE()";

    internal const string ScopeSql = """
        SELECT
          (SELECT COUNT(*) FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = @s),
          (SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = @s AND (@t IS NULL OR TABLE_NAME = @t)),
          (SELECT COUNT(*) FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = @s AND TABLE_NAME = @t AND (@i IS NULL OR INDEX_NAME = @i))
        """;

    internal const string IndexesSql = """
        SELECT s.TABLE_NAME, s.INDEX_NAME, s.SEQ_IN_INDEX, s.COLUMN_NAME, s.NON_UNIQUE, s.SUB_PART, s.INDEX_TYPE,
               s.IS_VISIBLE, s.EXPRESSION, s.COLLATION, t.ENGINE
          FROM information_schema.STATISTICS s
          JOIN information_schema.TABLES t ON t.TABLE_SCHEMA = s.TABLE_SCHEMA AND t.TABLE_NAME = s.TABLE_NAME
         WHERE s.TABLE_SCHEMA = @s AND t.TABLE_TYPE = 'BASE TABLE' AND (@t IS NULL OR s.TABLE_NAME = @t)
         ORDER BY s.TABLE_NAME, s.INDEX_NAME, s.SEQ_IN_INDEX
        """;

    internal const string TablesSql = """
        SELECT TABLE_NAME, DATA_LENGTH, INDEX_LENGTH, DATA_FREE
          FROM information_schema.TABLES
         WHERE TABLE_SCHEMA = @s AND TABLE_TYPE = 'BASE TABLE' AND (@t IS NULL OR TABLE_NAME = @t)
        """;

    // Partitioned tables report one row per partition (table#p#partition, or #P# before 8.0).
    internal const string IndexStatsSql = """
        SELECT table_name, index_name, stat_value
          FROM mysql.innodb_index_stats
         WHERE database_name = @s AND stat_name = 'size'
        """;

    internal const string PageSizeSql = "SELECT @@innodb_page_size";

    internal const string UsageSql = """
        SELECT OBJECT_NAME, INDEX_NAME, COUNT_FETCH, COUNT_INSERT + COUNT_UPDATE + COUNT_DELETE
          FROM performance_schema.table_io_waits_summary_by_index_usage
         WHERE OBJECT_TYPE = 'TABLE' AND OBJECT_SCHEMA = @s AND (@t IS NULL OR OBJECT_NAME = @t)
         ORDER BY OBJECT_NAME, INDEX_NAME
         LIMIT 20000
        """;

    internal const string UptimeSql = "SELECT VARIABLE_VALUE FROM performance_schema.global_status WHERE VARIABLE_NAME = 'Uptime'";

    protected override async Task<Scope> ResolveScopeAsync(DbaSession session, DbaNodeId? id, CancellationToken ct)
    {
        await using var conn = await session.OpenAsync(ct);
        string? schema = null;
        if (id is null || !id.TryName('s', out var named))
        {
            await using var cmd = session.Command(conn, CurrentSchemaSql);
            schema = await cmd.ExecuteScalarAsync(ct) as string;
            if (schema is null)
                throw new ArgumentException("Choose a database (schema) first: this connection has none selected.");
            if (id is null)
                return new Scope(schema, null, null);
        }
        else
        {
            schema = named;
        }
        string? table = id.TryName('t', out var t) ? t : null;
        string? index = id.TryName('i', out var i) ? i : null;
        if (index is not null && table is null)
            throw DbaNodeRefCodec.Invalid();
        await using (var cmd = session.Command(conn, ScopeSql))
        {
            Text(cmd, "@s", schema);
            Text(cmd, "@t", table);
            Text(cmd, "@i", index);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            if (GetLong(r, 0) == 0 || GetLong(r, 1) == 0 || (table is not null && GetLong(r, 2) == 0))
                throw Missing(id);
        }
        return new Scope(schema, table, index);
    }

    private static void Bind(DbCommand cmd, Scope scope)
    {
        Text(cmd, "@s", scope.Schema);
        Text(cmd, "@t", scope.Table);
    }

    protected override async Task<IReadOnlyList<IndexInfo>> IndexesAsync(DbaSession session, DbConnection conn, Scope scope, CancellationToken ct)
    {
        var rows = new List<(string Table, string Index, string Column, bool NonUnique, string Type, bool Visible, bool Desc, string? Engine)>();
        await using (var cmd = session.Command(conn, IndexesSql))
        {
            Bind(cmd, scope);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var column = GetString(r, 3);
                var subPart = GetLong(r, 5);
                var expression = GetString(r, 8);
                var name = column is not null
                    ? (subPart is null ? column : $"{column}({subPart.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)})")
                    : "(" + (expression ?? "expression") + ")";
                rows.Add((r.GetString(0), r.GetString(1), name, GetBool(r, 4), r.GetString(6),
                    !string.Equals(GetString(r, 7), "NO", StringComparison.OrdinalIgnoreCase),
                    string.Equals(GetString(r, 9), "D", StringComparison.Ordinal), GetString(r, 10)));
            }
        }

        var list = new List<IndexInfo>();
        foreach (var table in rows.GroupBy(x => x.Table, StringComparer.Ordinal))
        {
            var innoDb = string.Equals(table.First().Engine, "InnoDB", StringComparison.OrdinalIgnoreCase);
            var primaryColumns = table.Where(x => x.Index == "PRIMARY").Select(x => x.Column).ToList();
            var tableRef = DbaNodeRefCodec.For(BifrostDbProvider.MySql).Name('s', scope.Schema).Name('t', table.Key).Ref(DbaNodeKinds.Table);
            foreach (var index in table.GroupBy(x => x.Index, StringComparer.Ordinal))
            {
                if (scope.Index is not null && !string.Equals(index.Key, scope.Index, StringComparison.Ordinal))
                    continue;
                var first = index.First();
                var primary = index.Key == "PRIMARY";
                var type = first.Type;
                var btree = string.Equals(type, "BTREE", StringComparison.OrdinalIgnoreCase);
                list.Add(new IndexInfo(
                    DbaNodeRefCodec.For(BifrostDbProvider.MySql).Name('s', scope.Schema).Name('t', table.Key).Name('i', index.Key).Ref(DbaNodeKinds.Index),
                    tableRef, scope.Schema, table.Key, index.Key, primary ? "PRIMARY" : type,
                    index.Select(x => new IndexKeyColumn(x.Column, x.Desc)).ToList(),
                    [],
                    innoDb && !primary ? primaryColumns : [],
                    null,
                    Unique: !first.NonUnique,
                    Primary: primary,
                    ConstraintBacking: primary || !first.NonUnique,
                    CoversAllColumns: primary && innoDb,
                    Comparable: btree,
                    Disabled: !first.Visible));
            }
        }
        return list;
    }

    protected override async Task<DbaSection<IReadOnlyList<IndexPhysical>>> PhysicalAsync(
        DbaSession session, DbConnection conn, Scope scope, IReadOnlyList<IndexInfo> indexes, DbaScanMode mode, CancellationToken ct)
    {
        var tables = new Dictionary<string, (long Data, long Index, long Free)>(StringComparer.Ordinal);
        await using (var cmd = session.Command(conn, TablesSql))
        {
            Bind(cmd, scope);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                tables[r.GetString(0)] = (GetLong(r, 1) ?? 0, GetLong(r, 2) ?? 0, GetLong(r, 3) ?? 0);
        }

        long pageSize;
        await using (var cmd = session.Command(conn, PageSizeSql))
            pageSize = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);

        var notes = new List<DbaUnavailable>();
        var pagesByIndex = new Dictionary<(string, string), long>();
        try
        {
            await using var cmd = session.Command(conn, IndexStatsSql);
            Text(cmd, "@s", scope.Schema);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var table = BaseTableName(r.GetString(0));
                var key = (table, r.GetString(1));
                pagesByIndex[key] = pagesByIndex.GetValueOrDefault(key) + (GetLong(r, 2) ?? 0);
            }
        }
        catch (DbException ex) when (DbaErrorClassifier.TryUnavailable(ex, BifrostDbProvider.MySql, DbaFeatures.IndexHealth, out _))
        {
            notes.Add(new DbaUnavailable(DbaReasonCode.Permission, IndexStatsSentence, IndexStatsRemedy, DbaFeatures.IndexHealth));
        }

        var rows = new List<IndexPhysical>();
        foreach (var index in indexes)
        {
            tables.TryGetValue(index.Table, out var t);
            long? pages = pagesByIndex.TryGetValue((index.Table, index.Name), out var p) ? p
                : index.Primary && pageSize > 0 ? t.Data / pageSize : null;
            var fragmentation = Percent(t.Free, t.Data + t.Index + t.Free);
            rows.Add(new IndexPhysical(index, index.Ref, null, pages * pageSize, pages, fragmentation, null, null, "estimated"));
        }
        rows.Sort((a, b) => (b.Pages ?? -1).CompareTo(a.Pages ?? -1));
        return DbaSection<IReadOnlyList<IndexPhysical>>.PartialOf(rows, notes);
    }

    /// <summary><c>orders#p#p1</c> (or <c>#P#</c>) → <c>orders</c>: a partition's stats belong to its table.</summary>
    internal static string BaseTableName(string statsTable)
    {
        var at = statsTable.IndexOf("#p#", StringComparison.OrdinalIgnoreCase);
        return at < 0 ? statsTable : statsTable[..at];
    }

    protected override async Task<DbaSection<UsageResult>> UsageAsync(
        DbaSession session, DbConnection conn, Scope scope, IReadOnlyList<IndexInfo> indexes, CancellationToken ct)
    {
        var reads = new Dictionary<(string, string), long>();
        var writes = new Dictionary<string, long>(StringComparer.Ordinal);
        await using (var cmd = session.Command(conn, UsageSql))
        {
            Bind(cmd, scope);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var table = r.GetString(0);
                writes[table] = writes.GetValueOrDefault(table) + (GetLong(r, 3) ?? 0);
                if (GetString(r, 1) is { } index)
                    reads[(table, index)] = GetLong(r, 2) ?? 0;
            }
        }
        var rows = indexes
            .Select(i => new IndexUsage(i, null, reads.GetValueOrDefault((i.Table, i.Name)), null, writes.GetValueOrDefault(i.Table), null))
            .OrderBy(u => u.Reads)
            .ToList();

        DateTimeOffset? since = null;
        await using (var cmd = session.Command(conn, UptimeSql))
        {
            var uptime = await cmd.ExecuteScalarAsync(ct);
            if (uptime is not null && long.TryParse(Convert.ToString(uptime, System.Globalization.CultureInfo.InvariantCulture),
                    System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var seconds))
                since = DateTimeOffset.UtcNow.AddSeconds(-seconds);
        }
        return DbaSection<UsageResult>.Ok(new UsageResult(rows, since));
    }
}
