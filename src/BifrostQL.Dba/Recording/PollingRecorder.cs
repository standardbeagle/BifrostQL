using System.Data.Common;
using System.Globalization;
using BifrostQL.Core.Resolvers;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;
using BifrostQL.Server.Logging;

namespace BifrostQL.Dba.Recording;

/// <summary>
/// The loop every server recorder shares: <see cref="SetupAsync"/> once (create the capture,
/// prime cursors), then <see cref="PollAsync"/> every <see cref="Interval"/> on one dedicated
/// connection until stopped, then <see cref="TeardownAsync"/> (drop what was created). A poll
/// failure is a warning on the recording, not a crash: after <see cref="MaxConsecutiveFailures"/>
/// in a row the loop gives up and says so. Captured text is never logged.
/// </summary>
public abstract class PollingRecorder : IDbaRecorder
{
    public const int MaxConsecutiveFailures = 5;
    public const string GaveUpSentence = "Server capture stopped after repeated errors; bifrostui's own statements are still recorded.";

    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;
    private DbConnection? _connection;
    private int _disposed;

    protected PollingRecorder(DbaSession session, DbaRecordingStartRequest request, string recordingId)
    {
        Session = session;
        Request = request;
        RecordingId = recordingId;
    }

    protected DbaSession Session { get; }
    protected DbaRecordingStartRequest Request { get; }
    protected string RecordingId { get; }

    /// <summary>The recorder's own connection (opened by <see cref="StartAsync"/>, stamped <c>bifrostui-dba</c>).</summary>
    protected DbConnection Connection => _connection ?? throw new InvalidOperationException("The recorder is not started.");

    /// <summary>Delay between the end of one poll and the start of the next.</summary>
    protected abstract TimeSpan Interval { get; }

    public virtual string? ServerSessionName => null;

    /// <summary>Lowest duration a server event must have to be kept, in microseconds.</summary>
    protected long MinDurationUs => Request.MinDurationMs * 1000L;

    public async Task<DbaSection<object>> StartAsync(IDbaRecordingSink sink, CancellationToken ct)
    {
        _connection = await Session.OpenAsync(ct);
        var availability = await SetupAsync(sink, ct);
        if (availability.Status == DbaStatus.Unavailable)
            return availability;
        _loop = Task.Run(() => RunAsync(sink, _stop.Token), CancellationToken.None);
        return availability;
    }

    /// <summary>
    /// Longest <see cref="StopAsync"/> waits for an in-flight poll to end before tearing down. The
    /// teardown opens its own connection, so it never needs the loop gone; a poll stuck on a slow
    /// server must not spend the whole stop budget and leave the server-side capture behind.
    /// </summary>
    public static readonly TimeSpan LoopStopGrace = TimeSpan.FromSeconds(1);

    public async Task<DbaRecorderCleanup> StopAsync(CancellationToken ct)
    {
        await _stop.CancelAsync();
        if (_loop is not null)
        {
            try { await _loop.WaitAsync(LoopStopGrace, ct); }
            catch (TimeoutException) { /* a slow poll: tear down beside it */ }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* the loop's own cancellation */ }
        }
        return await TeardownAsync(ct);
    }

    /// <summary>Creates the server-side capture and primes cursors. Permission refusals come back as data.</summary>
    protected abstract Task<DbaSection<object>> SetupAsync(IDbaRecordingSink sink, CancellationToken ct);

    /// <summary>One read of what the server captured since the last one.</summary>
    protected abstract Task PollAsync(IDbaRecordingSink sink, CancellationToken ct);

    /// <summary>Removes the server-side capture (on the registry's short token).</summary>
    protected virtual Task<DbaRecorderCleanup> TeardownAsync(CancellationToken ct) =>
        Task.FromResult(new DbaRecorderCleanup(DbaCleanupOutcome.NothingToDrop, null));

    /// <summary>Last use of the recorder's connection before it goes back to the pool (the loop has ended).</summary>
    protected virtual Task BeforeCloseAsync(DbConnection connection) => Task.CompletedTask;

    private async Task RunAsync(IDbaRecordingSink sink, CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await PollAsync(sink, ct);
                failures = 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                failures++;
                if (DbaErrorClassifier.TryUnavailable(ex, Session.Engine, DbaFeatures.Recording, out var why))
                    sink.Warn(why);
                else
                    BifrostErrorSink.Handled(nameof(PollingRecorder),
                        $"dba-recording {LogText.Escape(RecordingId)}: a server poll failed ({failures} in a row).", ex);
                if (failures >= MaxConsecutiveFailures)
                {
                    sink.Warn(new DbaUnavailable(DbaReasonCode.FeatureOff, GaveUpSentence, null, DbaFeatures.Recording));
                    return;
                }
                await ReopenAsync(ct);
            }
            try { await Task.Delay(Interval, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>A failed poll may have broken the connection: open a fresh one for the next.</summary>
    private async Task ReopenAsync(CancellationToken ct)
    {
        try
        {
            if (_connection is { State: System.Data.ConnectionState.Open })
                return;
            if (_connection is not null)
                await _connection.DisposeAsync();
            _connection = await Session.OpenAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            BifrostErrorSink.Handled(nameof(PollingRecorder), $"dba-recording {LogText.Escape(RecordingId)}: reconnect failed.", ex);
        }
    }

    /// <summary>A command on the recorder's connection with this session's timeout.</summary>
    protected DbCommand Command(string sql) => Session.Command(Connection, sql);

    protected static string Iso(DateTimeOffset at) => at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    public virtual async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        await _stop.CancelAsync();
        if (_loop is not null)
        {
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException) { }
        }
        if (_connection is not null)
        {
            if ((_loop is null || _loop.IsCompleted) && _connection.State == System.Data.ConnectionState.Open)
            {
                try { await BeforeCloseAsync(_connection); }
                catch (Exception ex) when (ex is DbException or InvalidOperationException)
                {
                    BifrostErrorSink.Handled(nameof(PollingRecorder), $"dba-recording {LogText.Escape(RecordingId)}: closing the connection's state failed.", ex);
                }
            }
            await _connection.DisposeAsync();
        }
        _stop.Dispose();
        GC.SuppressFinalize(this);
    }
}
