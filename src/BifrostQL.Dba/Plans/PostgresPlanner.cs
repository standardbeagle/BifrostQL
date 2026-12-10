using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Plans;

/// <summary>
/// PostgreSQL plans (spec 1.2, 3.3). Estimated: <c>EXPLAIN (FORMAT JSON, VERBOSE, COSTS,
/// SETTINGS)</c> inside <c>BEGIN READ ONLY … ROLLBACK</c>. Actual: the same with <c>ANALYZE,
/// BUFFERS, TIMING</c>, inside a transaction that is always rolled back (read-only for a plain
/// read). A pg_stat_statements text with <c>$n</c> placeholders is explained as a
/// forced generic plan of a prepared statement (<see cref="GenericPlanOnAsync"/>).
/// </summary>
public sealed partial class PostgresPlanner : IDbaPlanner
{
    internal const string EstimatedPrefix = "EXPLAIN (FORMAT JSON, VERBOSE, COSTS, SETTINGS) ";
    internal const string ActualPrefix = "EXPLAIN (ANALYZE, BUFFERS, TIMING, FORMAT JSON, VERBOSE, COSTS, SETTINGS) ";

    public async Task<DbaSection<DbaPlanResult>> ExplainAsync(DbaSession session, string statement, bool actual, CancellationToken ct)
    {
        if (PlanGate.Refusal(session, actual) is { } refused)
            return refused;
        var readOnly = !actual || Safety.DbaStatementGuard.IsPlainRead(statement, session.Engine);
        await using var conn = await session.OpenAsync(ct);
        return await ExplainOnAsync(session, conn, (actual ? ActualPrefix : EstimatedPrefix) + statement, readOnly, ct);
    }

    /// <summary>Runs <paramref name="explain"/> (a prefix above plus one guarded statement) in a transaction that is rolled back.</summary>
    internal static async Task<DbaSection<DbaPlanResult>> ExplainOnAsync(DbaSession session, DbConnection conn, string explain, bool readOnly, CancellationToken ct)
    {
        await using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            if (readOnly)
            {
                await using var ro = session.Command(conn, "SET TRANSACTION READ ONLY", tx);
                await ro.ExecuteNonQueryAsync(ct);
            }
            await using var cmd = session.Command(conn, explain, tx);
            return Result(await cmd.ExecuteScalarAsync(ct));
        }
        finally
        {
            await PlanGate.RollbackAsync(tx);
        }
    }

    /// <summary>
    /// The generic plan of a normalized statement with <c>$n</c> placeholders (a
    /// pg_stat_statements text). <c>EXPLAIN (GENERIC_PLAN)</c> cannot go over the extended
    /// protocol: its Bind must carry one value per <c>$n</c>, and bound values (even nulls) turn
    /// it into a custom plan folded on them. So the statement is prepared under a unique name,
    /// <c>plan_cache_mode</c> is forced to generic for the transaction, and the plan is
    /// <c>EXPLAIN EXECUTE name(NULL, …)</c>, whose generic plan never reads the nulls. Read-only
    /// transaction, rolled back; the prepared statement is deallocated afterwards.
    /// </summary>
    internal static async Task<DbaSection<DbaPlanResult>> GenericPlanOnAsync(DbaSession session, DbConnection conn, string statement, CancellationToken ct)
    {
        var name = "bifrost_dba_" + Guid.NewGuid().ToString("N");
        var placeholders = PlaceholderCount(statement);
        var args = placeholders == 0 ? "" : "(" + string.Join(", ", Enumerable.Repeat("NULL", placeholders)) + ")";
        var prepared = false;
        try
        {
            await using var tx = await conn.BeginTransactionAsync(ct);
            try
            {
                foreach (var setup in new[] { "SET TRANSACTION READ ONLY", "SET LOCAL plan_cache_mode = force_generic_plan" })
                {
                    await using var set = session.Command(conn, setup, tx);
                    await set.ExecuteNonQueryAsync(ct);
                }
                await using (var prepare = session.Command(conn, "PREPARE " + name + " AS " + statement, tx))
                    await prepare.ExecuteNonQueryAsync(ct);
                prepared = true;
                await using var cmd = session.Command(conn, EstimatedPrefix + "EXECUTE " + name + args, tx);
                return Result(await cmd.ExecuteScalarAsync(ct));
            }
            finally
            {
                await PlanGate.RollbackAsync(tx);
            }
        }
        finally
        {
            if (prepared)
            {
                try
                {
                    await using var drop = session.Command(conn, "DEALLOCATE " + name);
                    await drop.ExecuteNonQueryAsync(CancellationToken.None);
                }
                catch (DbException)
                {
                    // Rolled back with the transaction, or the connection broke: nothing is left.
                }
            }
        }
    }

    private static DbaSection<DbaPlanResult> Result(object? scalar)
    {
        var json = scalar?.ToString();
        if (string.IsNullOrEmpty(json))
            return DbaSection<DbaPlanResult>.Missing(DbaUnavailable.NotApplicable(DbaFeatures.Plans, "PostgreSQL returned no plan for this statement."));
        return DbaSection<DbaPlanResult>.Ok(new DbaPlanResult(PostgresPlanParser.Parse(json), json, "pg-json"));
    }

    /// <summary>
    /// The highest <c>$n</c> placeholder in a normalized statement, ignoring quoted literals,
    /// quoted identifiers, dollar-quoted bodies and comments, where a <c>$1</c> is text.
    /// </summary>
    internal static int PlaceholderCount(string statement)
    {
        var bare = QuotedOrComment().Replace(statement, " ");
        var max = 0;
        foreach (Match m in Placeholder().Matches(bare))
        {
            if (int.TryParse(m.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > max)
                max = n;
        }
        return max;
    }

    [GeneratedRegex(@"'(?:[^']|'')*'|""(?:[^""]|"""")*""|\$\$[\s\S]*?\$\$|\$(?<tag>[A-Za-z_][A-Za-z_0-9]*)\$[\s\S]*?\$\k<tag>\$|--[^\n]*|/\*[\s\S]*?\*/")]
    private static partial Regex QuotedOrComment();

    [GeneratedRegex(@"\$([0-9]{1,5})(?![0-9])")]
    private static partial Regex Placeholder();
}
