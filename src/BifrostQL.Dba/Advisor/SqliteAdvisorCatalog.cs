using System.Data;
using System.Data.Common;
using System.Globalization;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.IndexHealth;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;
using static BifrostQL.Dba.Advisor.AdvisorCatalogs;

namespace BifrostQL.Dba.Advisor;

/// <summary>
/// SQLite: tables of the main database (<c>sqlite_schema</c>), columns from
/// <c>pragma_table_xinfo</c>, indexes from <c>pragma_index_list</c>/<c>pragma_index_xinfo</c>
/// (key columns only, DESC, partial and expression indexes marked; unique and primary-key
/// autoindexes back a constraint), row counts and leading-column distinct counts from
/// <c>sqlite_stat1</c> (after ANALYZE), sizes read from the file's b-trees (<see cref="FileSizesAsync"/>). A rowid
/// table's INTEGER PRIMARY KEY is the table's own b-tree and rides in every index entry.
/// </summary>
public sealed class SqliteAdvisorCatalog : IAdvisorCatalog
{
    private const string Filter = " AND (@t IS NULL OR m.name = @t)";

    internal const string TablesSql = """
        SELECT m.name, m.sql FROM main.sqlite_schema m
         WHERE m.type = 'table' AND m.name NOT LIKE 'sqlite\_%' ESCAPE '\'
        """ + Filter + " ORDER BY m.name LIMIT @cap";

    internal const string ColumnsSql = """
        SELECT m.name, p.name, p.cid, p.type, p.pk, p.hidden
          FROM main.sqlite_schema m JOIN pragma_table_xinfo(m.name, 'main') p
         WHERE m.type = 'table' AND m.name NOT LIKE 'sqlite\_%' ESCAPE '\'
        """ + Filter + " ORDER BY m.name, p.cid";

    internal const string IndexesSql = """
        SELECT m.name, il.name, il."unique", il.origin, il.partial, ix.seqno, ix.cid, ix.name, ix."desc"
          FROM main.sqlite_schema m
          JOIN pragma_index_list(m.name, 'main') il
          JOIN pragma_index_xinfo(il.name, 'main') ix
         WHERE m.type = 'table' AND ix.key = 1 AND m.name NOT LIKE 'sqlite\_%' ESCAPE '\'
        """ + Filter + " ORDER BY m.name, il.name, ix.seqno";

    internal const string Stat1Sql = "SELECT tbl, idx, stat FROM main.sqlite_stat1";

    internal const string SizesSql = "SELECT name, SUM(pgsize) FROM dbstat('main') GROUP BY name";

    public async Task<IReadOnlyList<AdvisorTable>> TablesAsync(DbaSession session, DbConnection conn, DbaNodeRef? scope, CancellationToken ct)
    {
        string? table = null;
        if (scope is not null)
        {
            var id = DbaNodeRefCodec.Parse(scope, BifrostDbProvider.Sqlite);
            if (id.TryName('s', out var s) && s != "main")
                throw OtherDatabase();
            if (id.TryName('t', out var t)) table = t;
        }
        void Bind(DbCommand cmd) => Param(cmd, "@t", table, DbType.String);

        var tables = new List<(string Name, bool WithoutRowid)>();
        await using (var cmd = session.Command(conn, TablesSql))
        {
            Bind(cmd);
            Param(cmd, "@cap", MaxTables + 1, DbType.Int32);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                tables.Add((r.GetString(0), (Str(r, 1) ?? "").Contains("WITHOUT ROWID", StringComparison.OrdinalIgnoreCase)));
        }
        if (tables.Count == 0)
        {
            if (table is not null)
                throw Gone(scope!);
            return [];
        }

        var columns = new Dictionary<string, List<(AdvisorColumn Column, long Pk)>>(StringComparer.Ordinal);
        await using (var cmd = session.Command(conn, ColumnsSql))
        {
            Bind(cmd);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (Long(r, 5) is 1)
                    continue; // a hidden column of a virtual table
                var type = Str(r, 3) ?? "";
                var col = new AdvisorColumn(r.GetString(1), (int)(Long(r, 2) ?? 0), type, Affinity(type), null, null);
                columns.TryAdd(r.GetString(0), []);
                columns[r.GetString(0)].Add((col, Long(r, 4) ?? 0));
            }
        }

        var indexes = new Dictionary<string, List<(string Name, bool Unique, string Origin, bool Filter, List<DbaIndexKeyColumn> Keys)>>(StringComparer.Ordinal);
        await using (var cmd = session.Command(conn, IndexesSql))
        {
            Bind(cmd);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var tableName = r.GetString(0);
                var name = r.GetString(1);
                if (!indexes.TryGetValue(tableName, out var list))
                    indexes[tableName] = list = [];
                if (list.Count == 0 || list[^1].Name != name)
                    list.Add((name, Bool(r, 2), Str(r, 3) ?? "c", Bool(r, 4), []));
                var colName = Str(r, 7);
                if (colName is null)
                {
                    list[^1] = list[^1] with { Filter = true };
                    continue;
                }
                list[^1].Keys.Add(new DbaIndexKeyColumn(colName, Bool(r, 8)));
            }
        }

        var rows = new Dictionary<string, long>(StringComparer.Ordinal);
        var distinct = new Dictionary<(string, string), double>();
        try
        {
            await using var cmd = session.Command(conn, Stat1Sql);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var parts = (Str(r, 2) ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0 || !long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
                    continue;
                var tbl = r.GetString(0);
                rows[tbl] = Math.Max(rows.GetValueOrDefault(tbl), n);
                if (Str(r, 1) is { } idx && parts.Length > 1 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var perKey) && perKey > 0
                    && indexes.GetValueOrDefault(tbl)?.FirstOrDefault(i => i.Name == idx).Keys is { Count: > 0 } keys)
                    distinct[(tbl, keys[0].Column)] = Math.Max(1, n / (double)perKey);
            }
        }
        catch (DbException)
        {
            // No sqlite_stat1: ANALYZE has never run. Row counts fall back to max(rowid) below.
        }

        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, _) in tables.Take(MaxTables))
        {
            wanted.Add(name);
            foreach (var i in indexes.GetValueOrDefault(name) ?? [])
                wanted.Add(i.Name);
        }
        var sizes = await FileSizesAsync(session, conn, wanted, ct) ?? new Dictionary<string, long>(StringComparer.Ordinal);
        if (sizes.Count == 0 && session.Capabilities.Has(DbaCapabilityFlags.DbStat))
        {
            // No file to read (an in-memory database) but a build with dbstat.
            await using var cmd = session.Command(conn, SizesSql);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                sizes[r.GetString(0)] = Long(r, 1) ?? 0;
        }

        var result = new List<AdvisorTable>();
        foreach (var (name, withoutRowid) in tables.Take(MaxTables))
        {
            var cols = columns.GetValueOrDefault(name) ?? [];
            var pk = cols.Where(c => c.Pk > 0).OrderBy(c => c.Pk).Select(c => c.Column).ToList();
            // INTEGER PRIMARY KEY (exactly that type name) aliases the rowid.
            var rowidAlias = !withoutRowid && pk.Count == 1 && string.Equals(pk[0].TypeName, "INTEGER", StringComparison.OrdinalIgnoreCase) ? pk[0].Name : null;
            if (!rows.TryGetValue(name, out var count))
                count = withoutRowid ? 0 : await MaxRowidAsync(session, conn, name, ct);

            var tableRef = DbaObjectRefs.SqliteTable("main", name).Ref(DbaNodeKinds.Table);
            var ix = (indexes.GetValueOrDefault(name) ?? []).Select(i => new AdvisorIndex(
                DbaObjectRefs.SqliteIndex("main", name, i.Name).Ref(DbaNodeKinds.Index),
                i.Name, i.Keys, [], i.Unique, i.Origin == "pk", withoutRowid && i.Origin == "pk", i.Filter, false,
                sizes.TryGetValue(i.Name, out var s) ? s : null, false, i.Origin is "pk" or "u")).ToList();
            if (rowidAlias is not null)
                ix.Insert(0, new AdvisorIndex(tableRef with { Kind = DbaNodeKinds.Table }, "(rowid)", [new DbaIndexKeyColumn(rowidAlias, false)], [], true, true, true, false));
            var withDistinct = cols.Select(c => distinct.TryGetValue((name, c.Column.Name), out var d) ? c.Column with { Distinct = d } : c.Column).ToList();
            result.Add(new AdvisorTable(tableRef, "main", name, count, sizes.TryGetValue(name, out var size) ? size : null, withDistinct, ix,
                rowidAlias is null ? [] : [rowidAlias]));
        }
        return result;
    }

    /// <summary>
    /// Each named b-tree's bytes, read from the database file page by page
    /// (<see cref="SqliteBTreeReader"/>): the bundled SQLite has no <c>dbstat</c>. Null when there is
    /// no plain file (in-memory, encrypted) or the file is over
    /// <see cref="SqliteIndexHealth.QuickPageLimit"/> pages, so an Analyze never reads a large file
    /// whole; sizes then come from row counts. A tree that changes under the walk is left out.
    /// </summary>
    internal static async Task<Dictionary<string, long>?> FileSizesAsync(DbaSession session, DbConnection conn, IReadOnlySet<string> names, CancellationToken ct)
    {
        if (names.Count == 0)
            return null;
        await using (var cmd = session.Command(conn, PageCountSql))
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) > SqliteIndexHealth.QuickPageLimit)
                return null;
        string? file;
        await using (var cmd = session.Command(conn, SqliteIndexHealth.FileSql))
        {
            Param(cmd, "@s", "main", DbType.String);
            file = await cmd.ExecuteScalarAsync(ct) as string;
        }
        using var reader = file is null ? null : await SqliteBTreeReader.TryOpenAsync(file, ct);
        if (reader is null)
            return null;

        var roots = new List<(string Name, long Root)>();
        await using (var cmd = session.Command(conn, RootPagesSql))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
                if (names.Contains(r.GetString(0)))
                    roots.Add((r.GetString(0), r.GetInt64(1)));
        }
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (name, root) in roots)
        {
            var measure = new SqliteIndexHealth.PageMeasure();
            try
            {
                await reader.WalkAsync(root, measure, ct);
            }
            catch (InvalidDataException)
            {
                continue; // a writer changed it between checkpoints: this tree falls back to row counts
            }
            sizes[name] = measure.Bytes;
        }
        return sizes;
    }

    internal const string PageCountSql = "PRAGMA main.page_count";

    internal const string RootPagesSql = "SELECT name, rootpage FROM main.sqlite_schema WHERE type IN ('table', 'index') AND rootpage > 0";

    /// <summary>max(rowid) answers from the b-tree's last page: an instant upper bound when ANALYZE never ran.</summary>
    private static async Task<long> MaxRowidAsync(DbaSession session, DbConnection conn, string table, CancellationToken ct)
    {
        // The table name is a sqlite_schema name, quoted by the dialect: never client text.
        await using var cmd = session.Command(conn, "SELECT max(rowid) FROM main." + session.Dialect.EscapeIdentifier(table));
        try
        {
            var value = await cmd.ExecuteScalarAsync(ct);
            return value is null or DBNull ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }
        catch (DbException)
        {
            return 0;
        }
    }

    private static int Affinity(string declared)
    {
        var t = declared.ToUpperInvariant();
        if (t.Contains("INT")) return 8;
        if (t.Contains("CHAR") || t.Contains("CLOB") || t.Contains("TEXT")) return 24;
        if (t.Contains("BLOB") || t.Length == 0) return 32;
        if (t.Contains("REAL") || t.Contains("FLOA") || t.Contains("DOUB")) return 8;
        return 8;
    }
}
