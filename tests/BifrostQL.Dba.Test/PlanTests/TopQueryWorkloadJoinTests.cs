using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Plans;
using BifrostQL.Dba.Queries;
using BifrostQL.Dba.Recording;
using BifrostQL.Dba.Session;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.PlanTests;

/// <summary>
/// The join between top queries (slice C) and the advisor's workload (slice D): the workload
/// source reads a top-query row's executions, total duration and logical reads by the keys
/// <see cref="TopQueryShape"/> names. A fractional duration keeps its microseconds (0.4 ms is
/// 400 µs, not 0), and a row without logical reads (MySQL) carries none rather than a guess.
/// The integration fact A_statement_run_five_times... pins that each engine emits these keys.
/// </summary>
public sealed class TopQueryWorkloadJoinTests
{
    private sealed class FixedStats(DbaTopQueries top) : IDbaQueryStats
    {
        public Task<DbaSection<DbaTopQueries>> TopQueriesAsync(DbaSession session, DbaTopQueriesRequest request, CancellationToken ct) =>
            Task.FromResult(DbaSection<DbaTopQueries>.Ok(top));

        public Task<DbaSection<DbaQueryDetail>> QueryDetailAsync(DbaSession session, DbaQueryDetailRequest request, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<DbaSection<DbaPlanResult>> StoredPlanAsync(DbaSession session, string planRef, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task The_workload_reads_executions_duration_and_reads_from_top_query_rows()
    {
        var rows = new List<DbaQueryStat>
        {
            new("mc:a", "SELECT * FROM orders WHERE status = @p", "shop", new Dictionary<string, object?>
            {
                [TopQueryShape.ExecutionsKey] = 12L,
                [TopQueryShape.DurationMsKey] = 1234.567,
                [TopQueryShape.LogicalReadsKey] = 9000.0,
            }),
            new("md:b", "SELECT id FROM customers WHERE id = ?", "shop", new Dictionary<string, object?>
            {
                [TopQueryShape.ExecutionsKey] = 3L,
                [TopQueryShape.DurationMsKey] = 0.4,
                ["rowsExamined"] = 3.0,
            }),
        };
        var top = new DbaTopQueries(rows, [], null, false, "cache", [], []);
        await using var db = await DbaTestDb.CreateAsync(BifrostDbProvider.Sqlite, "dba-workload-join");
        var bare = await db.SessionAsync();
        await using var registry = new DbaRecorderRegistry();
        var workload = new DbaWorkloadSource(registry);
        var session = new DbaSession(bare.Provider with { QueryStats = new FixedStats(top) }, db.ConnectionString, bare.Capabilities, db, 30,
            new DbaSessionServices(new DbaPlanSource(), workload), null);

        var answer = await workload.GetWorkloadAsync(session, null, topQueries: true, CancellationToken.None);

        answer.Data.Should().NotBeNull(answer.Unavailable?.Sentence);
        var orders = answer.Data!.Single(s => s.Text.Contains("orders", StringComparison.Ordinal));
        orders.Executions.Should().Be(12);
        orders.TotalDurationUs.Should().Be(1_234_567);
        orders.LogicalReads.Should().Be(9000);
        orders.Database.Should().Be("shop");
        var customers = answer.Data!.Single(s => s.Text.Contains("customers", StringComparison.Ordinal));
        customers.TotalDurationUs.Should().Be(400);
        customers.LogicalReads.Should().BeNull();
    }
}
