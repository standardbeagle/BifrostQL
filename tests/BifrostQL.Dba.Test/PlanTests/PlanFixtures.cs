using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Plans;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.PlanTests;

/// <summary>
/// The committed real plan captures under <c>Fixtures/plans/{mssql,pg,mysql,sqlite}</c> (slice C
/// owns the folder; the advisor's tests read it too). <see cref="PlanCaptureTests"/> regenerates
/// them from the standard DBA fixture on request (<c>BIFROST_CAPTURE_DBA_PLANS=1</c>).
/// </summary>
public static class PlanFixtures
{
    /// <summary>The join every engine's estimated and actual capture plans.</summary>
    public const string JoinStatement =
        "SELECT o.id, o.total, c.name FROM orders o JOIN customers c ON c.id = o.customer_id WHERE o.customer_id = 7 ORDER BY o.total DESC";

    /// <summary>A filter no index serves (SQL Server: the plan carries a MissingIndexes hint).</summary>
    public const string UnindexedStatement = "SELECT id, total FROM orders WHERE status = 'shipped' AND total > 990";

    public static string Folder(string engine) => Path.Combine(Root(), "tests", "BifrostQL.Dba.Test", "Fixtures", "plans", engine);

    public static string Read(string engine, string file) => File.ReadAllText(Path.Combine(Folder(engine), file));

    public static string EngineFolder(BifrostDbProvider engine) => engine switch
    {
        BifrostDbProvider.SqlServer => "mssql",
        BifrostDbProvider.PostgreSql => "pg",
        BifrostDbProvider.MySql => "mysql",
        _ => "sqlite",
    };

    public static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BifrostQL.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("BifrostQL.sln not found above the test output.");
    }

    public static IReadOnlyList<DbaPlanNode> Nodes(DbaPlan plan) => PlanNodeBuilder.Walk(plan.Root).ToList();

    /// <summary>Self costs of a plan with a cost model add up to the whole (within rounding).</summary>
    public static void CostsSumToWhole(DbaPlan plan)
    {
        plan.HasCostModel.Should().BeTrue();
        Nodes(plan).Sum(n => n.SelfCostPct ?? 0).Should().BeApproximately(100, 0.5);
        Nodes(plan).Should().OnlyContain(n => n.SelfCostPct >= 0 && n.SelfCostPct <= 100);
    }
}
