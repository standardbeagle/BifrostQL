namespace BifrostQL.Dba.DataTools.ColumnSearch;

/// <summary>Column search over <c>sys.columns</c> of the current database (tables and views).</summary>
public sealed class SqlServerColumnSearch : ColumnSearchCore
{
    protected override string Select => """
        SELECT s.name AS schema_name, o.name AS table_name, c.name AS column_name, TYPE_NAME(c.system_type_id) AS type_name,
            c.is_nullable,
            CASE WHEN EXISTS (
                SELECT 1 FROM sys.index_columns ic
                JOIN sys.indexes i ON i.object_id = ic.object_id AND i.index_id = ic.index_id
                WHERE i.is_primary_key = 1 AND ic.object_id = c.object_id AND ic.column_id = c.column_id) THEN 1 ELSE 0 END AS is_pk,
            CASE WHEN o.type = 'V' THEN 1 ELSE 0 END AS is_view,
            CAST(ep.value AS nvarchar(4000)) AS comment
        FROM sys.columns c
        JOIN sys.objects o ON o.object_id = c.object_id
        JOIN sys.schemas s ON s.schema_id = o.schema_id
        LEFT JOIN sys.extended_properties ep ON ep.class = 1 AND ep.major_id = c.object_id AND ep.minor_id = c.column_id AND ep.name = 'MS_Description'
        """;

    protected override string? BaseWhere => "o.type IN ('U', 'V') AND o.is_ms_shipped = 0";
    protected override string NameExpr => "c.name";
    protected override string TypeExpr => "TYPE_NAME(c.system_type_id)";
    protected override string SchemaExpr => "s.name";
    protected override IReadOnlyList<string> OrderBy => ["s.name", "o.name", "c.column_id"];
}
