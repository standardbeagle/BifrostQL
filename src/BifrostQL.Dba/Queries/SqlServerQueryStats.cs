using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Queries;

// Foundation stub: every method answers DbaUnavailable.NotImplemented until slice C
// replaces this file with the SQL Server implementation (spec 4).
public sealed class SqlServerQueryStats : IDbaQueryStats
{
    public Task<DbaSection<DbaTopQueries>> TopQueriesAsync(DbaSession session, DbaTopQueriesRequest request, CancellationToken ct) =>
        Task.FromResult(DbaSection<DbaTopQueries>.NotImplemented(DbaFeatures.TopQueries));

    public Task<DbaSection<DbaQueryDetail>> QueryDetailAsync(DbaSession session, DbaQueryDetailRequest request, CancellationToken ct) =>
        Task.FromResult(DbaSection<DbaQueryDetail>.NotImplemented(DbaFeatures.TopQueries));

    public Task<DbaSection<DbaPlanResult>> StoredPlanAsync(DbaSession session, string planRef, CancellationToken ct) =>
        Task.FromResult(DbaSection<DbaPlanResult>.NotImplemented(DbaFeatures.Plans));
}
