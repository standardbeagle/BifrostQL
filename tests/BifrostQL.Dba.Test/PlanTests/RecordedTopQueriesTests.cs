using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Plans;
using BifrostQL.Dba.Queries;
using BifrostQL.Dba.Session;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.PlanTests;

/// <summary>
/// The recording source of top queries (every engine; SQLite's only one): statement families
/// from the session's workload, ranked by the requested order, capped with a truncation flag,
/// read back by ref, and explained from the recorded text through the one-statement guard.
/// </summary>
public sealed class RecordedTopQueriesTests
{
    private sealed class FakeWorkload(IReadOnlyList<DbaWorkloadStatement> statements) : IDbaWorkloadSource
    {
        public string? AskedFor { get; private set; }

        public Task<DbaSection<IReadOnlyList<DbaWorkloadStatement>>> GetWorkloadAsync(DbaSession session, string? recordingId, bool topQueries, CancellationToken ct)
        {
            AskedFor = recordingId;
            return Task.FromResult(DbaSection<IReadOnlyList<DbaWorkloadStatement>>.Ok(statements));
        }
    }

    private static readonly DbaWorkloadStatement Slow = new("fp-slow", "SELECT * FROM orders WHERE status = 'open'", 2, 9_000_000, 400, "main");
    private static readonly DbaWorkloadStatement Busy = new("fp-busy", "SELECT id FROM customers WHERE id = 1", 50, 500_000, 100, "main");
    private static readonly DbaWorkloadStatement Batch = new("fp-batch", "SELECT 1; SELECT 2", 1, 10, null, "main");

    private static async Task<(DbaSession Session, FakeWorkload Workload, DbaTestDb Db)> SessionAsync()
    {
        var db = await DbaTestDb.CreateAsync(BifrostDbProvider.Sqlite, "dba-recorded-top");
        var bare = await db.SessionAsync();
        var workload = new FakeWorkload([Busy, Slow, Batch]);
        var session = new DbaSession(bare.Provider, db.ConnectionString, bare.Capabilities, db, 30,
            new DbaSessionServices(new DbaPlanSource(), workload), null);
        return (session, workload, db);
    }

    [Fact]
    public async Task Ranks_by_duration_or_executions_and_marks_truncation()
    {
        var (session, workload, db) = await SessionAsync();
        await using var _ = db;

        var byDuration = await session.Provider.QueryStats.TopQueriesAsync(session,
            new DbaTopQueriesRequest("recording", "duration", false, null, 2, "rec-1"), CancellationToken.None);
        workload.AskedFor.Should().Be("rec-1");
        byDuration.Data!.Rows.Select(r => r.TextPreview).Should().Equal(Slow.Text, Busy.Text);
        byDuration.Data.Truncated.Should().BeTrue();
        byDuration.Data.Source.Should().Be("recording");
        byDuration.Data.Rows[0].Values["durationMs"].Should().Be(9_000.0);

        var byExecutions = await session.Provider.QueryStats.TopQueriesAsync(session,
            new DbaTopQueriesRequest("recording", "executions", false, null, 10, "rec-1"), CancellationToken.None);
        byExecutions.Data!.Rows.Select(r => r.TextPreview).Should().Equal(Busy.Text, Slow.Text, Batch.Text);
        byExecutions.Data.Truncated.Should().BeFalse();

        var perRun = await session.Provider.QueryStats.TopQueriesAsync(session,
            new DbaTopQueriesRequest("recording", "duration", true, null, 10, "rec-1"), CancellationToken.None);
        perRun.Data!.Rows[0].Values["durationMs"].Should().Be(4_500.0);
        perRun.Data.Columns.Single(c => c.Key == "durationMs").Label.Should().Be("Avg duration");
    }

    [Fact]
    public async Task An_order_the_recording_lacks_falls_back_to_duration_with_a_note()
    {
        var (session, _, db) = await SessionAsync();
        await using var _db = db;

        var top = await session.Provider.QueryStats.TopQueriesAsync(session,
            new DbaTopQueriesRequest("recording", "cpu", false, null, 10, null), CancellationToken.None);

        top.Status.Should().Be(DbaStatus.Partial);
        top.Partial.Should().Contain(p => p.Sentence.StartsWith("CPU time is not recorded", StringComparison.Ordinal));
        top.Data!.Rows[0].TextPreview.Should().Be(Slow.Text);
    }

    [Fact]
    public async Task A_recorded_statement_reads_back_and_explains_but_a_recorded_batch_is_refused()
    {
        var (session, _, db) = await SessionAsync();
        await using var _db = db;
        var top = await session.Provider.QueryStats.TopQueriesAsync(session,
            new DbaTopQueriesRequest("cache", "duration", false, null, 10, null), CancellationToken.None);
        top.Partial.Should().Contain(p => p.Code == DbaReasonCode.NotApplicable, "SQLite answers any source from the recording, with a note");

        var slow = top.Data!.Rows.Single(r => r.TextPreview == Slow.Text);
        var detail = await session.Provider.QueryStats.QueryDetailAsync(session, new DbaQueryDetailRequest(slow.QueryRef), CancellationToken.None);
        detail.Data!.Text.Should().Be(Slow.Text);
        detail.Data.Stats["executions"].Should().Be(2L);
        var plan = await session.Provider.QueryStats.StoredPlanAsync(session, detail.Data.Plans.Single().PlanRef, CancellationToken.None);
        plan.Data!.Plan.Root.Children.Should().Contain(n => n.Object != null && n.Object.Table == "orders");

        var batch = top.Data.Rows.Single(r => r.TextPreview == Batch.Text);
        var batchDetail = await session.Provider.QueryStats.QueryDetailAsync(session, new DbaQueryDetailRequest(batch.QueryRef), CancellationToken.None);
        var explainBatch = () => session.Provider.QueryStats.StoredPlanAsync(session, batchDetail.Data!.Plans.Single().PlanRef, CancellationToken.None);
        await explainBatch.Should().ThrowAsync<ArgumentException>().WithMessage(Safety.DbaStatementGuard.MoreThanOneMessage);

        var gone = () => session.Provider.QueryStats.QueryDetailAsync(session,
            new DbaQueryDetailRequest(QueryRef.Make(QueryRef.Recorded, "", "fp-none")), CancellationToken.None);
        (await gone.Should().ThrowAsync<Exception>()).Which.Message.Should().Be(QueryRef.GoneMessage);
    }
}
