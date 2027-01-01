using GraphQL;
using BifrostQL.Model;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Schema;
using BifrostQL.Server.Auth;
using BifrostQL.Server.Hooks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server
{
    /// <summary>
    /// Builds the shared <see cref="Inputs"/> a <c>PathCache&lt;Inputs&gt;</c> loader returns for
    /// a single BifrostQL endpoint: reads the DB schema once, builds the base <see cref="DbModel"/>,
    /// pre-loads enum lookup values, and constructs the per-profile <see cref="ProfileModelCache"/>.
    /// Both <see cref="BifrostSetupOptions"/> (single endpoint) and <see cref="BifrostMultiDbOptions"/>
    /// (multiple endpoints) drive their PathCache loader through this single bootstrap sequence so the
    /// two configuration paths cannot drift out of sync.
    /// </summary>
    internal static class ProfileCacheBootstrapper
    {
        public static async Task<Inputs> BuildInputsAsync(
            string endpointPath,
            string connectionString,
            string? providerName,
            IReadOnlyList<string> metadataRules,
            IReadOnlyList<IMetadataSource> metadataSources,
            BifrostProfileRegistry registry,
            IReadOnlyList<BifrostQL.Core.Operations.IBifrostOperation>? operations = null,
            IReadOnlyList<SignInTable>? signInTables = null,
            IFilterTransformers? filterTransformers = null,
            IEnumerable<EndpointMetadata>? hostEndpoints = null,
            IConfiguration? configuration = null,
            Action<IDbModel>? checkModel = null)
        {
            IDictionary<string, IDictionary<string, object?>>? additionalMetadata = null;
            if (metadataSources.Count > 0)
            {
                var composite = new CompositeMetadataSource(metadataSources);
                additionalMetadata = await composite.LoadTableMetadataAsync();
            }
            // The steps that read no database run through EndpointConfigurationException.From, so
            // their failure is answered as a configuration fault and never as a failed connection.
            var connFactory = EndpointConfigurationException.From(() =>
            {
                var provider = string.IsNullOrWhiteSpace(providerName)
                    ? (BifrostDbProvider?)null
                    : DbConnFactoryResolver.ParseProviderName(providerName);
                return DbConnFactoryResolver.Create(connectionString, provider);
            });
            var rules = EndpointConfigurationException.From(() => new MetadataLoader(metadataRules));
            var endpoints = hostEndpoints?.ToList() ?? [];
            // Read once, then build a model+schema per profile from the shared read.
            var loader = new DbModelLoader(
                connFactory, rules, new SignInTables(signInTables ?? Array.Empty<SignInTable>(), rules),
                new EngineTables(rules, await EngineTableReferencesAsync(endpointPath, registry, endpoints, configuration)));
            var read = await loader.ReadAsync();
            // Pre-load enum lookup values once (async DB read) so the
            // synchronous per-profile cache can attach the enum map.
            var baseModel = EndpointConfigurationException.From(() => loader.BuildModel(read, rules, additionalMetadata));
            BifrostQL.Core.Auth.LinkRead.RequirePathsOutside(baseModel, endpointPath);
            // Checks that read the catalog (a user-context-function whose parameters do not match its
            // configured arguments) fail the endpoint's load, like any metadata error.
            await loader.VerifyCatalogAsync(baseModel);
            var enumValues = await loader.LoadEnumValuesAsync(baseModel);
            var profileCache = new ProfileModelCache(
                loader, read, metadataRules, additionalMetadata, registry, enumValues, operations)
            {
                EndpointPath = endpointPath,
                FilterTransformers = filterTransformers,
            };
            var (model, schema) = EndpointConfigurationException.From(() =>
            {
                // Default/base build (null → empty default profile) for back-compat extensions.
                var built = profileCache.GetFor(null);
                // A profile whose overlay widens a base tenant, soft-delete, visibility or policy
                // rule (without allowWidening) refuses the endpoint's load, and so does a host row
                // filter that history-require-scope finds missing from a trail.
                profileCache.ValidateOverlays();
                // What only the host can tell of its model (a webhook without its secret).
                checkModel?.Invoke(built.Item1);
                return built;
            });
            return new Inputs(new Dictionary<string, object?>
            {
                { "model", model },
                { "connFactory", connFactory },
                { "dbSchema", schema },
                { "profileModelCache", profileCache },
                { BifrostQL.Core.Resolvers.IntentEndpointResolver.EndpointInputKey, endpointPath },
            });
        }

        /// <summary>
        /// The hook inbox, and every <c>outbox-table</c> the host declares besides this endpoint's own base metadata: this
        /// endpoint's profiles, and the rules, metadata sources and profiles of the other endpoints. One
        /// that cannot be read fails where it is used; here it is left out, with a warning.
        /// </summary>
        private static async Task<IReadOnlyCollection<EngineTableReference>> EngineTableReferencesAsync(
            string endpointPath, BifrostProfileRegistry profiles, IReadOnlyCollection<EndpointMetadata> endpoints,
            IConfiguration? configuration)
        {
            var references = new List<EngineTableReference>();
            if (HookSettings.InboxReferenceFor(endpointPath, configuration, endpoints.Count) is { } inbox)
                references.Add(inbox);
            var others = endpoints.Where(e => e.Path != endpointPath).ToList();
            foreach (var profile in others.Select(e => e.Profiles).Append(profiles).Distinct().SelectMany(r => r.All))
                await AddAsync($"profile '{profile.Name}'", profile.Metadata ?? [], []);
            foreach (var endpoint in others)
            {
                await AddAsync($"endpoint '{endpoint.Path}'", endpoint.Rules, []);
                if (endpoint.Sources.Count > 0)
                    await AddAsync($"endpoint '{endpoint.Path}'", [], endpoint.Sources);
            }
            return references;

            async Task AddAsync(string owner, IReadOnlyCollection<string> rules, IReadOnlyList<IMetadataSource> sources)
            {
                try
                {
                    var additional = sources.Count == 0 ? null : await new CompositeMetadataSource(sources).LoadTableMetadataAsync();
                    if (EngineTables.ReferenceIn(new MetadataLoader(rules), additional) is { } reference && !string.IsNullOrWhiteSpace(reference))
                        references.Add(new EngineTableReference(EngineTable.Outbox, reference));
                }
                catch (Exception ex)
                {
                    BifrostQL.Core.Resolvers.BifrostErrorSink.Logger?.LogWarning(ex,
                        "The metadata of {Owner} could not be read while loading {Endpoint}, so an outbox table it names is not known there.",
                        owner, endpointPath);
                }
            }
        }
    }
}
