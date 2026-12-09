using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Ddl;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Recording;

/// <summary>
/// The MySQL <c>mysql-history-long-on</c> / <c>-restore</c> previews (spec 2e): one constant
/// <c>UPDATE performance_schema.setup_consumers</c> each, applied only through the preview token
/// and confirm path. Previewing "on" while the consumer is off notes that so the recording's stop
/// paths turn it back off (<see cref="MySqlHistoryLong"/>).
/// </summary>
public sealed class MySqlRecordingDdl : IDbaDdlActions
{
    public const string OnWarning =
        "This is a server-wide setting: every session's statements are kept in performance_schema (up to 10,000). "
        + "bifrostui turns it back off when this recording stops. If bifrostui closes unexpectedly it stays on, "
        + "and the next connection offers to turn it off.";
    public const string AlreadyOnReason = "Full statement history is already on.";
    public const string AlreadyOffReason = "Full statement history is already off.";
    public const string RestoreWarning = "This turns full statement history off for every session on the server.";
    public const string NoPerformanceSchemaReason = "performance_schema is off on this server; it can only be enabled at startup.";

    public async Task<DbaSection<DbaDdlPlan>> RenderAsync(DbaSession session, DbaDdlPreviewRequest request, CancellationToken ct)
    {
        var on = request.Action == "mysql-history-long-on";
        if (!on && request.Action != "mysql-history-long-restore")
            throw new ArgumentException("dba-ddl-preview: unknown action.");

        var statement = on ? MySqlHistoryLong.OnSql : MySqlHistoryLong.OffSql;
        var estimate = new DbaDdlEstimate(null, "seconds");
        if (!session.Capabilities.Has(DbaCapabilityFlags.PerformanceSchema))
            return DbaSection<DbaDdlPlan>.Ok(new DbaDdlPlan(request.Action, [statement], false, [], false, NoPerformanceSchemaReason, estimate));

        bool? current;
        await using (var conn = await session.OpenAsync(ct))
            current = await MySqlHistoryLong.IsOnAsync(session, conn, ct);

        if (on)
        {
            if (current == true)
                return DbaSection<DbaDdlPlan>.Ok(new DbaDdlPlan(request.Action, [statement], false, [OnWarning], false, AlreadyOnReason, estimate));
            MySqlHistoryLong.NotePriorOff(session.ConnectionKey);
            return DbaSection<DbaDdlPlan>.Ok(new DbaDdlPlan(request.Action, [statement], false, [OnWarning], true, null, estimate));
        }
        if (current == false)
            return DbaSection<DbaDdlPlan>.Ok(new DbaDdlPlan(request.Action, [statement], false, [RestoreWarning], false, AlreadyOffReason, estimate));
        return DbaSection<DbaDdlPlan>.Ok(new DbaDdlPlan(request.Action, [statement], false, [RestoreWarning], true, null, estimate));
    }
}
