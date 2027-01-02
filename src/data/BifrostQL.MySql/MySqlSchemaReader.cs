using System.Data;
using System.Data.Common;
using BifrostQL.Core.Model;

namespace BifrostQL.MySql;

/// <summary>
/// MySQL/MariaDB implementation of schema reader using information_schema views.
/// Uses key_column_usage instead of constraint_column_usage (which MySQL lacks).
/// Scopes queries to the current database via DATABASE() function.
/// Identity columns are detected via the 'auto_increment' extra flag.
/// </summary>
public sealed class MySqlSchemaReader : ISchemaReader, ITableGrantReader
{
    private const string SchemaSql = @"
-- Constraints
SELECT
    ccu.table_schema AS table_catalog,
    ccu.table_schema,
    ccu.table_name,
    ccu.column_name,
    ccu.constraint_schema AS constraint_catalog,
    ccu.constraint_schema,
    ccu.constraint_name,
    tc.constraint_type
FROM information_schema.key_column_usage ccu
INNER JOIN information_schema.table_constraints tc ON
    tc.constraint_schema = ccu.constraint_schema AND
    tc.constraint_name = ccu.constraint_name AND
    tc.table_name = ccu.table_name
WHERE ccu.table_schema = DATABASE()
UNION ALL
-- Unique constraints from unique indexes
SELECT
    DATABASE() AS table_catalog,
    DATABASE() AS table_schema,
    t.table_name,
    c.column_name,
    DATABASE() AS constraint_catalog,
    DATABASE() AS constraint_schema,
    t.index_name AS constraint_name,
    'UNIQUE' AS constraint_type
FROM information_schema.statistics t
JOIN information_schema.columns c ON 
    t.table_schema = c.table_schema AND
    t.table_name = c.table_name AND
    t.column_name = c.column_name
WHERE t.table_schema = DATABASE()
  AND t.non_unique = 0
  AND t.index_name != 'PRIMARY'
  AND t.seq_in_index = 1;

-- Columns
SELECT
    c.table_schema AS table_catalog,
    c.table_schema,
    c.table_name,
    c.column_name,
    c.ordinal_position,
    c.column_default,
    c.is_nullable,
    c.data_type,
    -- The refinement data_type drops and the type mapper needs (ColumnDto.NativeDataType):
    -- TINYINT(1) is MySQL's BOOL (connectors read it as a boolean; every other TINYINT is an
    -- integer), UNSIGNED widens an integer's range, and BIT(n>1) holds an integer, not a flag.
    -- MySQL 8.0.19+ prints no display width except TINYINT(1); MariaDB prints them all.
    CAST(CASE
        WHEN c.data_type = 'tinyint' AND c.column_type LIKE 'tinyint(1)%' THEN 'tinyint(1)'
        WHEN c.data_type IN ('tinyint', 'smallint', 'mediumint', 'int', 'bigint') AND c.column_type LIKE '% unsigned%'
            THEN CONCAT(c.data_type, ' unsigned')
        WHEN c.data_type = 'bit' AND c.numeric_precision > 1 THEN CONCAT('bit(', c.numeric_precision, ')')
        ELSE NULL
    END AS CHAR) AS native_data_type,
    -- An ENUM column's members are only in its COLUMN_TYPE (enum('a','b')); ColumnDto parses
    -- them into NativeEnumValues so forms offer a select. SET is a multi-value type, not offered.
    CASE WHEN c.data_type = 'enum' THEN c.column_type ELSE NULL END AS enum_column_type,
    c.character_maximum_length,
    c.character_octet_length,
    c.numeric_precision,
    10 AS numeric_precision_radix,
    c.numeric_scale,
    c.datetime_precision,
    NULL AS character_set_catalog,
    NULL AS character_set_schema,
    c.character_set_name,
    NULL AS collation_catalog,
    NULL AS collation_schema,
    c.collation_name,
    NULL AS domain_catalog,
    NULL AS domain_schema,
    NULL AS domain_name,
    CASE WHEN c.extra = 'auto_increment' THEN 1 ELSE 0 END AS is_identity,
    -- generation_expression is '' (MySQL) or NULL (MariaDB) for ordinary columns.
    -- EXTRA is not used here: 'DEFAULT_GENERATED' (a default expression) also contains 'GENERATED'.
    CASE WHEN c.generation_expression IS NOT NULL AND c.generation_expression <> '' THEN 1 ELSE 0 END AS is_computed,
    -- MariaDB reports the bare word NULL for a column whose default is NULL (its
    -- string literals come back quoted, so 'NULL' the string reads as '''NULL''').
    CASE
        WHEN c.column_default IS NOT NULL AND c.column_default <> 'NULL' THEN 1
        WHEN c.extra LIKE '%auto_increment%' THEN 1
        WHEN c.extra LIKE '%DEFAULT_GENERATED%' THEN 1
        ELSE 0
    END AS has_default,
    -- ColumnDto.MayHoldZeroDate. MariaDB quotes the default.
    CASE WHEN c.data_type IN ('date', 'datetime', 'timestamp')
          AND TRIM(BOTH '''' FROM c.column_default) LIKE '0000-00-00%' THEN 1 ELSE 0 END AS zero_date_default
FROM information_schema.columns c
WHERE c.table_schema = DATABASE()
ORDER BY c.table_schema, c.table_name, c.ordinal_position;

-- Tables
SELECT
    table_schema AS table_catalog,
    table_schema,
    table_name,
    table_type
FROM information_schema.tables
WHERE table_schema = DATABASE()
ORDER BY table_schema, table_name;

-- Foreign keys (child -> parent column pairs, ordered for composite keys), and those of other
-- databases through which deletes cascade out of this one
SELECT
    kcu.constraint_name,
    kcu.table_schema   AS child_schema,
    kcu.table_name     AS child_table,
    kcu.column_name    AS child_column,
    kcu.referenced_table_schema AS parent_schema,
    kcu.referenced_table_name   AS parent_table,
    kcu.referenced_column_name  AS parent_column,
    kcu.ordinal_position,
    rc.delete_rule     AS delete_rule
FROM information_schema.key_column_usage kcu
LEFT JOIN information_schema.referential_constraints rc
  ON rc.constraint_schema = kcu.constraint_schema
 AND rc.constraint_name = kcu.constraint_name
 AND rc.table_name = kcu.table_name
WHERE kcu.referenced_table_name IS NOT NULL
  AND (kcu.table_schema = DATABASE()
       OR (kcu.referenced_table_schema = DATABASE() AND rc.delete_rule = 'CASCADE'))
ORDER BY kcu.table_schema, kcu.table_name, kcu.constraint_name, kcu.ordinal_position;

-- Indexes (key columns in key order). Expression-key entries have a NULL
-- column_name and are filtered in code (the whole index is dropped there —
-- a partial column list would misrepresent the access path). InnoDB clusters
-- rows by the PRIMARY key, so that index is flagged clustered.
SELECT
    s.table_schema,
    s.table_name,
    s.index_name,
    (s.non_unique = 0)          AS is_unique,
    (s.index_name = 'PRIMARY')  AS is_clustered,
    (s.index_name = 'PRIMARY')  AS is_primary_key,
    s.column_name,
    s.seq_in_index              AS key_ordinal
FROM information_schema.statistics s
WHERE s.table_schema = DATABASE()
ORDER BY s.table_schema, s.table_name, s.index_name, s.seq_in_index;
";

    // A grant held by the account at any level: global (*.*), database (its name may be a LIKE
    // pattern such as `app\_%`), table, or any one column (INSERT and UPDATE only).
    private static string Held(string privilege, bool byColumn) => $@"(
    EXISTS (SELECT 1 FROM information_schema.user_privileges p
            WHERE p.grantee = me.grantee AND p.privilege_type = '{privilege}')
    OR EXISTS (SELECT 1 FROM information_schema.schema_privileges p
            WHERE p.grantee = me.grantee AND p.privilege_type = '{privilege}' AND t.table_schema LIKE p.table_schema)
    OR EXISTS (SELECT 1 FROM information_schema.table_privileges p
            WHERE p.grantee = me.grantee AND p.privilege_type = '{privilege}'
              AND p.table_schema = t.table_schema AND p.table_name = t.table_name)" + (byColumn ? $@"
    OR EXISTS (SELECT 1 FROM information_schema.column_privileges p
            WHERE p.grantee = me.grantee AND p.privilege_type = '{privilege}'
              AND p.table_schema = t.table_schema AND p.table_name = t.table_name)" : "") + ")";

    /// <summary>
    /// The connected account's INSERT, UPDATE and DELETE privilege on every table of the current
    /// database, none on a view information_schema reports as not updatable, from information_schema's privilege tables, which list the account's own grants
    /// (an unprivileged account sees only its own rows). The grantee is spelled as those tables
    /// spell it, <c>'user'@'host'</c>, from CURRENT_USER(): the account the server matched, not
    /// the name the client sent. Privileges that come through a role are not in those tables,
    /// so <see cref="ReadTableGrantsAsync"/> reports nothing (unknown) for a session with an
    /// active role, except that views which take no write still take none.
    /// </summary>
    internal static readonly string TableGrantsSql = $@"
SELECT t.table_schema AS table_schema, t.table_name AS table_name, me.active_role AS active_role,
    COALESCE(v.is_updatable, 'YES') = 'NO' AS read_only_view,
    {Held("INSERT", byColumn: true)} AND COALESCE(v.is_updatable, 'YES') <> 'NO' AS can_insert,
    {Held("UPDATE", byColumn: true)} AND COALESCE(v.is_updatable, 'YES') <> 'NO' AS can_update,
    {Held("DELETE", byColumn: false)} AND COALESCE(v.is_updatable, 'YES') <> 'NO' AS can_delete
FROM information_schema.tables t
LEFT JOIN information_schema.views v ON v.table_schema = t.table_schema AND v.table_name = t.table_name
CROSS JOIN (
    SELECT CONCAT('''', LEFT(CURRENT_USER(), CHAR_LENGTH(CURRENT_USER()) - CHAR_LENGTH(SUBSTRING_INDEX(CURRENT_USER(), '@', -1)) - 1),
                  '''@''', SUBSTRING_INDEX(CURRENT_USER(), '@', -1), '''') AS grantee,
           CURRENT_ROLE() AS active_role
) me
WHERE t.table_schema = DATABASE();";

    /// <inheritdoc />
    public async Task<IReadOnlyList<DbTableGrant>> ReadTableGrantsAsync(DbConnection connection, IReadOnlyList<IDbTable> tables)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = TableGrantsSql;
        await using var reader = await cmd.ExecuteReaderAsync();
        var grants = new List<DbTableGrant>();
        while (await reader.ReadAsync())
        {
            // MySQL answers 'NONE' with no active role, MariaDB answers NULL. With a role the
            // account's privileges are unknown, but a view that takes no write still takes none.
            if (reader["active_role"] is string role && !string.Equals(role, "NONE", StringComparison.OrdinalIgnoreCase)
                && Convert.ToInt64(reader["read_only_view"]) != 1)
                continue;
            var held = TableWriteGrants.None;
            if (Convert.ToInt64(reader["can_insert"]) == 1) held |= TableWriteGrants.Insert;
            if (Convert.ToInt64(reader["can_update"]) == 1) held |= TableWriteGrants.Update;
            if (Convert.ToInt64(reader["can_delete"]) == 1) held |= TableWriteGrants.Delete;
            grants.Add(new DbTableGrant((string)reader["table_schema"], (string)reader["table_name"], held));
        }
        return grants;
    }

    /// <inheritdoc />
    public async Task<SchemaData> ReadSchemaAsync(DbConnection connection)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = SchemaSql;

        await using var reader = await cmd.ExecuteReaderAsync();

        var columnConstraints = (await ReadDtosAsync(reader, ColumnConstraintDto.FromReader))
            .GroupBy(k => new ColumnRef(k.TableCatalog, k.TableSchema, k.TableName, k.ColumnName))
            .ToDictionary(g => g.Key, g => g.ToList());

        await reader.NextResultAsync();

        var rawColumns = (await ReadDtosAsync(reader, r => ColumnDto.FromReader(r, columnConstraints))).ToArray();
        var columns = rawColumns
            .GroupBy(c => new TableRef(c.TableCatalog, c.TableSchema, c.TableName))
            .ToDictionary(g => g.Key, g => ColumnDto.DeduplicateGraphQlNames(g).ToArray());

        await reader.NextResultAsync();

        // The statements of one batch do not share a snapshot of the catalog, so another session's
        // DDL between the columns query and the tables query shows up in one and not the other: a
        // table created in between has no columns read, and a table dropped in between leaves its
        // columns behind. Both are left out, so the read returns the tables it saw whole.
        var tables = new List<DbTable>();
        var tableRefs = new HashSet<TableRef>();
        while (await reader.ReadAsync())
        {
            var tableRef = new TableRef((string)reader["table_catalog"], (string)reader["table_schema"], (string)reader["table_name"]);
            if (!columns.TryGetValue(tableRef, out var tableColumns))
                continue;
            tables.Add(DbTable.FromReader(reader, tableColumns));
            tableRefs.Add(tableRef);
        }
        rawColumns = rawColumns.Where(c => tableRefs.Contains(new TableRef(c.TableCatalog, c.TableSchema, c.TableName))).ToArray();

        await reader.NextResultAsync();

        var foreignKeys = await ReadForeignKeysAsync(reader);

        await reader.NextResultAsync();

        var indexes = await ReadIndexesAsync(reader);

        return new SchemaData(columnConstraints, rawColumns, tables.Cast<IDbTable>().ToList(), foreignKeys, indexes);
    }

    private static async Task<IReadOnlyList<DbIndex>> ReadIndexesAsync(DbDataReader reader)
    {
        var rows = new List<(string Schema, string Table, string Name, bool IsUnique, bool IsClustered, bool IsPrimaryKey, string? Column)>();
        while (await reader.ReadAsync())
        {
            rows.Add((
                (string)reader["table_schema"],
                (string)reader["table_name"],
                (string)reader["index_name"],
                Convert.ToBoolean(reader["is_unique"]),
                Convert.ToBoolean(reader["is_clustered"]),
                Convert.ToBoolean(reader["is_primary_key"]),
                reader["column_name"] is DBNull ? null : (string)reader["column_name"]));
        }
        return rows
            .GroupBy(r => (r.Schema, r.Table, r.Name))
            // Functional (expression) index parts report a NULL column name;
            // drop the whole index — see the SQL comment.
            .Where(g => g.All(r => r.Column != null))
            .Select(g => new DbIndex
            {
                Name = g.Key.Name,
                TableSchema = g.Key.Schema,
                TableName = g.Key.Table,
                IsUnique = g.First().IsUnique,
                IsClustered = g.First().IsClustered,
                IsPrimaryKey = g.First().IsPrimaryKey,
                ColumnNames = g.Select(r => r.Column!).ToArray(),
            })
            .ToList();
    }

    private static async Task<IReadOnlyList<DbForeignKey>> ReadForeignKeysAsync(DbDataReader reader)
    {
        // Group adjacent FK rows by (schema, table, constraint name); the
        // SQL already orders by ordinal_position so columns line up across
        // the composite-key case.
        var rows = new List<(string ConstraintName, string ChildSchema, string ChildTable, string ChildCol,
            string ParentSchema, string ParentTable, string ParentCol, string? DeleteRule)>();
        while (await reader.ReadAsync())
        {
            rows.Add((
                (string)reader["constraint_name"],
                (string)reader["child_schema"],
                (string)reader["child_table"],
                (string)reader["child_column"],
                (string)reader["parent_schema"],
                (string)reader["parent_table"],
                (string)reader["parent_column"],
                reader["delete_rule"] as string));
        }
        return rows
            .GroupBy(r => (r.ChildSchema, r.ChildTable, r.ConstraintName))
            .Select(g => new DbForeignKey
            {
                ConstraintName = g.Key.ConstraintName,
                ChildTableSchema = g.Key.ChildSchema,
                ChildTableName = g.Key.ChildTable,
                ChildColumnNames = g.Select(r => r.ChildCol).ToArray(),
                ParentTableSchema = g.First().ParentSchema,
                ParentTableName = g.First().ParentTable,
                ParentColumnNames = g.Select(r => r.ParentCol).ToArray(),
                OnDelete = ForeignKeyDeleteRule.Normalize(g.First().DeleteRule),
            })
            .ToList();
    }

    private static async Task<List<T>> ReadDtosAsync<T>(DbDataReader reader, Func<IDataReader, T> getDto)
    {
        var list = new List<T>();
        while (await reader.ReadAsync())
        {
            list.Add(getDto(reader));
        }
        return list;
    }
}
