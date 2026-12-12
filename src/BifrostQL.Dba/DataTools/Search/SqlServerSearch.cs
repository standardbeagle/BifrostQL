using BifrostQL.Core.Model;
using BifrostQL.Dba.DataTools.ColumnSearch;

namespace BifrostQL.Dba.DataTools.Search;

/// <summary>
/// The search inventory of the current SQL Server database: schemas, every user object of
/// <c>sys.objects</c> (definitions through <c>OBJECT_DEFINITION</c>, comments from
/// <c>MS_Description</c>), indexes that back no constraint, and user-defined types.
/// </summary>
public sealed class SqlServerSearch() : SearchCore(new SqlServerColumnSearch())
{
    private const string Comment = """
        (SELECT CAST(ep.value AS nvarchar(4000)) FROM sys.extended_properties ep
          WHERE ep.class = 1 AND ep.major_id = o.object_id AND ep.minor_id = 0 AND ep.name = 'MS_Description')
        """;

    internal override IReadOnlyList<InventoryQuery> Inventory { get; } =
    [
        new("schemas", """
            SELECT 'schema', NULL, s.name, NULL, s.name, NULL, NULL, NULL
              FROM sys.schemas s
             WHERE s.schema_id < 16384 AND s.name NOT IN ('sys', 'INFORMATION_SCHEMA', 'guest')
            """),
        new("objects", $"""
            SELECT CASE WHEN o.type = 'U' THEN 'table' WHEN o.type = 'V' THEN 'view'
                        WHEN o.type IN ('P', 'PC') THEN 'procedure'
                        WHEN o.type IN ('FN', 'IF', 'TF', 'FS', 'FT', 'AF') THEN 'function'
                        WHEN o.type IN ('TR', 'TA') THEN 'trigger'
                        WHEN o.type = 'SO' THEN 'sequence'
                        ELSE 'constraint' END,
                   CASE o.type WHEN 'PK' THEN 'primary-key' WHEN 'UQ' THEN 'unique' WHEN 'F' THEN 'foreign-key'
                        WHEN 'C' THEN 'check' WHEN 'D' THEN 'default'
                        WHEN 'V' THEN CASE WHEN EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = o.object_id AND i.index_id = 1) THEN 'indexed' END
                        END,
                   s.name, p.name, o.name,
                   CASE WHEN o.type = 'F' THEN (SELECT rs.name + '.' + rt.name FROM sys.foreign_keys fk
                            JOIN sys.objects rt ON rt.object_id = fk.referenced_object_id
                            JOIN sys.schemas rs ON rs.schema_id = rt.schema_id
                           WHERE fk.object_id = o.object_id) END,
                   OBJECT_DEFINITION(o.object_id),
                   {Comment}
              FROM sys.objects o
              JOIN sys.schemas s ON s.schema_id = o.schema_id
              LEFT JOIN sys.objects p ON p.object_id = o.parent_object_id AND o.parent_object_id <> 0
             WHERE o.is_ms_shipped = 0
               AND o.type IN ('U', 'V', 'P', 'PC', 'FN', 'IF', 'TF', 'FS', 'FT', 'AF', 'TR', 'TA', 'SO', 'PK', 'UQ', 'F', 'C', 'D')
            """),
        new("indexes", """
            SELECT 'index', CASE WHEN i.is_unique = 1 THEN 'unique' END, s.name, o.name, i.name,
                   STUFF((SELECT ', ' + c.name
                            FROM sys.index_columns ic
                            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                           WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
                           ORDER BY ic.key_ordinal
                             FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, ''),
                   NULL, NULL
              FROM sys.indexes i
              JOIN sys.objects o ON o.object_id = i.object_id
              JOIN sys.schemas s ON s.schema_id = o.schema_id
             WHERE o.is_ms_shipped = 0 AND o.type IN ('U', 'V') AND i.name IS NOT NULL
               AND i.is_primary_key = 0 AND i.is_unique_constraint = 0 AND i.is_hypothetical = 0
            """),
        new("types", """
            SELECT 'type', CASE WHEN t.is_table_type = 1 THEN 'table-type' ELSE 'alias' END, s.name, NULL, t.name,
                   TYPE_NAME(t.system_type_id), NULL, NULL
              FROM sys.types t
              JOIN sys.schemas s ON s.schema_id = t.schema_id
             WHERE t.is_user_defined = 1
            """),
    ];

    /// <summary>LOWER() refuses the legacy text and ntext types; they are read as nvarchar(max).</summary>
    protected internal override string TextExpr(ColumnDto column, string quoted) =>
        TypeFamilies.Normalize(column.DataType) is "text" or "ntext" ? $"CAST({quoted} AS nvarchar(max))" : quoted;
}
