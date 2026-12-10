using System.Data.Common;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Plans;

/// <summary>
/// The probe's answer for plans, read once (spec 3.2: implementations read
/// <c>session.Capabilities</c> and never re-probe): an unavailable plans/actual-plans feature
/// comes back as its card before any statement is sent.
/// </summary>
internal static class PlanGate
{
    public static DbaSection<DbaPlanResult>? Refusal(DbaSession session, bool actual)
    {
        var feature = actual ? DbaFeatures.ActualPlans : DbaFeatures.Plans;
        foreach (var key in actual ? new[] { DbaFeatures.Plans, DbaFeatures.ActualPlans } : [DbaFeatures.Plans])
        {
            if (session.Capabilities.Features.TryGetValue(key, out var section) && section.Status == DbaStatus.Unavailable && section.Unavailable is { } why)
                return DbaSection<DbaPlanResult>.Missing(why with { Feature = feature });
        }
        return null;
    }

    /// <summary>Rolls back on the cleanup path, tolerating a transaction the statement's own error already ended.</summary>
    public static async Task RollbackAsync(DbTransaction tx)
    {
        try
        {
            await tx.RollbackAsync(CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            // Already completed (a batch abort, XACT_ABORT, a broken connection).
        }
        catch (DbException)
        {
            // As above: nothing left to roll back.
        }
    }
}
