using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Recording;
using BifrostQL.Dba.Session;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BifrostQL.Dba.Test;

/// <summary>
/// The recording registry's lifetime rules (spec 2e): a lease that expires without polls stops
/// the recording, the buffer drops its oldest events with a count, a connection change stops and
/// forgets everything, and every stop path cleans up on its own token, not the request's.
/// </summary>
public sealed class RecorderRegistryTests
{
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.Parse("2026-12-09T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    private readonly object _connection = new();

    private static DbaRecordingStartRequest Request(bool includeServer = false, int minDurationMs = 0, bool includeOwn = true) =>
        new(minDurationMs, false, includeServer, includeOwn, 250);

    private DbaRecorderRegistry Registry(DbaRecorderRegistryOptions? options = null) =>
        new(options ?? new DbaRecorderRegistryOptions { TickInterval = TimeSpan.FromHours(1) }, _clock);

    /// <summary>A session whose provider's recorder factory is <paramref name="recorders"/>.</summary>
    private DbaSession Session(DbaRecorderRegistry registry, IDbaRecorderFactory? recorders = null, object? key = null, DbaCapabilities? capabilities = null)
    {
        var sqlite = DbaProviders.For(BifrostDbProvider.Sqlite);
        var provider = recorders is null ? sqlite : sqlite with { Recorders = recorders };
        var caps = capabilities ?? DbaCapabilities.Unprobed(BifrostDbProvider.Sqlite) with { ServerCapture = DbaFlag.Ok() };
        return new DbaSession(provider, "Data Source=:memory:", caps, key ?? _connection, 30,
            new DbaSessionServices(new Plans.DbaPlanSource(), new DbaWorkloadSource(registry)), null);
    }

    private static DbaWorkloadEvent Console(string sql, int ms = 5) => new("console", sql, TimeSpan.FromMilliseconds(ms), 1);

    [Fact]
    public async Task Own_statements_are_captured_only_while_a_recording_runs()
    {
        await using var registry = Registry();
        registry.Report(Console("SELECT 0"));
        registry.IsRecording.Should().BeFalse();

        var started = await registry.StartAsync(Session(registry), Request(), CancellationToken.None);
        registry.IsRecording.Should().BeTrue();
        registry.Report(Console("SELECT 1"));
        registry.Report(Console("SELECT 2"));

        var poll = registry.Poll(started.RecordingId, 0, 100);
        poll.Events.Select(e => e.Text).Should().Equal("SELECT 1", "SELECT 2");
        poll.Events.Select(e => e.Seq).Should().Equal(1, 2);
        poll.Events.Should().AllSatisfy(e => e.Source.Should().Be("console"));
        poll.NextSeq.Should().Be(2);
        registry.Poll(started.RecordingId, poll.NextSeq, 100).Events.Should().BeEmpty("the cursor moves past what was read");
    }

    [Fact]
    public async Task A_second_recording_on_the_same_connection_is_refused()
    {
        await using var registry = Registry();
        await registry.StartAsync(Session(registry), Request(), CancellationToken.None);
        var second = () => registry.StartAsync(Session(registry), Request(), CancellationToken.None);
        await second.Should().ThrowAsync<ArgumentException>().WithMessage(DbaRecorderRegistry.AlreadyRunningMessage);
    }

    [Fact]
    public async Task On_SQLite_a_recording_without_own_statements_is_refused_with_the_reason()
    {
        await using var registry = Registry();
        // The real SQLite probe: it reports that server capture does not apply.
        var probed = await new BifrostQL.Dba.Probe.SqliteProbe().ProbeAsync(Session(registry), CancellationToken.None);
        probed.ServerCapture.Status.Should().Be(DbaStatus.Unavailable);
        var sqlite = Session(registry, capabilities: probed);

        var empty = () => registry.StartAsync(sqlite, Request(includeServer: true, includeOwn: false), CancellationToken.None);
        (await empty.Should().ThrowAsync<ArgumentException>())
            .Which.Message.Should().Be($"{DbaRecorderRegistry.NothingToRecordMessage} {probed.ServerCapture.Unavailable!.Sentence} Turn on bifrostui's own statements.");
        registry.IsRecording.Should().BeFalse("nothing was registered");

        // Control: the same session with own statements on starts, and records the console.
        var started = await registry.StartAsync(sqlite, Request(includeServer: true, includeOwn: true), CancellationToken.None);
        registry.Report(Console("SELECT 1"));
        registry.Poll(started.RecordingId, 0, 10).Events.Should().ContainSingle();
    }

    [Fact]
    public async Task With_neither_source_a_recording_is_refused_on_any_engine()
    {
        await using var registry = Registry();
        var recorder = new FakeRecorder();
        var session = Session(registry, new FakeFactory(recorder));

        var empty = () => registry.StartAsync(session, Request(includeServer: false, includeOwn: false), CancellationToken.None);
        (await empty.Should().ThrowAsync<ArgumentException>())
            .Which.Message.Should().StartWith(DbaRecorderRegistry.NothingToRecordMessage).And.Contain("server capture is off");

        // Control: server capture alone is enough where the engine has it.
        var started = await registry.StartAsync(session, Request(includeServer: true, includeOwn: false), CancellationToken.None);
        registry.Poll(started.RecordingId, 0, 10).State.Should().Be(DbaRecordingState.Running);
        registry.Report(Console("SELECT 1"));
        registry.Poll(started.RecordingId, 0, 10).Events.Should().BeEmpty("own statements were not asked for");
    }

    [Fact]
    public async Task A_lease_without_polls_stops_the_recording_and_cleans_up_the_server_side()
    {
        var recorder = new FakeRecorder();
        await using var registry = Registry(new DbaRecorderRegistryOptions { Lease = TimeSpan.FromSeconds(30), TickInterval = TimeSpan.FromHours(1) });
        var started = await registry.StartAsync(Session(registry, new FakeFactory(recorder)), Request(includeServer: true), CancellationToken.None);

        _clock.Advance(TimeSpan.FromSeconds(29));
        await registry.TickAsync();
        registry.Poll(started.RecordingId, 0, 10).State.Should().Be(DbaRecordingState.Running, "a poll inside the lease renews it");

        _clock.Advance(TimeSpan.FromSeconds(29));
        await registry.TickAsync();
        registry.Poll(started.RecordingId, 0, 10).State.Should().Be(DbaRecordingState.Running);

        _clock.Advance(TimeSpan.FromSeconds(30));
        await registry.TickAsync();
        var poll = registry.Poll(started.RecordingId, 0, 10);
        poll.State.Should().Be(DbaRecordingState.Stopped);
        poll.StopReason.Should().Be(DbaStopReason.Lease);
        recorder.Stops.Should().Be(1);
        registry.IsRecording.Should().BeFalse();
    }

    [Fact]
    public async Task The_hard_cap_stops_a_recording_that_is_still_polled()
    {
        await using var registry = Registry(new DbaRecorderRegistryOptions { MaxDuration = TimeSpan.FromMinutes(60), TickInterval = TimeSpan.FromHours(1) });
        var started = await registry.StartAsync(Session(registry), Request(), CancellationToken.None);
        for (var i = 0; i < 61; i++)
        {
            _clock.Advance(TimeSpan.FromMinutes(1));
            registry.Poll(started.RecordingId, 0, 1);
            await registry.TickAsync();
        }
        registry.Poll(started.RecordingId, 0, 1).StopReason.Should().Be(DbaStopReason.MaxDuration);
    }

    [Fact]
    public async Task The_event_cap_drops_the_oldest_with_a_count()
    {
        await using var registry = Registry(new DbaRecorderRegistryOptions { MaxEvents = 3, TickInterval = TimeSpan.FromHours(1) });
        var started = await registry.StartAsync(Session(registry), Request(), CancellationToken.None);
        for (var i = 1; i <= 5; i++)
            registry.Report(Console($"SELECT {i}"));

        var poll = registry.Poll(started.RecordingId, 0, 100);
        poll.Events.Select(e => e.Text).Should().Equal("SELECT 3", "SELECT 4", "SELECT 5");
        poll.Dropped.Should().Be(2);
    }

    [Fact]
    public async Task The_byte_cap_binds_on_its_own()
    {
        await using var registry = Registry(new DbaRecorderRegistryOptions { MaxEvents = 1000, MaxBytes = 3_000, TickInterval = TimeSpan.FromHours(1) });
        var started = await registry.StartAsync(Session(registry), Request(), CancellationToken.None);
        for (var i = 0; i < 5; i++)
            registry.Report(Console(new string('x', 500) + i));

        var poll = registry.Poll(started.RecordingId, 0, 100);
        poll.Dropped.Should().BeGreaterThan(0);
        poll.Events.Should().HaveCountLessThan(5).And.Contain(e => e.Text.EndsWith('4'));
    }

    [Fact]
    public async Task Long_text_is_capped_and_marked()
    {
        await using var registry = Registry(new DbaRecorderRegistryOptions { MaxTextBytes = 100, TickInterval = TimeSpan.FromHours(1) });
        var started = await registry.StartAsync(Session(registry), Request(), CancellationToken.None);
        registry.Report(Console(new string('é', 200)));
        registry.Report(Console("SELECT short"));

        var events = registry.Poll(started.RecordingId, 0, 10).Events;
        System.Text.Encoding.UTF8.GetByteCount(events[0].Text).Should().BeLessThanOrEqualTo(100);
        events[0].TextTruncated.Should().BeTrue();
        events[1].TextTruncated.Should().BeFalse();
    }

    [Fact]
    public async Task The_minimum_duration_filters_own_statements()
    {
        await using var registry = Registry();
        var started = await registry.StartAsync(Session(registry), Request(minDurationMs: 10), CancellationToken.None);
        registry.Report(Console("SELECT fast", ms: 2));
        registry.Report(Console("SELECT slow", ms: 20));
        registry.Poll(started.RecordingId, 0, 10).Events.Select(e => e.Text).Should().Equal("SELECT slow");
    }

    [Fact]
    public async Task A_connection_change_stops_everything_and_forgets_the_captured_text()
    {
        var recorder = new FakeRecorder();
        await using var registry = Registry();
        var started = await registry.StartAsync(Session(registry, new FakeFactory(recorder)), Request(includeServer: true), CancellationToken.None);
        registry.Report(Console("SELECT secret"));

        await registry.StopAllAsync(DbaStopReason.ConnectionChanged);

        recorder.Stops.Should().Be(1);
        registry.IsRecording.Should().BeFalse();
        registry.List().Recordings.Should().BeEmpty();
        var poll = () => registry.Poll(started.RecordingId, 0, 10);
        poll.Should().Throw<BifrostExecutionError>().WithMessage(DbaRecorderRegistry.UnknownRecordingMessage);
    }

    [Fact]
    public async Task Cleanup_runs_on_its_own_token_after_the_request_was_cancelled()
    {
        var recorder = new FakeRecorder();
        await using var registry = Registry();
        using var request = new CancellationTokenSource();
        var started = await registry.StartAsync(Session(registry, new FakeFactory(recorder)), Request(includeServer: true), request.Token);
        await request.CancelAsync();

        var stopped = await registry.StopAsync(started.RecordingId);

        stopped.Cleanup.Should().Be(DbaCleanupOutcome.Dropped);
        recorder.StopToken.Should().NotBe(request.Token);
        recorder.StopToken.IsCancellationRequested.Should().BeFalse("the registry's own 5 s budget, not the cancelled request");
        recorder.StopToken.CanBeCanceled.Should().BeTrue("bounded by the stop budget");
    }

    [Fact]
    public async Task Shutdown_stops_running_recordings()
    {
        var recorder = new FakeRecorder();
        var registry = Registry();
        await registry.StartAsync(Session(registry, new FakeFactory(recorder)), Request(includeServer: true), CancellationToken.None);
        await registry.DisposeAsync();
        recorder.Stops.Should().Be(1);
        recorder.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task A_stopped_recording_is_readable_until_retention_then_forgotten()
    {
        await using var registry = Registry(new DbaRecorderRegistryOptions { Retention = TimeSpan.FromMinutes(10), TickInterval = TimeSpan.FromHours(1) });
        var started = await registry.StartAsync(Session(registry), Request(), CancellationToken.None);
        registry.Report(Console("SELECT kept"));
        await registry.StopAsync(started.RecordingId);
        registry.Report(Console("SELECT after-stop"));

        _clock.Advance(TimeSpan.FromMinutes(9));
        await registry.TickAsync();
        registry.Poll(started.RecordingId, 0, 10).Events.Select(e => e.Text).Should().Equal("SELECT kept");

        _clock.Advance(TimeSpan.FromMinutes(1));
        await registry.TickAsync();
        var gone = () => registry.Poll(started.RecordingId, 0, 10);
        gone.Should().Throw<BifrostExecutionError>();
    }

    [Fact]
    public async Task The_unknown_recording_answer_names_no_id()
    {
        await using var registry = Registry();
        var act = () => registry.Poll("deadbeef<script>", 0, 1);
        act.Should().Throw<BifrostExecutionError>().Which.Message.Should().NotContain("deadbeef");
    }

    private sealed class FakeFactory(IDbaRecorder recorder) : IDbaRecorderFactory
    {
        public DbaSection<object> Availability(DbaSession session) => DbaFlag.Ok();
        public IDbaRecorder? Create(DbaSession session, DbaRecordingStartRequest request, string recordingId) => recorder;
        public Task<DbaSweepResult> SweepAsync(DbaSession session, IReadOnlyCollection<string> ownedServerSessions, CancellationToken ct) =>
            Task.FromResult(DbaSweepResult.None);
    }

    private sealed class FakeRecorder : IDbaRecorder
    {
        public int Stops;
        public bool Disposed;
        public CancellationToken StopToken;
        public string? ServerSessionName => "bifrostui_rec_test";
        public Task<DbaSection<object>> StartAsync(IDbaRecordingSink sink, CancellationToken ct) => Task.FromResult(DbaFlag.Ok());

        public Task<DbaRecorderCleanup> StopAsync(CancellationToken ct)
        {
            Stops++;
            StopToken = ct;
            return Task.FromResult(new DbaRecorderCleanup(DbaCleanupOutcome.Dropped, null));
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
