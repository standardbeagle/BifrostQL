using System.Data;
using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;
using static BifrostQL.Dba.Advisor.AdvisorCatalogs;

namespace BifrostQL.Dba.Advisor;

/// <summary>
/// PostgreSQL: ordinary and partitioned tables of the current database (partitions are read
/// through their parent), <c>reltuples</c> (summed over partitions), <c>pg_table_size</c>, columns
/// with <c>pg_stats.avg_width</c> and <c>n_distinct</c> (negative = a fraction of the rows), and
/// btree indexes with key order, DESC, INCLUDE (<c>indnkeyatts</c>, 11+), validity
/// (<c>indisvalid</c>: a cancelled CONCURRENTLY build leaves one INVALID) and the constraint each
/// backs. Postgres has no clustered index: every index needs a heap visit unless it covers.
/// </summary>
public sealed class PostgresAdvisorCatalog : IAdvisorCatalog
{
    private const string Filter = """
         AND n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname NOT LIKE 'pg\_toast%'
         AND c.relkind IN ('r', 'p') AND NOT c.relispartition
         AND (@r::bigint IS NULL OR c.oid = @r::bigint::oid) AND (@n::bigint IS NULL OR n.oid = @n::bigint::oid)
        """;

    internal const string TablesSql = """
        SELECT (SELECT oid FROM pg_database WHERE datname = current_database())::bigint, c.oid::bigint, n.nspname, c.relname,
               CASE WHEN c.relkind = 'p'
                    THEN (SELECT coalesce(sum(greatest(ch.reltuples, 0)), 0) FROM pg_partition_tree(c.oid) pt JOIN pg_class ch ON ch.oid = pt.relid WHERE pt.isleaf)
                    ELSE greatest(c.reltuples, 0) END::bigint,
               CASE WHEN c.relkind = 'p'
                    THEN (SELECT coalesce(sum(pg_table_size(pt.relid)), 0) FROM pg_partition_tree(c.oid) pt WHERE pt.isleaf)
                    ELSE pg_table_size(c.oid) END::bigint
          FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
         WHERE true
        """ + Filter + " ORDER BY n.nspname, c.relname LIMIT @cap";

    internal const string ColumnsSql = """
        SELECT c.oid::bigint, a.attname, a.attnum, format_type(a.atttypid, a.atttypmod), t.typlen, a.atttypmod,
               (SELECT s.avg_width FROM pg_stats s WHERE s.schemaname = n.nspname AND s.tablename = c.relname AND s.attname = a.attname ORDER BY s.inherited DESC LIMIT 1),
               (SELECT s.n_distinct FROM pg_stats s WHERE s.schemaname = n.nspname AND s.tablename = c.relname AND s.attname = a.attname ORDER BY s.inherited DESC LIMIT 1),
               t.typcategory::text, t.typname
          FROM pg_attribute a
          JOIN pg_class c ON c.oid = a.attrelid
          JOIN pg_namespace n ON n.oid = c.relnamespace
          JOIN pg_type t ON t.oid = a.atttypid
         WHERE a.attnum > 0 AND NOT a.attisdropped
        """ + Filter + " ORDER BY c.oid, a.attnum";

    private const string IndexesSqlTemplate = """
        SELECT c.oid::bigint, i.indexrelid::bigint, ic.relname, i.indisunique, i.indisprimary,
               (i.indpred IS NOT NULL OR i.indexprs IS NOT NULL), NOT i.indisvalid, {0}, k.ord, a.attname,
               (i.indoption[k.ord - 1] & 1) = 1,
               EXISTS (SELECT 1 FROM pg_constraint con WHERE con.conindid = i.indexrelid AND con.contype IN ('p', 'u', 'x')),
               pg_relation_size(i.indexrelid)
          FROM pg_index i
          JOIN pg_class ic ON ic.oid = i.indexrelid
          JOIN pg_am am ON am.oid = ic.relam AND am.amname = 'btree'
          JOIN pg_class c ON c.oid = i.indrelid
          JOIN pg_namespace n ON n.oid = c.relnamespace
         CROSS JOIN LATERAL unnest(i.indkey) WITH ORDINALITY AS k(attnum, ord)
          LEFT JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum
         WHERE true
        """;

    internal static readonly string IndexesSql = string.Format(System.Globalization.CultureInfo.InvariantCulture, IndexesSqlTemplate, "i.indnkeyatts") + Filter + " ORDER BY 1, 2, k.ord";
    internal static readonly string IndexesSqlBefore11 = string.Format(System.Globalization.CultureInfo.InvariantCulture, IndexesSqlTemplate, "i.indnatts") + Filter + " ORDER BY 1, 2, k.ord";

    public async Task<IReadOnlyList<AdvisorTable>> TablesAsync(DbaSession session, DbConnection conn, DbaNodeRef? scope, CancellationToken ct)
    {
        long? rel = null, ns = null, db = null;
        if (scope is not null)
        {
            var id = DbaNodeRefCodec.Parse(scope, BifrostDbProvider.PostgreSql);
            if (id.TryNumber('d', out var d)) db = d;
            if (id.TryNumber('r', out var r)) rel = r;
            else if (id.TryNumber('n', out var n)) ns = n;
        }

        void Bind(DbCommand cmd)
        {
            Param(cmd, "r", rel, DbType.Int64);
            Param(cmd, "n", ns, DbType.Int64);
        }

        var tables = new List<(long Db, long Id, string Schema, string Name, long Rows, long? Bytes)>();
        await using (var cmd = session.Command(conn, TablesSql))
        {
            Bind(cmd);
            Param(cmd, "cap", MaxTables + 1, DbType.Int32);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                tables.Add((r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), Long(r, 4) ?? 0, Long(r, 5)));
        }
        if (db is { } wanted)
        {
            await using var cmd = session.Command(conn, "SELECT oid::bigint FROM pg_database WHERE datname = current_database()");
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture) != wanted)
                throw OtherDatabase();
        }
        if (tables.Count == 0)
        {
            if (rel is not null || ns is not null)
                throw Gone(scope!);
            return [];
        }
        var rows = tables.ToDictionary(t => t.Id, t => t.Rows);

        var columns = new Dictionary<long, List<AdvisorColumn>>();
        await using (var cmd = session.Command(conn, ColumnsSql))
        {
            Bind(cmd);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var table = r.GetInt64(0);
                var type = r.GetString(3);
                var typlen = r.GetInt16(4);
                var typmod = r.GetInt32(5);
                var avg = r.IsDBNull(6) ? (int?)null : r.GetInt32(6);
                var nd = r.IsDBNull(7) ? (double?)null : r.GetFloat(7);
                var category = r.GetString(8);
                int? maxBytes = typlen > 0 ? typlen : typmod > 4 ? typmod - 4 : null;
                double? distinct = nd is null ? null : nd < 0 ? -nd.Value * Math.Max(1, rows.GetValueOrDefault(table)) : nd;
                // Arrays, json, geometric and range types have no btree opclass worth suggesting.
                var eligible = category is not ("A" or "G" or "R" or "U") && r.GetString(9) is not ("json" or "xml");
                columns.TryAdd(table, []);
                columns[table].Add(new AdvisorColumn(r.GetString(1), r.GetInt16(2), type,
                    avg ?? TypicalBytes(r.GetString(9), maxBytes), maxBytes, distinct, eligible, eligible));
            }
        }

        var indexes = new Dictionary<long, List<(long Oid, string Name, bool Unique, bool Pk, bool Filter, bool Invalid, int KeyCount, bool Constraint, long Size, List<DbaIndexKeyColumn> Keys, List<string> Includes)>>();
        await using (var cmd = session.Command(conn, session.Capabilities.MajorVersion is > 0 and < 11 ? IndexesSqlBefore11 : IndexesSql))
        {
            Bind(cmd);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var table = r.GetInt64(0);
                var oid = r.GetInt64(1);
                if (!indexes.TryGetValue(table, out var list))
                    indexes[table] = list = [];
                if (list.Count == 0 || list[^1].Oid != oid)
                    list.Add((oid, r.GetString(2), r.GetBoolean(3), r.GetBoolean(4), r.GetBoolean(5), r.GetBoolean(6), r.GetInt16(7), r.GetBoolean(11), r.GetInt64(12), [], []));
                var current = list[^1];
                var ord = r.GetInt64(8);
                if (r.IsDBNull(9))
                {
                    // An expression column: the advisor cannot reason about it, so treat the index as filtered.
                    list[^1] = current with { Filter = true };
                    continue;
                }
                if (ord <= current.KeyCount) current.Keys.Add(new DbaIndexKeyColumn(r.GetString(9), r.GetBoolean(10)));
                else current.Includes.Add(r.GetString(9));
            }
        }

        return tables.Take(MaxTables).Select(t =>
        {
            var tableRef = DbaNodeRefCodec.For(BifrostDbProvider.PostgreSql).Number('d', t.Db).Number('r', t.Id).Ref(DbaNodeKinds.Table);
            var ix = (indexes.GetValueOrDefault(t.Id) ?? []).Select(i => new AdvisorIndex(
                DbaNodeRefCodec.For(BifrostDbProvider.PostgreSql).Number('d', t.Db).Number('r', t.Id).Number('i', i.Oid).Ref(DbaNodeKinds.Index),
                i.Name, i.Keys, i.Includes, i.Unique, i.Pk, false, i.Filter, false, i.Size, i.Invalid, i.Constraint)).ToList();
            return new AdvisorTable(tableRef, t.Schema, t.Name, t.Rows, t.Bytes, columns.GetValueOrDefault(t.Id) ?? [], ix, []);
        }).ToList();
    }
}
