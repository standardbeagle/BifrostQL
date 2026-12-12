using BifrostQL.Dba.DataTools.ColumnSearch;

namespace BifrostQL.Dba.DataTools.Search;

/// <summary>
/// The search inventory of the current PostgreSQL database: schemas, relations (tables,
/// partitioned parents, foreign tables, views, materialized views, sequences), indexes that back
/// no constraint, constraints, routines, triggers and user-defined types, with definitions from
/// the <c>pg_get_*def</c> functions and comments from <c>obj_description</c>. Objects an extension
/// owns and partitions (listed through their parent) are left out.
/// </summary>
public sealed class PostgresSearch() : SearchCore(new PostgresColumnSearch())
{
    private const string UserSchema = "n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname NOT LIKE 'pg\\_%'";

    private static string NotExtension(string catalog, string oid) =>
        $"NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = '{catalog}'::regclass AND d.objid = {oid} AND d.deptype = 'e')";

    internal override IReadOnlyList<InventoryQuery> Inventory { get; } =
    [
        new("schemas", $"""
            SELECT 'schema', NULL, n.nspname::text, NULL, n.nspname::text, NULL, NULL, obj_description(n.oid, 'pg_namespace')
              FROM pg_namespace n
             WHERE {UserSchema} AND {NotExtension("pg_namespace", "n.oid")}
            """),
        new("relations", $"""
            SELECT CASE WHEN c.relkind IN ('r', 'p', 'f') THEN 'table' WHEN c.relkind IN ('v', 'm') THEN 'view' ELSE 'sequence' END,
                   CASE c.relkind WHEN 'p' THEN 'partitioned' WHEN 'f' THEN 'foreign' WHEN 'm' THEN 'materialized' END,
                   n.nspname::text, NULL, c.relname::text, NULL,
                   CASE WHEN c.relkind IN ('v', 'm') THEN pg_get_viewdef(c.oid) END,
                   obj_description(c.oid, 'pg_class')
              FROM pg_class c
              JOIN pg_namespace n ON n.oid = c.relnamespace
             WHERE c.relkind IN ('r', 'p', 'f', 'v', 'm', 'S') AND NOT c.relispartition
               AND {UserSchema} AND {NotExtension("pg_class", "c.oid")}
            """),
        new("indexes", $"""
            SELECT 'index', CASE WHEN x.indisunique THEN 'unique' END, n.nspname::text, t.relname::text, ic.relname::text,
                   am.amname::text, pg_get_indexdef(ic.oid), obj_description(ic.oid, 'pg_class')
              FROM pg_index x
              JOIN pg_class ic ON ic.oid = x.indexrelid
              JOIN pg_class t ON t.oid = x.indrelid
              JOIN pg_namespace n ON n.oid = t.relnamespace
              JOIN pg_am am ON am.oid = ic.relam
             WHERE NOT t.relispartition AND NOT ic.relispartition AND {UserSchema}
               AND NOT EXISTS (SELECT 1 FROM pg_constraint k WHERE k.conindid = ic.oid AND k.contype IN ('p', 'u', 'x'))
               AND {NotExtension("pg_class", "t.oid")}
            """),
        new("constraints", $"""
            SELECT 'constraint',
                   CASE k.contype WHEN 'p' THEN 'primary-key' WHEN 'u' THEN 'unique' WHEN 'f' THEN 'foreign-key'
                        WHEN 'c' THEN 'check' WHEN 'x' THEN 'exclusion' END,
                   n.nspname::text, t.relname::text, k.conname::text,
                   CASE WHEN k.contype = 'f' THEN (SELECT rn.nspname || '.' || r.relname FROM pg_class r
                            JOIN pg_namespace rn ON rn.oid = r.relnamespace WHERE r.oid = k.confrelid) END,
                   pg_get_constraintdef(k.oid), obj_description(k.oid, 'pg_constraint')
              FROM pg_constraint k
              JOIN pg_class t ON t.oid = k.conrelid
              JOIN pg_namespace n ON n.oid = t.relnamespace
             WHERE k.contype IN ('p', 'u', 'f', 'c', 'x') AND NOT t.relispartition AND {UserSchema}
               AND {NotExtension("pg_class", "t.oid")}
            """),
        new("routines", $"""
            SELECT CASE WHEN p.prokind = 'p' THEN 'procedure' ELSE 'function' END,
                   CASE p.prokind WHEN 'a' THEN 'aggregate' WHEN 'w' THEN 'window' END,
                   n.nspname::text, NULL, p.proname::text, pg_get_function_identity_arguments(p.oid), p.prosrc,
                   obj_description(p.oid, 'pg_proc')
              FROM pg_proc p
              JOIN pg_namespace n ON n.oid = p.pronamespace
             WHERE {UserSchema} AND {NotExtension("pg_proc", "p.oid")}
            """),
        new("triggers", $"""
            SELECT 'trigger', NULL, n.nspname::text, c.relname::text, t.tgname::text, NULL, pg_get_triggerdef(t.oid),
                   obj_description(t.oid, 'pg_trigger')
              FROM pg_trigger t
              JOIN pg_class c ON c.oid = t.tgrelid
              JOIN pg_namespace n ON n.oid = c.relnamespace
             WHERE NOT t.tgisinternal AND NOT c.relispartition AND {UserSchema}
            """),
        new("types", $"""
            SELECT 'type',
                   CASE t.typtype WHEN 'e' THEN 'enum' WHEN 'd' THEN 'domain' WHEN 'c' THEN 'composite' WHEN 'r' THEN 'range' WHEN 'm' THEN 'multirange' END,
                   n.nspname::text, NULL, t.typname::text,
                   CASE WHEN t.typtype = 'e' THEN (SELECT string_agg(e.enumlabel::text, ', ' ORDER BY e.enumsortorder) FROM pg_enum e WHERE e.enumtypid = t.oid)
                        WHEN t.typtype = 'd' THEN format_type(t.typbasetype, t.typtypmod) END,
                   NULL, obj_description(t.oid, 'pg_type')
              FROM pg_type t
              JOIN pg_namespace n ON n.oid = t.typnamespace
             WHERE {UserSchema}
               AND (t.typtype IN ('e', 'd', 'r', 'm')
                    OR (t.typtype = 'c' AND EXISTS (SELECT 1 FROM pg_class c WHERE c.oid = t.typrelid AND c.relkind = 'c')))
               AND {NotExtension("pg_type", "t.oid")}
            """),
    ];
}
