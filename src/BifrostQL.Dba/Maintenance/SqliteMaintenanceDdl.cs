using BifrostQL.Core.QueryModel;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Ddl;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Maintenance;

/// <summary>
/// SQLite maintenance DDL (spec 1.4): <c>REINDEX</c> of an index or of every index on a table,
/// <c>ANALYZE</c> of a table, and <c>VACUUM</c> of the database file the target lives in. VACUUM
/// rewrites the whole file and refuses a transaction, so it runs on its own. A read-only
/// connection still previews the text; the renderer's gate turns Apply off with the reason.
/// </summary>
public sealed class SqliteMaintenanceDdl : IDbaDdlActions
{
    public const string Offered = "reindex, analyze and vacuum";
    public const string VacuumWarning =
        "VACUUM rewrites the whole database file, needs it to itself while it runs, and temporarily needs as much free disk as the file uses.";

    public sealed record Target(string Schema, string Table, string? Index);

    public async Task<DbaSection<DbaDdlPlan>> RenderAsync(DbaSession session, DbaDdlPreviewRequest request, CancellationToken ct)
    {
        if (request.Action is not ("reindex" or "analyze" or "vacuum"))
            return MaintenanceDdl.NotOnThisEngine(request.Action, Offered);
        MaintenanceDdl.RequireTargets(request);

        var targets = new List<Target>();
        long? pageSize = null, pageCount = null;
        await using (var conn = await session.OpenAsync(ct))
        {
            var schemas = new HashSet<string>(StringComparer.Ordinal);
            await using (var cmd = session.Command(conn, "SELECT name FROM pragma_database_list"))
            await using (var r = await cmd.ExecuteReaderAsync(ct))
            {
                while (await r.ReadAsync(ct))
                    schemas.Add(r.GetString(0));
            }
            foreach (var node in request.Targets)
            {
                var id = MaintenanceDdl.Parse(node, session.Engine);
                var schema = id.TryName('s', out var s) ? s : "main";
                if (!id.TryName('t', out var table))
                    throw new ArgumentException("dba-ddl-preview: maintenance targets a table or an index.");
                string? index = id.TryName('i', out var i) ? i : null;
                if (!schemas.Contains(schema))
                    throw MaintenanceDdl.Missing(node);
                var quoted = session.Dialect.EscapeIdentifier(schema);
                await using var cmd = session.Command(conn,
                    $"SELECT count(*) FROM {quoted}.sqlite_master WHERE type = 'table' AND name = @t AND (@i IS NULL OR EXISTS (SELECT 1 FROM {quoted}.sqlite_master WHERE type = 'index' AND tbl_name = @t AND name = @i))");
                DbaSession.Param(cmd, "@t", table);
                DbaSession.Param(cmd, "@i", index);
                if (Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture) == 0)
                    throw MaintenanceDdl.Missing(node);
                targets.Add(new Target(schema, table, index));
            }
            if (request.Action == "vacuum")
            {
                var quoted = session.Dialect.EscapeIdentifier(targets[0].Schema);
                await using (var cmd = session.Command(conn, $"PRAGMA {quoted}.page_size"))
                    pageSize = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
                await using (var cmd = session.Command(conn, $"PRAGMA {quoted}.page_count"))
                    pageCount = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        var statements = targets
            .Select(t => Render(session.Dialect, request.Action, t))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var vacuum = request.Action == "vacuum";
        return MaintenanceDdl.Plan(request.Action, statements, !vacuum, vacuum ? [VacuumWarning] : [], null, pageSize * pageCount);
    }

    /// <summary>The statement for one resolved target. Pure: names come only from <paramref name="target"/>.</summary>
    public static string Render(ISqlDialect dialect, string action, Target target)
    {
        var schema = dialect.EscapeIdentifier(target.Schema);
        return action switch
        {
            "vacuum" => $"VACUUM {schema}",
            "analyze" => $"ANALYZE {schema}.{dialect.EscapeIdentifier(target.Table)}",
            _ => $"REINDEX {schema}.{dialect.EscapeIdentifier(target.Index ?? target.Table)}",
        };
    }
}
