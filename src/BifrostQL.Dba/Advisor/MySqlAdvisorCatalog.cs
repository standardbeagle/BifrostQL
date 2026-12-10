using System.Data;
using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;
using static BifrostQL.Dba.Advisor.AdvisorCatalogs;

namespace BifrostQL.Dba.Advisor;

/// <summary>
/// MySQL 8: base tables of the current schema (<c>information_schema.TABLES</c>: estimated
/// TABLE_ROWS, DATA_LENGTH), columns (TEXT/BLOB/JSON/spatial cannot be indexed without a prefix,
/// so the advisor leaves them out with a note), BTREE indexes from <c>STATISTICS</c> (descending
/// parts from COLLATION 'D', expression parts marked), and the leading column's CARDINALITY as its
/// distinct count. InnoDB secondaries end with the primary key, so its columns are implicit.
/// </summary>
public sealed class MySqlAdvisorCatalog : IAdvisorCatalog
{
    private const string Filter = " AND (@t IS NULL OR t.TABLE_NAME = @t)";

    internal const string TablesSql = """
        SELECT DATABASE(), t.TABLE_NAME, t.TABLE_ROWS, t.DATA_LENGTH
          FROM information_schema.TABLES t
         WHERE t.TABLE_SCHEMA = DATABASE() AND t.TABLE_TYPE = 'BASE TABLE'
        """ + Filter + " ORDER BY t.TABLE_NAME LIMIT @cap";

    internal const string ColumnsSql = """
        SELECT c.TABLE_NAME, c.COLUMN_NAME, c.ORDINAL_POSITION, c.DATA_TYPE, c.CHARACTER_OCTET_LENGTH
          FROM information_schema.COLUMNS c
          JOIN information_schema.TABLES t ON t.TABLE_SCHEMA = c.TABLE_SCHEMA AND t.TABLE_NAME = c.TABLE_NAME
         WHERE c.TABLE_SCHEMA = DATABASE() AND t.TABLE_TYPE = 'BASE TABLE'
        """ + Filter + " ORDER BY c.TABLE_NAME, c.ORDINAL_POSITION";

    internal const string IndexesSql = """
        SELECT s.TABLE_NAME, s.INDEX_NAME, s.NON_UNIQUE, s.SEQ_IN_INDEX, s.COLUMN_NAME, s.COLLATION, s.SUB_PART, s.CARDINALITY,
               EXISTS (SELECT 1 FROM information_schema.TABLE_CONSTRAINTS tc
                        WHERE tc.TABLE_SCHEMA = s.TABLE_SCHEMA AND tc.TABLE_NAME = s.TABLE_NAME AND tc.CONSTRAINT_NAME = s.INDEX_NAME
                          AND tc.CONSTRAINT_TYPE IN ('PRIMARY KEY', 'UNIQUE'))
          FROM information_schema.STATISTICS s
          JOIN information_schema.TABLES t ON t.TABLE_SCHEMA = s.TABLE_SCHEMA AND t.TABLE_NAME = s.TABLE_NAME
         WHERE s.TABLE_SCHEMA = DATABASE() AND s.INDEX_TYPE = 'BTREE' AND t.TABLE_TYPE = 'BASE TABLE'
        """ + Filter + " ORDER BY s.TABLE_NAME, s.INDEX_NAME, s.SEQ_IN_INDEX";

    private static readonly HashSet<string> Unindexable = new(StringComparer.OrdinalIgnoreCase)
    {
        "tinytext", "text", "mediumtext", "longtext", "tinyblob", "blob", "mediumblob", "longblob", "json",
        "geometry", "point", "linestring", "polygon", "multipoint", "multilinestring", "multipolygon", "geometrycollection",
    };

    public async Task<IReadOnlyList<AdvisorTable>> TablesAsync(DbaSession session, DbConnection conn, DbaNodeRef? scope, CancellationToken ct)
    {
        string? table = null, schema = null;
        if (scope is not null)
        {
            var id = DbaNodeRefCodec.Parse(scope, BifrostDbProvider.MySql);
            if (id.TryName('s', out var s)) schema = s;
            if (id.TryName('t', out var t)) table = t;
        }
        void Bind(DbCommand cmd) => Param(cmd, "@t", table, DbType.String);

        var tables = new List<(string Schema, string Name, long Rows, long? Bytes)>();
        string? current = null;
        await using (var cmd = session.Command(conn, TablesSql))
        {
            Bind(cmd);
            Param(cmd, "@cap", MaxTables + 1, DbType.Int32);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                current = r.GetString(0);
                tables.Add((current, r.GetString(1), Long(r, 2) ?? 0, Long(r, 3)));
            }
        }
        if (schema is not null)
        {
            await using var cmd = session.Command(conn, "SELECT DATABASE()");
            current = (string?)await cmd.ExecuteScalarAsync(ct);
            if (!string.Equals(current, schema, StringComparison.Ordinal))
                throw OtherDatabase();
        }
        if (tables.Count == 0)
        {
            if (table is not null)
                throw Gone(scope!);
            return [];
        }

        var columns = new Dictionary<string, List<AdvisorColumn>>(StringComparer.Ordinal);
        await using (var cmd = session.Command(conn, ColumnsSql))
        {
            Bind(cmd);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var type = r.GetString(3);
                var octets = Long(r, 4);
                var eligible = !Unindexable.Contains(type);
                int? maxBytes = octets is { } o ? (int)Math.Min(o, int.MaxValue) : null;
                if (maxBytes is null && eligible)
                    maxBytes = TypicalBytes(type, null);
                columns.TryAdd(r.GetString(0), []);
                columns[r.GetString(0)].Add(new AdvisorColumn(r.GetString(1), (int)(Long(r, 2) ?? 0), type,
                    eligible ? TypicalBytes(type, maxBytes) : 500, eligible ? maxBytes : null, null, eligible, eligible));
            }
        }

        var indexes = new Dictionary<string, List<(string Name, bool Unique, bool Constraint, bool Filter, List<DbaIndexKeyColumn> Keys)>>(StringComparer.Ordinal);
        var cardinality = new Dictionary<(string, string), double>();
        await using (var cmd = session.Command(conn, IndexesSql))
        {
            Bind(cmd);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var tableName = r.GetString(0);
                var indexName = r.GetString(1);
                if (!indexes.TryGetValue(tableName, out var list))
                    indexes[tableName] = list = [];
                if (list.Count == 0 || list[^1].Name != indexName)
                    list.Add((indexName, Long(r, 2) == 0, Bool(r, 8), false, []));
                var column = Str(r, 4);
                if (column is null || !r.IsDBNull(6))
                {
                    // A functional part or a prefix: the advisor cannot treat it as the whole column.
                    list[^1] = list[^1] with { Filter = true };
                    continue;
                }
                list[^1].Keys.Add(new DbaIndexKeyColumn(column, Str(r, 5) == "D"));
                if (Long(r, 3) == 1 && Double(r, 7) is { } card && card > 0)
                    cardinality[(tableName, column)] = Math.Max(cardinality.GetValueOrDefault((tableName, column)), card);
            }
        }

        return tables.Take(MaxTables).Select(t =>
        {
            var tableRef = DbaNodeRefCodec.For(BifrostDbProvider.MySql).Name('s', t.Schema).Name('t', t.Name).Ref(DbaNodeKinds.Table);
            var ix = (indexes.GetValueOrDefault(t.Name) ?? []).Select(i => new AdvisorIndex(
                DbaNodeRefCodec.For(BifrostDbProvider.MySql).Name('s', t.Schema).Name('t', t.Name).Name('i', i.Name).Ref(DbaNodeKinds.Index),
                i.Name, i.Keys, [], i.Unique, i.Name == "PRIMARY", i.Name == "PRIMARY", i.Filter, false, null, false, i.Constraint)).ToList();
            var cols = (columns.GetValueOrDefault(t.Name) ?? [])
                .Select(c => cardinality.TryGetValue((t.Name, c.Name), out var d) ? c with { Distinct = d } : c).ToList();
            var pk = ix.FirstOrDefault(i => i.Primary)?.Keys.Select(k => k.Column).ToArray() ?? [];
            return new AdvisorTable(tableRef, t.Schema, t.Name, t.Rows, t.Bytes, cols, ix, pk);
        }).ToList();
    }
}
