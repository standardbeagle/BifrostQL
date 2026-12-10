using System.Data.Common;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;
using MySqlConnector;

namespace BifrostQL.Dba.Plans;

/// <summary>
/// MySQL plans (spec 1.3, 3.3). Estimated: <c>EXPLAIN FORMAT=JSON</c>. Actual: <c>EXPLAIN
/// ANALYZE</c> (8.0.18+), whose TREE text is parsed. Both run inside a transaction that is rolled
/// back (<c>READ ONLY</c> for a plain read). MySQL runs EXPLAIN ANALYZE only for SELECT, TABLE and
/// multi-table UPDATE/DELETE; anything else answers a card saying so.
/// </summary>
public sealed class MySqlPlanner : IDbaPlanner
{
    internal const string EstimatedPrefix = "EXPLAIN FORMAT=JSON ";
    internal const string ActualPrefix = "EXPLAIN ANALYZE ";
    internal const string NotIterator = "<not executable by iterator executor>";

    public const string AnalyzeNotSupported =
        "MySQL runs EXPLAIN ANALYZE only for SELECT, TABLE and multi-table UPDATE or DELETE statements. Explain (estimated) still works.";

    public async Task<DbaSection<DbaPlanResult>> ExplainAsync(DbaSession session, string statement, bool actual, CancellationToken ct)
    {
        if (PlanGate.Refusal(session, actual) is { } refused)
            return refused;
        await using var conn = await session.OpenAsync(ct);
        return await ExplainOnAsync(session, conn, statement, actual, ct);
    }

    internal static async Task<DbaSection<DbaPlanResult>> ExplainOnAsync(DbaSession session, DbConnection conn, string statement, bool actual, CancellationToken ct)
    {
        var readOnly = Safety.DbaStatementGuard.IsPlainRead(statement, session.Engine);
        await using (var start = session.Command(conn, readOnly ? "START TRANSACTION READ ONLY" : "START TRANSACTION"))
            await start.ExecuteNonQueryAsync(ct);
        try
        {
            await using var cmd = session.Command(conn, (actual ? ActualPrefix : EstimatedPrefix) + statement);
            string? text;
            try
            {
                text = (await cmd.ExecuteScalarAsync(ct))?.ToString();
            }
            catch (MySqlException ex) when (actual && ex.ErrorCode == MySqlErrorCode.NotSupportedYet)
            {
                return DbaSection<DbaPlanResult>.Missing(new DbaUnavailable(DbaReasonCode.NotApplicable, AnalyzeNotSupported, null, DbaFeatures.ActualPlans));
            }
            if (string.IsNullOrEmpty(text))
                return DbaSection<DbaPlanResult>.Missing(DbaUnavailable.NotApplicable(DbaFeatures.Plans, "MySQL returned no plan for this statement."));
            // MySQL 8.4 accepts EXPLAIN ANALYZE of a single-table UPDATE or DELETE but answers with
            // this one line and no figures (older servers refuse with 1235): the same card.
            if (actual && text.Contains(NotIterator, StringComparison.Ordinal))
                return DbaSection<DbaPlanResult>.Missing(new DbaUnavailable(DbaReasonCode.NotApplicable, AnalyzeNotSupported, null, DbaFeatures.ActualPlans));
            return actual
                ? DbaSection<DbaPlanResult>.Ok(new DbaPlanResult(MySqlPlanParser.ParseTree(text), text, "mysql-tree"))
                : DbaSection<DbaPlanResult>.Ok(new DbaPlanResult(MySqlPlanParser.ParseJson(text), text, "mysql-json"));
        }
        finally
        {
            try
            {
                await using var rollback = session.Command(conn, "ROLLBACK");
                await rollback.ExecuteNonQueryAsync(CancellationToken.None);
            }
            catch (DbException)
            {
                // The connection broke with the statement; the server rolled it back.
            }
            catch (InvalidOperationException)
            {
                // As above.
            }
        }
    }
}
