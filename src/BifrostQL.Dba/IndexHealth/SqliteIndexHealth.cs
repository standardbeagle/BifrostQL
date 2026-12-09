using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.IndexHealth;

// Foundation stub: every method answers DbaUnavailable.NotImplemented until slice B
// replaces this file with the SQLite implementation (spec 4).
public sealed class SqliteIndexHealth : IDbaIndexHealth
{
    public Task<DbaIndexHealthResponse> AnalyzeAsync(DbaSession session, DbaIndexHealthRequest request, CancellationToken ct) =>
        Task.FromResult(new DbaIndexHealthResponse(
            DbaSection<DbaRowSet>.NotImplemented(DbaFeatures.IndexHealth),
            DbaSection<DbaRowSet>.NotImplemented(DbaFeatures.IndexUsage),
            DbaSection<IReadOnlyList<DbaOverlapGroup>>.NotImplemented(DbaFeatures.IndexHealth),
            null,
            []));
}
