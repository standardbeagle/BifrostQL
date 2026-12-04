using System.Data;
using System.Data.Common;
using BifrostQL.Core.Model;
using Microsoft.Data.SqlClient;

namespace BifrostQL.SqlServer;

/// <summary>
/// SQL Server implementation of schema reader using INFORMATION_SCHEMA views.
/// Queries CONSTRAINT_COLUMN_USAGE, COLUMNS, and TABLES views in a single batch.
/// Identity and computed flags come from sys.columns, joined by quoted object name.
/// </summary>
public sealed class SqlServerSchemaReader : ISchemaReader
{
    private const string SchemaSql = @"
SELECT CCU.[TABLE_CATALOG]
      ,CCU.[TABLE_SCHEMA]
      ,CCU.[TABLE_NAME]
      ,CCU.[COLUMN_NAME]
      ,CCU.[CONSTRAINT_CATALOG]
      ,CCU.[CONSTRAINT_SCHEMA]
      ,CCU.[CONSTRAINT_NAME]
	  ,TC.[CONSTRAINT_TYPE]
  FROM [INFORMATION_SCHEMA].[CONSTRAINT_COLUMN_USAGE] CCU
  INNER JOIN [INFORMATION_SCHEMA].[TABLE_CONSTRAINTS] TC ON
	TC.CONSTRAINT_CATALOG = CCU.CONSTRAINT_CATALOG AND
	TC.CONSTRAINT_SCHEMA = CCU.CONSTRAINT_SCHEMA AND
	TC.CONSTRAINT_NAME = CCU.CONSTRAINT_NAME
UNION ALL
-- Unique constraints from unique indexes
SELECT 
    DB_NAME() AS TABLE_CATALOG,
    SCHEMA_NAME(t.schema_id) AS TABLE_SCHEMA,
    t.name AS TABLE_NAME,
    c.name AS COLUMN_NAME,
    DB_NAME() AS CONSTRAINT_CATALOG,
    SCHEMA_NAME(t.schema_id) AS CONSTRAINT_SCHEMA,
    i.name AS CONSTRAINT_NAME,
    'UNIQUE' AS CONSTRAINT_TYPE
FROM sys.indexes i
INNER JOIN sys.tables t ON i.object_id = t.object_id
INNER JOIN sys.index_columns ic ON i.object_id = ic.object_id AND i.index_id = ic.index_id
INNER JOIN sys.columns c ON ic.object_id = c.object_id AND ic.column_id = c.column_id
WHERE i.is_unique = 1
  AND i.is_primary_key = 0
  AND t.is_ms_shipped = 0;
SELECT C.[TABLE_CATALOG]
      ,C.[TABLE_SCHEMA]
      ,C.[TABLE_NAME]
      ,C.[COLUMN_NAME]
      ,C.[ORDINAL_POSITION]
      ,C.[COLUMN_DEFAULT]
      ,C.[IS_NULLABLE]
      ,C.[DATA_TYPE]
      ,C.[CHARACTER_MAXIMUM_LENGTH]
      ,C.[CHARACTER_OCTET_LENGTH]
      ,C.[NUMERIC_PRECISION]
      ,C.[NUMERIC_PRECISION_RADIX]
      ,C.[NUMERIC_SCALE]
      ,C.[DATETIME_PRECISION]
      ,C.[CHARACTER_SET_CATALOG]
      ,C.[CHARACTER_SET_SCHEMA]
      ,C.[CHARACTER_SET_NAME]
      ,C.[COLLATION_CATALOG]
      ,C.[COLLATION_SCHEMA]
      ,C.[COLLATION_NAME]
      ,C.[DOMAIN_CATALOG]
      ,C.[DOMAIN_SCHEMA]
      ,C.[DOMAIN_NAME]
      ,CAST(SC.[is_identity] AS int) [IS_IDENTITY]
      -- rowversion (DATA_TYPE 'timestamp') is engine-assigned on every write: read-only like a computed column.
      ,CASE WHEN SC.[is_computed] = 1 OR C.[DATA_TYPE] = 'timestamp' THEN 1 ELSE 0 END [IS_COMPUTED]
      -- Identity and rowversion (DATA_TYPE 'timestamp') are server-assigned; COLUMN_DEFAULT is NULL for both.
      ,CASE WHEN C.[COLUMN_DEFAULT] IS NOT NULL OR C.[DATA_TYPE] = 'timestamp'
            OR SC.[is_identity] = 1
            THEN 1 ELSE 0 END [HAS_DEFAULT]
  FROM [INFORMATION_SCHEMA].[COLUMNS] C
  -- Resolve the column by quoted name: OBJECT_ID('s.report.v2') would read a dotted
  -- table name as db.schema.table and find nothing. INNER: the view can list a column of a
  -- table another session is creating or dropping that OBJECT_ID does not resolve; such a
  -- column is left out, and its table with it.
  INNER JOIN sys.columns SC
    ON SC.[object_id] = OBJECT_ID(QUOTENAME(C.[TABLE_SCHEMA]) + '.' + QUOTENAME(C.[TABLE_NAME]))
   AND SC.[name] = C.[COLUMN_NAME]
  ORDER BY C.[TABLE_CATALOG],C.[TABLE_SCHEMA],C.[TABLE_NAME],C.[ORDINAL_POSITION];
SELECT [TABLE_CATALOG]
      ,[TABLE_SCHEMA]
      ,[TABLE_NAME]
      ,[TABLE_TYPE]
  FROM [INFORMATION_SCHEMA].[TABLES]
  ORDER BY [TABLE_CATALOG],[TABLE_SCHEMA],[TABLE_NAME];

-- Foreign keys (child -> parent column pairs, ordered for composite keys).
SELECT
    fk.name                       AS constraint_name,
    SCHEMA_NAME(fk.schema_id)     AS child_schema,
    OBJECT_NAME(fkc.parent_object_id)     AS child_table,
    cc.name                       AS child_column,
    SCHEMA_NAME(rt.schema_id)     AS parent_schema,
    OBJECT_NAME(fkc.referenced_object_id) AS parent_table,
    pc.name                       AS parent_column,
    fkc.constraint_column_id      AS ordinal_position
FROM sys.foreign_keys fk
INNER JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
INNER JOIN sys.columns cc ON cc.object_id = fkc.parent_object_id     AND cc.column_id = fkc.parent_column_id
INNER JOIN sys.columns pc ON pc.object_id = fkc.referenced_object_id AND pc.column_id = fkc.referenced_column_id
INNER JOIN sys.tables  rt ON rt.object_id = fkc.referenced_object_id
ORDER BY SCHEMA_NAME(fk.schema_id), OBJECT_NAME(fkc.parent_object_id), fk.name, fkc.constraint_column_id;

-- Indexes (key columns in key order; included columns excluded — they carry no
-- ordering). Heaps (index_id 0) have no name and are skipped; hypothetical and
-- disabled indexes cannot serve queries so they are skipped too.
SELECT
    SCHEMA_NAME(t.schema_id) AS table_schema,
    t.name                   AS table_name,
    i.name                   AS index_name,
    i.is_unique              AS is_unique,
    CASE WHEN i.type = 1 THEN 1 ELSE 0 END AS is_clustered,
    i.is_primary_key         AS is_primary_key,
    c.name                   AS column_name,
    ic.key_ordinal           AS key_ordinal
FROM sys.indexes i
INNER JOIN sys.tables t ON i.object_id = t.object_id
INNER JOIN sys.index_columns ic ON i.object_id = ic.object_id AND i.index_id = ic.index_id
INNER JOIN sys.columns c ON ic.object_id = c.object_id AND ic.column_id = c.column_id
WHERE i.type > 0
  AND i.is_hypothetical = 0
  AND i.is_disabled = 0
  AND ic.key_ordinal > 0
  AND t.is_ms_shipped = 0
ORDER BY SCHEMA_NAME(t.schema_id), t.name, i.index_id, ic.key_ordinal;
";

    /// <inheritdoc />
    public async Task<SchemaData> ReadSchemaAsync(DbConnection connection)
    {
        var cmd = connection.CreateCommand();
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
