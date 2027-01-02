using System.Text.RegularExpressions;
using BifrostQL.Core.Model;
using BifrostQL.Integration.Test.SchemaLoading;
using BifrostQL.SqlServer;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Xunit;

namespace BifrostQL.Integration.Test.SchemaReaders;

/// <summary>
/// The SQL Server reader moved off the INFORMATION_SCHEMA views and the per-object metadata
/// functions (which deadlocked a model load against concurrent DDL) onto the sys.* catalog views.
/// It must read exactly what it read before: this runs the old INFORMATION_SCHEMA SQL (verbatim,
/// below) and the new SQL through the same parsing on one database, and compares every field of
/// the <see cref="SchemaData"/> both produce. The database holds the schema-loading tests' schema
/// plus every column shape the old views computed a value for: each system type, an alias type,
/// CLR types, a dropped column (ordinal gaps), computed and rowversion columns, defaults, column-
/// and table-level CHECKs, composite and cross-schema foreign keys, unique constraints and
/// indexes, a view, and a dotted table name.
/// </summary>
public sealed class SqlServerSchemaReaderParityTests
{
    [Fact]
    public async Task Catalog_view_reader_reads_the_same_schema_as_the_information_schema_reader()
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));

        await using var db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "reader parity");
        await using var conn = new SqlConnection(db.ConnectionString);
        await conn.OpenAsync();
        await SqlServerSchemaLoadingTests.CreateComplexSchemaAsync(conn);
        foreach (var batch in Regex.Split(ExtraDdl, @"^\s*GO\s*$", RegexOptions.Multiline))
        {
            if (string.IsNullOrWhiteSpace(batch)) continue;
            await using var cmd = new SqlCommand(batch, conn);
            await cmd.ExecuteNonQueryAsync();
        }

        var legacy = Describe(await new SqlServerSchemaReader(InformationSchemaSql).ReadSchemaAsync(conn));
        var current = Describe(await new SqlServerSchemaReader().ReadSchemaAsync(conn));

        // Control: the fixture really carries the shapes the comparison is about.
        legacy.Columns.Should().Contain(c => c.Contains("[types].[an]") && c.Contains("ord=40"), "the dropped column leaves a gap");
        legacy.Columns.Should().Contain(c => c.Contains("[types].[ag]") && c.Contains("len=892"), "hierarchyid reports its byte length");
        legacy.Constraints.Should().Contain(c => c.Contains("CHECK"), "check constraints are read");
        legacy.ForeignKeys.Should().Contain(f => f.Contains("fk_cross_schema"), "cross-schema foreign keys are read");
        legacy.Tables.Should().Contain(t => t.Contains("VIEW"), "views are read");

        current.Constraints.Should().Equal(legacy.Constraints);
        current.Columns.Should().Equal(legacy.Columns);
        current.Tables.Should().Equal(legacy.Tables);
        current.ForeignKeys.Should().Equal(legacy.ForeignKeys);
        current.Indexes.Should().Equal(legacy.Indexes);
    }

    private sealed record Description(
        List<string> Constraints, List<string> Columns, List<string> Tables, List<string> ForeignKeys, List<string> Indexes);

    private static Description Describe(SchemaData data) => new(
        data.ColumnConstraints
            .SelectMany(kv => kv.Value.Select(c =>
                $"{kv.Key} <- {c.ConstraintCatalog}.{c.ConstraintSchema}.{c.ConstraintName} {c.ConstraintType} on {c.TableCatalog}.{c.TableSchema}.{c.TableName}.{c.ColumnName}"))
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList(),
        // In read order: the order is part of what the reader returns.
        data.RawColumns.Select(Column).ToList(),
        data.Tables.Select(t =>
                $"{t.TableSchema}.{t.DbName} {((DbTable)t).TableType} gql={t.GraphQlName} cols=[{string.Join(", ", t.Columns.Select(Column))}]")
            .ToList(),
        data.ForeignKeys.Select(f =>
                $"{f.ConstraintName}: {f.ChildTableSchema}.{f.ChildTableName}({string.Join(",", f.ChildColumnNames)}) -> {f.ParentTableSchema}.{f.ParentTableName}({string.Join(",", f.ParentColumnNames)}) on delete {f.OnDelete}")
            .ToList(),
        data.Indexes.Select(i =>
                $"{i.TableSchema}.{i.TableName}.{i.Name} unique={i.IsUnique} clustered={i.IsClustered} pk={i.IsPrimaryKey} ({string.Join(",", i.ColumnNames)})")
            .ToList());

    private static string Column(ColumnDto c) =>
        $"{c} {c.TableCatalog} gql={c.GraphQlName} type={c.DataType} len={c.CharacterMaxLength} prec={c.NumericPrecision} scale={c.NumericScale} ord={c.OrdinalPosition}";

    private const string ExtraDdl = """
        CREATE TYPE dbo.Phone FROM varchar(20) NULL;
        GO
        CREATE TABLE dbo.types (
            a int PRIMARY KEY, b bigint, c smallint, d tinyint, e bit, f decimal(18,2), g numeric(10,0) NOT NULL DEFAULT 0,
            h money, i smallmoney, j float, k real, l date, m datetime, n datetime2(3), o datetimeoffset,
            p smalldatetime, q time(2), r char(10), s varchar(50), t varchar(max), u nchar(5), v nvarchar(100),
            w nvarchar(max), x text, y ntext, z image, aa binary(8), ab varbinary(16), ac varbinary(max), ad xml,
            ae uniqueidentifier DEFAULT NEWID(), af sql_variant, ag hierarchyid, ah geography, ai geometry,
            aj rowversion, ak sysname, al dbo.Phone, am AS (a + 1), dropped int, an int IDENTITY(1,1),
            CONSTRAINT ck_types_range CHECK (b > c AND d < 200));
        ALTER TABLE dbo.types DROP COLUMN dropped;
        GO
        CREATE SCHEMA other;
        GO
        CREATE TABLE other.parents (
            tenant int NOT NULL, id int NOT NULL, code varchar(10) NOT NULL CHECK (code <> ''),
            CONSTRAINT pk_parents PRIMARY KEY (tenant, id), CONSTRAINT uq_parents_code UNIQUE (tenant, code));
        CREATE TABLE dbo.children (
            id int IDENTITY PRIMARY KEY, tenant int NOT NULL, parent_id int NOT NULL, label nvarchar(20) NULL,
            CONSTRAINT fk_cross_schema FOREIGN KEY (tenant, parent_id) REFERENCES other.parents (tenant, id));
        CREATE UNIQUE INDEX ux_children_label ON dbo.children (label) WHERE label IS NOT NULL;
        CREATE INDEX ix_children_parent ON dbo.children (parent_id DESC, tenant) INCLUDE (label);
        CREATE TABLE [dbo].[report.v2] (id int IDENTITY PRIMARY KEY, name nvarchar(50) NOT NULL, name_len AS LEN(name));
        GO
        CREATE VIEW dbo.child_labels AS SELECT c.id, c.label, p.code FROM dbo.children c JOIN other.parents p ON p.tenant = c.tenant AND p.id = c.parent_id;
        GO
        """;

    /// <summary>The reader's SQL before it moved to the catalog views (commit 4b5e95d5), verbatim.</summary>
    private const string InformationSchemaSql = @"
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
    fkc.constraint_column_id      AS ordinal_position,
    -- Added with the ON DELETE rule (UI review R1-22): the shared parsing reads it.
    fk.delete_referential_action_desc AS delete_rule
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
    ic.key_ordinal           AS key_ordinal,
    0                        AS null_collides -- newer than this text, and not compared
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
}
