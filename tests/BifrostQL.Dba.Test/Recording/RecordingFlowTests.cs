using System.Globalization;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Recording;
using BifrostQL.Dba.Session;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Xunit;

namespace BifrostQL.Dba.Test.Recording;

/// <summary>
/// What slice D adds on top of the registry: every captured statement carries its fingerprint
/// and (for bifrostui's own sources) the recording's database; a server event and the own event
/// that sent it point at each other's seq; the api observer reports BifrostQL's SQL with its
/// GraphQL path; and the workload source groups a recording into statement families, counting a
/// correlated pair once.
/// </summary>
public sealed class RecordingFlowTests
{
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.Parse("2026-12-09T10:00:00Z", CultureInfo.InvariantCulture));
    private readonly object _connection = new();

    private DbaRecorderRegistry Registry() => new(new DbaRecorderRegistryOptions { TickInterval = TimeSpan.FromHours(1) }, _clock);

    private DbaSession Session(DbaRecorderRegistry registry, IDbaRecorderFactory recorders, string connectionString = "Data Source=:memory:")
    {
        var provider = DbaProviders.For(BifrostDbProvider.Sqlite) with { Recorders = recorders };
        var caps = DbaCapabilities.Unprobed(BifrostDbProvider.Sqlite) with { ServerCapture = DbaFlag.Ok() };
        return new DbaSession(provider, connectionString, caps, _connection, 30,
            new DbaSessionServices(new Plans.DbaPlanSource(), new DbaWorkloadSource(registry)), null);
    }

    private sealed class SinkRecorder : IDbaRecorder
    {
        public IDbaRecordingSink? Sink { get; private set; }
        public string? ServerSessionName => null;
        public Task<DbaSection<object>> StartAsync(IDbaRecordingSink sink, CancellationToken ct)
        {
            Sink = sink;
            return Task.FromResult(DbaFlag.Ok());
        }
        public Task<DbaRecorderCleanup> StopAsync(CancellationToken ct) => Task.FromResult(new DbaRecorderCleanup(DbaCleanupOutcome.NothingToDrop, null));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Factory(IDbaRecorder recorder) : IDbaRecorderFactory
    {
        public DbaSection<object> Availability(DbaSession session) => DbaFlag.Ok();
        public IDbaRecorder? Create(DbaSession session, DbaRecordingStartRequest request, string recordingId) => recorder;
        public Task<DbaSweepResult> SweepAsync(DbaSession session, IReadOnlyCollection<string> owned, CancellationToken ct) => Task.FromResult(DbaSweepResult.None);
    }

    private static DbaRecordingStartRequest Request() => new(0, false, true, true, 250);

    [Fact]
    public async Task A_server_event_points_at_the_api_event_that_sent_it_and_both_carry_one_fingerprint()
    {
        var recorder = new SinkRecorder();
        await using var registry = Registry();
        var started = await registry.StartAsync(Session(registry, new Factory(recorder)), Request(), CancellationToken.None);

        registry.Report(new DbaWorkloadEvent("api", "SELECT id FROM orders WHERE customer_id = @p0", TimeSpan.FromMilliseconds(4), 3, GraphQlPath: "orders"));
        registry.Report(new DbaWorkloadEvent("console", "SELECT 1", TimeSpan.FromMilliseconds(1), 1));
        _clock.Advance(TimeSpan.FromMilliseconds(800));
        recorder.Sink!.Add(new DbaCapturedStatement(0, _clock.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            "server", 3900, "SELECT id FROM orders WHERE customer_id = 11", false, LogicalReads: 12, Database: "main"));
        recorder.Sink!.Add(new DbaCapturedStatement(0, _clock.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            "server", 100, "SELECT name FROM customers", false, Database: "main"));

        var poll = registry.Poll(started.RecordingId, 0, 100);
        poll.Events.Select(e => (e.Seq, e.Source, e.CorrelatedSeq)).Should().Equal(
            (1L, "api", (long?)null), (2L, "console", (long?)null), (3L, "server", (long?)1), (4L, "server", (long?)null));
        poll.Events[0].Fingerprint.Should().Be(poll.Events[2].Fingerprint).And.Be(DbaFingerprint.Of("SELECT id FROM orders WHERE customer_id = ?"));
        poll.Events[0].Database.Should().Be("main", "own statements run in the recording's database");
        poll.Events[0].GraphQlPath.Should().Be("orders");
    }

    [Fact]
    public async Task The_fingerprint_covers_the_whole_text_even_when_the_cap_cuts_it()
    {
        await using var registry = new DbaRecorderRegistry(new DbaRecorderRegistryOptions { TickInterval = TimeSpan.FromHours(1), MaxTextBytes = 16 }, _clock);
        var started = await registry.StartAsync(Session(registry, new Factory(new SinkRecorder())), Request(), CancellationToken.None);
        const string sql = "SELECT a, b, c, d, e FROM wide_table WHERE id = @p0";
        registry.Report(new DbaWorkloadEvent("console", sql, TimeSpan.FromMilliseconds(1), 1));
        var e = registry.Poll(started.RecordingId, 0, 10).Events.Single();
        e.TextTruncated.Should().BeTrue();
        e.Fingerprint.Should().Be(DbaFingerprint.Of(sql));
    }

    [Fact]
    public async Task The_observer_reports_BifrostQLs_sql_with_its_path_only_after_execute_and_only_while_recording()
    {
        var sink = Substitute.For<IDbaWorkloadSink>();
        var observer = new DbaRecordingObserver(sink);
        observer.Phases.Should().Equal(QueryPhase.AfterExecute);
        var table = Substitute.For<IDbTable>();
        table.DbName.Returns("orders");
        var context = new QueryObserverContext
        {
            Table = table,
            Model = Substitute.For<IDbModel>(),
            UserContext = new Dictionary<string, object?>(),
            QueryType = QueryType.Standard,
            Path = "orders",
            Sql = "SELECT [id] FROM [orders]",
            RowCount = 5,
            Duration = TimeSpan.FromMilliseconds(12),
        };

        sink.IsRecording.Returns(false);
        await observer.OnQueryPhaseAsync(QueryPhase.AfterExecute, context);
        sink.DidNotReceiveWithAnyArgs().Report(default!);

        sink.IsRecording.Returns(true);
        await observer.OnQueryPhaseAsync(QueryPhase.BeforeExecute, context);
        sink.DidNotReceiveWithAnyArgs().Report(default!);

        await observer.OnQueryPhaseAsync(QueryPhase.AfterExecute, context);
        sink.Received(1).Report(Arg.Is<DbaWorkloadEvent>(e =>
            e.Source == "api" && e.Sql == "SELECT [id] FROM [orders]" && e.Rows == 5
            && e.Duration == TimeSpan.FromMilliseconds(12) && e.GraphQlPath == "orders" && e.Table == "orders"));
    }

    [Fact]
    public void A_recording_groups_into_families_and_a_correlated_pair_counts_once()
    {
        var events = new[]
        {
            new DbaCapturedStatement(1, "t", "api", 4000, "SELECT id FROM orders WHERE customer_id = @p0", false, Fingerprint: DbaFingerprint.Of("SELECT id FROM orders WHERE customer_id = ?")),
            new DbaCapturedStatement(2, "t", "server", 3500, "exec sp_executesql N'SELECT id FROM orders WHERE customer_id = @p0',N'@p0 int',@p0=4", false,
                LogicalReads: 12, Database: "shop", Fingerprint: DbaFingerprint.Of("SELECT id FROM orders WHERE customer_id = ?"), CorrelatedSeq: 1),
            new DbaCapturedStatement(3, "t", "api", 5000, "SELECT id FROM orders WHERE customer_id = @p0", false, Fingerprint: DbaFingerprint.Of("SELECT id FROM orders WHERE customer_id = ?")),
            new DbaCapturedStatement(4, "t", "console", 90_000, "SELECT * FROM order_lines", false),
            new DbaCapturedStatement(5, "t", "console", 1, "SELECT broken", false, Error: WorkloadReport.Failed),
        };
        var aggregates = new[] { new DbaAggregateDelta("t", DbaFingerprint.Of("SELECT * FROM order_lines"), "SELECT * FROM order_lines", 7, 50_000) };
        var recording = new DbaRecordingPollResponse(events, aggregates, 5, DbaRecordingState.Stopped, DbaStopReason.User, 0, []);

        var families = DbaWorkloadSource.Group(recording);

        families.Should().HaveCount(2, "the failed statement is not workload");
        families[0].Text.Should().Be("SELECT * FROM order_lines");
        families[0].Executions.Should().Be(7, "the exact aggregate count beats the one sampled event");
        families[0].TotalDurationUs.Should().Be(90_000);
        var orders = families[1];
        orders.Executions.Should().Be(2, "seq 1 and its server half are one execution; seq 3 is another");
        orders.TotalDurationUs.Should().Be(8500);
        orders.LogicalReads.Should().Be(12);
        orders.Database.Should().Be("shop");
        orders.Text.Should().Be("SELECT id FROM orders WHERE customer_id = @p0", "the server's sp_executesql text is unwrapped");
    }

    [Fact]
    public async Task The_workload_of_a_recording_is_readable_only_from_its_own_connection()
    {
        await using var registry = Registry();
        var session = Session(registry, new Factory(new SinkRecorder()));
        var started = await registry.StartAsync(session, Request(), CancellationToken.None);
        registry.Report(new DbaWorkloadEvent("console", "SELECT 1", TimeSpan.FromMilliseconds(1), 1));

        var ok = await session.Workload.GetWorkloadAsync(session, started.RecordingId, false, CancellationToken.None);
        ok.Data.Should().ContainSingle().Which.Executions.Should().Be(1);

        var other = () => registry.Snapshot(started.RecordingId, new object());
        other.Should().Throw<Exception>().WithMessage(DbaRecorderRegistry.UnknownRecordingMessage);

        var none = await session.Workload.GetWorkloadAsync(session, null, false, CancellationToken.None);
        none.Status.Should().Be(DbaStatus.Unavailable);
        none.Unavailable!.Sentence.Should().Be(DbaWorkloadSource.NoInputSentence);
    }
}
