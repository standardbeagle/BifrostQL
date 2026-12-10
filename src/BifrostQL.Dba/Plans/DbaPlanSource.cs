using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Plans;

/// <summary>
/// Normalized estimated plans of statements for the advisor (spec 4: C implements
/// <see cref="IDbaPlanSource"/>, E consumes it). Each statement goes through the same guard as
/// the bridge's Explain (one statement only) and the engine's estimated planner, which never
/// executes it. A statement that is more than one is refused as a card, not an exception, so
/// one bad statement in a workload does not stop the advisor.
/// </summary>
public sealed class DbaPlanSource : IDbaPlanSource
{
    public async Task<DbaSection<DbaPlan>> GetPlanAsync(DbaSession session, string statement, CancellationToken ct)
    {
        string single;
        try
        {
            single = DbaStatementGuard.RequireSingle(statement, session.Engine);
        }
        catch (ArgumentException ex)
        {
            return DbaSection<DbaPlan>.Missing(new DbaUnavailable(DbaReasonCode.NotApplicable, ex.Message, null, DbaFeatures.Plans));
        }
        DbaSection<DbaPlanResult> result;
        try
        {
            result = await session.Provider.Planner.ExplainAsync(session, single, actual: false, ct);
        }
        catch (Exception ex) when (DbaErrorClassifier.TryUnavailable(ex, session.Engine, DbaFeatures.Plans, out var why))
        {
            return DbaSection<DbaPlan>.Missing(why);
        }
        return new DbaSection<DbaPlan>(result.Status, result.Data?.Plan, result.Unavailable, result.Partial);
    }
}
