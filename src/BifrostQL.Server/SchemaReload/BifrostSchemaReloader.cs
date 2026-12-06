using System.Collections.Concurrent;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using GraphQL;

namespace BifrostQL.Server.SchemaReload
{
    /// <summary>
    /// Default <see cref="IBifrostSchemaReloader"/>. The endpoint's <see cref="Inputs"/> (model,
    /// GraphQL schema, profile cache, connection factory) are the one unit every front door
    /// resolves per request from <see cref="PathCache{T}"/>. A reload runs the endpoint's own
    /// loader (the same bootstrap a first request runs: schema read, metadata, enum values, base
    /// model and schema), then builds every profile the old cache had built, and only then
    /// swaps the new Inputs in with one reference assignment (<see cref="PathCache{T}.ReloadAsync(string, Func{T, T, Task})"/>).
    /// A request holds the Inputs it resolved, so it finishes on one model.
    /// </summary>
    internal sealed class BifrostSchemaReloader : IBifrostSchemaReloader
    {
        /// <summary>Client-safe text of a failed reload (invariant 3); the detail goes to the log.</summary>
        internal const string FailedMessage = "The schema reload failed; the previous schema is still being served.";

        internal const string Site = nameof(BifrostSchemaReloader);

        /// <summary>
        /// Client-safe text of a reload a schema reset overtook (<see cref="SchemaReloadResult.Superseded"/>):
        /// the reset retired the settings the reload read, so its model was discarded, and the
        /// next request loads one under the reset's settings.
        /// </summary>
        internal const string SupersededMessage =
            "The schema was reset while the reload ran; the reloaded schema was discarded and the next request loads the schema again.";

        private readonly PathCache<Inputs> _endpoints;
        private readonly BifrostSchemaReloadOptions _options;
        private readonly TimeProvider _time;
        private readonly ILogger? _logger;
        private readonly ConcurrentDictionary<string, SchemaReloadCoalescer> _coalescers = new(StringComparer.Ordinal);
        private int _reloadsStarted;

        private readonly Func<IEnumerable<ISchemaReloadCheck>> _checks;

        public BifrostSchemaReloader(
            PathCache<Inputs> endpoints, BifrostSchemaReloadOptions? options = null,
            TimeProvider? time = null, ILoggerFactory? loggerFactory = null,
            Func<IEnumerable<ISchemaReloadCheck>>? checks = null)
        {
            _checks = checks ?? (() => Array.Empty<ISchemaReloadCheck>());
            _endpoints = endpoints ?? throw new ArgumentNullException(nameof(endpoints));
            _options = options ?? new BifrostSchemaReloadOptions();
            _time = time ?? TimeProvider.System;
            _logger = loggerFactory?.CreateLogger<BifrostSchemaReloader>();
            BifrostErrorSink.Attach(loggerFactory?.CreateLogger(nameof(BifrostErrorSink)));
        }

        /// <summary>How many reloads have started (not requests: coalesced requests share one).</summary>
        internal int ReloadsStarted => Volatile.Read(ref _reloadsStarted);

        public Task<SchemaReloadResult> ReloadAsync(string? endpoint = null, CancellationToken cancellationToken = default)
        {
            var path = ResolvePath(_endpoints, endpoint);
            var coalescer = _coalescers.GetOrAdd(path,
                key => new SchemaReloadCoalescer(generation => RunAsync(key, generation), _options.MinInterval, _time));
            // Read now, not when the reload starts: a reset in between retires what was asked for.
            return coalescer.RequestAsync(_endpoints.GenerationOf(path)).WaitAsync(cancellationToken);
        }

        /// <summary>
        /// The registered path <paramref name="endpoint"/> names (matched case-insensitively), or
        /// the single registered path for null. Mirrors <c>IntentEndpointResolver</c>: never a
        /// guess between endpoints.
        /// </summary>
        internal static string ResolvePath(PathCache<Inputs> endpoints, string? endpoint)
        {
            if (endpoint is not null)
            {
                var key = endpoint.ToLowerInvariant();
                return endpoints.HasPath(key)
                    ? key
                    : throw new ArgumentException($"No BifrostQL endpoint is registered at '{endpoint}'.", nameof(endpoint));
            }
            return endpoints.Count switch
            {
                1 => endpoints.Paths[0],
                0 => throw new ArgumentException("No BifrostQL endpoints are registered.", nameof(endpoint)),
                _ => throw new ArgumentException(
                    "Several BifrostQL endpoints are registered; name the one to reload.", nameof(endpoint)),
            };
        }

        private async Task<SchemaReloadResult> RunAsync(string path, long requestedAt)
        {
            Interlocked.Increment(ref _reloadsStarted);
            var previousHash = HashOf(path);
            try
            {
                var fresh = await _endpoints.ReloadAsync(path, (previous, next) => PrepareAsync(path, previous, next), requestedAt)
                    .ConfigureAwait(false);
                var hash = ModelOf(fresh) is { } model ? SchemaIdentity.Of(model) : null;
                _logger?.LogInformation(
                    "Schema reloaded for endpoint {Endpoint}: {SchemaHash} (was {PreviousHash}).",
                    path, hash, previousHash ?? "not loaded");
                return new SchemaReloadResult
                {
                    Succeeded = true,
                    Endpoint = path,
                    SchemaHash = hash,
                    Changed = !string.Equals(hash, previousHash, StringComparison.Ordinal),
                };
            }
            catch (PathReloadSupersededException)
            {
                // A reset (the desktop UI switching connection) landed after the reload was
                // requested: before it started, or while it ran. Not a
                // fault: the reset's own load serves the next request, and the stale model was
                // discarded on purpose.
                _logger?.LogInformation(
                    "Schema reload for endpoint {Endpoint} was superseded by a schema reset; its model was discarded.",
                    path);
                return new SchemaReloadResult
                {
                    Succeeded = false,
                    Superseded = true,
                    Endpoint = path,
                    SchemaHash = HashOf(path),
                    Error = SupersededMessage,
                };
            }
            catch (Exception ex)
            {
                // A schema read that collides with DDL (a SQL Server deadlock, issue #80) lands
                // here too: an operational failure, not retried. The old model stays.
                BifrostErrorSink.ServerFault(FailedMessage,
                    $"Schema reload for endpoint '{path}' failed; the previous model is still served.",
                    Site, ex);
                return new SchemaReloadResult
                {
                    Succeeded = false,
                    Endpoint = path,
                    SchemaHash = HashOf(path),
                    Error = FailedMessage,
                };
            }
        }

        /// <summary>
        /// Builds, before the swap, every profile the replaced cache had built: those are the
        /// profiles serving traffic, so a profile the new schema breaks (its metadata names a
        /// dropped column, say) fails the reload instead of failing every request after it.
        /// Profiles never requested stay lazy, as on a first load.
        /// <para>Then every registered <see cref="ISchemaReloadCheck"/> runs on the new model: a
        /// component whose startup check would have refused this model (a declarative MCP tool
        /// naming a dropped column) fails the reload the same way, before the swap.</para>
        /// </summary>
        private async Task PrepareAsync(string path, Inputs? previous, Inputs fresh)
        {
            if (fresh.TryGetValue(ProfileModelCacheKey, out var freshValue) && freshValue is ProfileModelCache freshCache
                && previous is not null
                && previous.TryGetValue(ProfileModelCacheKey, out var oldValue) && oldValue is ProfileModelCache oldCache)
            {
                foreach (var profile in oldCache.BuiltProfileNames)
                    freshCache.Prebuild(profile);
            }
            if (ModelOf(fresh) is { } model)
                foreach (var check in _checks())
                    await check.CheckAsync(path, model, CancellationToken.None).ConfigureAwait(false);
        }

        private const string ProfileModelCacheKey = "profileModelCache";

        private string? HashOf(string path)
            => _endpoints.TryGetLoaded(path, out var inputs) && ModelOf(inputs) is { } model
                ? SchemaIdentity.Of(model)
                : null;

        private static IDbModel? ModelOf(Inputs inputs)
            => inputs.TryGetValue("model", out var value) ? value as IDbModel : null;
    }
}
