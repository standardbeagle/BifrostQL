using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BifrostQL.Core.Resolvers;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;
using BifrostQL.Server.Logging;

namespace BifrostQL.Dba.Recording;

/// <summary>Limits of <see cref="DbaRecorderRegistry"/> (spec 2e). Tests shorten them.</summary>
public sealed class DbaRecorderRegistryOptions
{
    /// <summary>A running recording that nobody polls for this long is stopped (<see cref="DbaStopReason.Lease"/>).</summary>
    public TimeSpan Lease { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Hard cap on a recording's length (<see cref="DbaStopReason.MaxDuration"/>).</summary>
    public TimeSpan MaxDuration { get; init; } = TimeSpan.FromMinutes(60);

    /// <summary>Most events (statements + aggregate deltas) held per recording; the oldest drop past it.</summary>
    public int MaxEvents { get; init; } = 50_000;

    /// <summary>Most bytes held per recording (estimated); the oldest drop past it.</summary>
    public long MaxBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>Longest statement text kept, in UTF-8 bytes; longer text is cut and marked <c>textTruncated</c>.</summary>
    public int MaxTextBytes { get; init; } = 64 * 1024;

    /// <summary>How long a stopped recording stays readable before its captured text is cleared.</summary>
    public TimeSpan Retention { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Budget of each stop path's cleanup, on its own token (never the request's).</summary>
    public TimeSpan StopBudget { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How often the lease, max-duration and retention checks run.</summary>
    public TimeSpan TickInterval { get; init; } = TimeSpan.FromSeconds(1);
}

/// <summary>
/// Owns every live recording (spec 2e): one per connection, a bounded buffer (50,000 events or
/// 64 MiB, the oldest dropped with a count), a poll lease, and every stop path: an explicit stop,
/// lease expiry, the 60-minute cap, a connection change (<see cref="StopAllAsync"/> from the
/// activation callback) and shutdown (<see cref="DisposeAsync"/> / the host's stopping hook).
/// Each stop path cleans up on its own short token, so a cancelled request never strands a server
/// session. Engine recorders (slice D) write into it through <see cref="IDbaRecordingSink"/>;
/// bifrostui's own statements arrive through <see cref="IDbaWorkloadSink"/>.
/// Captured text is never logged: log lines carry ids (escaped) and counts only.
/// </summary>
public sealed class DbaRecorderRegistry : IDbaWorkloadSink, IAsyncDisposable
{
    public const string AlreadyRunningMessage = "A recording is already running on this connection. Stop it first.";
    public const string UnknownRecordingMessage = "This recording no longer exists. Start a new one.";
    /// <summary>The start of the refusal of a recording that could capture nothing.</summary>
    public const string NothingToRecordMessage = "This recording would capture nothing:";
    public const int MaxWarnings = 20;

    private readonly DbaRecorderRegistryOptions _options;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Recording> _recordings = new(StringComparer.Ordinal);
    private readonly ITimer _timer;
    private int _running;
    private bool _disposed;

    public DbaRecorderRegistry(DbaRecorderRegistryOptions? options = null, TimeProvider? clock = null)
    {
        _options = options ?? new DbaRecorderRegistryOptions();
        _clock = clock ?? TimeProvider.System;
        _timer = _clock.CreateTimer(_ => _ = TickAsync(), null, _options.TickInterval, _options.TickInterval);
    }

    public DbaRecorderRegistryOptions Options => _options;

    /// <inheritdoc />
    public bool IsRecording => Volatile.Read(ref _running) > 0;

    /// <summary>Server-side session names of running recordings (the capability sweep must not drop them).</summary>
    public IReadOnlyCollection<string> OwnedServerSessions()
    {
        lock (_gate)
            return _recordings.Values
                .Where(r => r.State == DbaRecordingState.Running && r.Recorder?.ServerSessionName is not null)
                .Select(r => r.Recorder!.ServerSessionName!)
                .ToArray();
    }

    /// <summary>
    /// Starts a recording on <paramref name="session"/>'s connection. A second start while one
    /// runs is refused. Server capture starts when requested and available; its refusal (a
    /// missing permission) comes back as the response's <c>serverCapture</c> section and the
    /// recording still runs with bifrostui's own sources.
    /// </summary>
    public async Task<DbaRecordingStartResponse> StartAsync(DbaSession session, DbaRecordingStartRequest request, CancellationToken ct)
    {
        // Without bifrostui's own statements, only server capture can fill it. Refuse a recording
        // that would sit empty and later read as "no workload".
        if (!request.IncludeOwn && NoServerCapture(session, request) is { } nothing)
            throw new ArgumentException($"{NothingToRecordMessage} {nothing} Turn on bifrostui's own statements.");

        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        var recording = new Recording(this, id, session.ConnectionKey, _clock.GetUtcNow(), request,
            session.Engine, DbaSessionDatabase.Of(session));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_recordings.Values.Any(r => r.State == DbaRecordingState.Running && ReferenceEquals(r.ConnectionKey, session.ConnectionKey)))
                throw new ArgumentException(AlreadyRunningMessage);
            _recordings[id] = recording;
            Interlocked.Increment(ref _running);
        }

        DbaSection<object> serverCapture;
        if (!request.IncludeServer)
        {
            serverCapture = DbaFlag.Missing(DbaUnavailable.NotApplicable(DbaFeatures.Recording, "Server capture was not requested."));
        }
        else
        {
            var probed = session.Capabilities.ServerCapture;
            serverCapture = probed.Status == DbaStatus.Unavailable ? probed : session.Provider.Recorders.Availability(session);
            if (serverCapture.Status != DbaStatus.Unavailable
                && session.Provider.Recorders.Create(session, request, id) is { } recorder)
            {
                recording.Recorder = recorder;
                try
                {
                    serverCapture = await recorder.StartAsync(recording, ct);
                }
                catch (Exception ex) when (DbaErrorClassifier.TryUnavailable(ex, session.Engine, DbaFeatures.Recording, out var why))
                {
                    serverCapture = DbaFlag.Missing(why);
                    await StopRecordingAsync(recording, DbaStopReason.Error, keepRunningInProcess: true);
                }
                catch
                {
                    await StopRecordingAsync(recording, DbaStopReason.Error);
                    throw;
                }
            }
        }
        return new DbaRecordingStartResponse(id, serverCapture, Iso(recording.StartedAt));
    }

    /// <summary>Why server capture cannot fill this recording, or null when it can.</summary>
    private static string? NoServerCapture(DbaSession session, DbaRecordingStartRequest request)
    {
        if (!request.IncludeServer)
            return "server capture is off.";
        var probed = session.Capabilities.ServerCapture;
        if (probed.Status == DbaStatus.Unavailable)
            return probed.Unavailable?.Sentence ?? "server capture is unavailable.";
        var available = session.Provider.Recorders.Availability(session);
        return available.Status == DbaStatus.Unavailable ? available.Unavailable?.Sentence ?? "server capture is unavailable." : null;
    }

    /// <summary>The events after <paramref name="afterSeq"/> (at most <paramref name="max"/>); renews the lease.</summary>
    public DbaRecordingPollResponse Poll(string recordingId, long afterSeq, int max)
    {
        var recording = Find(recordingId);
        return recording.Poll(afterSeq, max, _clock.GetUtcNow());
    }

    /// <summary>Stops a recording at the user's request and cleans up on the server.</summary>
    public async Task<DbaRecordingStopResponse> StopAsync(string recordingId)
    {
        var recording = Find(recordingId);
        var cleanup = await StopRecordingAsync(recording, DbaStopReason.User);
        return new DbaRecordingStopResponse(true, cleanup.Outcome, cleanup.Detail);
    }

    /// <summary>
    /// Everything a recording still holds (statements and aggregate deltas), without renewing its
    /// lease: the advisor's workload input (<see cref="DbaWorkloadSource"/>). Only the connection
    /// that recorded it may read it.
    /// </summary>
    public DbaRecordingPollResponse Snapshot(string recordingId, object connectionKey)
    {
        var recording = Find(recordingId);
        if (!ReferenceEquals(recording.ConnectionKey, connectionKey))
            throw BifrostErrorSink.LookupMiss(UnknownRecordingMessage,
                $"dba-recording: recording {LogText.Escape(recordingId)} belongs to another connection.", nameof(DbaRecorderRegistry));
        return recording.Snapshot();
    }

    public DbaRecordingListResponse List()
    {
        lock (_gate)
            return new DbaRecordingListResponse(_recordings.Values
                .OrderBy(r => r.StartedAt)
                .Select(r => new DbaRecordingSummary(r.Id, r.State, Iso(r.StartedAt), r.EventCount))
                .ToArray());
    }

    /// <summary>
    /// Stops every running recording within <see cref="DbaRecorderRegistryOptions.StopBudget"/>.
    /// A connection change also forgets every recording, so no captured text outlives the
    /// connection it came from.
    /// </summary>
    public async Task StopAllAsync(DbaStopReason reason)
    {
        Recording[] all;
        lock (_gate)
            all = _recordings.Values.ToArray();
        var stops = all.Where(r => r.State == DbaRecordingState.Running).Select(r => StopRecordingAsync(r, reason)).ToArray();
        try
        {
            await Task.WhenAll(stops).WaitAsync(_options.StopBudget);
        }
        catch (TimeoutException)
        {
            BifrostErrorSink.Handled(nameof(DbaRecorderRegistry), $"stop-all ({reason}) exceeded its {_options.StopBudget.TotalSeconds:0}s budget; cleanup continues in the background.");
        }
        if (reason is DbaStopReason.ConnectionChanged or DbaStopReason.Shutdown)
        {
            lock (_gate)
            {
                foreach (var r in all)
                {
                    _recordings.Remove(r.Id);
                    r.Clear();
                }
            }
        }
    }

    /// <summary>One check of every recording's lease, max duration and retention. The timer calls it each tick.</summary>
    internal async Task TickAsync()
    {
        var now = _clock.GetUtcNow();
        var due = new List<(Recording Recording, DbaStopReason Reason)>();
        lock (_gate)
        {
            foreach (var r in _recordings.Values.ToArray())
            {
                if (r.State == DbaRecordingState.Running)
                {
                    if (now - r.StartedAt >= _options.MaxDuration)
                        due.Add((r, DbaStopReason.MaxDuration));
                    else if (now - r.LastPoll >= _options.Lease)
                        due.Add((r, DbaStopReason.Lease));
                }
                else if (r.StoppedAt is { } stoppedAt && now - stoppedAt >= _options.Retention)
                {
                    _recordings.Remove(r.Id);
                    r.Clear();
                }
            }
        }
        try
        {
            await Task.WhenAll(due.Select(d => StopRecordingAsync(d.Recording, d.Reason)));
        }
        catch (Exception ex)
        {
            BifrostErrorSink.Handled(nameof(DbaRecorderRegistry), "a timed stop failed.", ex);
        }
    }

    /// <inheritdoc />
    public void Report(DbaWorkloadEvent statement)
    {
        if (!IsRecording)
            return;
        Recording[] running;
        lock (_gate)
            running = _recordings.Values.Where(r => r.State == DbaRecordingState.Running && r.Request.IncludeOwn).ToArray();
        var durationUs = (long)statement.Duration.TotalMicroseconds;
        foreach (var r in running)
        {
            if (durationUs < r.Request.MinDurationMs * 1000L)
                continue;
            r.Add(new DbaCapturedStatement(
                0, Iso(_clock.GetUtcNow()), statement.Source, durationUs, statement.Sql, false,
                Rows: statement.Rows, Database: r.Database, Error: statement.Error, GraphQlPath: statement.GraphQlPath));
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        await _timer.DisposeAsync();
        await StopAllAsync(DbaStopReason.Shutdown);
    }

    private Recording Find(string recordingId)
    {
        lock (_gate)
        {
            if (_recordings.TryGetValue(recordingId, out var recording))
                return recording;
        }
        throw BifrostErrorSink.LookupMiss(UnknownRecordingMessage,
            $"dba-recording: unknown recording id {LogText.Escape(recordingId)}.", nameof(DbaRecorderRegistry));
    }

    private async Task<DbaRecorderCleanup> StopRecordingAsync(Recording recording, DbaStopReason reason, bool keepRunningInProcess = false)
    {
        IDbaRecorder? recorder;
        lock (_gate)
        {
            if (keepRunningInProcess)
            {
                recorder = recording.Recorder;
                recording.Recorder = null;
            }
            else
            {
                if (recording.State != DbaRecordingState.Running)
                    return recording.Cleanup ?? new DbaRecorderCleanup(DbaCleanupOutcome.NothingToDrop, null);
                recording.MarkStopped(reason, _clock.GetUtcNow());
                Interlocked.Decrement(ref _running);
                recorder = recording.Recorder;
            }
        }
        if (recorder is null)
            return recording.Cleanup = new DbaRecorderCleanup(DbaCleanupOutcome.NothingToDrop, null);

        // Never the request's token: cleanup must run after a cancelled request (spec 3.6).
        using var budget = new CancellationTokenSource(_options.StopBudget);
        DbaRecorderCleanup cleanup;
        try
        {
            cleanup = await recorder.StopAsync(budget.Token);
        }
        catch (Exception ex)
        {
            BifrostErrorSink.ServerFault("Recording cleanup failed.",
                $"dba-recording {LogText.Escape(recording.Id)}: recorder cleanup failed ({reason}).", nameof(DbaRecorderRegistry), ex);
            cleanup = new DbaRecorderCleanup(DbaCleanupOutcome.Failed, "The server-side capture could not be removed; it is dropped on the next connection.");
        }
        finally
        {
            await recorder.DisposeAsync();
        }
        if (!keepRunningInProcess)
            recording.Cleanup = cleanup;
        return cleanup;
    }

    private static string Iso(DateTimeOffset at) => at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>One recording: its buffer, cursor and state. Every member is guarded by its own lock.</summary>
    private sealed class Recording : IDbaRecordingSink
    {
        private readonly DbaRecorderRegistry _owner;
        private readonly Lock _lock = new();
        private readonly LinkedList<Entry> _entries = new();
        private readonly List<DbaUnavailable> _warnings = [];
        private long _nextSeq;
        private long _bytes;
        private long _dropped;
        private long _total;

        private readonly record struct Entry(long Seq, DbaCapturedStatement? Statement, DbaAggregateDelta? Aggregate, long Bytes);

        private readonly WorkloadCorrelator _correlator;

        public Recording(DbaRecorderRegistry owner, string id, object connectionKey, DateTimeOffset startedAt, DbaRecordingStartRequest request,
            BifrostQL.Core.Model.BifrostDbProvider engine, string? database)
        {
            _owner = owner;
            _correlator = new WorkloadCorrelator(engine);
            Database = database;
            Id = id;
            ConnectionKey = connectionKey;
            StartedAt = startedAt;
            LastPoll = startedAt;
            Request = request;
        }

        public string Id { get; }
        public object ConnectionKey { get; }
        public DateTimeOffset StartedAt { get; }
        public DbaRecordingStartRequest Request { get; }

        /// <summary>The database the recording's connection is on: bifrostui's own statements run there.</summary>
        public string? Database { get; }
        public IDbaRecorder? Recorder { get; set; }
        public DbaRecorderCleanup? Cleanup { get; set; }
        public DbaRecordingState State { get; private set; } = DbaRecordingState.Running;
        public DbaStopReason? StopReason { get; private set; }
        public DateTimeOffset? StoppedAt { get; private set; }
        public DateTimeOffset LastPoll { get; private set; }

        public long EventCount
        {
            get { lock (_lock) return _total; }
        }

        public void MarkStopped(DbaStopReason reason, DateTimeOffset at)
        {
            lock (_lock)
            {
                State = DbaRecordingState.Stopped;
                StopReason = reason;
                StoppedAt = at;
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _entries.Clear();
                _warnings.Clear();
                _bytes = 0;
            }
        }

        public void Add(DbaCapturedStatement statement)
        {
            // Fingerprinted over the whole text, before the cap cuts it.
            var fingerprint = statement.Fingerprint ?? DbaFingerprint.Of(statement.Text);
            var (text, truncated) = Cap(statement.Text, _owner._options.MaxTextBytes);
            Append(statement with { Text = text, TextTruncated = statement.TextTruncated || truncated, Fingerprint = fingerprint }, null,
                256 + (long)text.Length * 2 + (statement.GraphQlPath?.Length ?? 0) * 2L);
        }

        public void AddAggregate(DbaAggregateDelta delta)
        {
            var (text, _) = Cap(delta.Text, _owner._options.MaxTextBytes);
            Append(null, delta with { Text = text }, 256 + (long)text.Length * 2);
        }

        public void Warn(DbaUnavailable warning)
        {
            lock (_lock)
            {
                if (_warnings.Count < MaxWarnings && !_warnings.Contains(warning))
                    _warnings.Add(warning);
            }
        }

        private void Append(DbaCapturedStatement? statement, DbaAggregateDelta? aggregate, long bytes)
        {
            lock (_lock)
            {
                if (State != DbaRecordingState.Running)
                    return;
                var seq = ++_nextSeq;
                if (statement is not null)
                {
                    statement = statement with { Seq = seq };
                    var at = DateTimeOffset.TryParse(statement.At, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                        ? parsed : _owner._clock.GetUtcNow();
                    if (_correlator.Offer(statement, at) is { } partner)
                        statement = statement with { CorrelatedSeq = partner };
                }
                _entries.AddLast(new Entry(seq, statement, aggregate, bytes));
                _bytes += bytes;
                _total++;
                while (_entries.Count > _owner._options.MaxEvents || (_bytes > _owner._options.MaxBytes && _entries.Count > 1))
                {
                    _bytes -= _entries.First!.Value.Bytes;
                    _entries.RemoveFirst();
                    _dropped++;
                }
            }
        }

        public DbaRecordingPollResponse Poll(long afterSeq, int max, DateTimeOffset now)
        {
            lock (_lock)
            {
                if (State == DbaRecordingState.Running)
                    LastPoll = now;
                var events = new List<DbaCapturedStatement>();
                var aggregates = new List<DbaAggregateDelta>();
                var next = afterSeq;
                var taken = 0;
                for (var node = _entries.First; node is not null && taken < max; node = node.Next)
                {
                    var entry = node.Value;
                    if (entry.Seq <= afterSeq)
                        continue;
                    if (entry.Statement is not null) events.Add(entry.Statement);
                    if (entry.Aggregate is not null) aggregates.Add(entry.Aggregate);
                    next = entry.Seq;
                    taken++;
                }
                return new DbaRecordingPollResponse(events, aggregates, next, State, StopReason, _dropped, _warnings.ToArray());
            }
        }

        public DbaRecordingPollResponse Snapshot()
        {
            lock (_lock)
            {
                var events = new List<DbaCapturedStatement>(_entries.Count);
                var aggregates = new List<DbaAggregateDelta>();
                foreach (var entry in _entries)
                {
                    if (entry.Statement is not null) events.Add(entry.Statement);
                    if (entry.Aggregate is not null) aggregates.Add(entry.Aggregate);
                }
                return new DbaRecordingPollResponse(events, aggregates, _nextSeq, State, StopReason, _dropped, _warnings.ToArray());
            }
        }

        private static (string Text, bool Truncated) Cap(string text, int maxBytes)
        {
            if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
                return (text, false);
            var chars = Math.Min(text.Length, maxBytes);
            while (chars > 0 && Encoding.UTF8.GetByteCount(text.AsSpan(0, chars)) > maxBytes)
                chars -= Math.Max(1, (Encoding.UTF8.GetByteCount(text.AsSpan(0, chars)) - maxBytes) / 3);
            if (chars > 0 && char.IsHighSurrogate(text[chars - 1]))
                chars--;
            return (text[..chars], true);
        }
    }
}
