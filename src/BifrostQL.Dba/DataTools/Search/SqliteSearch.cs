using BifrostQL.Dba.DataTools.ColumnSearch;

namespace BifrostQL.Dba.DataTools.Search;

/// <summary>
/// The search inventory of SQLite's <c>main</c>: tables, views, indexes and triggers from
/// <c>sqlite_schema</c> (with their CREATE text for views, indexes and triggers), and the primary
/// and foreign keys from the table pragmas. SQLite names neither, so a key is listed as
/// <c>PRIMARY KEY</c> or <c>FOREIGN KEY (cols) → parent</c> under its table. SQLite has no
/// schemas beyond <c>main</c>, routines, sequences or user-defined types, and its unique and
/// check constraints live only inside the table's CREATE text.
/// </summary>
public sealed class SqliteSearch() : SearchCore(new SqliteColumnSearch())
{
    private const string UserObject = "m.name NOT LIKE 'sqlite\\_%' ESCAPE '\\'";

    internal override IReadOnlyList<InventoryQuery> Inventory { get; } =
    [
        new("schemas", "SELECT 'schema', NULL, 'main', NULL, 'main', NULL, NULL, NULL"),
        new("objects", $"""
            SELECT CASE m.type WHEN 'trigger' THEN 'trigger' ELSE m.type END,
                   CASE WHEN m.type = 'table' AND m.sql LIKE 'CREATE VIRTUAL%' THEN 'virtual' END,
                   'main', CASE WHEN m.type IN ('index', 'trigger') THEN m.tbl_name END, m.name, NULL,
                   CASE WHEN m.type IN ('view', 'index', 'trigger') THEN m.sql END, NULL
              FROM sqlite_schema m
             WHERE m.type IN ('table', 'view', 'index', 'trigger') AND {UserObject}
            """),
        new("primary keys", $"""
            SELECT 'constraint', 'primary-key', 'main', m.name, 'PRIMARY KEY', group_concat(p.name, ', '), NULL, NULL
              FROM sqlite_schema m
              JOIN pragma_table_info(m.name) p
             WHERE m.type = 'table' AND p.pk > 0 AND {UserObject}
             GROUP BY m.name
            """),
        new("foreign keys", $"""
            SELECT 'constraint', 'foreign-key', 'main', m.name,
                   'FOREIGN KEY (' || group_concat(f."from", ', ') || ') → ' || f."table", 'main.' || f."table", NULL, NULL
              FROM sqlite_schema m
              JOIN pragma_foreign_key_list(m.name) f
             WHERE m.type = 'table' AND {UserObject}
             GROUP BY m.name, f.id
            """),
    ];
}
