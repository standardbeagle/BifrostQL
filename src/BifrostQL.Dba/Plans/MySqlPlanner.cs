using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Plans;

// Foundation stub: every method answers DbaUnavailable.NotImplemented until slice C
// replaces this file with the MySQL implementation (spec 4).
public sealed class MySqlPlanner : IDbaPlanner
{
    public Task<DbaSection<DbaPlanResult>> ExplainAsync(DbaSession session, string statement, bool actual, CancellationToken ct) =>
        Task.FromResult(DbaSection<DbaPlanResult>.NotImplemented(actual ? DbaFeatures.ActualPlans : DbaFeatures.Plans));
}
