using System.Data;
using System.Data.Common;
using BifrostQL.Core.Model;
using Microsoft.Data.SqlClient;

namespace BifrostQL.SqlServer;

/// <summary>
/// SQL Server implementation of schema reader. Reads constraints, columns, tables, foreign keys
/// and indexes from the sys.* catalog views in a single batch.
/// </summary>
public sealed class SqlServerSchemaReader : ISchemaReader, ITableGrantReader
{
    private readonly string _schemaSql;
    private readonly string _tableGrantsSql;

    /// <summary>Creates a reader over the catalog views (<see cref="SchemaSql"/>).</summary>
    public SqlServerSchemaReader() : this(SchemaSql)
    {
    }

    /// <summary>A reader over other catalog SQL of the same shape: the parity tests' baseline.</summary>
    internal SqlServerSchemaReader(string schemaSql, string? tableGrantsSql = null)
    {
        _schemaSql = schemaSql;
        _tableGrantsSql = tableGrantsSql ?? TableGrantsSql;
    }

    /// <summary>
    /// Every query reads the sys.* catalog views, joined by id, and calls no per-object metadata
    /// function (OBJECT_ID, OBJECT_NAME, SCHEMA_NAME, COL_NAME, COLUMNPROPERTY, OBJECT_DEFINITION,
    /// TYPE_NAME). Each of those takes a schema-stability lock on the object it names, after the
    /// scan already holds a shared lock on its system-table row; a concurrent CREATE or DROP
    /// TABLE takes those two in the opposite order (Sch-M on the object, then X on the row), so
    /// the INFORMATION_SCHEMA views this reader used to query deadlocked a model load against a
    /// running migration (error 1205). The expressions below reproduce the view columns the
    /// reader consumes; SqlServerSchemaReaderParityTests pins the result against the old views.
    /// <para>No catalog view is read <c>WITH (NOLOCK)</c> (SqlServerSchemaSqlLockHintTests). A
    /// dirty read scans a large system table in allocation order, and a row that another
    /// session's CREATE TABLE moves behind the scan with a page split is never read: a table
    /// nobody touched went missing from the model (SqlServerSchemaReaderPageSplitTests). Read
    /// under READ COMMITTED, the views' joins still hold S on a system-table row while they take
    /// Sch-S on the object, which a CREATE or DROP TABLE takes in the opposite order, so a read
    /// overlapping DDL can be the deadlock victim (error 1205, GitHub issue #80).
    /// <see cref="ReadSchemaAsync"/> runs a deadlocked read again; nothing it read is kept.</para>
    /// <para>Every statement runs <c>OPTION (KEEPFIXED PLAN)</c>. Concurrent DDL rewrites the
    /// system tables, so their statistics are stale at almost every read; without the hint each
    /// read recompiled its statements and refreshed those statistics synchronously
    /// (WAIT_ON_SYNC_STATISTICS_REFRESH, then WRITELOG for the statistics update), and reads
    /// overlapping a create-and-drop churn ran past the 30 s command timeout. The hint stops only
    /// statistics-driven recompiles; the plan still compiles on first use and after eviction.</para>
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
  AND t.is_ms_shipped = 0
OPTION (KEEPFIXED PLAN);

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
      -- So are the period columns of a system-versioned table. sys.columns has generated_always_type since
      -- SQL Server 2016; on an older server the name in the subquery is before_2016's.
      ,CASE WHEN c.is_computed = 1 OR ISNULL(st.name, ut.name) = 'timestamp'
            OR (SELECT generated_always_type FROM sys.columns g WHERE g.object_id = c.object_id AND g.column_id = c.column_id) <> 0
            THEN 1 ELSE 0 END AS IS_COMPUTED
      -- A bound default, identity or rowversion is server-assigned.
      ,CASE WHEN c.default_object_id <> 0 OR ISNULL(st.name, ut.name) = 'timestamp'
            OR c.is_identity = 1
            THEN 1 ELSE 0 END AS HAS_DEFAULT
      -- The text filters read it to compare a character the collation ignores (SqlServerDialect.PlanTextComparison).
      ,c.collation_name AS COLLATION_NAME
      -- What CHARACTER_MAXIMUM_LENGTH counts (ColumnDto.TextLengthUnit): nchar/nvarchar count UTF-16
      -- code units (a character outside the BMP takes two); char/varchar count bytes, which is
      -- UTF-8 bytes under a UTF-8 collation and one per UTF-16 unit on a single-byte code page.
      ,CASE
           WHEN c.system_type_id IN (231, 239) THEN 'utf16'
           WHEN c.system_type_id IN (167, 175) THEN
               CASE WHEN COLLATIONPROPERTY(c.collation_name, 'CodePage') = 65001 THEN 'utf8' ELSE 'utf16' END
       END AS TEXT_LENGTH_UNIT
  FROM sys.objects o
  INNER JOIN sys.schemas s ON s.schema_id = o.schema_id
  INNER JOIN sys.columns c ON c.object_id = o.object_id
  LEFT JOIN sys.types ut ON ut.user_type_id = c.user_type_id
  LEFT JOIN sys.types st ON st.user_type_id = c.system_type_id
  CROSS JOIN (SELECT 0 AS generated_always_type) before_2016
  WHERE o.type IN ('U', 'V')
  ORDER BY TABLE_CATALOG, TABLE_SCHEMA, TABLE_NAME, ORDINAL_POSITION
OPTION (KEEPFIXED PLAN);

-- Tables and views, as INFORMATION_SCHEMA.TABLES reported them.
SELECT DB_NAME() AS TABLE_CATALOG
      ,s.name AS TABLE_SCHEMA
      ,o.name AS TABLE_NAME
      ,CASE o.type WHEN 'U' THEN 'BASE TABLE' ELSE 'VIEW' END AS TABLE_TYPE
  FROM sys.objects o
  INNER JOIN sys.schemas s ON s.schema_id = o.schema_id
  WHERE o.type IN ('U', 'V')
  ORDER BY TABLE_CATALOG, TABLE_SCHEMA, TABLE_NAME
OPTION (KEEPFIXED PLAN);

-- Foreign keys (child -> parent column pairs, ordered for composite keys).
SELECT
    fk.name                       AS constraint_name,
    fs.name                       AS child_schema,
    ct.name                       AS child_table,
    cc.name                       AS child_column,
    rs.name                       AS parent_schema,
    rt.name                       AS parent_table,
    pc.name                       AS parent_column,
    fkc.constraint_column_id      AS ordinal_position,
    fk.delete_referential_action_desc AS delete_rule
FROM sys.foreign_keys fk
INNER JOIN sys.schemas fs ON fs.schema_id = fk.schema_id
INNER JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
INNER JOIN sys.objects ct ON ct.object_id = fkc.parent_object_id
INNER JOIN sys.columns cc ON cc.object_id = fkc.parent_object_id     AND cc.column_id = fkc.parent_column_id
INNER JOIN sys.columns pc ON pc.object_id = fkc.referenced_object_id AND pc.column_id = fkc.referenced_column_id
INNER JOIN sys.tables  rt ON rt.object_id = fkc.referenced_object_id
INNER JOIN sys.schemas rs ON rs.schema_id = rt.schema_id
ORDER BY fs.name, ct.name, fk.name, fkc.constraint_column_id
OPTION (KEEPFIXED PLAN);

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
    ic.key_ordinal           AS key_ordinal,
    -- Two nulls collide, unless the filter leaves them out: it joins its tests with AND only, and no test
    -- but IS NULL holds for a null.
    CASE WHEN i.is_unique = 1 AND (i.filter_definition IS NULL
            OR CHARINDEX(QUOTENAME(c.name), i.filter_definition) = 0
            OR CHARINDEX(QUOTENAME(c.name) + N' IS NULL', i.filter_definition) > 0)
        THEN 1 ELSE 0 END    AS null_collides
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
ORDER BY ts.name, t.name, i.index_id, ic.key_ordinal
OPTION (KEEPFIXED PLAN);
";

    /// <summary>
    /// The connected login's INSERT, UPDATE and DELETE permission on every table and view, as
    /// HAS_PERMS_BY_NAME answers it (role membership, schema and database grants, DENY and
    /// sysadmin included), less the writes a view cannot take: none through an aggregate,
    /// DISTINCT or UNION, and no DELETE through a join, unless an INSTEAD OF trigger handles
    /// that write. A separate statement from <see cref="SchemaSql"/>: HAS_PERMS_BY_NAME
    /// resolves each name and takes a per-object lock, so a failure here costs only the grants,
    /// never the model. Like the schema read it reads no catalog view <c>WITH (NOLOCK)</c>: a
    /// dirty scan misses rows that concurrent DDL moves, and a missed table's grants silently
    /// went unknown. A deadlock victim runs again within <see cref="DeadlockRetryBudget"/>.
    /// </summary>
    internal const string TableGrantsSql = @"
SELECT s.name AS table_schema, o.name AS table_name,
       CASE WHEN w.error_number IN (4403, 4426) AND NOT EXISTS (
                     SELECT 1 FROM sys.triggers r INNER JOIN sys.trigger_events e ON e.object_id = r.object_id
                      WHERE r.parent_id = o.object_id AND r.is_instead_of_trigger = 1 AND r.is_disabled = 0 AND e.type_desc = N'INSERT')
            THEN 0 ELSE HAS_PERMS_BY_NAME(QUOTENAME(s.name) + '.' + QUOTENAME(o.name), 'OBJECT', 'INSERT') END AS can_insert,
       CASE WHEN w.error_number IN (4403, 4426) AND NOT EXISTS (
                     SELECT 1 FROM sys.triggers r INNER JOIN sys.trigger_events e ON e.object_id = r.object_id
                      WHERE r.parent_id = o.object_id AND r.is_instead_of_trigger = 1 AND r.is_disabled = 0 AND e.type_desc = N'UPDATE')
            THEN 0 ELSE HAS_PERMS_BY_NAME(QUOTENAME(s.name) + '.' + QUOTENAME(o.name), 'OBJECT', 'UPDATE') END AS can_update,
       CASE WHEN w.error_number IN (4403, 4405, 4426) AND NOT EXISTS (
                     SELECT 1 FROM sys.triggers r INNER JOIN sys.trigger_events e ON e.object_id = r.object_id
                      WHERE r.parent_id = o.object_id AND r.is_instead_of_trigger = 1 AND r.is_disabled = 0 AND e.type_desc = N'DELETE')
            THEN 0 ELSE HAS_PERMS_BY_NAME(QUOTENAME(s.name) + '.' + QUOTENAME(o.name), 'OBJECT', 'DELETE') END AS can_delete
  FROM sys.objects o
  INNER JOIN sys.schemas s ON s.schema_id = o.schema_id
  -- Why a view takes no write: the engine compiles a DELETE from it, running nothing.
  OUTER APPLY (
      SELECT TOP (1) d.error_number
        FROM sys.dm_exec_describe_first_result_set(
                 CASE WHEN o.type = 'V' THEN N'DELETE FROM ' + QUOTENAME(s.name) + N'.' + QUOTENAME(o.name) ELSE N'' END,
                 NULL, 0) d
       WHERE d.error_number IN (4403, 4405, 4426)) w
  WHERE o.type IN ('U', 'V')
OPTION (KEEPFIXED PLAN);";

    /// <inheritdoc />
    /// <remarks>
    /// A read chosen as the deadlock victim runs again, as <see cref="ReadSchemaAsync"/> does;
    /// one still losing after <see cref="DeadlockRetryBudget"/> throws the driver's exception,
    /// which leaves the grants unknown.
    /// </remarks>
    public Task<IReadOnlyList<DbTableGrant>> ReadTableGrantsAsync(DbConnection connection, IReadOnlyList<IDbTable> tables)
        => RetryDeadlockedAsync(() => ReadTableGrantsOnceAsync(connection));

    private async Task<IReadOnlyList<DbTableGrant>> ReadTableGrantsOnceAsync(DbConnection connection)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = _tableGrantsSql;
        await using var reader = await cmd.ExecuteReaderAsync();
        var grants = new List<DbTableGrant>();
        while (await reader.ReadAsync())
        {
            var held = TableWriteGrants.None;
            if (IsGranted(reader["can_insert"])) held |= TableWriteGrants.Insert;
            if (IsGranted(reader["can_update"])) held |= TableWriteGrants.Update;
            if (IsGranted(reader["can_delete"])) held |= TableWriteGrants.Delete;
            grants.Add(new DbTableGrant((string)reader["table_schema"], (string)reader["table_name"], held));
        }
        return grants;
    }

    // HAS_PERMS_BY_NAME answers 1, 0, or NULL for a name it cannot resolve.
    private static bool IsGranted(object value) => value is not DBNull && Convert.ToInt32(value) == 1;

    /// <summary>SQL Server's "chosen as the deadlock victim" error.</summary>
    internal const int DeadlockVictimError = 1205;

    /// <summary>
    /// How long a read chosen as the deadlock victim keeps running again: the default command
    /// timeout, the time a read blocked by DDL would wait. Under nonstop create-and-drop churn
    /// about a third to a half of the reads are victims, so a fixed handful of attempts ran out;
    /// a migration's DDL ends, and the read then completes.
    /// </summary>
    internal static readonly TimeSpan DeadlockRetryBudget = TimeSpan.FromSeconds(30);

    /// <summary>
    /// What a model load reports when SQL Server picked the schema read as a deadlock victim
    /// on every attempt within <see cref="DeadlockRetryBudget"/>.
    /// </summary>
    internal const string DeadlockedReadMessage =
        "The SQL Server schema read deadlocked with concurrent DDL (a CREATE, ALTER or DROP running in the "
        + "same database) and SQL Server rolled the read back. The model was not loaded; it loads again on "
        + "the next request. If this repeats, load the model after the schema change has finished.";

    /// <inheritdoc />
    /// <remarks>
    /// The catalog is read under READ COMMITTED (<see cref="SchemaSql"/>), so a read that
    /// overlaps a CREATE or DROP TABLE can be chosen as the deadlock victim. SQL Server rolls
    /// the read back whole, so the read runs again after a short, jittered backoff, for up to
    /// <see cref="DeadlockRetryBudget"/>. A read still the victim then surfaces as a failed model
    /// load (an <see cref="InvalidOperationException"/> carrying <see cref="DeadlockedReadMessage"/>,
    /// with the driver's exception inside), which the host logs and retries on its next request.
    /// </remarks>
    public async Task<SchemaData> ReadSchemaAsync(DbConnection connection)
    {
        try
        {
            return await RetryDeadlockedAsync(() => ReadOnceAsync(connection));
        }
        catch (SqlException ex) when (ex.Number == DeadlockVictimError)
        {
            throw new InvalidOperationException(DeadlockedReadMessage, ex);
        }
    }

    /// <summary>
    /// Runs <paramref name="read"/> again while SQL Server picks it as the deadlock victim, after
    /// <see cref="DeadlockBackoff"/>, until <see cref="DeadlockRetryBudget"/> runs out; then the
    /// last <see cref="SqlException"/> is rethrown. The one deadlock policy for every catalog read.
    /// </summary>
    private static Task<T> RetryDeadlockedAsync<T>(Func<Task<T>> read)
    {
        var deadline = DateTime.UtcNow + DeadlockRetryBudget;
        return RetryAsync(read,
            ex => ex is SqlException { Number: DeadlockVictimError },
            async failures =>
            {
                var wait = DeadlockBackoff(failures, Random.Shared.NextDouble());
                if (DateTime.UtcNow + wait > deadline)
                    return false;
                await Task.Delay(wait);
                return true;
            });
    }

    /// <summary>
    /// The wait after the n-th deadlocked attempt: 25 ms doubling to at most 800 ms, scaled by
    /// 0.5 to 1.5 (<paramref name="jitter"/> in [0, 1)) so a read stops meeting the DDL in step.
    /// </summary>
    internal static TimeSpan DeadlockBackoff(int failures, double jitter) =>
        TimeSpan.FromMilliseconds(25 * Math.Pow(2, Math.Min(failures - 1, 5)) * (0.5 + jitter));

    /// <summary>
    /// Runs <paramref name="attempt"/> again while it fails with an exception
    /// <paramref name="retryable"/> accepts and <paramref name="backoff"/>(n), awaited after the
    /// n-th failure, returns true; any other failure, or the one after which backoff returns
    /// false, is rethrown.
    /// </summary>
    internal static async Task<T> RetryAsync<T>(
        Func<Task<T>> attempt, Func<Exception, bool> retryable, Func<int, Task<bool>> backoff)
    {
        for (var n = 1; ; n++)
        {
            try
            {
                return await attempt();
            }
            catch (Exception ex) when (retryable(ex))
            {
                if (!await backoff(n))
                    throw;
            }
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
        var rows = new List<(string Schema, string Table, string Name, bool IsUnique, bool IsClustered, bool IsPrimaryKey, string Column, bool NullCollides)>();
        while (await reader.ReadAsync())
        {
            rows.Add((
                (string)reader["table_schema"],
                (string)reader["table_name"],
                (string)reader["index_name"],
                (bool)reader["is_unique"],
                Convert.ToInt32(reader["is_clustered"]) == 1,
                (bool)reader["is_primary_key"],
                (string)reader["column_name"],
                Convert.ToInt32(reader["null_collides"]) == 1));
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
                NullCollidesIn = g.Where(r => r.NullCollides).Select(r => r.Column).ToArray(),
            })
            .ToList();
    }

    private static async Task<IReadOnlyList<DbForeignKey>> ReadForeignKeysAsync(DbDataReader reader)
    {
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
