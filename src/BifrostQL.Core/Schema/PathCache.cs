using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BifrostQL.Core.Schema
{
    public sealed class PathCache<T>
    {
        private readonly ConcurrentDictionary<string, Cache<T>> _schemas = new();
        public PathCache() { }

        public void AddLoader(string path, Func<Task<T>> loader)
        {
            if (!_schemas.TryAdd(path, new Cache<T>(loader, value => OnPublished(path, value))))
                throw new ArgumentException("A loader is already registered for path: " + path, nameof(path));
        }

        /// <summary>
        /// True if a loader is registered for the path. Does not trigger loading.
        /// </summary>
        public bool HasPath(string path) => _schemas.ContainsKey(path);

        /// <summary>
        /// Number of registered endpoint loaders. Used to decide whether an unmatched
        /// request path may safely fall back to the single registered endpoint (1) or
        /// must be rejected because it could resolve to the wrong database (2+).
        /// </summary>
        public int Count => _schemas.Count;

        /// <summary>
        /// Every registered endpoint path, in ordinal order so a caller that walks all endpoints
        /// (the retention purge) visits them in the same order on every pass. Does not trigger
        /// loading.
        /// </summary>
        public IReadOnlyList<string> Paths => _schemas.Keys.OrderBy(p => p, StringComparer.Ordinal).ToList();

        /// <summary>
        /// Returns the cached value for a path, loading it on first access.
        /// </summary>
        public Task<T> GetValueAsync(string path)
        {
            return _schemas.TryGetValue(path, out var cache)
                ? cache.GetValueAsync()
                : throw new ArgumentOutOfRangeException(nameof(path), "Path cache not configured for path:" + path);
        }

        /// <summary>
        /// Returns the value of the first path in <see cref="Paths"/> order (ordinal), or default
        /// if no loaders are registered. Triggers lazy loading of that entry if not yet loaded.
        ///
        /// <para>"First" is the ordinal-first path, never the dictionary's enumeration order:
        /// that order is unspecified, so two callers that each take "the first endpoint" (the CDC
        /// webhook-secret resolver and the outbox dispatcher, for one) could otherwise land on
        /// different databases. A caller that must not guess between endpoints checks
        /// <see cref="Count"/> first.</para>
        /// </summary>
        public async Task<T?> GetFirstValueAsync()
        {
            var first = _schemas.Keys.Min(StringComparer.Ordinal);
            if (first is null || !_schemas.TryGetValue(first, out var cache))
                return default;
            return await cache.GetValueAsync();
        }

        /// <summary>
        /// The value for <paramref name="path"/> when its load has already completed successfully;
        /// false while it is unloaded, loading, or its last load failed. Never starts a load, so a
        /// synchronous caller can ask what is known without blocking on the database.
        /// </summary>
        internal bool TryGetLoaded(string path, out T value)
        {
            if (_schemas.TryGetValue(path, out var cache) && cache.TryGetCompleted(out value))
                return true;
            value = default!;
            return false;
        }

        /// <summary>
        /// Clears the cached value for a path so the loader re-executes on next access.
        /// </summary>
        public void Reset(string path)
        {
            if (_schemas.TryGetValue(path, out var cache))
            {
                cache.Reset();
                OnWasReset(path);
            }
        }

        /// <summary>
        /// Clears all cached values so loaders re-execute on next access.
        /// </summary>
        public void ResetAll()
        {
            foreach (var (path, cache) in _schemas)
            {
                cache.Reset();
                OnWasReset(path);
            }
        }

        /// <summary>
        /// Raised after <see cref="Reset(string)"/> or <see cref="ResetAll"/> cleared a path's value:
        /// the settings it was loaded under are retired, and nothing is published for the path
        /// until the next load. Holders of something built from the retired value (the schema
        /// reload channel's connection) release it here. Handlers run on the resetting thread and
        /// must not block; a handler's exception is swallowed.
        /// </summary>
        public event Action<string>? WasReset;

        private void OnWasReset(string path)
        {
            var handlers = WasReset;
            if (handlers is null)
                return;
            foreach (var handler in handlers.GetInvocationList())
            {
                try
                {
                    ((Action<string>)handler)(path);
                }
                catch
                {
                    // A subscriber's fault is its own; the reset already happened.
                }
            }
        }

        /// <summary>
        /// Runs the path's loader again off to the side, then <paramref name="prepare"/> on the
        /// fresh value, and publishes the fresh value only when both succeed. Until the swap every
        /// caller keeps getting the value already published, and a caller that already holds it
        /// keeps it for as long as it runs. A failure leaves the published value in place and is
        /// rethrown. A <see cref="Reset(string)"/> that lands while the reload runs wins: the
        /// fresh value was built from settings the reset retired, so it is discarded and
        /// <see cref="PathReloadSupersededException"/> is thrown.
        /// </summary>
        /// <param name="path">A registered path.</param>
        /// <param name="prepare">
        /// Finishes the fresh value before anyone can see it (builds what would otherwise be built
        /// lazily on first use). Its first argument is the value being replaced, default when none
        /// has loaded.
        /// </param>
        public Task<T> ReloadAsync(string path, Func<T?, T, Task>? prepare = null)
            => ReloadAsync(path, prepare, requestedAt: null);

        /// <summary>
        /// <see cref="ReloadAsync(string, Func{T, T, Task})"/> for a reload requested at
        /// <paramref name="requestedAt"/> (a <see cref="GenerationOf"/> the caller read when the
        /// reload was asked for), which may start later (it queued behind a running reload, or
        /// waited for its turn on a busy thread pool). A reset between the request and the start
        /// supersedes it too, and then it reads nothing: the settings it was asked under are
        /// retired, and a value it built from the new ones would be published although nothing
        /// loaded under them yet.
        /// </summary>
        internal Task<T> ReloadAsync(string path, Func<T?, T, Task>? prepare, long? requestedAt)
        {
            return _schemas.TryGetValue(path, out var cache)
                ? cache.ReloadAsync(prepare, requestedAt)
                : throw new ArgumentOutOfRangeException(nameof(path), "Path cache not configured for path:" + path);
        }

        /// <summary>
        /// How many times <paramref name="path"/> has been reset: a reload requested at one
        /// generation is superseded by any reset after it
        /// (<see cref="ReloadAsync(string, Func{T, T, Task}, long?)"/>).
        /// </summary>
        internal long GenerationOf(string path)
        {
            return _schemas.TryGetValue(path, out var cache)
                ? cache.Generation
                : throw new ArgumentOutOfRangeException(nameof(path), "Path cache not configured for path:" + path);
        }

        /// <summary>
        /// Raised after a value is published for a path: a first load that completed, or a
        /// <see cref="ReloadAsync(string, Func{T, T, Task})"/> that swapped one in. Handlers run on
        /// the publishing thread and must not block. A handler's exception is swallowed: the load
        /// already succeeded.
        /// </summary>
        public event Action<string, T>? Published;

        private void OnPublished(string path, T value)
        {
            var handlers = Published;
            if (handlers is null)
                return;
            foreach (var handler in handlers.GetInvocationList())
            {
                try
                {
                    ((Action<string, T>)handler)(path, value);
                }
                catch
                {
                    // A subscriber's fault is its own; it must not fail the load it observes.
                }
            }
        }
    }

    /// <summary>
    /// Thrown by <see cref="PathCache{T}.ReloadAsync(string, Func{T, T, Task})"/> when the path was
    /// reset after the reload was requested: the reset retired the settings the fresh value was
    /// built from (the desktop UI switched connection, say), so the fresh value is discarded (or,
    /// for a reload that had not started, never read) and the next caller loads under the new
    /// settings.
    /// </summary>
    public sealed class PathReloadSupersededException : InvalidOperationException
    {
        public PathReloadSupersededException()
            : base("The path was reset after the reload was requested; the reloaded value was discarded.")
        {
        }
    }

    internal sealed class Cache<T>
    {
        private readonly Func<Task<T>> _loader;
        private readonly Action<T>? _published;
        private readonly object _gate = new();
        private Task<T>? _task;
        // Bumped by Reset, so a reload that started before a reset never publishes after it.
        private long _generation;

        public Cache(Func<Task<T>> loader, Action<T>? published = null)
        {
            _loader = loader;
            _published = published;
        }

        /// <summary>
        /// Memoizes the loader's task. The fast path is lock-free once a successful
        /// task is published; a faulted or canceled task is discarded so the next
        /// caller retries (preserving the original retry-on-failure behavior).
        /// </summary>
        public Task<T> GetValueAsync()
        {
            var current = _task;
            if (current is { IsFaulted: false, IsCanceled: false })
                return current;

            lock (_gate)
            {
                if (_task is null || _task.IsFaulted || _task.IsCanceled)
                {
                    var loading = _loader();
                    _task = loading;
                    if (_published is not null)
                        _ = loading.ContinueWith(
                            // Only while still the published value: a reload may have swapped
                            // in a newer one before this first load finished.
                            t =>
                            {
                                if (ReferenceEquals(Volatile.Read(ref _task), t))
                                    _published(t.Result);
                            },
                            CancellationToken.None,
                            TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                            TaskScheduler.Default);
                }
                return _task;
            }
        }

        public long Generation
        {
            get
            {
                lock (_gate)
                    return _generation;
            }
        }

        public async Task<T> ReloadAsync(Func<T?, T, Task>? prepare, long? requestedAt = null)
        {
            long generation;
            T? previous;
            lock (_gate)
            {
                generation = requestedAt ?? _generation;
                if (_generation != generation)
                    throw new PathReloadSupersededException();
                previous = _task is { IsCompletedSuccessfully: true } loaded ? loaded.Result : default;
            }

            // Built off to the side: nothing below is reachable through GetValueAsync until the swap.
            var fresh = await _loader().ConfigureAwait(false);
            if (prepare is not null)
                await prepare(previous, fresh).ConfigureAwait(false);

            lock (_gate)
            {
                if (_generation != generation)
                    throw new PathReloadSupersededException();
                // One reference assignment: a caller gets the old value or the new one, never a mix.
                _task = Task.FromResult(fresh);
            }
            _published?.Invoke(fresh);
            return fresh;
        }

        public bool TryGetCompleted(out T value)
        {
            var current = Volatile.Read(ref _task);
            if (current is { IsCompletedSuccessfully: true })
            {
                value = current.Result;
                return true;
            }
            value = default!;
            return false;
        }

        public void Reset()
        {
            lock (_gate)
            {
                _task = null;
                _generation++;
            }
        }
    }
}
