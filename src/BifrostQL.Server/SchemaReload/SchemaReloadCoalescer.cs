namespace BifrostQL.Server.SchemaReload
{
    /// <summary>
    /// Serializes one endpoint's reloads: at most one running and at most one queued. A request
    /// made while none runs starts one. A request made while one runs joins the single queued
    /// reload, which starts when the running one ends, so its caller gets an outcome that read
    /// the schema after the request was made. Starts are spaced by the minimum interval on the
    /// injected clock.
    /// <para>Each request carries the endpoint's reset generation at the moment it was made, and
    /// a reload runs at the newest generation among the requests it serves: a reset between a
    /// request and its reload's start (the reload queued, or waited for the interval or a busy
    /// thread pool) supersedes it, as a reset during the reload does.</para>
    /// </summary>
    internal sealed class SchemaReloadCoalescer
    {
        private readonly Func<long, Task<SchemaReloadResult>> _run;
        private readonly TimeSpan _minInterval;
        private readonly TimeProvider _time;
        private readonly object _gate = new();
        private bool _busy;
        private TaskCompletionSource<SchemaReloadResult>? _queued;
        private long _queuedGeneration;
        private long? _lastStart;

        public SchemaReloadCoalescer(Func<long, Task<SchemaReloadResult>> run, TimeSpan minInterval, TimeProvider time)
        {
            _run = run ?? throw new ArgumentNullException(nameof(run));
            _minInterval = minInterval < TimeSpan.Zero ? TimeSpan.Zero : minInterval;
            _time = time ?? throw new ArgumentNullException(nameof(time));
        }

        /// <summary>
        /// The outcome of the reload this request is served by. <paramref name="generation"/> is
        /// the endpoint's reset generation when the request was made.
        /// </summary>
        public Task<SchemaReloadResult> RequestAsync(long generation)
        {
            lock (_gate)
            {
                if (_busy)
                {
                    if (_queued is null)
                    {
                        _queued = new TaskCompletionSource<SchemaReloadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                        _queuedGeneration = generation;
                    }
                    else
                    {
                        _queuedGeneration = Math.Max(_queuedGeneration, generation);
                    }
                    return _queued.Task;
                }
                _busy = true;
                var first = new TaskCompletionSource<SchemaReloadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                _ = Task.Run(() => DrainAsync(first, generation));
                return first.Task;
            }
        }

        private async Task DrainAsync(TaskCompletionSource<SchemaReloadResult> current, long generation)
        {
            while (true)
            {
                try
                {
                    await WaitForIntervalAsync().ConfigureAwait(false);
                    lock (_gate)
                        _lastStart = _time.GetTimestamp();
                    current.TrySetResult(await _run(generation).ConfigureAwait(false));
                }
                catch (Exception ex)
                {
                    // The reload reports failures as results; this is a defect in it, surfaced to
                    // its waiters rather than leaving them hanging.
                    current.TrySetException(ex);
                }

                lock (_gate)
                {
                    if (_queued is null)
                    {
                        _busy = false;
                        return;
                    }
                    current = _queued;
                    generation = _queuedGeneration;
                    _queued = null;
                }
            }
        }

        private Task WaitForIntervalAsync()
        {
            long? last;
            lock (_gate)
                last = _lastStart;
            if (last is null || _minInterval == TimeSpan.Zero)
                return Task.CompletedTask;
            var remaining = _minInterval - _time.GetElapsedTime(last.Value);
            return remaining > TimeSpan.Zero ? Task.Delay(remaining, _time) : Task.CompletedTask;
        }
    }
}
