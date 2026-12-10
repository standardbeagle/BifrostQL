using System.Globalization;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Catalog;

/// <summary>
/// A table's whole definition from the engine's catalog, by schema and name: what the Explorer's
/// table detail shows, for the editor's "Copy DDL" too, so both give the same, complete text.
/// Null when the catalog does not have the table or the login cannot read it; the caller then
/// falls back to the loaded model's partial sketch and says so.
/// </summary>
public static class DbaTableDefinition
{
    public static async Task<string?> ReadAsync(DbaSession session, string schema, string table, CancellationToken ct)
    {
        await using var conn = await session.OpenAsync(ct);
        return await DbaTableDdl.TryAsync(async () =>
        {
            switch (session.Engine)
            {
                case BifrostDbProvider.SqlServer:
                {
                    await using var cmd = session.Command(conn, "SELECT OBJECT_ID(QUOTENAME(@s) + '.' + QUOTENAME(@t), 'U')");
                    DbaSession.Param(cmd, "@s", schema);
                    DbaSession.Param(cmd, "@t", table);
                    var id = await cmd.ExecuteScalarAsync(ct);
                    return id is null or DBNull ? null
                        : await DbaTableDdl.SqlServerAsync(session, conn, Convert.ToInt64(id, CultureInfo.InvariantCulture), schema, table, ct);
                }
                case BifrostDbProvider.PostgreSql:
                {
                    await using var cmd = session.Command(conn,
                        "SELECT c.oid::bigint FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @s AND c.relname = @t AND c.relkind IN ('r', 'p')");
                    DbaSession.Param(cmd, "@s", schema);
                    DbaSession.Param(cmd, "@t", table);
                    var oid = await cmd.ExecuteScalarAsync(ct);
                    return oid is null or DBNull ? null
                        : await DbaTableDdl.PostgresAsync(session, conn, Convert.ToInt64(oid, CultureInfo.InvariantCulture), schema, table, ct);
                }
                case BifrostDbProvider.MySql:
                    return await DbaTableDdl.MySqlAsync(session, conn, schema, table, ct);
                default:
                    return await DbaTableDdl.SqliteAsync(session, conn,
                        session.Dialect.EscapeIdentifier(string.IsNullOrEmpty(schema) ? "main" : schema), table, ct);
            }
        }, nameof(DbaTableDefinition));
    }
}
