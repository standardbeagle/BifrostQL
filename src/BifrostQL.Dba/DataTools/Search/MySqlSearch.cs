using BifrostQL.Dba.DataTools.ColumnSearch;

namespace BifrostQL.Dba.DataTools.Search;

/// <summary>
/// The search inventory of the connection's MySQL database from <c>information_schema</c>:
/// the schema, tables and views (view text, table comments), indexes that back no primary or
/// unique constraint, constraints (check clauses where the server has <c>CHECK_CONSTRAINTS</c>,
/// 8.0.16 and later), routines and triggers. MySQL has no sequences or user-defined types.
/// </summary>
public sealed class MySqlSearch() : SearchCore(new MySqlColumnSearch())
{
    internal override IReadOnlyList<InventoryQuery> Inventory { get; } =
    [
        new("schemas", """
            SELECT 'schema', NULL, s.SCHEMA_NAME, NULL, s.SCHEMA_NAME, NULL, NULL, NULL
              FROM information_schema.SCHEMATA s
             WHERE s.SCHEMA_NAME = DATABASE()
            """),
        new("tables", """
            SELECT CASE WHEN t.TABLE_TYPE = 'VIEW' THEN 'view' ELSE 'table' END, NULL, t.TABLE_SCHEMA, NULL, t.TABLE_NAME, NULL,
                   v.VIEW_DEFINITION,
                   CASE WHEN t.TABLE_TYPE = 'VIEW' THEN NULL ELSE NULLIF(t.TABLE_COMMENT, '') END
              FROM information_schema.TABLES t
              LEFT JOIN information_schema.VIEWS v ON v.TABLE_SCHEMA = t.TABLE_SCHEMA AND v.TABLE_NAME = t.TABLE_NAME
             WHERE t.TABLE_SCHEMA = DATABASE()
            """),
        new("indexes", """
            SELECT 'index', CASE WHEN MIN(s.NON_UNIQUE) = 0 THEN 'unique' END, s.TABLE_SCHEMA, s.TABLE_NAME, s.INDEX_NAME,
                   GROUP_CONCAT(s.COLUMN_NAME ORDER BY s.SEQ_IN_INDEX SEPARATOR ', '), NULL, NULLIF(MAX(s.INDEX_COMMENT), '')
              FROM information_schema.STATISTICS s
             WHERE s.TABLE_SCHEMA = DATABASE() AND s.INDEX_NAME <> 'PRIMARY'
               AND NOT EXISTS (SELECT 1 FROM information_schema.TABLE_CONSTRAINTS k
                                WHERE k.TABLE_SCHEMA = s.TABLE_SCHEMA AND k.TABLE_NAME = s.TABLE_NAME
                                  AND k.CONSTRAINT_NAME = s.INDEX_NAME AND k.CONSTRAINT_TYPE = 'UNIQUE')
             GROUP BY s.TABLE_SCHEMA, s.TABLE_NAME, s.INDEX_NAME
            """),
        new("constraints", """
            SELECT 'constraint',
                   CASE k.CONSTRAINT_TYPE WHEN 'PRIMARY KEY' THEN 'primary-key' WHEN 'UNIQUE' THEN 'unique' WHEN 'FOREIGN KEY' THEN 'foreign-key' END,
                   k.TABLE_SCHEMA, k.TABLE_NAME, k.CONSTRAINT_NAME,
                   CASE WHEN r.REFERENCED_TABLE_NAME IS NOT NULL THEN CONCAT(r.UNIQUE_CONSTRAINT_SCHEMA, '.', r.REFERENCED_TABLE_NAME) END,
                   NULL, NULL
              FROM information_schema.TABLE_CONSTRAINTS k
              LEFT JOIN information_schema.REFERENTIAL_CONSTRAINTS r
                ON r.CONSTRAINT_SCHEMA = k.CONSTRAINT_SCHEMA AND r.CONSTRAINT_NAME = k.CONSTRAINT_NAME AND r.TABLE_NAME = k.TABLE_NAME
             WHERE k.TABLE_SCHEMA = DATABASE() AND k.CONSTRAINT_TYPE IN ('PRIMARY KEY', 'UNIQUE', 'FOREIGN KEY')
            """),
        new("check constraints", """
            SELECT 'constraint', 'check', k.TABLE_SCHEMA, k.TABLE_NAME, k.CONSTRAINT_NAME, NULL, c.CHECK_CLAUSE, NULL
              FROM information_schema.TABLE_CONSTRAINTS k
              JOIN information_schema.CHECK_CONSTRAINTS c ON c.CONSTRAINT_SCHEMA = k.CONSTRAINT_SCHEMA AND c.CONSTRAINT_NAME = k.CONSTRAINT_NAME
             WHERE k.TABLE_SCHEMA = DATABASE() AND k.CONSTRAINT_TYPE = 'CHECK'
            """, Optional: true),
        new("routines", """
            SELECT CASE WHEN r.ROUTINE_TYPE = 'PROCEDURE' THEN 'procedure' ELSE 'function' END, NULL, r.ROUTINE_SCHEMA, NULL,
                   r.ROUTINE_NAME, r.DTD_IDENTIFIER, r.ROUTINE_DEFINITION, NULLIF(r.ROUTINE_COMMENT, '')
              FROM information_schema.ROUTINES r
             WHERE r.ROUTINE_SCHEMA = DATABASE()
            """),
        new("triggers", """
            SELECT 'trigger', NULL, t.TRIGGER_SCHEMA, t.EVENT_OBJECT_TABLE, t.TRIGGER_NAME,
                   CONCAT(t.ACTION_TIMING, ' ', t.EVENT_MANIPULATION), t.ACTION_STATEMENT, NULL
              FROM information_schema.TRIGGERS t
             WHERE t.TRIGGER_SCHEMA = DATABASE()
            """),
    ];
}
