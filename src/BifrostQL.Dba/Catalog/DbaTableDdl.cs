using System.Data.Common;
using System.Globalization;
using System.Text;
using BifrostQL.Dba.Session;
using static BifrostQL.Dba.Catalog.DbaCatalogKit;

namespace BifrostQL.Dba.Catalog;

/// <summary>
/// A table's whole definition read from the engine's own catalog, for reading and copying
/// (never executed): every column with its type, default (and the default's constraint name),
/// identity or computed expression; the primary key and unique constraints by name, clustered
/// or not; check and foreign-key constraints; the partition key; and every other index. The
/// loaded model knows only columns, nullability and the key, which is all the model-based
/// generator (<c>TableDdlGenerator</c>) could print: a DBA comparing it with sp_helpindex found
/// the defaults, the constraint name, CLUSTERED, three indexes and PARTITION BY missing.
/// MySQL and SQLite store the statement itself; SQL Server and Postgres have it rebuilt here.
/// </summary>
internal static class DbaTableDdl
{
    // ---- SQL Server ----------------------------------------------------------------------

    private const string SqlServerColumnsSql = """
        SELECT c.name, TYPE_NAME(c.user_type_id), c.max_length, c.precision, c.scale, c.is_nullable,
               c.is_identity, CONVERT(nvarchar(40), ic.seed_value), CONVERT(nvarchar(40), ic.increment_value),
               cc.definition, cc.is_persisted, dc.name, dc.definition, t.is_user_defined, SCHEMA_NAME(t.schema_id),
               c.is_rowguidcol, c.collation_name, CONVERT(nvarchar(128), DATABASEPROPERTYEX(DB_NAME(), 'Collation'))
          FROM sys.columns c
          JOIN sys.types t ON t.user_type_id = c.user_type_id
          LEFT JOIN sys.identity_columns ic ON ic.object_id = c.object_id AND ic.column_id = c.column_id
          LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
          LEFT JOIN sys.default_constraints dc ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id
         WHERE c.object_id = @o
         ORDER BY c.column_id
        """;

    private const string SqlServerIndexesSql = """
        SELECT i.index_id, i.name, i.type_desc, i.is_unique, i.is_primary_key, i.is_unique_constraint, i.has_filter, i.filter_definition,
               c.name, ic.is_descending_key, ic.is_included_column, i.fill_factor
          FROM sys.indexes i
          JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
          JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
         WHERE i.object_id = @o AND i.type > 0 AND i.is_hypothetical = 0
         ORDER BY CASE WHEN i.is_primary_key = 1 THEN 0 WHEN i.is_unique_constraint = 1 THEN 1 ELSE 2 END, i.index_id,
                  ic.is_included_column, ic.key_ordinal, ic.index_column_id
        """;

    private const string SqlServerChecksSql = """
        SELECT name, definition FROM sys.check_constraints WHERE parent_object_id = @o ORDER BY name
        """;

    private const string SqlServerForeignKeysSql = """
        SELECT fk.name, SCHEMA_NAME(rt.schema_id), rt.name, pc.name, rc.name, fk.delete_referential_action_desc, fk.update_referential_action_desc,
               fk.is_not_trusted, fk.is_disabled
          FROM sys.foreign_keys fk
          JOIN sys.tables rt ON rt.object_id = fk.referenced_object_id
          JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
          JOIN sys.columns pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
          JOIN sys.columns rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
         WHERE fk.parent_object_id = @o
         ORDER BY fk.name, fkc.constraint_column_id
        """;

    /// <summary>SQL Server's type as declared: lengths in characters, MAX, precision and scale where the type takes them.</summary>
    internal static string SqlServerType(string type, long maxLength, long precision, long scale) => type.ToLowerInvariant() switch
    {
        "varchar" or "char" or "varbinary" or "binary" => $"{type}({(maxLength == -1 ? "max" : maxLength.ToString(CultureInfo.InvariantCulture))})",
        "nvarchar" or "nchar" => $"{type}({(maxLength == -1 ? "max" : (maxLength / 2).ToString(CultureInfo.InvariantCulture))})",
        "decimal" or "numeric" => $"{type}({precision}, {scale})",
        "datetime2" or "time" or "datetimeoffset" => scale == 7 ? type : $"{type}({scale})",
        "float" => precision == 53 ? type : $"{type}({precision})",
        _ => type,
    };

    public static async Task<string> SqlServerAsync(DbaSession session, DbConnection conn, long objectId, string schema, string table, CancellationToken ct)
    {
        var d = session.Dialect;
        string Q(string name) => d.EscapeIdentifier(name);
        void Bind(DbCommand cmd) => DbaSession.Param(cmd, "@o", (int)objectId);
        var target = $"{Q(schema)}.{Q(table)}";

        var columns = await ReadAsync(session, conn, SqlServerColumnsSql, Bind, r =>
        {
            var name = r.StrOr(0, "");
            var line = new StringBuilder("    ").Append(Q(name));
            if (r.Str(9) is { } computed)
            {
                line.Append(" AS ").Append(computed);
                if (r.Bool(10)) line.Append(" PERSISTED");
                return line.ToString();
            }
            var type = r.StrOr(1, "");
            line.Append(' ').Append(r.Bool(13)
                ? $"{Q(r.StrOr(14, "dbo"))}.{Q(type)}"
                : SqlServerType(type, r.LongOr(2, 0), r.LongOr(3, 0), r.LongOr(4, 0)));
            if (r.Str(16) is { } collation && collation != r.Str(17))
                line.Append(" COLLATE ").Append(collation);
            if (r.Bool(6))
                line.Append($" IDENTITY({r.StrOr(7, "1")}, {r.StrOr(8, "1")})");
            if (r.Bool(15))
                line.Append(" ROWGUIDCOL");
            line.Append(r.Bool(5) ? " NULL" : " NOT NULL");
            if (r.Str(12) is { } def)
                line.Append(" CONSTRAINT ").Append(Q(r.StrOr(11, ""))).Append(" DEFAULT ").Append(def);
            return line.ToString();
        }, ct);

        var indexRows = await ReadAsync(session, conn, SqlServerIndexesSql, Bind, r => (
            Id: r.LongOr(0, 0), Name: r.StrOr(1, ""), Type: r.StrOr(2, ""), Unique: r.Bool(3), Pk: r.Bool(4), Uq: r.Bool(5),
            Filter: r.Bool(6) ? r.Str(7) : null, Column: r.StrOr(8, ""), Desc: r.Bool(9), Included: r.Bool(10), Fill: r.LongOr(11, 0)), ct);
        var lines = new List<string>(columns);
        var after = new List<string>();
        foreach (var ix in indexRows.GroupBy(x => x.Id))
        {
            var first = ix.First();
            var keys = ix.Where(x => !x.Included).Select(x => Q(x.Column) + (x.Desc ? " DESC" : " ASC")).ToList();
            var clustered = first.Type.StartsWith("CLUSTERED", StringComparison.Ordinal) ? "CLUSTERED" : "NONCLUSTERED";
            if (first.Pk || first.Uq)
            {
                lines.Add($"    CONSTRAINT {Q(first.Name)} {(first.Pk ? "PRIMARY KEY" : "UNIQUE")} {clustered} ({string.Join(", ", keys)})");
                continue;
            }
            var ddl = SqlServerCatalog.IndexDdl(session, schema, table, first.Name, first.Type, first.Unique, false, false,
                ix.Where(x => !x.Included).Select(x => (x.Column, x.Desc)).ToList(), ix.Where(x => x.Included).Select(x => x.Column).ToList(), first.Filter);
            if (first.Fill is > 0 and < 100)
                ddl = ddl.TrimEnd(';') + $" WITH (FILLFACTOR = {first.Fill});";
            after.Add(ddl);
        }

        var checks = await ReadAsync(session, conn, SqlServerChecksSql, Bind, r => $"    CONSTRAINT {Q(r.StrOr(0, ""))} CHECK {r.StrOr(1, "")}", ct);
        lines.AddRange(checks);

        var fkRows = await ReadAsync(session, conn, SqlServerForeignKeysSql, Bind, r => (
            Name: r.StrOr(0, ""), RefSchema: r.StrOr(1, ""), RefTable: r.StrOr(2, ""), Column: r.StrOr(3, ""), RefColumn: r.StrOr(4, ""),
            OnDelete: r.StrOr(5, "NO_ACTION"), OnUpdate: r.StrOr(6, "NO_ACTION"), Untrusted: r.Bool(7), Disabled: r.Bool(8)), ct);
        foreach (var fk in fkRows.GroupBy(x => x.Name))
        {
            var f = fk.First();
            var sql = $"ALTER TABLE {target} WITH {(f.Untrusted ? "NOCHECK" : "CHECK")} ADD CONSTRAINT {Q(f.Name)} FOREIGN KEY ({string.Join(", ", fk.Select(x => Q(x.Column)))}) " +
                      $"REFERENCES {Q(f.RefSchema)}.{Q(f.RefTable)} ({string.Join(", ", fk.Select(x => Q(x.RefColumn)))})";
            if (f.OnDelete != "NO_ACTION") sql += " ON DELETE " + f.OnDelete.Replace('_', ' ');
            if (f.OnUpdate != "NO_ACTION") sql += " ON UPDATE " + f.OnUpdate.Replace('_', ' ');
            after.Add(sql + ";");
            if (f.Disabled)
                after.Add($"ALTER TABLE {target} NOCHECK CONSTRAINT {Q(f.Name)};");
        }

        return Compose($"CREATE TABLE {target} (", lines, ");", after);
    }

    // ---- Postgres ------------------------------------------------------------------------

    private const string PostgresColumnsSql = """
        SELECT a.attname, format_type(a.atttypid, a.atttypmod), a.attnotnull, pg_get_expr(ad.adbin, ad.adrelid),
               a.attidentity::text, a.attgenerated::text, co.collname, a.attcollation <> t.typcollation
          FROM pg_attribute a
          JOIN pg_type t ON t.oid = a.atttypid
          LEFT JOIN pg_attrdef ad ON ad.adrelid = a.attrelid AND ad.adnum = a.attnum
          LEFT JOIN pg_collation co ON co.oid = a.attcollation
         WHERE a.attrelid = @r AND a.attnum > 0 AND NOT a.attisdropped
         ORDER BY a.attnum
        """;

    // Constraints the table declares itself (a partition inherits its parent's: conislocal).
    private const string PostgresConstraintsSql = """
        SELECT conname, pg_get_constraintdef(oid, true), contype::text
          FROM pg_constraint
         WHERE conrelid = @r AND conislocal
         ORDER BY CASE contype WHEN 'p' THEN 0 WHEN 'u' THEN 1 WHEN 'c' THEN 2 WHEN 'x' THEN 3 ELSE 4 END, conname
        """;

    private const string PostgresTableSql = """
        SELECT c.relkind::text, c.relpersistence::text, CASE WHEN c.relkind = 'p' THEN pg_get_partkeydef(c.oid) END,
               CASE WHEN c.relispartition THEN (SELECT format('%I.%I', pn.nspname, p.relname) FROM pg_inherits i JOIN pg_class p ON p.oid = i.inhparent
                                                  JOIN pg_namespace pn ON pn.oid = p.relnamespace WHERE i.inhrelid = c.oid LIMIT 1) END,
               pg_get_expr(c.relpartbound, c.oid), am.amname, array_to_string(c.reloptions, ', ')
          FROM pg_class c LEFT JOIN pg_am am ON am.oid = c.relam
         WHERE c.oid = @r
        """;

    // Indexes that back no constraint (those are in the constraint list) and are not a parent's partition index.
    private const string PostgresIndexesSql = """
        SELECT pg_get_indexdef(x.indexrelid)
          FROM pg_index x JOIN pg_class ic ON ic.oid = x.indexrelid
         WHERE x.indrelid = @r
           AND NOT EXISTS (SELECT 1 FROM pg_constraint k WHERE k.conindid = x.indexrelid AND k.conrelid = x.indrelid)
           AND NOT EXISTS (SELECT 1 FROM pg_inherits h WHERE h.inhrelid = x.indexrelid)
         ORDER BY ic.relname
        """;

    public static async Task<string> PostgresAsync(DbaSession session, DbConnection conn, long relationOid, string schema, string table, CancellationToken ct)
    {
        var d = session.Dialect;
        string Q(string name) => d.EscapeIdentifier(name);
        void Bind(DbCommand cmd) => PostgresCatalog.Param(cmd, "@r", (uint)relationOid);
        var target = $"{Q(schema)}.{Q(table)}";

        var rel = await FirstAsync(session, conn, PostgresTableSql, Bind, r => (Kind: r.StrOr(0, "r"), Persistence: r.StrOr(1, "p"),
            PartKey: r.Str(2), Parent: r.Str(3), Bound: r.Str(4), Am: r.Str(5), Options: r.Str(6)), ct);

        var lines = new List<string>();
        if (rel.Parent is null)
        {
            lines.AddRange(await ReadAsync(session, conn, PostgresColumnsSql, Bind, r =>
            {
                var line = new StringBuilder("    ").Append(Q(r.StrOr(0, ""))).Append(' ').Append(r.StrOr(1, ""));
                if (r.Bool(7) && r.Str(6) is { } collation)
                    line.Append(" COLLATE ").Append(Q(collation));
                var identity = r.StrOr(4, "");
                var generated = r.StrOr(5, "");
                if (identity is "a" or "d")
                    line.Append(identity == "a" ? " GENERATED ALWAYS AS IDENTITY" : " GENERATED BY DEFAULT AS IDENTITY");
                else if (generated == "s" && r.Str(3) is { } expr)
                    line.Append(" GENERATED ALWAYS AS (").Append(expr).Append(") STORED");
                else if (r.Str(3) is { } def)
                    line.Append(" DEFAULT ").Append(def);
                if (r.Bool(2))
                    line.Append(" NOT NULL");
                return line.ToString();
            }, ct));
        }
        lines.AddRange(await ReadAsync(session, conn, PostgresConstraintsSql, Bind,
            r => $"    CONSTRAINT {Q(r.StrOr(0, ""))} {r.StrOr(1, "")}", ct));

        var head = new StringBuilder("CREATE ");
        if (rel.Persistence == "u") head.Append("UNLOGGED ");
        head.Append("TABLE ").Append(target);
        string open, close;
        if (rel.Parent is not null)
        {
            // A partition: its columns are its parent's.
            open = $"{head} PARTITION OF {rel.Parent}" + (lines.Count > 0 ? " (" : "");
            close = (lines.Count > 0 ? ")" : "") + $" {rel.Bound}";
        }
        else
        {
            open = head + " (";
            close = ")";
        }
        if (rel.PartKey is not null)
            close += $" PARTITION BY {rel.PartKey}";
        if (rel.Am is { } am && am != "heap" && rel.Kind != "p")
            close += $" USING {am}";
        if (rel.Options is { Length: > 0 } options)
            close += $" WITH ({options})";
        close += ";";

        var after = (await ReadAsync(session, conn, PostgresIndexesSql, Bind, r => r.StrOr(0, "") + ";", ct)).ToList();
        return Compose(open, lines, close, after);
    }

    // ---- MySQL and SQLite: the engine keeps the statement ----------------------------------

    public static async Task<string?> MySqlAsync(DbaSession session, DbConnection conn, string schema, string table, CancellationToken ct)
    {
        var d = session.Dialect;
        // Catalog names, dialect-quoted: SHOW CREATE TABLE takes no parameters.
        var statement = await FirstAsync(session, conn, $"SHOW CREATE TABLE {d.EscapeIdentifier(schema)}.{d.EscapeIdentifier(table)}", null, r => r.Str(1), ct);
        return statement is null ? null : statement + ";";
    }

    public static async Task<string?> SqliteAsync(DbaSession session, DbConnection conn, string quotedSchema, string table, CancellationToken ct)
    {
        var rows = await ReadAsync(session, conn,
            $"SELECT type, sql FROM {quotedSchema}.sqlite_master WHERE tbl_name = @t AND sql IS NOT NULL AND type IN ('table', 'index', 'trigger') ORDER BY CASE type WHEN 'table' THEN 0 WHEN 'index' THEN 1 ELSE 2 END, name",
            cmd => DbaSession.Param(cmd, "@t", table), r => r.StrOr(1, ""), ct);
        return rows.Count == 0 ? null : string.Join("\n\n", rows.Select(s => s.TrimEnd().TrimEnd(';') + ";"));
    }

    /// <summary>
    /// Runs one engine's read; a catalog the login cannot see (or an object gone mid-read) leaves
    /// the definition out, and the detail's properties still answer.
    /// </summary>
    public static async Task<string?> TryAsync(Func<Task<string?>> read, string site)
    {
        try
        {
            return await read();
        }
        catch (DbException ex)
        {
            BifrostQL.Core.Resolvers.BifrostErrorSink.Handled(site, "the table's definition could not be read from the catalog", ex);
            return null;
        }
    }

    private static string Compose(string open, IReadOnlyList<string> lines, string close, IReadOnlyList<string> after)
    {
        var sb = new StringBuilder(open);
        if (lines.Count > 0)
            sb.Append('\n').Append(string.Join(",\n", lines)).Append('\n');
        sb.Append(close);
        foreach (var statement in after)
            sb.Append("\n\n").Append(statement);
        return sb.ToString();
    }
}
