namespace BifrostQL.Dba.DataTools.ColumnSearch;

/// <summary>
/// Column search over <c>pragma_table_xinfo</c> of every table and view in <c>main</c>. SQLite
/// types are free-form text, so the type families apply after the read
/// (<see cref="ColumnSearchCore.FamiliesAfterRead"/>), by the affinity words.
/// </summary>
public sealed class SqliteColumnSearch : ColumnSearchCore
{
    protected override string Select => """
        SELECT 'main', m.name, p.name, p.type, p."notnull" = 0, p.pk > 0, m.type = 'view', NULL
        FROM sqlite_schema m
        JOIN pragma_table_xinfo(m.name) p
        """;

    protected override string? BaseWhere => "m.type IN ('table', 'view') AND m.name NOT LIKE 'sqlite\\_%' ESCAPE '\\'";
    protected override string NameExpr => "p.name";
    protected override string TypeExpr => "p.type";
    protected override string SchemaExpr => "'main'";
    protected override IReadOnlyList<string> OrderBy => ["m.name", "p.cid"];
    protected override bool FamiliesAfterRead => true;
}
