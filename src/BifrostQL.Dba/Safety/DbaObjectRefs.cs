using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;

namespace BifrostQL.Dba.Safety;

/// <summary>
/// The one shape of a table's and an index's node ref on each engine, shared by every view
/// that addresses them (the Explorer tree and space map, the index advisor, index DDL), so a
/// ref one view issues opens in another:
/// <list type="bullet">
/// <item>SQL Server <c>mssql:d&lt;database_id&gt;:o&lt;object_id&gt;[:i&lt;index_id&gt;]</c></item>
/// <item>PostgreSQL <c>pg:d&lt;database oid&gt;:r&lt;relation oid&gt;[:i&lt;index oid&gt;]</c></item>
/// <item>MySQL <c>mysql:s&lt;schema&gt;:t&lt;table&gt;[:i&lt;index&gt;]</c></item>
/// <item>SQLite <c>sqlite:s&lt;schema&gt;:t&lt;table&gt;[:i&lt;index&gt;]</c></item>
/// </list>
/// Other node kinds (schemas, files, partitions) are built with <see cref="DbaNodeRefCodec"/>
/// by the view that lists them; a partition ref extends its table's or index's ref.
/// </summary>
public static class DbaObjectRefs
{
    public static DbaNodeIdBuilder SqlServerTable(long databaseId, long objectId) =>
        DbaNodeRefCodec.For(BifrostDbProvider.SqlServer).Number('d', databaseId).Number('o', objectId);

    public static DbaNodeIdBuilder SqlServerIndex(long databaseId, long objectId, long indexId) =>
        SqlServerTable(databaseId, objectId).Number('i', indexId);

    public static DbaNodeIdBuilder PostgresTable(long databaseOid, long relationOid) =>
        DbaNodeRefCodec.For(BifrostDbProvider.PostgreSql).Number('d', databaseOid).Number('r', relationOid);

    public static DbaNodeIdBuilder PostgresIndex(long databaseOid, long relationOid, long indexOid) =>
        PostgresTable(databaseOid, relationOid).Number('i', indexOid);

    public static DbaNodeIdBuilder MySqlTable(string schema, string table) =>
        DbaNodeRefCodec.For(BifrostDbProvider.MySql).Name('s', schema).Name('t', table);

    public static DbaNodeIdBuilder MySqlIndex(string schema, string table, string index) =>
        MySqlTable(schema, table).Name('i', index);

    public static DbaNodeIdBuilder SqliteTable(string schema, string table) =>
        DbaNodeRefCodec.For(BifrostDbProvider.Sqlite).Name('s', schema).Name('t', table);

    public static DbaNodeIdBuilder SqliteIndex(string schema, string table, string index) =>
        SqliteTable(schema, table).Name('i', index);
}
