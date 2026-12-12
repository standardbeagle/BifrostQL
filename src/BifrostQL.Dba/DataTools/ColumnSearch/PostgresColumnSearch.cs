namespace BifrostQL.Dba.DataTools.ColumnSearch;

/// <summary>
/// Column search over <c>pg_attribute</c> of the current database: tables, partitioned parents,
/// views and materialized views (partitions are listed through their parent). A domain reads as
/// its base type.
/// </summary>
public sealed class PostgresColumnSearch : ColumnSearchCore
{
    protected override string Select => """
        SELECT n.nspname::text AS schema_name, c.relname::text AS table_name, a.attname::text AS column_name,
            COALESCE(bt.typname, t.typname)::text AS type_name,
            NOT a.attnotnull AS is_nullable,
            EXISTS (SELECT 1 FROM pg_index i WHERE i.indrelid = c.oid AND i.indisprimary AND a.attnum = ANY(i.indkey)) AS is_pk,
            c.relkind IN ('v', 'm') AS is_view,
            col_description(c.oid, a.attnum) AS comment
        FROM pg_attribute a
        JOIN pg_class c ON c.oid = a.attrelid
        JOIN pg_namespace n ON n.oid = c.relnamespace
        JOIN pg_type t ON t.oid = a.atttypid
        LEFT JOIN pg_type bt ON t.typtype = 'd' AND bt.oid = t.typbasetype
        """;

    protected override string? BaseWhere =>
        "a.attnum > 0 AND NOT a.attisdropped AND c.relkind IN ('r', 'p', 'v', 'm') AND NOT c.relispartition " +
        "AND n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname NOT LIKE 'pg\\_toast%'";
    protected override string NameExpr => "a.attname::text";
    protected override string TypeExpr => "COALESCE(bt.typname, t.typname)::text";
    protected override string SchemaExpr => "n.nspname::text";
    protected override IReadOnlyList<string> OrderBy => ["n.nspname", "c.relname", "a.attnum"];
}
