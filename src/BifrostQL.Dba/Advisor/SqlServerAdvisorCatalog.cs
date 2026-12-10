using System.Data;
using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;
using static BifrostQL.Dba.Advisor.AdvisorCatalogs;

namespace BifrostQL.Dba.Advisor;

/// <summary>
/// SQL Server: user tables of the current database (<c>sys.tables</c>), row counts from
/// <c>sys.partitions</c> and used pages from <c>sys.allocation_units</c> (metadata visibility
/// only), columns with their system type, rowstore indexes with key order, direction and INCLUDE
/// columns (<c>sys.index_columns</c>), and distinct counts from the leading column's statistics
/// histogram (<c>sys.dm_db_stats_histogram</c>, 2016 SP1 CU2+, skipped where it is refused).
/// The clustered key is every nonclustered index's implicit row locator.
/// </summary>
public sealed class SqlServerAdvisorCatalog : IAdvisorCatalog
{
    private const string Filter = " AND (@o IS NULL OR t.object_id = @o) AND (@s IS NULL OR t.schema_id = @s)";

    internal const string TablesSql = """
        SELECT TOP (@cap) DB_ID(), t.object_id, s.name, t.name,
               (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = t.object_id AND p.index_id IN (0, 1)),
               (SELECT SUM(a.used_pages) FROM sys.partitions p JOIN sys.allocation_units a ON a.container_id = p.partition_id
                 WHERE p.object_id = t.object_id AND p.index_id IN (0, 1)) * 8192
          FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id
         WHERE t.is_ms_shipped = 0
        """ + Filter + " ORDER BY s.name, t.name";

    internal const string ColumnsSql = """
        SELECT c.object_id, c.name, c.column_id, TYPE_NAME(c.system_type_id), c.max_length
          FROM sys.columns c JOIN sys.tables t ON t.object_id = c.object_id
         WHERE t.is_ms_shipped = 0
        """ + Filter + " ORDER BY c.object_id, c.column_id";

    internal const string IndexesSql = """
        SELECT i.object_id, i.index_id, i.name, i.type, i.is_unique, i.is_primary_key, i.is_unique_constraint,
               i.has_filter, i.is_disabled, ic.is_included_column, ic.is_descending_key, c.name
          FROM sys.indexes i
          JOIN sys.tables t ON t.object_id = i.object_id
          JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
          JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
         WHERE t.is_ms_shipped = 0 AND i.type IN (1, 2)
        """ + Filter + " ORDER BY i.object_id, i.index_id, ic.is_included_column, ic.key_ordinal, ic.index_column_id";

    internal const string DistinctSql = """
        SELECT s.object_id, c.name, SUM(h.distinct_range_rows) + COUNT(*)
          FROM sys.stats s
          JOIN sys.tables t ON t.object_id = s.object_id
          JOIN sys.stats_columns sc ON sc.object_id = s.object_id AND sc.stats_id = s.stats_id AND sc.stats_column_id = 1
          JOIN sys.columns c ON c.object_id = sc.object_id AND c.column_id = sc.column_id
         CROSS APPLY sys.dm_db_stats_histogram(s.object_id, s.stats_id) h
         WHERE t.is_ms_shipped = 0
        """ + Filter + " GROUP BY s.object_id, s.stats_id, c.name";

    public async Task<IReadOnlyList<AdvisorTable>> TablesAsync(DbaSession session, DbConnection conn, DbaNodeRef? scope, CancellationToken ct)
    {
        long? objectId = null, schemaId = null, dbId = null;
        if (scope is not null)
        {
            var id = DbaNodeRefCodec.Parse(scope, BifrostDbProvider.SqlServer);
            if (id.TryNumber('d', out var d)) dbId = d;
            if (id.TryNumber('o', out var o)) objectId = o;
            else if (id.TryNumber('s', out var s)) schemaId = s;
        }

        void Bind(DbCommand cmd)
        {
            Param(cmd, "@o", objectId is { } o ? (int)o : null, DbType.Int32);
            Param(cmd, "@s", schemaId is { } s ? (int)s : null, DbType.Int32);
        }

        var tables = new List<(long Id, string Schema, string Name, long Rows, long? Bytes)>();
        long currentDb = 0;
        await using (var cmd = session.Command(conn, TablesSql))
        {
            Bind(cmd);
            Param(cmd, "@cap", MaxTables + 1, DbType.Int32);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                currentDb = r.GetInt16(0);
                tables.Add((r.GetInt32(1), r.GetString(2), r.GetString(3), Long(r, 4) ?? 0, Long(r, 5)));
            }
        }
        if (dbId is { } wanted)
        {
            await using var cmd = session.Command(conn, "SELECT DB_ID()");
            currentDb = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
            if (wanted != currentDb)
                throw OtherDatabase();
        }
        if (tables.Count == 0)
        {
            if (objectId is not null || schemaId is not null)
                throw Gone(scope!);
            return [];
        }

        var columns = new Dictionary<long, List<AdvisorColumn>>();
        await using (var cmd = session.Command(conn, ColumnsSql))
        {
            Bind(cmd);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var type = r.IsDBNull(3) ? "sql_variant" : r.GetString(3);
                int maxLength = r.GetInt16(4);
                columns.TryAdd(r.GetInt32(0), []);
                columns[r.GetInt32(0)].Add(Column(r.GetString(1), r.GetInt32(2), type, maxLength));
            }
        }

        var distinct = new Dictionary<(long, string), double>();
        try
        {
            await using var cmd = session.Command(conn, DistinctSql);
            Bind(cmd);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var key = ((long)r.GetInt32(0), r.GetString(1));
                var value = Double(r, 2) ?? 0;
                distinct[key] = Math.Max(distinct.GetValueOrDefault(key), value);
            }
        }
        catch (DbException)
        {
            // Older than 2016 SP1 CU2, or statistics the login may not read: equality columns keep
            // their statement order instead of a selectivity order.
        }

        var indexes = new Dictionary<long, List<(int Id, string Name, int Type, bool Unique, bool Pk, bool Uq, bool Filter, bool Disabled, List<DbaIndexKeyColumn> Keys, List<string> Includes)>>();
        await using (var cmd = session.Command(conn, IndexesSql))
        {
            Bind(cmd);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                long obj = r.GetInt32(0);
                var indexId = r.GetInt32(1);
                if (!indexes.TryGetValue(obj, out var list))
                    indexes[obj] = list = [];
                if (list.Count == 0 || list[^1].Id != indexId)
                    list.Add((indexId, r.IsDBNull(2) ? "" : r.GetString(2), r.GetByte(3), r.GetBoolean(4), r.GetBoolean(5), r.GetBoolean(6), r.GetBoolean(7), r.GetBoolean(8), [], []));
                var current = list[^1];
                if (r.GetBoolean(9)) current.Includes.Add(r.GetString(11));
                else current.Keys.Add(new DbaIndexKeyColumn(r.GetString(11), r.GetBoolean(10)));
            }
        }

        var result = new List<AdvisorTable>(tables.Count);
        foreach (var (id, schema, name, rows, bytes) in tables.Take(MaxTables))
        {
            var tableRef = DbaNodeRefCodec.For(BifrostDbProvider.SqlServer).Number('d', currentDb).Number('o', id).Ref(DbaNodeKinds.Table);
            var cols = (columns.GetValueOrDefault(id) ?? [])
                .Select(c => distinct.TryGetValue((id, c.Name), out var d) ? c with { Distinct = d } : c)
                .ToList();
            var ix = (indexes.GetValueOrDefault(id) ?? []).Select(i => new AdvisorIndex(
                DbaNodeRefCodec.For(BifrostDbProvider.SqlServer).Number('d', currentDb).Number('o', id).Number('i', i.Id).Ref(DbaNodeKinds.Index),
                i.Name, i.Keys, i.Includes, i.Unique, i.Pk, i.Type == 1, i.Filter, i.Disabled, null, false, i.Pk || i.Uq)).ToList();
            var clustered = ix.FirstOrDefault(i => i.Clustered);
            result.Add(new AdvisorTable(tableRef, schema, name, rows, bytes, cols, ix,
                clustered?.Keys.Select(k => k.Column).ToArray() ?? []));
        }
        return result;
    }

    internal static AdvisorColumn Column(string name, int ordinal, string type, int maxLength)
    {
        var t = type.ToLowerInvariant();
        var lob = maxLength == -1 || t is "text" or "ntext" or "image" or "xml" or "geography" or "geometry" or "hierarchyid" or "sql_variant";
        var keyEligible = !lob;
        var indexEligible = t is not ("text" or "ntext" or "image");
        int? maxBytes = maxLength == -1 ? null : maxLength;
        var avg = lob ? 500 : AdvisorCatalogs.TypicalBytes(t, maxBytes);
        if (t is "nvarchar" or "varchar" or "varbinary" && maxBytes is { } m)
            avg = Math.Clamp(m / 2 + 2, 4, 200);
        return new AdvisorColumn(name, ordinal, type, avg, maxBytes, null, keyEligible, indexEligible);
    }
}
