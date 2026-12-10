using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Advisor;

/// <summary>
/// MySQL's level 1 (spec 2f): the statement digests of the current schema that ran with no index
/// or no good index (<c>SUM_NO_INDEX_USED</c>, <c>SUM_NO_GOOD_INDEX_USED</c> in
/// <c>performance_schema.events_statements_summary_by_digest</c>), analyzed into suggestions. All
/// digests, heaviest by rows examined, are the last-resort workload for levels 2 and 3. Needs
/// performance_schema and SELECT on it (the probe says which is missing).
/// </summary>
public sealed class MySqlAdvisorSource : IndexAdvisorSource
{
    internal const string DigestSql = """
        SELECT DIGEST, DIGEST_TEXT, COUNT_STAR, SUM_TIMER_WAIT DIV 1000000, SUM_ROWS_EXAMINED,
               SUM_NO_INDEX_USED + SUM_NO_GOOD_INDEX_USED
          FROM performance_schema.events_statements_summary_by_digest
         WHERE SCHEMA_NAME = DATABASE() AND DIGEST_TEXT IS NOT NULL
         ORDER BY SUM_ROWS_EXAMINED DESC
         LIMIT 200
        """;

    protected override IAdvisorCatalog Catalog { get; } = new MySqlAdvisorCatalog();

    protected override string TopQuerySource => "digest";

    protected override async Task<EngineAdvice> EngineAdviceAsync(DbaSession session, DbConnection conn, IReadOnlyList<AdvisorTable> tables, bool level1, CancellationToken ct)
    {
        if (!session.Capabilities.Has(DbaCapabilityFlags.PerformanceSchema))
            return EngineAdvice.None(new DbaUnavailable(DbaReasonCode.FeatureOff,
                "Engine advice reads the statement digests in performance_schema, which this login cannot read or the server has off.",
                "GRANT SELECT ON performance_schema.* TO <your account>;", DbaFeatures.Advisor));

        var statements = new List<DbaWorkloadStatement>();
        try
        {
            await using var cmd = session.Command(conn, DigestSql);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var noIndex = Convert.ToInt64(r.GetValue(5), System.Globalization.CultureInfo.InvariantCulture);
                if (level1 && noIndex == 0) continue;
                statements.Add(new DbaWorkloadStatement(
                    "digest:" + (r.IsDBNull(0) ? "?" : r.GetString(0)),
                    r.GetString(1),
                    Convert.ToInt64(r.GetValue(2), System.Globalization.CultureInfo.InvariantCulture),
                    Convert.ToInt64(r.GetValue(3), System.Globalization.CultureInfo.InvariantCulture),
                    Convert.ToInt64(r.GetValue(4), System.Globalization.CultureInfo.InvariantCulture),
                    null));
            }
        }
        catch (DbException ex) when (DbaErrorClassifier.TryUnavailable(ex, BifrostDbProvider.MySql, DbaFeatures.Advisor, out var why))
        {
            return EngineAdvice.None(why);
        }
        return new EngineAdvice([], statements, level1 && statements.Count == 0
            ? ["No statement in this schema ran without a usable index since the digest summary was last reset."]
            : []);
    }
}
