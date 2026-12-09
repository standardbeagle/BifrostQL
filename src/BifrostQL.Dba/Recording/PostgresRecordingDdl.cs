using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;
using BifrostQL.Dba.Ddl;

namespace BifrostQL.Dba.Recording;

// Foundation stub: every method answers DbaUnavailable.NotImplemented until slice D
// replaces this file with the PostgreSQL implementation (spec 4).
public sealed class PostgresRecordingDdl : IDbaDdlActions
{
    public Task<DbaSection<DbaDdlPlan>> RenderAsync(DbaSession session, DbaDdlPreviewRequest request, CancellationToken ct) =>
        Task.FromResult(DbaSection<DbaDdlPlan>.NotImplemented(DbaFeatures.Recording));
}
