using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using GraphQL;
using Microsoft.Extensions.Hosting;

namespace BifrostQL.Server.SchemaReload
{
    /// <summary>
    /// Listens on each endpoint's <c>schema-reload-channel</c> and reloads that endpoint on every
    /// notification. It never loads a model itself: it watches <see cref="PathCache{T}.Published"/>,
    /// so an endpoint starts listening once its model has loaded (on its first request), and a
    /// reload that changes or removes the channel restarts or stops the listen. An instance that
    /// has not loaded a model has nothing stale to reload.
    /// <para>Each listen runs on a dedicated connection. Every time LISTEN is established, the first
    /// time included, it reloads once through the reloader (and so its coalescer): the model being
    /// served was read before LISTEN began, and a notification sent in between is lost. When the
    /// connection is lost it reconnects with exponential backoff
    /// (<see cref="BifrostSchemaReloadOptions.ReconnectInitialDelay"/> up to
    /// <see cref="BifrostSchemaReloadOptions.ReconnectMaxDelay"/>) and catches up the same way.</para>
    /// </summary>
    internal sealed class SchemaReloadChannelListener : IHostedService, IDisposable
    {
        private readonly PathCache<Inputs> _endpoints;
        private readonly IBifrostSchemaReloader _reloader;
        private readonly BifrostSchemaReloadOptions _options;
        private readonly TimeProvider _time;
        private readonly ILogger<SchemaReloadChannelListener>? _logger;
        private readonly object _gate = new();
        private readonly Dictionary<string, Listen> _listens = new(StringComparer.Ordinal);
        private readonly CancellationTokenSource _stopping = new();
        private bool _started;

        public SchemaReloadChannelListener(
            PathCache<Inputs> endpoints, IBifrostSchemaReloader reloader, BifrostSchemaReloadOptions options,
            TimeProvider? time = null, ILogger<SchemaReloadChannelListener>? logger = null)
        {
            _endpoints = endpoints ?? throw new ArgumentNullException(nameof(endpoints));
            _reloader = reloader ?? throw new ArgumentNullException(nameof(reloader));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _time = time ?? TimeProvider.System;
            _logger = logger;
        }

        // Source is the notification listener the loop runs on. A model published with the same channel
        // name but a listener that is not Equal (the desktop UI switched databases, then the next
        // request loaded the new one) restarts the listen on the new database.
        private sealed record Listen(string Channel, IDbNotificationListener Source, CancellationTokenSource Stop, Task Loop);

        public Task StartAsync(CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                // Registered once per registrar call; a host that composes two only starts once.
                if (_started)
                    return Task.CompletedTask;
                _started = true;
            }
            _endpoints.Published += OnPublished;
            _endpoints.WasReset += OnReset;
            // A model that loaded before the host started (a warm-up) is picked up here.
            foreach (var path in _endpoints.Paths)
                if (_endpoints.TryGetLoaded(path, out var inputs))
                    OnPublished(path, inputs);
            return Task.CompletedTask;
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            _endpoints.Published -= OnPublished;
            _endpoints.WasReset -= OnReset;
            Task[] loops;
            lock (_gate)
            {
                _started = false;
                loops = _listens.Values.Select(l => l.Loop).ToArray();
                _listens.Clear();
                // A host stops a hosted service once per registration, and may do so after the
                // container disposed the singleton: the stop is then already done.
                if (_disposed != 0)
                    return;
                _stopping.Cancel();
            }
            try
            {
                await Task.WhenAll(loops).WaitAsync(cancellationToken);
                // A reload a notification started may still be running: let it finish (it swaps
                // or fails as a unit) before the host disposes what it uses, but no longer than
                // the host's shutdown allows.
                Task[] reloads;
                lock (_gate)
                    reloads = _reloads.ToArray();
                await Task.WhenAll(reloads).WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Host shutdown timed out; the loops and reloads end with the process.
            }
        }

        /// <summary>Reloads a notification or reconnect started and that have not finished.</summary>
        private readonly HashSet<Task> _reloads = new();

        /// <summary>Listen token sources created and not yet disposed (tests).</summary>
        internal int LiveListenTokenSources => Volatile.Read(ref _liveTokenSources);
        private int _liveTokenSources;

        /// <summary>
        /// Cancels a listen's token source. The source is disposed by its loop when the loop ends,
        /// so a cancel that comes after that finds it disposed and has nothing left to do.
        /// </summary>
        private static void CancelQuietly(CancellationTokenSource stop)
        {
            try
            {
                stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The loop already ended and released it.
            }
        }

        /// <summary>The channel <paramref name="path"/> is listening on, or null (tests).</summary>
        internal string? ChannelOf(string path)
        {
            lock (_gate)
                return _listens.TryGetValue(path, out var listen) ? listen.Channel : null;
        }

        private void OnPublished(string path, Inputs inputs)
        {
            string? channel;
            IDbNotificationListener? source;
            try
            {
                var model = inputs.TryGetValue("model", out var m) ? m as IDbModel : null;
                channel = model is null ? null : SchemaReloadChannel.FromModel(model);
                source = inputs.TryGetValue("connFactory", out var f) && f is IDbConnFactory factory
                    ? factory.NotificationListener
                    : null;
            }
            catch (InvalidOperationException ex)
            {
                // Model load validates the key, so only a hand-built model gets here.
                BifrostErrorSink.ServerFault("schema reload channel unavailable",
                    $"Endpoint '{path}' declares an invalid schema-reload-channel; not listening.",
                    nameof(SchemaReloadChannelListener), ex);
                channel = null;
                source = null;
            }

            lock (_gate)
            {
                if (!_started || _disposed != 0)
                    return;
                // The cache swaps a value in before it raises Published, and clears it before it
                // raises WasReset, so a reset (or a newer publish) can overtake this publish
                // before this handler runs. Its model is then retired: a listen started for it
                // would hold a connection to a database nothing serves any more (the desktop UI
                // switched away), or replace the newer publish's listen. Act only on the value
                // still served. OnReset takes the same lock, so a reset after this check removes
                // whatever this publish starts.
                if (!_endpoints.TryGetLoaded(path, out var served) || !ReferenceEquals(served, inputs))
                    return;
                _listens.TryGetValue(path, out var running);
                if (running is not null && string.Equals(running.Channel, channel, StringComparison.Ordinal)
                    && Equals(running.Source, source))
                    return;
                if (running is not null)
                {
                    CancelQuietly(running.Stop);
                    _listens.Remove(path);
                }
                if (channel is null)
                    return;
                if (source is null)
                {
                    BifrostErrorSink.ServerFault("schema reload channel unavailable",
                        $"Endpoint '{path}' declares schema-reload-channel '{channel}', but its database provider has no notification listener; not listening.",
                        nameof(SchemaReloadChannelListener));
                    return;
                }
                var stop = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
                Interlocked.Increment(ref _liveTokenSources);
                var loop = Task.Run(async () =>
                {
                    try
                    {
                        await ListenLoopAsync(path, channel, source, stop.Token);
                    }
                    finally
                    {
                        // The loop ends only once its token is cancelled; nothing uses it after.
                        stop.Dispose();
                        Interlocked.Decrement(ref _liveTokenSources);
                    }
                });
                _listens[path] = new Listen(channel, source, stop, loop);
            }
        }

        /// <summary>
        /// A reset retired the settings the endpoint's model was loaded under (the desktop UI
        /// switched connection): drop its listen now, so no connection to the database it left
        /// stays open. The next load publishes and starts a listen on whatever it declares.
        /// </summary>
        private void OnReset(string path)
        {
            lock (_gate)
            {
                if (_listens.Remove(path, out var running))
                    CancelQuietly(running.Stop);
            }
        }

        private async Task ListenLoopAsync(string path, string channel, IDbNotificationListener source, CancellationToken stop)
        {
            var failures = 0;
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await source.ListenAsync(channel,
                        onListening: () =>
                        {
                            _logger?.LogInformation(
                                "Listening on schema reload channel {Channel} for endpoint {Endpoint}.", channel, path);
                            failures = 0;
                            // A NOTIFY reaches only a connection that has run LISTEN. The served
                            // model was always read before this LISTEN began: on the first connect
                            // it was published before the listen even started (and under load that
                            // gap is seconds), on a reconnect the connection was away. A migration
                            // and NOTIFY in that window are lost, so reload once to catch up. It goes
                            // through the reloader's coalescer like any trigger, and its publish keeps
                            // this listen (same channel, same database), so it cannot loop. Not
                            // awaited, so the connection is waiting for the next NOTIFY while the
                            // reload runs.
                            StartReload(path, "listening");
                            return Task.CompletedTask;
                        },
                        onNotification: () => StartReload(path, "notification"),
                        _options.ListenerKeepAlive, stop);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex,
                        "Schema reload channel {Channel} for endpoint {Endpoint} lost its connection; reconnecting.",
                        channel, path);
                }
                // A listen that returned or threw counts as a lost connection; the next successful
                // LISTEN catches up as every LISTEN does.
                var delay = Backoff(failures++);
                try
                {
                    await Task.Delay(delay, _time, stop);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        private TimeSpan Backoff(int failures)
        {
            var initial = _options.ReconnectInitialDelay;
            var max = _options.ReconnectMaxDelay < initial ? initial : _options.ReconnectMaxDelay;
            var factor = Math.Pow(2, Math.Min(failures, 30));
            var ticks = Math.Min(initial.Ticks * factor, max.Ticks);
            return TimeSpan.FromTicks((long)ticks);
        }

        /// <summary>Starts a reload without waiting for it, tracked so <see cref="StopAsync"/> can.</summary>
        private void StartReload(string path, string trigger)
        {
            var reload = ReloadAsync(path, trigger);
            lock (_gate)
                _reloads.Add(reload);
            _ = reload.ContinueWith(done =>
            {
                lock (_gate)
                    _reloads.Remove(done);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private async Task ReloadAsync(string path, string trigger)
        {
            try
            {
                var result = await _reloader.ReloadAsync(path);
                if (result.Superseded)
                    _logger?.LogDebug("Schema reload on {Trigger} for endpoint {Endpoint} was superseded by a schema reset.",
                        trigger, path);
                else if (!result.Succeeded)
                    _logger?.LogWarning("Schema reload on {Trigger} for endpoint {Endpoint} failed; the previous schema is still served.",
                        trigger, path);
            }
            catch (Exception ex)
            {
                BifrostErrorSink.ServerFault(BifrostSchemaReloader.FailedMessage,
                    $"Schema reload on {trigger} for endpoint '{path}' threw.", nameof(SchemaReloadChannelListener), ex);
            }
        }

        private int _disposed;

        /// <summary>
        /// Stops every listen. Idempotent: the container disposes the instance once as the
        /// singleton and once as the hosted service it also returned.
        /// </summary>
        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed != 0)
                    return;
                _disposed = 1;
                _stopping.Cancel();
            }
            _stopping.Dispose();
        }
    }
}
