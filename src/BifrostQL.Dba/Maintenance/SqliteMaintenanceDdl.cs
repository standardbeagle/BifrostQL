using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;
using BifrostQL.Dba.Ddl;

namespace BifrostQL.Dba.Maintenance;

// Foundation stub: every method answers DbaUnavailable.NotImplemented until slice B
// replaces this file with the SQLite implementation (spec 4).
public sealed class SqliteMaintenanceDdl : IDbaDdlActions
{
    public Task<DbaSection<DbaDdlPlan>> RenderAsync(DbaSession session, DbaDdlPreviewRequest request, CancellationToken ct) =>
        Task.FromResult(DbaSection<DbaDdlPlan>.NotImplemented(DbaFeatures.Maintenance));
}
