using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Plans;

/// <summary>
/// SQLite plans (spec 1.4): <c>EXPLAIN QUERY PLAN</c>, which compiles and never runs the
/// statement. Microsoft.Data.Sqlite runs every statement in a command's text, so the bridge's
/// <c>DbaStatementGuard</c> (one statement only) is the defence. SQLite has no actual plans; the
/// probe says so and that card comes back.
/// </summary>
public sealed class SqlitePlanner : IDbaPlanner
{
    internal const string Prefix = "EXPLAIN QUERY PLAN ";

    public async Task<DbaSection<DbaPlanResult>> ExplainAsync(DbaSession session, string statement, bool actual, CancellationToken ct)
    {
        if (PlanGate.Refusal(session, actual) is { } refused)
            return refused;
        if (actual)
            return DbaSection<DbaPlanResult>.Missing(DbaUnavailable.NotApplicable(DbaFeatures.ActualPlans, "SQLite has no actual plans; Explain shows the query plan."));

        var rows = new List<SqliteEqpRow>();
        await using var conn = await session.OpenAsync(ct);
        await using var cmd = session.Command(conn, Prefix + statement);
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                rows.Add(new SqliteEqpRow(Convert.ToInt32(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture),
                    Convert.ToInt32(reader.GetValue(1), System.Globalization.CultureInfo.InvariantCulture), reader.GetString(3)));
        }
        if (rows.Count == 0)
            return DbaSection<DbaPlanResult>.Missing(DbaUnavailable.NotApplicable(DbaFeatures.Plans, "SQLite returned no plan for this statement."));
        return DbaSection<DbaPlanResult>.Ok(new DbaPlanResult(SqlitePlanParser.Parse(rows), SqlitePlanParser.Raw(rows), "sqlite-eqp"));
    }
}
