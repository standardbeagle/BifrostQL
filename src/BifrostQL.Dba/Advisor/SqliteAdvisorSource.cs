using System.Data.Common;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Advisor;

/// <summary>
/// SQLite keeps no statistics of its own statements, so level 1 is not applicable (spec 2f);
/// levels 2 and 3 work from what bifrostui recorded. SQLite has no INCLUDE: a covering index is
/// an extended key (the covered columns trail the key, the rowid rides along), which
/// <c>EXPLAIN QUERY PLAN</c> reports as <c>USING COVERING INDEX</c>.
/// </summary>
public sealed class SqliteAdvisorSource : IndexAdvisorSource
{
    public const string NoEngineAdvice = "SQLite makes no index suggestions of its own. Use Workload or Covering set: they read what bifrostui recorded.";

    protected override IAdvisorCatalog Catalog { get; } = new SqliteAdvisorCatalog();

    protected override string TopQuerySource => "recording";

    protected override Task<EngineAdvice> EngineAdviceAsync(DbaSession session, DbConnection conn, IReadOnlyList<AdvisorTable> tables, bool level1, CancellationToken ct) =>
        Task.FromResult(level1
            ? EngineAdvice.None(DbaUnavailable.NotApplicable(DbaFeatures.Advisor, NoEngineAdvice))
            : EngineAdvice.None());
}
