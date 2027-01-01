using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Model;
using GraphQL.Types;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace BifrostQL.Core.Schema
{
    /// <summary>
    /// Per-connection cache that turns a single shared DB read into a
    /// <c>(model, schema)</c> pair per profile, memoized per registered profile instance.
    /// </summary>
    /// <remarks>
    /// The expensive DB <see cref="SchemaData">read</see> is shared across all
    /// profiles; only the metadata-driven <c>BuildModel</c> + schema generation
    /// re-run per profile (CPU-only, then memoized). Each cache instance is bound
    /// to one read — reconnect creates a new cache (or calls <see cref="Reset"/>).
    /// <para>A memo entry is keyed by the profile's name but remembers the
    /// <see cref="BifrostProfile"/> instance it was built from, and serves only while the
    /// registry still holds that instance. Rebinding the registry (<see cref="BifrostProfileRegistry.ReplaceAll"/>,
    /// <see cref="BifrostProfileRegistry.Add"/>) makes a new instance, so the next request
    /// builds the new rules without waiting for a <see cref="Reset"/>, and a request that
    /// resolved the old instance before the rebind can never leave the old model behind: it
    /// checks the registry again after installing its entry. The same holds for a cache built
    /// off to the side by a schema reload and swapped in after a rebind.</para>
    /// </remarks>
    public sealed class ProfileModelCache
    {
        private readonly DbModelLoader _loader;
        private readonly SchemaData _read;
        private readonly IReadOnlyList<string> _baseMetadataRules;
        private readonly IDictionary<string, IDictionary<string, object?>>? _additionalMetadata;
        private readonly BifrostProfileRegistry? _registry;
        private readonly EnumValueLoader.LoadResult? _enumValues;
        private readonly IReadOnlyList<Operations.IBifrostOperation> _operations;

        // Per-profile memo: builds are seconds-long (model clone + metadata +
        // full schema generation), so a single cache-wide lock would serialize
        // every profile behind whichever build is in flight — hits included.
        // Lazy<T> with ExecutionAndPublication makes each profile build exactly
        // once while hits and builds for other profiles proceed concurrently.
        private readonly ConcurrentDictionary<string, Entry> _memo =
            new(StringComparer.OrdinalIgnoreCase);

        // The tables whose history advisory this cache has logged: one warning per table, however
        // many profiles are built.
        private readonly ConcurrentDictionary<string, bool> _historyAdvised = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The host's filter transformers, when the cache serves a host: every model it builds is
        /// checked for a history table that one of them does not scope.
        /// </summary>
        internal IFilterTransformers? FilterTransformers { get; init; }

        // One memo entry: the profile instance it was built from (its version) and the build.
        private sealed record Entry(BifrostProfile Profile, Lazy<(IDbModel Model, ISchema Schema)> Build);

        /// <summary>The path of the endpoint this cache serves, stamped on every model it builds.</summary>
        internal string? EndpointPath { get; init; }

        /// <summary>Test hook: invoked with the profile name at the start of each build.</summary>
        internal Action<string>? OnBuilding { get; set; }

        /// <summary>
        /// Test hook: invoked with the profile name after <see cref="GetFor"/> resolved the profile
        /// from the registry and before it reads or installs the memo entry, so a test can rebind the
        /// registry in exactly that window.
        /// </summary>
        internal Action<string>? OnResolved { get; set; }

        // The base rules' model, built once and without a schema: the reference every overlay is
        // checked against (ProfileOverlayGuard). It depends only on the read and the base rules.
        private Lazy<IDbModel>? _baseModel;
        private IDbModel BaseModel
            => LazyInitializer.EnsureInitialized(ref _baseModel, () => new Lazy<IDbModel>(
                () => _loader.BuildModel(_read, new MetadataLoader(_baseMetadataRules), _additionalMetadata),
                LazyThreadSafetyMode.ExecutionAndPublication)).Value;

        public ProfileModelCache(
            DbModelLoader loader,
            SchemaData read,
            IReadOnlyList<string> baseMetadataRules,
            IDictionary<string, IDictionary<string, object?>>? additionalMetadata,
            BifrostProfileRegistry? registry,
            EnumValueLoader.LoadResult? enumValues = null,
            IReadOnlyList<Operations.IBifrostOperation>? operations = null)
        {
            _loader = loader ?? throw new ArgumentNullException(nameof(loader));
            _read = read ?? throw new ArgumentNullException(nameof(read));
            _baseMetadataRules = baseMetadataRules ?? Array.Empty<string>();
            _additionalMetadata = additionalMetadata;
            _registry = registry;
            _enumValues = enumValues;
            _operations = operations ?? Array.Empty<Operations.IBifrostOperation>();
        }

        /// <summary>
        /// Returns the <c>(model, schema)</c> built for the given profile, building
        /// and memoizing on first request. A null/empty/unknown name resolves to an
        /// empty default profile (raw base schema, no opt-in modules).
        /// </summary>
        public (IDbModel Model, ISchema Schema) GetFor(string? profileName)
        {
            while (true)
            {
                var profile = ResolveProfile(profileName);
                OnResolved?.Invoke(profile.Name);

                if (!_memo.TryGetValue(profile.Name, out var entry) || !ReferenceEquals(entry.Profile, profile))
                {
                    // A miss, or an entry built from another instance of this profile. When the
                    // registry has moved on since we resolved, ours is the stale one: start again.
                    if (!IsCurrent(profileName, profile))
                        continue;
                    var fresh = new Entry(profile, new Lazy<(IDbModel Model, ISchema Schema)>(
                        () => Build(profile), LazyThreadSafetyMode.ExecutionAndPublication));
                    var installed = entry is null
                        ? _memo.TryAdd(profile.Name, fresh)
                        : _memo.TryUpdate(profile.Name, fresh, entry);
                    if (!installed)
                        continue;
                    entry = fresh;
                }

                // The registry may have been rebound after we resolved: then the entry we found or
                // installed is the old profile's, and it must not be served or left for the next
                // reader as if it were current. Start again with the instance the registry holds.
                if (!IsCurrent(profileName, profile))
                    continue;

                try
                {
                    return entry.Build.Value;
                }
                catch
                {
                    // Lazy caches exceptions under ExecutionAndPublication; evict the
                    // failed entry (only if it is still ours) so the next request
                    // retries the build instead of replaying the cached failure.
                    _memo.TryRemove(KeyValuePair.Create(profile.Name, entry));
                    throw;
                }
            }
        }

        // Whether the registry still resolves profileName to this very instance.
        private bool IsCurrent(string? profileName, BifrostProfile profile)
            => ReferenceEquals(ResolveProfile(profileName), profile);

        /// <summary>
        /// The profiles whose build has completed successfully, by name (the default profile under
        /// its system name). A schema reload rebuilds exactly these before it swaps the new cache
        /// in, so every profile that is serving traffic is proven against the new schema first.
        /// </summary>
        public IReadOnlyList<string> BuiltProfileNames
            => _memo.Where(entry => entry.Value.Build.IsValueCreated).Select(entry => entry.Key).ToList();

        /// <summary>
        /// Builds <paramref name="profileName"/> now (as <see cref="GetFor"/> would on its first
        /// request). Throws what the build throws; a failed build is not memoized.
        /// </summary>
        public void Prebuild(string? profileName) => GetFor(profileName);

        /// <summary>
        /// Builds the model (not the schema) of every registered profile that carries an overlay and
        /// refuses one that widens the base rules (<see cref="ProfileOverlayGuard"/>), so a widening
        /// overlay stops the endpoint's load instead of waiting for the first request to select it.
        /// Every profile's history tables are checked against the host's filter transformers here too.
        /// An overlay that fails to build for another reason is left to <see cref="GetFor"/>, which
        /// reports it when the profile is selected, as before.
        /// </summary>
        public void ValidateOverlays()
        {
            if (_registry is null)
                return;
            var baseModel = BaseModel;
            var hasHostFilters = FilterTransformers?.Any(ModelConfigValidator.IsHostOwned) == true;
            foreach (var profile in _registry.All)
            {
                if (profile.Metadata is not { Count: > 0 })
                {
                    CheckHistoryRowFilters(profile, baseModel);
                    continue;
                }
                if (profile.AllowWidening && !hasHostFilters)
                    continue;
                IDbModel model;
                try
                {
                    model = _loader.BuildModel(
                        _read, new MetadataLoader(_baseMetadataRules.Concat(profile.Metadata).ToList()), _additionalMetadata);
                }
                catch (Exception)
                {
                    continue;
                }
                if (!profile.AllowWidening)
                    ProfileOverlayGuard.EnsureTightensOnly(profile, baseModel, model);
                CheckHistoryRowFilters(profile, model);
            }
        }

        /// <summary>
        /// Reports each tracked table of <paramref name="model"/> whose trail a host row filter active
        /// under <paramref name="profile"/> does not scope: a refusal with
        /// <c>history-require-scope</c>, one warning per table without it.
        /// </summary>
        private void CheckHistoryRowFilters(BifrostProfile profile, IDbModel model)
        {
            if (FilterTransformers is null)
                return;
            var advisories = ModelConfigValidator.HistoryRowFilterAdvisories(
                model, BifrostProfileRegistry.FilterBy(FilterTransformers, profile));
            if (advisories.Count == 0)
                return;
            if (ModelConfigValidator.RequiresHistoryScope(model))
                throw new ModelConfigValidationException(
                    $"':root {{ {MetadataKeys.History.RequireScope}: enabled }}' refuses this model:" + Environment.NewLine +
                    string.Join(Environment.NewLine, advisories.Values.Select(a => "  " + a)));
            // The one warning names the filters of every profile, not only those of the one built first.
            var anyProfile = (_registry?.All ?? []).Prepend(profile)
                .SelectMany(p => BifrostProfileRegistry.FilterBy(FilterTransformers, p)).Distinct().ToList();
            foreach (var (table, advisory) in ModelConfigValidator.HistoryRowFilterAdvisories(model, anyProfile))
                if (_historyAdvised.TryAdd(table, true))
                    Resolvers.BifrostErrorSink.Logger?.LogWarning(
                        "BifrostQL metadata: {Advisory}",
                        $"{advisory} ':root {{ {MetadataKeys.History.RequireScope}: enabled }}' makes this a load error.");
        }

        /// <summary>
        /// True when <paramref name="profileName"/> names a profile this cache's registry holds, so
        /// <see cref="GetFor"/> builds that profile's own overlay rather than falling back to the
        /// raw default. The intent executors ask before resolving a stamped profile: a stamp the
        /// registry no longer holds is refused, never served the raw schema.
        /// </summary>
        public bool IsRegistered(string? profileName)
            => !string.IsNullOrEmpty(profileName) && _registry?.Get(profileName) != null;

        /// <summary>
        /// Clears the per-profile memo (called on reconnect, and by the desktop's profile apply to
        /// release the replaced models). Not needed for correctness after a registry rebind: an
        /// entry built from a replaced profile instance is never served.
        /// </summary>
        public void Reset()
        {
            _memo.Clear();
        }

        private BifrostProfile ResolveProfile(string? profileName)
        {
            if (!string.IsNullOrEmpty(profileName))
            {
                var found = _registry?.Get(profileName);
                if (found != null)
                    return found;
            }

            // Empty modules = nothing opt-in active (no "no-profile = all-on" path). One shared
            // instance, so the default's memo entry stays current from call to call.
            return BifrostProfile.SystemDefault;
        }

        /// <summary>
        /// Builds the model (no schema) <paramref name="profile"/> would serve, by the rules
        /// <see cref="GetFor"/> uses: the base rules plus its overlay over this cache's one read, the
        /// widening guard unless it opts in, and the enum map. Nothing is memoized and the profile
        /// need not be registered, so an author's unsaved draft can be validated and previewed.
        /// Throws what the build throws: <see cref="ModelConfigValidationException"/> for a rule the
        /// model refuses, <see cref="ProfileOverlayWideningException"/> for a widening overlay.
        /// </summary>
        public IDbModel BuildModelFor(BifrostProfile profile)
        {
            ArgumentNullException.ThrowIfNull(profile);
            return BuildModel(profile);
        }

        /// <summary>
        /// The selectors of <paramref name="rules"/> that match no table or column of this cache's
        /// database read, by the runtime's own matching (<see cref="MetadataLoader.UnmatchedSelectors"/>).
        /// Throws what <see cref="MetadataLoader"/> throws for a rule it cannot parse.
        /// </summary>
        public IReadOnlyList<string> UnmatchedSelectors(IReadOnlyCollection<string> rules)
        {
            ArgumentNullException.ThrowIfNull(rules);
            return new MetadataLoader(rules).UnmatchedSelectors(_read.Tables);
        }

        private (IDbModel Model, ISchema Schema) Build(BifrostProfile profile)
        {
            OnBuilding?.Invoke(profile.Name);
            var model = BuildModel(profile);
            var schema = DbSchema.FromModel(model, profile, _operations);
            return (model, schema);
        }

        private IDbModel BuildModel(BifrostProfile profile)
        {
            var rules = profile.Metadata is { Count: > 0 }
                ? _baseMetadataRules.Concat(profile.Metadata).ToList()
                : (IReadOnlyCollection<string>)_baseMetadataRules;

            var model = _loader.BuildModel(_read, new MetadataLoader(rules), _additionalMetadata);
            if (model is DbModel served)
                served.EndpointPath = EndpointPath;

            // Unless the profile opts in, an overlay may make only the changes the guard names.
            if (profile.Metadata is { Count: > 0 } && !profile.AllowWidening)
                ProfileOverlayGuard.EnsureTightensOnly(profile, BaseModel, model);
            CheckHistoryRowFilters(profile, model);

            // Attach the pre-loaded enum map BEFORE schema emission so enum-aware
            // schema generation and request-time code can read it off the model.
            if (_enumValues != null && model is DbModel dbm)
                dbm.EnumColumns = EnumColumnMap.Build(model, _enumValues.Values, _enumValues.ValueColumns);
            return model;
        }
    }
}
