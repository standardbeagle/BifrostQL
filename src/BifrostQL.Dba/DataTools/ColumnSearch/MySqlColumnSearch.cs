namespace BifrostQL.Dba.DataTools.ColumnSearch;

/// <summary>Column search over <c>information_schema.COLUMNS</c> of the connection's database.</summary>
public sealed class MySqlColumnSearch : ColumnSearchCore
{
    protected override string Select => """
        SELECT c.TABLE_SCHEMA, c.TABLE_NAME, c.COLUMN_NAME, c.DATA_TYPE,
            c.IS_NULLABLE = 'YES', c.COLUMN_KEY = 'PRI', t.TABLE_TYPE = 'VIEW',
            NULLIF(c.COLUMN_COMMENT, '')
        FROM information_schema.COLUMNS c
        JOIN information_schema.TABLES t ON t.TABLE_SCHEMA = c.TABLE_SCHEMA AND t.TABLE_NAME = c.TABLE_NAME
        """;

    protected override string? BaseWhere => "c.TABLE_SCHEMA = DATABASE()";
    protected override string NameExpr => "c.COLUMN_NAME";
    protected override string TypeExpr => "c.DATA_TYPE";
    protected override string SchemaExpr => "c.TABLE_SCHEMA";
    protected override IReadOnlyList<string> OrderBy => ["c.TABLE_NAME", "c.ORDINAL_POSITION"];
}
