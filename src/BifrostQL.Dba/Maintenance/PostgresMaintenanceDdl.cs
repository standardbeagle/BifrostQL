using System.Data;
using System.Data.Common;
using BifrostQL.Core.QueryModel;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Ddl;
using BifrostQL.Dba.IndexHealth;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Maintenance;

/// <summary>
/// PostgreSQL maintenance DDL (spec 1.2): <c>REINDEX INDEX|TABLE [CONCURRENTLY]</c>,
/// <c>VACUUM (ANALYZE)</c> and <c>ANALYZE</c>. CONCURRENTLY (12+, the default) and VACUUM refuse a
/// transaction block, so the plan runs statement by statement. Each target is re-resolved by oid,
/// and the login must own the table or (17+) hold MAINTAIN on it.
/// </summary>
public sealed class PostgresMaintenanceDdl : IDbaDdlActions
{
    public const string Offered = "reindex, vacuum and analyze";
    public const string NotOwnerReason = "Your login does not own this table (or hold MAINTAIN on it).";
    public const string OtherDatabaseReason = "This object is in another database: connect to that database to apply it.";
    public const string ConcurrentlyWarning =
        "REINDEX CONCURRENTLY keeps the table writable while it builds; a cancelled run leaves an invalid index named <index>_ccnew to drop.";
    public const string LockingReindexWarning = "REINDEX without CONCURRENTLY blocks writes to the table while it runs.";
    public const string VacuumWarning = "VACUUM reclaims dead rows for reuse and refreshes statistics; it does not shrink the file.";

    public sealed record Target(string Schema, string Table, string? Index, bool PartitionedIndex, bool CanMaintain, long? Bytes, bool OtherDatabase);

    private const string ResolveHead = """
        SELECT n.nspname, t.relname, c.relname, c.relkind = 'I',
               pg_has_role(current_user, t.relowner, 'USAGE')
        """;

    private const string ResolveTail = """
               , CASE WHEN c.oid IS NOT NULL THEN pg_relation_size(c.oid) ELSE pg_total_relation_size(t.oid) END
          FROM pg_class t
          JOIN pg_namespace n ON n.oid = t.relnamespace
          LEFT JOIN pg_index x ON x.indexrelid = @i::bigint::oid AND x.indrelid = t.oid
          LEFT JOIN pg_class c ON c.oid = x.indexrelid
         WHERE t.oid = @r::bigint::oid AND t.relkind IN ('r', 'p', 'm')
        """;

    internal const string ResolveSql = ResolveHead + ResolveTail;

    /// <summary>17+: MAINTAIN is a grantable table privilege.</summary>
    internal const string Resolve17Sql = ResolveHead + " OR has_table_privilege(t.oid, 'MAINTAIN')\n" + ResolveTail;

    public async Task<DbaSection<DbaDdlPlan>> RenderAsync(DbaSession session, DbaDdlPreviewRequest request, CancellationToken ct)
    {
        if (request.Action is not ("reindex" or "vacuum" or "analyze"))
            return MaintenanceDdl.NotOnThisEngine(request.Action, Offered);
        MaintenanceDdl.RequireTargets(request);

        var targets = new List<Target>();
        foreach (var node in request.Targets)
            targets.Add(await ResolveAsync(session, node, ct));

        var concurrently = request.Action == "reindex" && session.Capabilities.MajorVersion >= 12 && request.Options.Concurrently != false;
        var statements = new List<string>();
        var warnings = new List<string>();
        string? cannot = null;
        foreach (var target in targets.DistinctBy(t => (t.Schema, t.Table, request.Action == "reindex" ? t.Index : null)))
        {
            var (sql, w) = Render(session.Dialect, request.Action, target, concurrently);
            statements.Add(sql);
            warnings.AddRange(w);
            cannot ??= target.OtherDatabase ? OtherDatabaseReason : target.CanMaintain ? null : NotOwnerReason;
        }
        var runsInTransaction = request.Action == "analyze";
        long? bytes = targets.All(t => t.Bytes is null) ? null : targets.Sum(t => t.Bytes ?? 0);
        return MaintenanceDdl.Plan(request.Action, statements, runsInTransaction, warnings, cannot, bytes);
    }

    /// <summary>The statement for one resolved target. Pure: names come only from <paramref name="target"/>.</summary>
    public static (string Sql, IReadOnlyList<string> Warnings) Render(ISqlDialect dialect, string action, Target target, bool concurrently)
    {
        var table = dialect.EscapeIdentifier(target.Schema) + "." + dialect.EscapeIdentifier(target.Table);
        switch (action)
        {
            case "vacuum":
                return ($"VACUUM (ANALYZE) {table}", [VacuumWarning]);
            case "analyze":
                return ($"ANALYZE {table}", []);
            default:
                var how = concurrently ? "CONCURRENTLY " : "";
                var sql = target.Index is null
                    ? $"REINDEX TABLE {how}{table}"
                    : $"REINDEX INDEX {how}{dialect.EscapeIdentifier(target.Schema)}.{dialect.EscapeIdentifier(target.Index)}";
                return (sql, [concurrently ? ConcurrentlyWarning : LockingReindexWarning]);
        }
    }

    private static async Task<Target> ResolveAsync(DbaSession session, DbaNodeRef node, CancellationToken ct)
    {
        var id = MaintenanceDdl.Parse(node, session.Engine);
        if (!id.TryNumber('r', out var relation))
            throw new ArgumentException("dba-ddl-preview: maintenance targets a table or an index.");
        long? index = id.TryNumber('i', out var i) ? i : null;

        string? database = null;
        if (id.TryNumber('d', out var dbOid))
        {
            await using var conn = await session.OpenAsync(ct);
            await using var cmd = session.Command(conn, PostgresIndexHealth.DatabaseSql);
            Long(cmd, "@d", dbOid);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct))
                throw MaintenanceDdl.Missing(node);
            database = r.GetBoolean(1) ? null : r.GetString(0);
        }

        await using (var conn = await session.OpenAsync(database, ct))
        {
            await using var cmd = session.Command(conn, session.Capabilities.MajorVersion >= 17 ? Resolve17Sql : ResolveSql);
            Long(cmd, "@r", relation);
            Long(cmd, "@i", index);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct) || (index is not null && r.IsDBNull(2)))
                throw MaintenanceDdl.Missing(node);
            return new Target(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
                !r.IsDBNull(3) && r.GetBoolean(3), r.GetBoolean(4), r.IsDBNull(5) ? null : r.GetInt64(5), database is not null);
        }
    }

    private static void Long(DbCommand cmd, string name, long? value)
    {
        var p = DbaSession.Param(cmd, name, value);
        p.DbType = DbType.Int64;
    }
}
