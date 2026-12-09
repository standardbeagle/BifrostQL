using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Ddl;

// Foundation stub: every method answers DbaUnavailable.NotImplemented until slice E
// replaces this file with the SQL Server implementation (spec 4).
public sealed class SqlServerIndexDdl : IDbaDdlActions
{
    public Task<DbaSection<DbaDdlPlan>> RenderAsync(DbaSession session, DbaDdlPreviewRequest request, CancellationToken ct) =>
        Task.FromResult(DbaSection<DbaDdlPlan>.NotImplemented(DbaFeatures.Advisor));
}
