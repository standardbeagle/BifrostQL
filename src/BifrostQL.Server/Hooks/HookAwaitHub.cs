using BifrostQL.Core.Model;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server.Hooks
{
    /// <summary>
    /// Wakes awaited <c>function</c> hook calls. One dedicated connection per process LISTENs on the
    /// await channel, shared by every waiter; a notification whose payload is a waiting key wakes
    /// every call waiting on that key. Nothing polls: a waiter's task completes on the notification
    /// or at its own deadline, whichever comes first.
    /// <para>A waiter is registered before the transaction that asked for the wait commits, and only
    /// once the LISTEN is in place, so a <c>pg_notify</c> made by that transaction, or by anything
    /// after it, cannot be missed. A notification sent while the connection is being re-established
    /// is lost; the waiter then wakes at its deadline with <c>timed_out: true</c>, and the resume
    /// function reads the real state either way.</para>
    /// <para>Waits are capped twice: <see cref="HookSettings.MaxWaiters"/> across the process and
    /// <see cref="HookSettings.MaxWaitersPerCaller"/> per caller (a user, else a client address), so one
    /// caller cannot hold every slot. A caller's slot is held until its call has answered.</para>
    /// <para>The listen starts on the first awaited call and runs until the host stops, reconnecting
    /// with backoff (1 s doubling to 30 s) when the connection is lost. When the endpoint's database
    /// changes (a reload onto another connection), the listen moves to it.</para>
    /// </summary>
    internal sealed class HookAwaitHub : IAsyncDisposable
    {
        /// <summary>The <c>application_name</c> of the listening connection.</summary>
        public const string ApplicationName = "bifrostql-hook-listener";

        private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan InitialBackoff = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

        private readonly string _channel;
        private readonly int _maxWaiters;
        private readonly TimeProvider _time;
        private readonly ILogger? _logger;
        private readonly object _gate = new();
        private readonly int _maxPerCaller;
        private readonly Dictionary<string, List<TaskCompletionSource<bool>>> _waiters = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _perCaller = new(StringComparer.Ordinal);
        private int _waiterCount;
        private IDbNotificationListener? _source;
        private CancellationTokenSource? _loopStop;
        private Task _loop = Task.CompletedTask;
        private TaskCompletionSource _listening = NewSignal();
        private bool _disposed;

        public HookAwaitHub(string channel, int maxWaiters, int maxPerCaller, TimeProvider? time = null, ILogger? logger = null)
        {
            _channel = channel;
            _maxWaiters = maxWaiters;
            _maxPerCaller = maxPerCaller;
            _time = time ?? TimeProvider.System;
            _logger = logger;
        }

        /// <summary>Calls waiting now (tests and diagnostics).</summary>
        public int WaiterCount { get { lock (_gate) return _waiterCount; } }

        /// <summary>
        /// Starts (or moves) the listen onto <paramref name="source"/> and returns once its LISTEN is
        /// in place. Called before the function's transaction opens, so a slow reconnect never holds
        /// a transaction or a pooled connection. Throws <see cref="TimeoutException"/> when the LISTEN
        /// is not in place within <paramref name="timeout"/>.
        /// </summary>
        public async Task EnsureListeningAsync(IDbNotificationListener source, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Task listening;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_source is null || !_source.Equals(source))
                    StartLoop(source);
                listening = _listening.Task;
            }
            await listening.WaitAsync(timeout, _time, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Registers a wait on <paramref name="key"/> without waiting for anything, for a caller
        /// identified by <paramref name="caller"/> (a user or a client address). The outcome says
        /// why it was refused: the listen on <paramref name="source"/> is not in place (it dropped
        /// after <see cref="EnsureListeningAsync"/>), <see cref="HookSettings.MaxWaiters"/> calls are
        /// waiting, or this caller already holds <see cref="HookSettings.MaxWaitersPerCaller"/>.
        /// </summary>
        public HookWaitRegistration Register(IDbNotificationListener source, string key, string caller)
        {
            var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_source is null || !_source.Equals(source) || !_listening.Task.IsCompletedSuccessfully)
                    return new(null, "the await channel is not listening");
                if (_waiterCount >= _maxWaiters)
                    return new(null, "Hooks:MaxWaiters calls are already waiting");
                var held = _perCaller.GetValueOrDefault(caller);
                if (held >= _maxPerCaller)
                    return new(null, "this caller already holds Hooks:MaxWaitersPerCaller waits");
                if (!_waiters.TryGetValue(key, out var list))
                    _waiters[key] = list = new List<TaskCompletionSource<bool>>(1);
                list.Add(signal);
                _waiterCount++;
                _perCaller[caller] = held + 1;
            }
            return new(new HookWait(this, key, caller, signal, _time), null);
        }

        private void StartLoop(IDbNotificationListener source)
        {
            // Called under _gate. The previous loop (another database) is stopped; its waiters stay
            // registered and wake on this connection's notifications or at their deadlines.
            _loopStop?.Cancel();
            _loopStop?.Dispose();
            _source = source;
            _loopStop = new CancellationTokenSource();
            _listening = NewSignal();
            var stop = _loopStop.Token;
            _loop = Task.Run(() => ListenLoopAsync(source, stop));
        }

        private async Task ListenLoopAsync(IDbNotificationListener source, CancellationToken stop)
        {
            var backoff = InitialBackoff;
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await source.ListenAsync(
                        _channel,
                        onListening: () =>
                        {
                            // Only the current loop may say the listen is in place: a loop stopped
                            // by a move to another database must not complete its successor's signal.
                            lock (_gate)
                                if (!stop.IsCancellationRequested && ReferenceEquals(_source, source))
                                    _listening.TrySetResult();
                            backoff = InitialBackoff;
                            _logger?.LogInformation("Inbound hooks: listening on await channel '{Channel}'.", _channel);
                            return Task.CompletedTask;
                        },
                        onPayload: Wake,
                        KeepAlive, ApplicationName, stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_source, source) && _listening.Task.IsCompleted)
                            _listening = NewSignal();
                    }
                    _logger?.LogWarning(ex,
                        "Inbound hooks: the await channel's LISTEN was lost; reconnecting in {Delay}.", backoff);
                }

                try
                {
                    // Back-off between reconnects, not a poll: nothing is read on this timer.
                    await Task.Delay(backoff, _time, stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                backoff = backoff * 2 > MaxBackoff ? MaxBackoff : backoff * 2;
            }
        }

        // Called on the listening connection's thread: completes the waiters and returns at once.
        private void Wake(string key)
        {
            List<TaskCompletionSource<bool>>? woken;
            lock (_gate)
            {
                if (!_waiters.Remove(key, out woken))
                    return;
                _waiterCount -= woken.Count;
            }
            foreach (var signal in woken)
                signal.TrySetResult(true);
        }

        internal void Unregister(string key, string caller, TaskCompletionSource<bool> signal)
        {
            lock (_gate)
            {
                // The caller's slot is held from registration to dispose, woken or not.
                if (_perCaller.TryGetValue(caller, out var held))
                {
                    if (held <= 1)
                        _perCaller.Remove(caller);
                    else
                        _perCaller[caller] = held - 1;
                }
                if (!_waiters.TryGetValue(key, out var list) || !list.Remove(signal))
                    return;
                _waiterCount--;
                if (list.Count == 0)
                    _waiters.Remove(key);
            }
        }

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask DisposeAsync()
        {
            Task loop;
            lock (_gate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _loopStop?.Cancel();
                loop = _loop;
                foreach (var list in _waiters.Values)
                    foreach (var signal in list)
                        signal.TrySetResult(false);
                _waiters.Clear();
                _perCaller.Clear();
                _waiterCount = 0;
            }
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The loop logs its own failures; a stop never throws.
            }
            _loopStop?.Dispose();
        }
    }

    /// <summary>A registered wait, or why none was registered.</summary>
    internal readonly record struct HookWaitRegistration(HookWait? Wait, string? Refusal);

    /// <summary>One registered wait. Dispose it whether or not it was woken.</summary>
    internal sealed class HookWait : IDisposable
    {
        private readonly HookAwaitHub _hub;
        private readonly string _key;
        private readonly string _caller;
        private readonly TaskCompletionSource<bool> _signal;
        private readonly TimeProvider _time;
        private int _disposed;

        internal HookWait(HookAwaitHub hub, string key, string caller, TaskCompletionSource<bool> signal, TimeProvider time)
        {
            _hub = hub;
            _key = key;
            _caller = caller;
            _signal = signal;
            _time = time;
        }

        /// <summary>True when the notification arrived within <paramref name="timeout"/>, false at the deadline.</summary>
        public async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            try
            {
                return await _signal.Task.WaitAsync(timeout, _time, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _hub.Unregister(_key, _caller, _signal);
        }
    }
}
