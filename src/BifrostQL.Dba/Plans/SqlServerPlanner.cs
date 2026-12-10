using System.Data;
using System.Data.Common;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Plans;

/// <summary>
/// SQL Server plans (spec 1.1, 3.3). Estimated: <c>SET SHOWPLAN_XML ON</c> on a dedicated
/// connection, so the statement is compiled and never executed. Actual: <c>SET STATISTICS XML
/// ON</c> inside <c>BEGIN TRAN … ROLLBACK</c>: the statement runs, its result sets are skipped, and
/// the showplan result set that follows them is kept.
/// </summary>
public sealed class SqlServerPlanner : IDbaPlanner
{
    internal const string ShowplanOn = "SET SHOWPLAN_XML ON";
    internal const string ShowplanOff = "SET SHOWPLAN_XML OFF";
    internal const string StatisticsOn = "SET STATISTICS XML ON";
    internal const string StatisticsOff = "SET STATISTICS XML OFF";

    public async Task<DbaSection<DbaPlanResult>> ExplainAsync(DbaSession session, string statement, bool actual, CancellationToken ct)
    {
        if (PlanGate.Refusal(session, actual) is { } refused)
            return refused;
        var xml = actual ? await ActualAsync(session, statement, ct) : await EstimatedAsync(session, statement, ct);
        return Result(xml);
    }

    internal static DbaSection<DbaPlanResult> Result(string? xml) => xml is null
        ? DbaSection<DbaPlanResult>.Missing(DbaUnavailable.NotApplicable(DbaFeatures.Plans, "SQL Server returned no plan for this statement."))
        : DbaSection<DbaPlanResult>.Ok(new DbaPlanResult(ShowplanXmlParser.Parse(xml), xml, "showplan-xml"));

    private static async Task<string?> EstimatedAsync(DbaSession session, string statement, CancellationToken ct)
    {
        await using var conn = await session.OpenAsync(ct);
        await using (var on = session.Command(conn, ShowplanOn))
            await on.ExecuteNonQueryAsync(ct);
        try
        {
            await using var cmd = session.Command(conn, statement);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            string? xml = null;
            do
            {
                while (await reader.ReadAsync(ct))
                    xml ??= reader.IsDBNull(0) ? null : reader.GetString(0);
            } while (await reader.NextResultAsync(ct));
            return xml;
        }
        finally
        {
            // The pool would reset it; turning it off here keeps the connection honest anyway.
            if (conn.State == ConnectionState.Open)
            {
                await using var off = session.Command(conn, ShowplanOff);
                await off.ExecuteNonQueryAsync(CancellationToken.None);
            }
        }
    }

    private static async Task<string?> ActualAsync(DbaSession session, string statement, CancellationToken ct)
    {
        await using var conn = await session.OpenAsync(ct);
        await using (var on = session.Command(conn, StatisticsOn))
            await on.ExecuteNonQueryAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            await using var cmd = session.Command(conn, statement, tx);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            string? xml = null;
            do
            {
                // The showplan result set is one row, one column named after the showplan.
                var isPlan = reader.FieldCount == 1 && reader.GetName(0).Contains("Showplan", StringComparison.OrdinalIgnoreCase);
                while (await reader.ReadAsync(ct))
                {
                    if (isPlan && !reader.IsDBNull(0))
                        xml = reader.GetString(0);
                }
            } while (await reader.NextResultAsync(ct));
            return xml;
        }
        finally
        {
            await PlanGate.RollbackAsync(tx);
        }
    }
}
