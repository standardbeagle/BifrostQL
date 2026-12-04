using System.Data;
using System.Data.Common;
using BifrostQL.Core.Model;
using Microsoft.Data.SqlClient;

namespace BifrostQL.SqlServer;

/// <summary>
/// SQL Server implementation of schema reader. Reads constraints, columns, tables, foreign keys
/// and indexes from the sys.* catalog views in a single batch.
/// </summary>
public sealed class SqlServerSchemaReader : ISchemaReader
{
    private readonly string _schemaSql;

    /// <summary>Creates a reader over the catalog views (<see cref="SchemaSql"/>).</summary>
    public SqlServerSchemaReader() : this(SchemaSql)
    {
    }

    /// <summary>A reader over other catalog SQL of the same shape: the parity tests' baseline.</summary>
    internal SqlServerSchemaReader(string schemaSql) => _schemaSql = schemaSql;

    /// <summary>
    /// Every query reads the sys.* catalog views, joined by id, and calls no per-object metadata
    /// function (OBJECT_ID, OBJECT_NAME, SCHEMA_NAME, COL_NAME, COLUMNPROPERTY, OBJECT_DEFINITION,
    /// TYPE_NAME). Each of those takes a schema-stability lock on the object it names, after the
    /// scan already holds a shared lock on its system-table row; a concurrent CREATE or DROP
    /// TABLE takes those two in the opposite order (Sch-M on the object, then X on the row), so
    /// the INFORMATION_SCHEMA views this reader used to query deadlocked a model load against a
    /// running migration (error 1205). The catalog views' own joins still take both locks, so
    /// this makes the deadlock rarer without removing it (GitHub issue #80; see
    /// <see cref="ReadSchemaAsync"/>). The expressions below reproduce the view columns the
    /// reader consumes; SqlServerSchemaReaderParityTests pins the result against the old views.
    /// </summary>
    internal const string SchemaSql = @"
-- Constraint columns, as INFORMATION_SCHEMA.CONSTRAINT_COLUMN_USAGE joined to TABLE_CONSTRAINTS
-- reported them: a foreign key's own (child) columns, a primary key's or unique constraint's
-- key columns, and the columns a CHECK constraint depends on. (A bound rule also appeared in
-- CONSTRAINT_COLUMN_USAGE, but has no TABLE_CONSTRAINTS row, so the join always dropped it.)
SELECT DB_NAME() AS TABLE_CATALOG, ts.name AS TABLE_SCHEMA, t.name AS TABLE_NAME, c.name AS COLUMN_NAME,
       DB_NAME() AS CONSTRAINT_CATALOG, fs.name AS CONSTRAINT_SCHEMA, f.name AS CONSTRAINT_NAME,
       'FOREIGN KEY' AS CONSTRAINT_TYPE
FROM sys.foreign_keys f
INNER JOIN sys.schemas fs ON fs.schema_id = f.schema_id
INNER JOIN sys.foreign_key_columns k ON k.constraint_object_id = f.object_id
INNER JOIN sys.tables t ON t.object_id = f.parent_object_id
INNER JOIN sys.schemas ts ON ts.schema_id = t.schema_id
INNER JOIN sys.columns c ON c.object_id = k.parent_object_id AND c.column_id = k.parent_column_id
UNION ALL
SELECT DB_NAME(), ts.name, t.name, c.name,
       DB_NAME(), ks.name, k.name,
       CASE k.type WHEN 'PK' THEN 'PRIMARY KEY' ELSE 'UNIQUE' END
FROM sys.key_constraints k
INNER JOIN sys.schemas ks ON ks.schema_id = k.schema_id
INNER JOIN sys.index_columns ic ON ic.object_id = k.parent_object_id AND ic.index_id = k.unique_index_id
INNER JOIN sys.tables t ON t.object_id = k.parent_object_id
INNER JOIN sys.schemas ts ON ts.schema_id = t.schema_id
INNER JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
UNION ALL
SELECT DB_NAME(), us.name, u.name, c.name,
       DB_NAME(), ks.name, k.name,
       'CHECK'
FROM sys.check_constraints k
INNER JOIN sys.schemas ks ON ks.schema_id = k.schema_id
INNER JOIN sys.objects u ON u.object_id = k.parent_object_id
INNER JOIN sys.schemas us ON us.schema_id = u.schema_id
INNER JOIN sys.sql_dependencies d ON d.class = 1
    AND d.object_id = k.object_id
    AND d.column_id = 0
    AND d.referenced_major_id = u.object_id
INNER JOIN sys.columns c ON c.object_id = d.referenced_major_id AND c.column_id = d.referenced_minor_id
WHERE u.type <> 'TF'
UNION ALL
-- Unique constraints from unique indexes
SELECT DB_NAME(), ts.name, t.name, c.name,
       DB_NAME(), ts.name, i.name,
       'UNIQUE'
FROM sys.indexes i
INNER JOIN sys.tables t ON i.object_id = t.object_id
INNER JOIN sys.schemas ts ON ts.schema_id = t.schema_id
INNER JOIN sys.index_columns ic ON i.object_id = ic.object_id AND i.index_id = ic.index_id
INNER JOIN sys.columns c ON ic.object_id = c.object_id AND ic.column_id = c.column_id
WHERE i.is_unique = 1
  AND i.is_primary_key = 0
  AND t.is_ms_shipped = 0;

-- Columns of every table and view, as INFORMATION_SCHEMA.COLUMNS reported them. The ordinal is
-- the position among the table's live columns (COLUMNPROPERTY 'ordinal'), not column_id, which
-- keeps the gaps a dropped column leaves. The data type is the base system type, or the type's
-- own name for a CLR type (hierarchyid, geometry, geography).
SELECT DB_NAME() AS TABLE_CATALOG
      ,s.name AS TABLE_SCHEMA
      ,o.name AS TABLE_NAME
      ,c.name AS COLUMN_NAME
      ,CAST(ROW_NUMBER() OVER (PARTITION BY c.object_id ORDER BY c.column_id) AS int) AS ORDINAL_POSITION
      ,CASE c.is_nullable WHEN 1 THEN 'YES' ELSE 'NO' END AS IS_NULLABLE
      ,ISNULL(st.name, ut.name) AS DATA_TYPE
      -- COLUMNPROPERTY 'charmaxlen': characters for (n)char/(n)varchar, bytes for binary types,
      -- -1 for MAX and xml, the fixed maximum for the legacy LOB types.
      ,CASE
           WHEN c.system_type_id IN (167, 175, 165, 173) THEN CAST(c.max_length AS int)
           WHEN c.system_type_id IN (231, 239) THEN CASE c.max_length WHEN -1 THEN -1 ELSE c.max_length / 2 END
           WHEN c.system_type_id IN (34, 35) THEN 2147483647
           WHEN c.system_type_id = 99 THEN 1073741823
           WHEN c.system_type_id = 241 THEN -1
           WHEN c.system_type_id = 240 THEN CAST(c.max_length AS int)
           WHEN c.system_type_id = 98 THEN 0
       END AS CHARACTER_MAXIMUM_LENGTH
      ,CONVERT(tinyint, CASE
           WHEN c.system_type_id IN (48, 52, 56, 59, 60, 62, 106, 108, 122, 127) THEN c.precision
       END) AS NUMERIC_PRECISION
      ,CONVERT(int, CASE
           WHEN c.system_type_id IN (40, 41, 42, 43, 58, 61) THEN NULL
           ELSE ODBCSCALE(c.system_type_id, c.scale)
       END) AS NUMERIC_SCALE
      ,CAST(c.is_identity AS int) AS IS_IDENTITY
      -- rowversion (DATA_TYPE 'timestamp') is engine-assigned on every write: read-only like a computed column.
      ,CASE WHEN c.is_computed = 1 OR ISNULL(st.name, ut.name) = 'timestamp' THEN 1 ELSE 0 END AS IS_COMPUTED
      -- A bound default, identity or rowversion is server-assigned.
      ,CASE WHEN c.default_object_id <> 0 OR ISNULL(st.name, ut.name) = 'timestamp'
            OR c.is_identity = 1
            THEN 1 ELSE 0 END AS HAS_DEFAULT
  FROM sys.objects o
  INNER JOIN sys.schemas s ON s.schema_id = o.schema_id
  INNER JOIN sys.columns c ON c.object_id = o.object_id
  LEFT JOIN sys.types ut ON ut.user_type_id = c.user_type_id
  LEFT JOIN sys.types st ON st.user_type_id = c.system_type_id
  WHERE o.type IN ('U', 'V')
  ORDER BY TABLE_CATALOG, TABLE_SCHEMA, TABLE_NAME, ORDINAL_POSITION;

-- Tables and views, as INFORMATION_SCHEMA.TABLES reported them.
SELECT DB_NAME() AS TABLE_CATALOG
      ,s.name AS TABLE_SCHEMA
      ,o.name AS TABLE_NAME
      ,CASE o.type WHEN 'U' THEN 'BASE TABLE' ELSE 'VIEW' END AS TABLE_TYPE
  FROM sys.objects o
  INNER JOIN sys.schemas s ON s.schema_id = o.schema_id
  WHERE o.type IN ('U', 'V')
  ORDER BY TABLE_CATALOG, TABLE_SCHEMA, TABLE_NAME;

-- Foreign keys (child -> parent column pairs, ordered for composite keys).
SELECT
    fk.name                       AS constraint_name,
    fs.name                       AS child_schema,
    ct.name                       AS child_table,
    cc.name                       AS child_column,
    rs.name                       AS parent_schema,
    rt.name                       AS parent_table,
    pc.name                       AS parent_column,
    fkc.constraint_column_id      AS ordinal_position
FROM sys.foreign_keys fk
INNER JOIN sys.schemas fs ON fs.schema_id = fk.schema_id
INNER JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
INNER JOIN sys.objects ct ON ct.object_id = fkc.parent_object_id
INNER JOIN sys.columns cc ON cc.object_id = fkc.parent_object_id     AND cc.column_id = fkc.parent_column_id
INNER JOIN sys.columns pc ON pc.object_id = fkc.referenced_object_id AND pc.column_id = fkc.referenced_column_id
INNER JOIN sys.tables  rt ON rt.object_id = fkc.referenced_object_id
INNER JOIN sys.schemas rs ON rs.schema_id = rt.schema_id
ORDER BY fs.name, ct.name, fk.name, fkc.constraint_column_id;

-- Indexes (key columns in key order; included columns excluded — they carry no
-- ordering). Heaps (index_id 0) have no name and are skipped; hypothetical and
-- disabled indexes cannot serve queries so they are skipped too.
SELECT
    ts.name                  AS table_schema,
    t.name                   AS table_name,
    i.name                   AS index_name,
    i.is_unique              AS is_unique,
    CASE WHEN i.type = 1 THEN 1 ELSE 0 END AS is_clustered,
    i.is_primary_key         AS is_primary_key,
    c.name                   AS column_name,
    ic.key_ordinal           AS key_ordinal
FROM sys.indexes i
INNER JOIN sys.tables t ON i.object_id = t.object_id
INNER JOIN sys.schemas ts ON ts.schema_id = t.schema_id
INNER JOIN sys.index_columns ic ON i.object_id = ic.object_id AND i.index_id = ic.index_id
INNER JOIN sys.columns c ON ic.object_id = c.object_id AND ic.column_id = c.column_id
WHERE i.type > 0
  AND i.is_hypothetical = 0
  AND i.is_disabled = 0
  AND ic.key_ordinal > 0
  AND t.is_ms_shipped = 0
ORDER BY ts.name, t.name, i.index_id, ic.key_ordinal;
";

    /// <summary>SQL Server's "chosen as the deadlock victim" error.</summary>
    internal const int DeadlockVictimError = 1205;

    /// <summary>
    /// What a model load reports when SQL Server picked the schema read as a deadlock victim.
    /// </summary>
    internal const string DeadlockedReadMessage =
        "The SQL Server schema read deadlocked with concurrent DDL (a CREATE, ALTER or DROP running in the "
        + "same database) and SQL Server rolled the read back. The model was not loaded; it loads again on "
        + "the next request. If this repeats, load the model after the schema change has finished.";

    /// <inheritdoc />
    /// <remarks>
    /// The catalog views still read system-table rows under shared locks and resolve object
    /// names under schema-stability locks, and CREATE and DROP TABLE take the same two in the
    /// opposite order, so a read that overlaps DDL can still be chosen as a deadlock victim.
    /// That is not retried here: it surfaces as a failed model load (an
    /// <see cref="InvalidOperationException"/> carrying <see cref="DeadlockedReadMessage"/>, with
    /// the driver's exception inside), which the host logs and retries on its next request.
    /// </remarks>
    public async Task<SchemaData> ReadSchemaAsync(DbConnection connection)
    {
        try
        {
            return await ReadOnceAsync(connection);
        }
        catch (SqlException ex) when (ex.Number == DeadlockVictimError)
        {
            throw new InvalidOperationException(DeadlockedReadMessage, ex);
        }
    }

    private async Task<SchemaData> ReadOnceAsync(DbConnection connection)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = _schemaSql;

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
            var tableRef = new TableRef((string)reader["TABLE_CATALOG"], (string)reader["TABLE_SCHEMA"], (string)reader["TABLE_NAME"]);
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
        var rows = new List<(string Schema, string Table, string Name, bool IsUnique, bool IsClustered, bool IsPrimaryKey, string Column)>();
        while (await reader.ReadAsync())
        {
            rows.Add((
                (string)reader["table_schema"],
                (string)reader["table_name"],
                (string)reader["index_name"],
                (bool)reader["is_unique"],
                Convert.ToInt32(reader["is_clustered"]) == 1,
                (bool)reader["is_primary_key"],
                (string)reader["column_name"]));
        }
        return rows
            .GroupBy(r => (r.Schema, r.Table, r.Name))
            .Select(g => new DbIndex
            {
                Name = g.Key.Name,
                TableSchema = g.Key.Schema,
                TableName = g.Key.Table,
                IsUnique = g.First().IsUnique,
                IsClustered = g.First().IsClustered,
                IsPrimaryKey = g.First().IsPrimaryKey,
                ColumnNames = g.Select(r => r.Column).ToArray(),
            })
            .ToList();
    }

    private static async Task<IReadOnlyList<DbForeignKey>> ReadForeignKeysAsync(DbDataReader reader)
    {
        var rows = new List<(string ConstraintName, string ChildSchema, string ChildTable, string ChildCol,
            string ParentSchema, string ParentTable, string ParentCol)>();
        while (await reader.ReadAsync())
        {
            rows.Add((
                (string)reader["constraint_name"],
                (string)reader["child_schema"],
                (string)reader["child_table"],
                (string)reader["child_column"],
                (string)reader["parent_schema"],
                (string)reader["parent_table"],
                (string)reader["parent_column"]));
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
