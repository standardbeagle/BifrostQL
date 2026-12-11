using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Monitor;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Ddl;

/// <summary>
/// The DDL renderer every engine uses (spec 2f, 3.7): routes an action to the slice that owns it
/// (maintenance to B's <c>Maintenance/&lt;Engine&gt;MaintenanceDdl</c>, create/drop-index to E's
/// <c>Ddl/&lt;Engine&gt;IndexDdl</c>, the MySQL history_long toggle to D's
/// <c>Recording/&lt;Engine&gt;RecordingDdl</c>), then applies the connection-level write gate: a
/// probe that says the login cannot write DDL turns <c>canApply</c> off with its reason, and an
/// unknown answer adds the "the database will decide" warning. The statements are always
/// rendered, so a read-only user can still copy them.
/// </summary>
public sealed class DbaDdlRenderer : IDbaDdlRenderer
{
    public const string UnknownPermissionWarning = "BifrostQL could not check your permissions; the database will decide.";
    public const string NoDdlPermissionReason = "Your login cannot change this database's schema.";

    private readonly IDbaDdlActions _maintenance;
    private readonly IDbaDdlActions _indexes;
    private readonly IDbaDdlActions _recording;

    public DbaDdlRenderer(IDbaDdlActions maintenance, IDbaDdlActions indexes, IDbaDdlActions recording)
    {
        _maintenance = maintenance;
        _indexes = indexes;
        _recording = recording;
    }

    public async Task<DbaSection<DbaDdlPlan>> RenderAsync(DbaSession session, DbaDdlPreviewRequest request, CancellationToken ct)
    {
        // Ending a session is not a schema change: the DDL write gate does not apply, and the
        // permission it needs is the session action's own check.
        if (DbaSessionActions.Owns(request.Action))
            return await DbaSessionActions.RenderAsync(session, request, ct);
        var owner = request.Action switch
        {
            "create-index" or "drop-index" => _indexes,
            "mysql-history-long-on" or "mysql-history-long-restore" => _recording,
            _ when DbaDdlPreviewRequest.MaintenanceActions.Contains(request.Action) => _maintenance,
            _ => throw new ArgumentException("dba-ddl-preview: unknown action."),
        };
        var section = await owner.RenderAsync(session, request, ct);
        return section.Data is null ? section : section with { Data = ApplyGate(section.Data, session.Capabilities) };
    }

    /// <summary>The connection-level gate over a rendered plan (also re-checked at apply).</summary>
    public static DbaDdlPlan ApplyGate(DbaDdlPlan plan, DbaCapabilities capabilities) => capabilities.CanWriteDdl switch
    {
        DbaWriteAbility.No => plan with
        {
            CanApply = false,
            CannotApplyReason = plan.CannotApplyReason ?? capabilities.ReadOnlyReason ?? NoDdlPermissionReason,
        },
        DbaWriteAbility.Unknown when !plan.Warnings.Contains(UnknownPermissionWarning) =>
            plan with { Warnings = [.. plan.Warnings, UnknownPermissionWarning] },
        _ => plan,
    };
}
