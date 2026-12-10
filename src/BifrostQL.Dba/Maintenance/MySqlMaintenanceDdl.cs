using BifrostQL.Core.QueryModel;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Ddl;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Maintenance;

/// <summary>
/// MySQL maintenance DDL (spec 1.3): <c>OPTIMIZE TABLE</c> (on InnoDB, a rebuild of the table and
/// its indexes, then an analyze) and <c>ANALYZE TABLE</c>. Both work on whole tables, so an index
/// target maintains its table, once. Each target is re-resolved in <c>information_schema</c>.
/// </summary>
public sealed class MySqlMaintenanceDdl : IDbaDdlActions
{
    public const string Offered = "optimize and analyze";
    public const string OptimizeWarning =
        "On InnoDB, OPTIMIZE TABLE rebuilds the table and every index on it (online, with brief locks at the start and end), then analyzes it.";
    public const string AnalyzeWarning = "ANALYZE TABLE re-samples index statistics; it holds a brief read lock.";

    public sealed record Target(string Schema, string Table, long? Bytes);

    internal const string ResolveSql = """
        SELECT TABLE_SCHEMA, TABLE_NAME, DATA_LENGTH + INDEX_LENGTH,
               (SELECT COUNT(*) FROM information_schema.STATISTICS s
                 WHERE s.TABLE_SCHEMA = t.TABLE_SCHEMA AND s.TABLE_NAME = t.TABLE_NAME AND s.INDEX_NAME = @i)
          FROM information_schema.TABLES t
         WHERE TABLE_SCHEMA = @s AND TABLE_NAME = @t AND TABLE_TYPE = 'BASE TABLE'
        """;

    public async Task<DbaSection<DbaDdlPlan>> RenderAsync(DbaSession session, DbaDdlPreviewRequest request, CancellationToken ct)
    {
        if (request.Action is not ("optimize" or "analyze"))
            return MaintenanceDdl.NotOnThisEngine(request.Action, Offered);
        MaintenanceDdl.RequireTargets(request);

        var targets = new List<Target>();
        await using (var conn = await session.OpenAsync(ct))
        {
            foreach (var node in request.Targets)
            {
                var id = MaintenanceDdl.Parse(node, session.Engine);
                if (!id.TryName('s', out var schema) || !id.TryName('t', out var table))
                    throw new ArgumentException("dba-ddl-preview: maintenance targets a table or an index.");
                string? index = id.TryName('i', out var i) ? i : null;
                await using var cmd = session.Command(conn, ResolveSql);
                DbaSession.Param(cmd, "@s", schema);
                DbaSession.Param(cmd, "@t", table);
                DbaSession.Param(cmd, "@i", index ?? "");
                await using var r = await cmd.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct) || (index is not null && Convert.ToInt64(r.GetValue(3), System.Globalization.CultureInfo.InvariantCulture) == 0))
                    throw MaintenanceDdl.Missing(node);
                targets.Add(new Target(r.GetString(0), r.GetString(1),
                    r.IsDBNull(2) ? null : Convert.ToInt64(r.GetValue(2), System.Globalization.CultureInfo.InvariantCulture)));
            }
        }

        var distinct = targets.DistinctBy(t => (t.Schema, t.Table)).ToList();
        var statements = distinct.Select(t => Render(session.Dialect, request.Action, t)).ToList();
        long? bytes = distinct.All(t => t.Bytes is null) ? null : distinct.Sum(t => t.Bytes ?? 0);
        return MaintenanceDdl.Plan(request.Action, statements, false,
            [request.Action == "optimize" ? OptimizeWarning : AnalyzeWarning], null, bytes);
    }

    /// <summary>The statement for one resolved table. Pure: names come only from <paramref name="target"/>.</summary>
    public static string Render(ISqlDialect dialect, string action, Target target) =>
        (action == "optimize" ? "OPTIMIZE TABLE " : "ANALYZE TABLE ")
        + dialect.EscapeIdentifier(target.Schema) + "." + dialect.EscapeIdentifier(target.Table);
}
