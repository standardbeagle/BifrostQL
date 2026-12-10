using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Recording;
using BifrostQL.Dba.Session;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.Recording;

/// <summary>
/// The stop path of the shared polling loop: a poll stuck on a slow server (one that does not
/// answer its cancellation) must not spend the whole stop budget, or the teardown that drops the
/// server-side capture (an Extended Events session, MySQL's full history) never runs.
/// </summary>
public sealed class PollingRecorderTests
{
    private static DbaSession Session()
    {
        var provider = DbaProviders.For(BifrostDbProvider.Sqlite);
        var caps = DbaCapabilities.Unprobed(BifrostDbProvider.Sqlite) with { ServerCapture = DbaFlag.Ok() };
        return new DbaSession(provider, "Data Source=:memory:", caps, new object(), 30,
            new DbaSessionServices(new Plans.DbaPlanSource(), new DbaWorkloadSource(new DbaRecorderRegistry())), null);
    }

    /// <summary>A recorder whose poll ignores cancellation until <see cref="Release"/>, as a server that is slow to answer one.</summary>
    private sealed class StuckPollRecorder(DbaSession session)
        : PollingRecorder(session, new DbaRecordingStartRequest(0, false, true, true, 50), "0123456789abcdef")
    {
        public readonly TaskCompletionSource Polling = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Teardowns;

        protected override TimeSpan Interval => TimeSpan.FromMilliseconds(10);

        protected override Task<DbaSection<object>> SetupAsync(IDbaRecordingSink sink, CancellationToken ct) => Task.FromResult(DbaFlag.Ok());

        protected override async Task PollAsync(IDbaRecordingSink sink, CancellationToken ct)
        {
            Polling.TrySetResult();
            await Release.Task;
        }

        protected override Task<DbaRecorderCleanup> TeardownAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Teardowns);
            return Task.FromResult(new DbaRecorderCleanup(DbaCleanupOutcome.Dropped, null));
        }
    }

    private sealed class NullSink : IDbaRecordingSink
    {
        public void Add(DbaCapturedStatement statement) { }
        public void AddAggregate(DbaAggregateDelta delta) { }
        public void Warn(DbaUnavailable warning) { }
    }

    [Fact]
    public async Task A_poll_stuck_past_the_stop_budget_still_lets_the_teardown_drop_the_capture()
    {
        await using var recorder = new StuckPollRecorder(Session());
        await recorder.StartAsync(new NullSink(), CancellationToken.None);
        await recorder.Polling.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // The registry's stop budget; the stuck poll outlives it.
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var cleanup = await recorder.StopAsync(budget.Token);

            cleanup.Outcome.Should().Be(DbaCleanupOutcome.Dropped);
            recorder.Teardowns.Should().Be(1, "the teardown runs while the stuck poll is still in flight");
            budget.IsCancellationRequested.Should().BeFalse("the teardown ran inside the budget");
        }
        finally
        {
            recorder.Release.TrySetResult();
        }
    }
}
