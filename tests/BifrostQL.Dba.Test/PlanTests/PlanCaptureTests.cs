using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.PlanTests;

/// <summary>
/// The committed plan captures come from the standard DBA fixture (spec 4, slice C). Every run
/// explains the capture statements on each engine and checks the plan parses; with
/// <c>BIFROST_CAPTURE_DBA_PLANS=1</c> it also rewrites the files:
/// <c>BIFROST_CAPTURE_DBA_PLANS=1 dotnet test tests/BifrostQL.Dba.Test --filter Category=Capture</c>.
/// </summary>
[Trait("Category", "Capture")]
public sealed class PlanCaptureTests
{
    private const string Variable = "BIFROST_CAPTURE_DBA_PLANS";

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task Capture(BifrostDbProvider engine)
    {
        Skip.IfNot(DbaTestDb.IsConfigured(engine), DbaTestDb.IsConfigured(engine) ? null : DbaTestDb.NotConfiguredReason(engine));
        var write = Environment.GetEnvironmentVariable(Variable) == "1";

        await using var db = await DbaTestDb.CreateAsync(engine, "dba-plan-capture");
        var session = await db.SessionAsync();
        var folder = PlanFixtures.Folder(PlanFixtures.EngineFolder(engine));
        if (write)
            Directory.CreateDirectory(folder);
        (string Estimated, string Actual) ext = engine switch
        {
            BifrostDbProvider.SqlServer => ("xml", "xml"),
            BifrostDbProvider.PostgreSql => ("json", "json"),
            BifrostDbProvider.MySql => ("json", "txt"),
            _ => ("eqp", ""),
        };

        async Task Save(string statement, bool actual, string name)
        {
            var result = await session.Provider.Planner.ExplainAsync(session, statement, actual, CancellationToken.None);
            result.Status.Should().Be(DbaStatus.Ok, result.Unavailable?.Sentence);
            PlanFixtures.Nodes(result.Data!.Plan).Should().NotBeEmpty("{0} parses into operators", name);
            if (write)
                await File.WriteAllTextAsync(Path.Combine(folder, name), result.Data.Raw.Replace("\r\n", "\n", StringComparison.Ordinal));
        }

        await Save(PlanFixtures.JoinStatement, false, "estimated." + ext.Estimated);
        if (engine != BifrostDbProvider.Sqlite)
            await Save(PlanFixtures.JoinStatement, true, "actual." + ext.Actual);
        await Save(PlanFixtures.UnindexedStatement, false, "unindexed." + ext.Estimated);
    }
}
