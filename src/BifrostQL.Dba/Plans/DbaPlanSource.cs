using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Plans;

// Foundation stub: answers DbaUnavailable.NotImplemented until slice C implements plan
// lookup for the advisor (spec 4: C implements IDbaPlanSource, E consumes it).
public sealed class DbaPlanSource : IDbaPlanSource
{
    public Task<DbaSection<DbaPlan>> GetPlanAsync(DbaSession session, string statement, CancellationToken ct) =>
        Task.FromResult(DbaSection<DbaPlan>.NotImplemented(DbaFeatures.Plans));
}
