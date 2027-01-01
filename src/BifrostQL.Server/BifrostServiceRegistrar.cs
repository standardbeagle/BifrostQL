using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Configuration;
using GraphQL;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.AspNetCore.Authentication;
using System.Security.Claims;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.ComputedColumns;
using BifrostQL.Core.Modules.Eav;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Core.Storage;
using BifrostQL.Core.Workflows;
using BifrostQL.Server.Logging;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server
{
    /// <summary>
    /// Shared DI wiring for the single-database (<see cref="BifrostSetupOptions"/>) and
    /// multi-database (<see cref="BifrostMultiDbOptions"/>) hosts. Both host option classes
    /// share near-verbatim service registration (workflow services, filter/mutation/observer
    /// composition, computed-column providers, the GraphQL pipeline, and cookie + OIDC auth);
    /// centralizing it here means adding one transformer type or tuning one guard is edited in
    /// exactly one place rather than in both ConfigureServices paths.
    /// </summary>
    internal static class BifrostServiceRegistrar
    {
        /// <summary>
        /// Registers the workflow executor, trigger host, scheduler, and the mutation/state
        /// observers that fan work into them. The workflow executor runs sidecar workflow
        /// endpoints through the same GraphQL pipeline as a direct request, so policy and
        /// tenant-filter still apply. See the Workflow Mutations guide.
        /// </summary>
        public static void RegisterWorkflowServices(IServiceCollection services)
        {
            services.AddSingleton<IBifrostWorkflowExecutor>(sp => new BifrostWorkflowExecutor(
                sp.GetRequiredService<IDocumentExecuter>(),
                sp.GetRequiredService<PathCache<Inputs>>(),
                sp,
                sp.GetService<IConfiguration>()?["Workflows:Endpoint"]));
            services.AddSingleton<IReadOnlyDictionary<string, WorkflowDefinition>>(
                new Dictionary<string, WorkflowDefinition>(StringComparer.OrdinalIgnoreCase));
            services.AddSingleton<IWorkflowDataExecutor>(sp => sp.GetRequiredService<IBifrostWorkflowExecutor>());
            services.AddSingleton<IWorkflowRunner>(sp => new ConfiguredWorkflowRunner(sp));
            services.AddSingleton<WorkflowTriggerHost>();
            services.AddSingleton<WorkflowScheduler>();
            services.AddSingleton<MutationObservers>(sp =>
            {
                // The workflow trigger host is registered as a concrete type; DI-registered
                // IMutationObserver singletons (e.g. the Prometheus slice-5 engine self-metrics
                // observer, added by AddBifrostPrometheus regardless of call order) are composed in
                // additively so a host opting into a scrape surface measures its write path too.
                var observers = new List<IMutationObserver> { sp.GetRequiredService<WorkflowTriggerHost>() };
                observers.AddRange(sp.GetServices<IMutationObserver>());
                return new MutationObservers(observers, sp.GetService<ILogger<MutationObservers>>());
            });
            // The change-history writer spans BOTH in-transaction phases: it reads the
            // before-image in the before-commit phase and writes the history row in the
            // after-write phase, where the write's result is known. One registration,
            // surfaced under both hook interfaces. It no-ops for tables without history
            // metadata. It stores each change through the IHistoryWriter the table's
            // `history-writer` names: the built-in history-table writer, or any
            // IHistoryWriter singleton the host registers (injected as IEnumerable).
            services.AddSingleton<BifrostQL.Core.Modules.History.HistoryMutationHook>();
            services.AddSingleton<IBeforeCommitMutationHook>(sp =>
                sp.GetRequiredService<BifrostQL.Core.Modules.History.HistoryMutationHook>());
            services.AddSingleton<IInTransactionMutationHook>(sp =>
                sp.GetRequiredService<BifrostQL.Core.Modules.History.HistoryMutationHook>());
            // Erases the rows a purge removes by ON DELETE CASCADE. Like the history writer it spans both
            // phases: it reads the rows before the delete and erases those that are gone after it.
            services.AddSingleton<BifrostQL.Core.Modules.Retention.CascadeErasureHook>();
            services.AddSingleton<IBeforeCommitMutationHook>(sp =>
                sp.GetRequiredService<BifrostQL.Core.Modules.Retention.CascadeErasureHook>());
            services.AddSingleton<IInTransactionMutationHook>(sp =>
                sp.GetRequiredService<BifrostQL.Core.Modules.Retention.CascadeErasureHook>());
            // The approval write-gate. On a table opted into `approval`, it enqueues the
            // (post-transformer, tenant/policy-scoped) intended change into a pending_changes
            // row on its OWN committed connection, then vetoes the target write so the change
            // never applies — only the pending row lands. It no-ops for ungated tables. It is
            // stateless (resolves everything from the hook context), so registration order is
            // immaterial: hooks always run AFTER the transformer chain, so the payload it
            // serializes is already the scoped intent.
            services.AddSingleton<IBeforeCommitMutationHook,
                BifrostQL.Core.Modules.Approval.ApprovalInterceptMutationHook>();
            // Before-commit veto hooks: built from every registered IBeforeCommitMutationHook.
            services.AddSingleton<BeforeCommitMutationHooks>(sp => new BeforeCommitMutationHooks(
                sp.GetServices<IBeforeCommitMutationHook>().ToArray()));
            // After-write, in-transaction hooks: the CDC transactional-outbox writer is
            // the one built-in — it no-ops for tables without emit-events metadata and
            // writes its event on the mutation's own transaction, after the write, so it
            // can name the generated identity. A host/test may register additional hooks.
            services.AddSingleton<IInTransactionMutationHook, BifrostQL.Core.Modules.Deferred.DeferredDeltaMutationHook>();
            services.AddSingleton<IInTransactionMutationHook, BifrostQL.Core.Modules.Cdc.OutboxMutationHook>();
            // The audit row of a transition on a state-audit: in-transaction table.
            services.AddSingleton<IInTransactionMutationHook, BifrostQL.Core.Modules.StateAudit.StateAuditMutationHook>();
            services.AddSingleton<InTransactionMutationHooks>(sp => new InTransactionMutationHooks(
                sp.GetServices<IInTransactionMutationHook>().ToArray()));

            AddEnvelopeKeyManager(services);
            services.AddSingleton<StateTransitionObservers>(sp => new StateTransitionObservers(
                new IStateTransitionObserver[]
                {
                    new StateTransitionAuditObserver(sp.GetRequiredService<IBifrostWorkflowExecutor>()),
                    sp.GetRequiredService<WorkflowTriggerHost>(),
                },
                sp.GetService<ILogger<StateTransitionObservers>>()));
        }

        /// <summary>
        /// Field-level encryption: compose the envelope key manager from the host's root-key
        /// provider + wrapped-DEK store. Resolution is LAZY — the factory reads the dependencies
        /// when the manager is first requested, not at registration — so a host that registers
        /// them later still gets a working manager. When either is absent the factory returns
        /// null and every consumer fails closed (EncryptOnWriteMutationTransformer refuses to write
        /// plaintext; local-auth MFA refuses to start). We never fabricate a root key or an
        /// in-memory store here, since an in-memory store would silently lose DEKs (and make data
        /// unrecoverable) on restart. <c>TryAdd</c>, so <c>AddBifrostQL</c> and
        /// <c>AddBifrostLocalAuth</c> share one manager whichever registers first.
        /// </summary>
        public static void AddEnvelopeKeyManager(IServiceCollection services)
        {
            services.TryAddSingleton<BifrostQL.Core.Crypto.EnvelopeKeyManager>(sp =>
            {
                var root = sp.GetService<BifrostQL.Core.Crypto.IRootKeyProvider>();
                var store = sp.GetService<BifrostQL.Core.Crypto.IDataEncryptionKeyStore>();
                // Null factory result ⇒ GetService returns null ⇒ the consumer fails closed.
                return root is not null && store is not null
                    ? new BifrostQL.Core.Crypto.EnvelopeKeyManager(root, store)
                    : null!;
            });
        }

        /// <summary>
        /// Registers the filter/mutation transformer and query observer collections, composed
        /// with the always-on built-in transformers (see
        /// <see cref="BifrostServiceCollectionExtensions.WithBuiltInFilterTransformers"/> and
        /// <see cref="BifrostServiceCollectionExtensions.WithBuiltInMutationTransformers"/>).
        /// The generic <c>AddXTransformer&lt;T&gt;</c> types are added to DI and appended to the
        /// collection/factory overloads at build time.
        /// </summary>
        public static void RegisterTransformerServices(
            IServiceCollection services,
            IReadOnlyCollection<IFilterTransformer> filterTransformers,
            Func<IServiceProvider, IReadOnlyCollection<IFilterTransformer>>? filterTransformerLoader,
            IReadOnlyList<Type> filterTransformerTypes,
            IReadOnlyCollection<IMutationTransformer> mutationTransformers,
            Func<IServiceProvider, IReadOnlyCollection<IMutationTransformer>>? mutationTransformerLoader,
            IReadOnlyList<Type> mutationTransformerTypes,
            IReadOnlyCollection<IQueryObserver> queryObservers,
            Func<IServiceProvider, IReadOnlyCollection<IQueryObserver>>? queryObserverLoader,
            IReadOnlyList<Type> queryObserverTypes)
        {
            foreach (var t in filterTransformerTypes) services.TryAddSingleton(t);
            services.AddSingleton<IFilterTransformers>(sp => new FilterTransformersWrap
            {
                Transformers = BifrostServiceCollectionExtensions.WithBuiltInFilterTransformers(
                    BifrostServiceCollectionExtensions.ResolveTransformers(
                        filterTransformerLoader != null ? filterTransformerLoader(sp) : filterTransformers,
                        filterTransformerTypes, sp))
            });

            foreach (var t in mutationTransformerTypes) services.TryAddSingleton(t);
            services.AddSingleton<IMutationTransformers>(sp => new MutationTransformersWrap
            {
                Transformers = BifrostServiceCollectionExtensions.WithBuiltInMutationTransformers(
                    BifrostServiceCollectionExtensions.ResolveTransformers(
                        mutationTransformerLoader != null ? mutationTransformerLoader(sp) : mutationTransformers,
                        mutationTransformerTypes, sp), sp)
            });

            foreach (var t in queryObserverTypes) services.TryAddSingleton(t);
            services.AddSingleton<IQueryObservers>(sp =>
            {
                var userObservers = BifrostServiceCollectionExtensions.ResolveTransformers(
                    queryObserverLoader != null ? queryObserverLoader(sp) : queryObservers,
                    queryObserverTypes, sp);
                var loggingConfig = sp.GetRequiredService<BifrostLoggingConfiguration>();
                var allObservers = new List<IQueryObserver>(userObservers);
                if (loggingConfig.EnableQueryLogging)
                {
                    allObservers.Insert(0, new QueryLoggingObserver(
                        sp.GetRequiredService<ILogger<QueryLoggingObserver>>(), loggingConfig));
                }
                // DI-registered IQueryObserver singletons (e.g. the Prometheus slice-5 engine
                // self-metrics observer, added by AddBifrostPrometheus regardless of call order) are
                // composed in additively; the user-observer types above are registered as concrete
                // types, not as IQueryObserver, so there is no double-count.
                allObservers.AddRange(sp.GetServices<IQueryObserver>());
                return new QueryObserversWrap
                {
                    Observers = allObservers,
                    OnError = (ex, observer, phase) =>
                        sp.GetRequiredService<ILogger<QueryObserversWrap>>()
                          .LogError(ex, "Observer {Observer} failed at {Phase}", observer.GetType().Name, phase),
                };
            });
        }

        /// <summary>
        /// Registers the query transformer service and the built-in computed-column providers
        /// (local/S3 file folders, state-machine transitions, row capabilities, EAV metadata).
        /// </summary>
        public static void RegisterComputedColumnServices(IServiceCollection services)
        {
            services.AddSingleton<IQueryTransformerService, QueryTransformerService>();
            services.AddSingleton<IComputedColumnProvider, LocalFileFolderComputedColumnProvider>();
            services.AddSingleton<IComputedColumnProvider, S3FileFolderComputedColumnProvider>();
            services.AddSingleton<IComputedColumnProvider>(_ => new StateMachineTransitionsProvider());
            services.AddSingleton<IComputedColumnProvider>(_ => new RowCapabilityProvider());
            services.AddSingleton<IComputedColumnProvider, EavMetaProvider>();
            services.AddSingleton<IComputedColumnProvider, EavMetaTruncatedProvider>();
            services.AddSingleton<IComputedColumnProviders>(sp => new ComputedColumnProviders(sp.GetServices<IComputedColumnProvider>()));
        }

        /// <summary>
        /// Registers the protocol-adapter intent entry points. Both executors resolve
        /// endpoint schemas from the same PathCache the HTTP middleware uses and route
        /// execution through the shared seams (SqlExecutionManager for reads,
        /// TableMutationPipeline for writes), so the security transformer pipelines
        /// (tenant isolation, soft-delete, policy, column read guards; policy/tenant/
        /// audit/concurrency on mutations) apply to intents exactly as they do to
        /// GraphQL requests — adapters have no way around them.
        /// </summary>
        public static void RegisterQueryIntentServices(IServiceCollection services)
        {
            RegisterSchemaReloadServices(services);
            services.AddSingleton<IQueryIntentExecutor>(sp => new QueryIntentExecutor(
                sp.GetRequiredService<PathCache<GraphQL.Inputs>>(),
                sp.GetRequiredService<IQueryTransformerService>(),
                sp.GetService<IQueryObservers>(),
                sp));
            services.AddSingleton<IMutationIntentExecutor>(sp => new MutationIntentExecutor(
                sp.GetRequiredService<PathCache<GraphQL.Inputs>>(),
                sp.GetRequiredService<IMutationTransformers>(),
                sp));
            // Chat module LLM seam. TryAdd so a host can substitute its own provider;
            // lazy singleton so the constructor's fail-fast api-key check fires when a
            // chat feature first resolves it — hosts that never use chat don't need
            // ANTHROPIC_API_KEY configured.
            services.TryAddSingleton<BifrostQL.Core.Modules.Chat.IChatCompletionService>(sp =>
                new BifrostQL.Core.Modules.Chat.AnthropicChatCompletionService(
                    BifrostQL.Core.Modules.Chat.ChatCompletionOptions.FromConfiguration(
                        sp.GetRequiredService<IConfiguration>()),
                    sp.GetService<ILogger<BifrostQL.Core.Modules.Chat.AnthropicChatCompletionService>>()));
        }

        /// <summary>
        /// Registers the schema reloader (<see cref="SchemaReload.IBifrostSchemaReloader"/>) every
        /// reload trigger calls, its options (TryAdd, so a host registers its own first to tune
        /// them), and the hosted listener for <c>schema-reload-channel</c>, which idles unless a
        /// loaded model declares the key.
        /// </summary>
        public static void RegisterSchemaReloadServices(IServiceCollection services)
        {
            services.TryAddSingleton<SchemaReload.BifrostSchemaReloadOptions>();
            services.TryAddSingleton<SchemaReload.IBifrostSchemaReloader>(sp => new SchemaReload.BifrostSchemaReloader(
                sp.GetRequiredService<PathCache<GraphQL.Inputs>>(),
                sp.GetRequiredService<SchemaReload.BifrostSchemaReloadOptions>(),
                sp.GetService<TimeProvider>(),
                sp.GetService<ILoggerFactory>(),
                // Resolved per reload, not here: a check may depend on services that depend on
                // the reloader.
                () => sp.GetServices<SchemaReload.ISchemaReloadCheck>()));
            services.TryAddSingleton(sp => new SchemaReload.SchemaReloadChannelListener(
                sp.GetRequiredService<PathCache<GraphQL.Inputs>>(),
                sp.GetRequiredService<SchemaReload.IBifrostSchemaReloader>(),
                sp.GetRequiredService<SchemaReload.BifrostSchemaReloadOptions>(),
                sp.GetService<TimeProvider>(),
                sp.GetService<ILogger<SchemaReload.SchemaReloadChannelListener>>()));
            services.AddHostedService(sp => sp.GetRequiredService<SchemaReload.SchemaReloadChannelListener>());
        }

        /// <summary>
        /// Registers the built-in <see cref="BifrostQL.Core.Modules.Chat.ExploreChatConnector"/>,
        /// <see cref="BifrostQL.Core.Modules.Chat.AggregateChatConnector"/>,
        /// <see cref="BifrostQL.Core.Modules.Chat.MediaChatConnector"/>,
        /// <see cref="BifrostQL.Core.Modules.Chat.PlanChatConnector"/>, and
        /// <see cref="BifrostQL.Core.Modules.Chat.ViewChatConnector"/>
        /// plus the chat-connector types (from <c>AddChatConnector&lt;T&gt;</c>) under
        /// <see cref="BifrostQL.Core.Modules.Chat.IChatConnector"/> and the
        /// <see cref="BifrostQL.Core.Modules.Chat.ChatConnectorRegistry"/> that collects
        /// every registered connector — including any a host registered directly as
        /// <c>IChatConnector</c> services — in priority order. The registry is registered
        /// unconditionally (an empty one is valid: the chat completion simply carries no
        /// tools) so <see cref="BifrostChatMiddleware"/> can always resolve it.
        /// </summary>
        public static void RegisterChatConnectorServices(IServiceCollection services, IReadOnlyList<Type> connectorTypes)
        {
            // The built-in explore, aggregate and media connectors ship by default (mirroring
            // the built-in transformers): they expose tools only for tables carrying
            // their `chat-connector` type token, so hosts without bindings carry no
            // tools and pay nothing. The factories pin the intent-executor seam
            // explicitly; caps come from ChatConnectorOptions, overridable by
            // registering one first.
            services.TryAddSingleton<BifrostQL.Core.Modules.Chat.ChatConnectorOptions>();
            services.TryAddSingleton(sp => new BifrostQL.Core.Modules.Chat.ExploreChatConnector(
                sp.GetRequiredService<IQueryIntentExecutor>(),
                sp.GetRequiredService<BifrostQL.Core.Modules.Chat.ChatConnectorOptions>()));
            services.TryAddSingleton(sp => new BifrostQL.Core.Modules.Chat.AggregateChatConnector(
                sp.GetRequiredService<IQueryIntentExecutor>(),
                sp.GetRequiredService<BifrostQL.Core.Modules.Chat.ChatConnectorOptions>()));
            // The model-scoped view tools (show_grid, show_chart, show_pivot, build_dashboard,
            // pin_to_dashboard) over the same explore tables: reads only, through the intent seam.
            services.TryAddSingleton(sp => new BifrostQL.Core.Modules.Chat.ViewChatConnector(
                sp.GetRequiredService<IQueryIntentExecutor>(),
                sp.GetRequiredService<BifrostQL.Core.Modules.Chat.ChatConnectorOptions>()));
            services.TryAddSingleton(sp => new BifrostQL.Core.Modules.Chat.MediaChatConnector(
                sp.GetRequiredService<IQueryIntentExecutor>(),
                sp.GetRequiredService<BifrostQL.Core.Modules.Chat.ChatConnectorOptions>()));
            // The plan connector's confirmation registry is in-process, per-node —
            // like the chat middleware's one-stream-per-conversation guard; a
            // confirmation must reach the node holding the parked stream.
            services.TryAddSingleton<BifrostQL.Core.Modules.Chat.ChatPlanConfirmationRegistry>();
            services.TryAddSingleton(sp => new BifrostQL.Core.Modules.Chat.PlanChatConnector(
                sp.GetRequiredService<IQueryIntentExecutor>(),
                sp.GetRequiredService<IMutationIntentExecutor>(),
                sp.GetRequiredService<BifrostQL.Core.Modules.Chat.ChatPlanConfirmationRegistry>(),
                sp.GetRequiredService<BifrostQL.Core.Modules.Chat.ChatConnectorOptions>(),
                logger: sp.GetService<ILogger<BifrostQL.Core.Modules.Chat.PlanChatConnector>>()));

            // De-duplicated against AddChatConnector<ExploreChatConnector> (or the
            // media/plan connectors): a double registration would define every
            // generated tool twice and fail the registry's collision gate on the
            // first chat request.
            var builtIns = new[]
            {
                typeof(BifrostQL.Core.Modules.Chat.ExploreChatConnector),
                typeof(BifrostQL.Core.Modules.Chat.AggregateChatConnector),
                typeof(BifrostQL.Core.Modules.Chat.MediaChatConnector),
                typeof(BifrostQL.Core.Modules.Chat.PlanChatConnector),
                typeof(BifrostQL.Core.Modules.Chat.ViewChatConnector),
            };
            var types = new List<Type>(builtIns);
            types.AddRange(connectorTypes.Where(t => !builtIns.Contains(t)));
            foreach (var connectorType in types)
            {
                var type = connectorType;
                services.TryAddSingleton(type);
                services.AddSingleton(sp =>
                    (BifrostQL.Core.Modules.Chat.IChatConnector)sp.GetRequiredService(type));
            }
            services.AddSingleton(sp => new BifrostQL.Core.Modules.Chat.ChatConnectorRegistry(
                sp.GetServices<BifrostQL.Core.Modules.Chat.IChatConnector>()));
        }

        /// <summary>
        /// Registers the CDC outbox dispatcher (<see cref="BifrostQL.Core.Modules.Cdc.OutboxDispatcher"/>)
        /// and its <see cref="Microsoft.Extensions.Hosting.IHostedService"/> wrapper, so the host
        /// drains the transactional outbox to a registered
        /// <see cref="BifrostQL.Core.Modules.Cdc.IEventSink"/> in the background. The dispatcher
        /// resolves the model/connection from the same <see cref="Core.Schema.PathCache{T}"/> the
        /// GraphQL middleware uses. The <c>IEventSink</c> is optional: while the model declares no
        /// <c>outbox-table</c>, the dispatcher idles without touching the database (one cached
        /// model lookup per poll interval), so a reload that adds an outbox is picked up. TryAdd so a host may register its own dispatcher first.
        /// </summary>
        public static void RegisterCdcDispatcherServices(IServiceCollection services)
        {
            // Opt-in sink selection: exactly ONE IEventSink, chosen at runtime from the configured
            // sink URLs with NATS-then-webhook-then-none precedence (see CdcSinkSelector). This is a
            // SINGLE TryAddSingleton, NOT one per sink: TryAdd keys on descriptor presence at
            // registration time, not on a factory's runtime return, so two TryAdds ("NATS then
            // webhook") would make the second a dead no-op and a webhook-only host would resolve the
            // NATS factory, get null, and silently get no sink. The selector builds ONLY the chosen
            // sink, so the loser opens no connection / no HttpClient; a host configuring neither
            // builds nothing and the dispatcher idles (non-CDC host pays nothing). Webhook signing
            // secrets are resolved LAZILY from the model's `webhook-secret` metadata each delivery
            // (via the same PathCache the dispatcher uses), so rotating the comma-separated value
            // takes effect on the next delivery with no restart. Core stays hosting-free: this is
            // pure DI wiring in Server, mirroring the slice-4a dispatcher/hosted-service split.
            //
            // A `Cdc:Postmark` section puts the Postmark email sink IN FRONT of that choice: rows
            // whose aggregate starts with its prefix go to Postmark, every other row to the sink
            // chosen above (AggregatePrefixRoutingSink). The section is parsed by
            // PostmarkSinkSettings.FromConfiguration, which is also the validator: a section missing
            // its token or From throws here, when the dispatcher's hosted service is built at startup.
            // The client's base address is the section's BaseAddress (default Postmark's API), so a
            // host can point the sink at a loopback stand-in; the parser refuses plain http elsewhere.
            services.AddHttpClient(BifrostQL.Core.Modules.Cdc.PostmarkEventSink.HttpClientName, (sp, client) =>
            {
                client.BaseAddress = BifrostQL.Core.Modules.Cdc.PostmarkSinkSettings
                        .FromConfiguration(sp.GetRequiredService<IConfiguration>())?.BaseAddress
                    ?? BifrostQL.Core.Modules.Cdc.PostmarkEventSink.DefaultBaseAddress;
                client.Timeout = BifrostQL.Core.Modules.Cdc.PostmarkEventSink.DefaultTimeout;
            });
            // A `Cdc:Http` section puts the HTTP connector sink in front of all of that the same way:
            // rows whose aggregate starts with its prefix become HTTP requests (X-90). Two clients,
            // neither following redirects: providers' own hosts, and absolute URLs, whose connections
            // are refused to private addresses unless the section allows them (OutboundAddressGuard).
            services.AddHttpClient(BifrostQL.Core.Modules.Cdc.HttpConnectorSink.ProviderClientName, client =>
                    client.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
                .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { AllowAutoRedirect = false });
            services.AddHttpClient(BifrostQL.Core.Modules.Cdc.HttpConnectorSink.UrlClientName, client =>
                    client.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
                .ConfigurePrimaryHttpMessageHandler(sp =>
                {
                    var settings = HttpSinkSettingsFor(sp);
                    var handler = new System.Net.Http.SocketsHttpHandler { AllowAutoRedirect = false };
                    if (settings is null || !settings.AllowPrivateNetworks)
                    {
                        // A proxy would make the connection, so the guard could not see the address.
                        handler.UseProxy = false;
                        handler.ConnectCallback = BifrostQL.Core.Modules.Cdc.OutboundAddressGuard.ConnectCallback(
                            allowLoopback: settings?.AllowLoopbackUrls == true);
                    }
                    return handler;
                });
            services.TryAddSingleton<BifrostQL.Core.Modules.Cdc.CdcSinkHealth>();
            // Its own registration, built only when the selector picks NATS, so the container
            // disposes the connection although the event sink handed out is the guard around it.
            services.TryAddSingleton(sp => new BifrostQL.Core.Modules.Cdc.NatsEventSink(
                new BifrostQL.Core.Modules.Cdc.NatsConnectionPublisher(new NATS.Client.Core.NatsConnection(
                    new NATS.Client.Core.NatsOpts
                    {
                        Url = sp.GetRequiredService<IConfiguration>()[BifrostQL.Core.Modules.Cdc.NatsEventSink.UrlConfigKey]!,
                    })),
                logger: sp.GetService<ILogger<BifrostQL.Core.Modules.Cdc.NatsEventSink>>()));
            services.TryAddSingleton<BifrostQL.Core.Modules.Cdc.IEventSink>(sp =>
            {
                var config = sp.GetRequiredService<IConfiguration>();
                var postmark = BifrostQL.Core.Modules.Cdc.PostmarkSinkSettings.FromConfiguration(config);
                var http = HttpSinkSettingsFor(sp);
                var sink = SelectDefaultCdcSink(sp, config);

                if (postmark is not null)
                {
                    var postmarkSink = new BifrostQL.Core.Modules.Cdc.PostmarkEventSink(
                        sp.GetRequiredService<System.Net.Http.IHttpClientFactory>()
                            .CreateClient(BifrostQL.Core.Modules.Cdc.PostmarkEventSink.HttpClientName),
                        postmark,
                        sp.GetService<ILogger<BifrostQL.Core.Modules.Cdc.PostmarkEventSink>>());
                    // A rate limit, a 5xx or an outage backs Postmark off as a whole, so queued
                    // emails are not each sent into the same refusal; other sinks keep draining.
                    // A rejected token, sender or account pauses it instead, holding every email until
                    // the configuration is fixed; the health registry reports both states.
                    var guardedPostmark = Guarded(sp, "postmark", postmarkSink);
                    WatchPostmarkReload(config, postmarkSink, guardedPostmark,
                        sp.GetService<ILogger<BifrostQL.Core.Modules.Cdc.PostmarkEventSink>>());
                    sink = new BifrostQL.Core.Modules.Cdc.AggregatePrefixRoutingSink(
                        postmark.AggregatePrefix,
                        guardedPostmark,
                        sink,
                        sp.GetService<ILogger<BifrostQL.Core.Modules.Cdc.AggregatePrefixRoutingSink>>());
                }

                if (http is not null)
                {
                    var clients = sp.GetRequiredService<System.Net.Http.IHttpClientFactory>();
                    var httpSink = new BifrostQL.Core.Modules.Cdc.HttpConnectorSink(
                        clients.CreateClient(BifrostQL.Core.Modules.Cdc.HttpConnectorSink.ProviderClientName),
                        clients.CreateClient(BifrostQL.Core.Modules.Cdc.HttpConnectorSink.UrlClientName),
                        http,
                        BifrostQL.Core.Modules.Connectors.ConnectorSettings.FromConfiguration(config),
                        () => sp.GetService<BifrostQL.Core.Crypto.EnvelopeKeyManager>(),
                        sp.GetService<TimeProvider>(),
                        sp.GetService<ILogger<BifrostQL.Core.Modules.Cdc.HttpConnectorSink>>());
                    sink = new BifrostQL.Core.Modules.Cdc.AggregatePrefixRoutingSink(
                        http.AggregatePrefix,
                        httpSink,
                        sink,
                        sp.GetService<ILogger<BifrostQL.Core.Modules.Cdc.AggregatePrefixRoutingSink>>());
                }

                return sink!; // null when nothing is configured — the dispatcher tolerates a null sink and idles.
            });

            // The retry budget and back-off come from the `Cdc:Delivery` section (default: retry a
            // failing row for 72 hours, back off 1 s doubling to 5 min). A value that does not parse
            // fails startup here, naming the key.
            services.TryAddSingleton(sp => new BifrostQL.Core.Modules.Cdc.OutboxDispatcher(
                sp.GetRequiredService<Core.Schema.PathCache<GraphQL.Inputs>>(),
                sp.GetService<BifrostQL.Core.Modules.Cdc.IEventSink>(),
                jitter: null,
                logger: sp.GetService<ILogger<BifrostQL.Core.Modules.Cdc.OutboxDispatcher>>(),
                delivery: BifrostQL.Core.Modules.Cdc.OutboxDeliverySettings.FromConfiguration(
                    sp.GetRequiredService<IConfiguration>())));
            // The supported replay of dead-lettered rows (OutboxRequeue.RequeueAsync).
            services.TryAddSingleton(sp => new BifrostQL.Core.Modules.Cdc.OutboxRequeue(
                sp.GetRequiredService<Core.Schema.PathCache<GraphQL.Inputs>>(),
                sp.GetService<BifrostQL.Core.Modules.Cdc.OutboxDispatcher>()));
            services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(sp =>
                new DetachedLoopHostedService(
                    "cdc-outbox-dispatcher",
                    sp.GetRequiredService<BifrostQL.Core.Modules.Cdc.OutboxDispatcher>().RunAsync,
                    sp.GetService<ILogger<DetachedLoopHostedService>>()));
            services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(sp =>
                new DetachedLoopHostedService(
                    "deferred-outbox-release",
                    ct => DeferredOutboxReleaseLoop.RunAsync(
                        sp.GetRequiredService<Core.Schema.PathCache<GraphQL.Inputs>>(),
                        sp.GetService<ILogger<DetachedLoopHostedService>>(),
                        ct),
                    sp.GetService<ILogger<DetachedLoopHostedService>>()));

            // The metadata-driven retention purge is a background worker in the same shape as the
            // CDC dispatcher (Core engine + thin IHostedService wrapper), so it is registered here
            // on the same host-common hook. It reuses the shared scoped read/write seams, so every
            // purge delete is pipeline-routed and per-tenant-scoped; a host with no retain/ttl
            // metadata idles without touching the database and picks up a reload that adds one.
            RegisterRetentionPurgeServices(services);
            RegisterTransferServices(services);
        }

        // A configuration reload (a rotated token, a confirmed sender) swaps the Postmark sink's
        // settings and resumes a paused sink at once. A reloaded section that does not parse is
        // refused with an error and the sink keeps the settings it has.
        private static void WatchPostmarkReload(
            IConfiguration config,
            BifrostQL.Core.Modules.Cdc.PostmarkEventSink sink,
            BifrostQL.Core.Modules.Cdc.GuardedEventSink guard,
            ILogger? logger)
        {
            Microsoft.Extensions.Primitives.ChangeToken.OnChange(config.GetReloadToken, () =>
            {
                try
                {
                    var next = BifrostQL.Core.Modules.Cdc.PostmarkSinkSettings.FromConfiguration(config);
                    if (next is null)
                        return; // The section was removed; the sink is only built at startup.
                    sink.UpdateSettings(next);
                    guard.Resume("its configuration reloaded");
                }
                catch (InvalidOperationException ex)
                {
                    // The parser's messages name keys, never the token's value.
                    logger?.LogError("The reloaded '{Section}' section was refused ({Error}); the Postmark sink keeps its previous settings.",
                        BifrostQL.Core.Modules.Cdc.PostmarkSinkSettings.SectionKey, ex.Message);
                }
            });
        }

        // The `Cdc:Http` section, with loopback URLs allowed only in the Development environment.
        private static BifrostQL.Core.Modules.Cdc.HttpSinkSettings? HttpSinkSettingsFor(IServiceProvider sp)
        {
            var settings = BifrostQL.Core.Modules.Cdc.HttpSinkSettings.FromConfiguration(sp.GetRequiredService<IConfiguration>());
            if (settings is null)
                return null;
            var development = sp.GetService<Microsoft.Extensions.Hosting.IHostEnvironment>()?.EnvironmentName
                is { } name && string.Equals(name, "Development", StringComparison.OrdinalIgnoreCase);
            return development ? settings.WithLoopbackUrls() : settings;
        }

        // The single webhook/NATS choice (CdcSinkSelector): NATS, then webhook, then none (null).
        private static BifrostQL.Core.Modules.Cdc.IEventSink? SelectDefaultCdcSink(IServiceProvider sp, IConfiguration config)
        {
            var natsUrl = config[BifrostQL.Core.Modules.Cdc.NatsEventSink.UrlConfigKey];
            var webhookUrl = config[BifrostQL.Core.Modules.Cdc.WebhookEventSink.EndpointConfigKey];

            return BifrostQL.Core.Modules.Cdc.CdcSinkSelector.Select(
                natsUrl,
                buildNats: () => Guarded(sp, BifrostQL.Core.Modules.Cdc.NatsEventSink.SinkName,
                    sp.GetRequiredService<BifrostQL.Core.Modules.Cdc.NatsEventSink>()),
                webhookUrl,
                buildWebhook: () =>
                {
                    if (!Uri.TryCreate(webhookUrl, UriKind.Absolute, out var endpoint))
                        throw new InvalidOperationException(
                            $"'{BifrostQL.Core.Modules.Cdc.WebhookEventSink.EndpointConfigKey}' is not an absolute URL: '{webhookUrl}'.");

                    var pathCache = sp.GetRequiredService<Core.Schema.PathCache<GraphQL.Inputs>>();
                    return Guarded(sp, BifrostQL.Core.Modules.Cdc.WebhookEventSink.SinkName, new BifrostQL.Core.Modules.Cdc.WebhookEventSink(
                        // A redirect is a failed delivery: it was counted as delivered and the event was lost.
                        new System.Net.Http.HttpClient(new System.Net.Http.SocketsHttpHandler { AllowAutoRedirect = false }),
                        endpoint,
                        // Awaited, never blocked: the first delivery after a cache reset
                        // triggers the endpoint's full model load here. Resolves from the
                        // first endpoint by path — the same one the OutboxDispatcher drains, which
                        // warns when more than one endpoint is registered (CDC is
                        // single-endpoint; secret and outbox stay coupled to that one).
                        activeSecrets: async cancellationToken =>
                        {
                            // WaitAsync because PathCache has no token-aware overload: a
                            // delivery cancelled mid model-load (dispatcher shutdown, hung DB)
                            // must stop waiting even though the underlying load runs on.
                            var inputs = await pathCache.GetFirstValueAsync().WaitAsync(cancellationToken);
                            var model = inputs is not null && inputs.TryGetValue("model", out var m)
                                ? m as BifrostQL.Core.Model.IDbModel
                                : null;
                            return BifrostQL.Core.Modules.Cdc.WebhookEventSink.ParseSecrets(
                                model?.GetMetadataValue(BifrostQL.Core.Model.MetadataKeys.Cdc.WebhookSecret));
                        },
                        logger: sp.GetService<ILogger<BifrostQL.Core.Modules.Cdc.WebhookEventSink>>()));
                }); // null when neither URL is set.
        }

        // Every built-in sink but the HTTP connector (whose requests go to many hosts) is guarded
        // and shown in the host's health check.
        private static BifrostQL.Core.Modules.Cdc.GuardedEventSink Guarded(
            IServiceProvider sp, string name, BifrostQL.Core.Modules.Cdc.IEventSink sink)
        {
            var guarded = new BifrostQL.Core.Modules.Cdc.GuardedEventSink(
                name,
                sink,
                BifrostQL.Core.Modules.Cdc.OutboxDeliverySettings.FromConfiguration(sp.GetRequiredService<IConfiguration>()),
                sp.GetService<TimeProvider>(),
                logger: sp.GetService<ILogger<BifrostQL.Core.Modules.Cdc.GuardedEventSink>>());
            sp.GetRequiredService<BifrostQL.Core.Modules.Cdc.CdcSinkHealth>().Register(guarded);
            return guarded;
        }

        /// <summary>
        /// Refuses an endpoint's load when its outbox drains to the host's webhook and its model
        /// has no active <c>webhook-secret</c>: a delivery is never sent unsigned, so none would
        /// ever go. Checked here and not by the model's own validation, because the webhook is the
        /// host's configuration. Only the outbox of the first endpoint by path is drained, so only it is asked.
        /// </summary>
        internal static void RequireWebhookSecret(
            IServiceProvider sp, Core.Schema.PathCache<GraphQL.Inputs> endpoints, string endpointPath, BifrostQL.Core.Model.IDbModel model)
        {
            if (endpoints.Paths[0] != endpointPath
                || string.IsNullOrWhiteSpace(model.GetMetadataValue(BifrostQL.Core.Model.MetadataKeys.Cdc.OutboxTable))
                || BifrostQL.Core.Modules.Cdc.WebhookEventSink.ParseSecrets(
                    model.GetMetadataValue(BifrostQL.Core.Model.MetadataKeys.Cdc.WebhookSecret)).Count > 0)
                return;
            // Building the sink registers it; a host's own sink, or NATS, leaves the webhook out.
            sp.GetService<BifrostQL.Core.Modules.Cdc.IEventSink>();
            var webhook = sp.GetService<BifrostQL.Core.Modules.Cdc.CdcSinkHealth>()?.Statuses
                .Any(s => s.Name == BifrostQL.Core.Modules.Cdc.WebhookEventSink.SinkName);
            if (webhook == true)
                throw new BifrostQL.Core.Model.ModelConfigValidationException(
                    $":root [{BifrostQL.Core.Model.MetadataKeys.Cdc.WebhookSecret}]: no secret is set, but " +
                    $"'{BifrostQL.Core.Modules.Cdc.WebhookEventSink.EndpointConfigKey}' sends the outbox's events to a webhook, and a " +
                    "delivery is never sent unsigned. Set the secret the receiver checks signatures with.");
        }

        /// <summary>
        /// Registers the metadata-driven retention purge engine
        /// (<see cref="BifrostQL.Core.Modules.Retention.RetentionPurgeEngine"/>) and its
        /// <see cref="Microsoft.Extensions.Hosting.IHostedService"/> wrapper. The engine resolves
        /// the model/connection from the same <see cref="Core.Schema.PathCache{T}"/> the GraphQL
        /// middleware uses and routes every delete through the shared <see cref="IQueryIntentExecutor"/>
        /// / <see cref="IMutationIntentExecutor"/> seams — so a background purge cannot bypass the
        /// mutation pipeline or cross a tenant boundary. A host with no <c>retain</c>/<c>ttl</c>
        /// metadata idles without touching the database (one cached model lookup per poll
        /// interval), so a reload that adds retention is picked up. TryAdd so a host
        /// may register its own engine first.
        /// </summary>
        private static void RegisterRetentionPurgeServices(IServiceCollection services)
        {
            services.TryAddSingleton(sp => new BifrostQL.Core.Modules.Retention.RetentionPurgeEngine(
                sp.GetRequiredService<IQueryIntentExecutor>(),
                sp.GetRequiredService<IMutationIntentExecutor>(),
                sp.GetRequiredService<Core.Schema.PathCache<GraphQL.Inputs>>(),
                logger: sp.GetService<ILogger<BifrostQL.Core.Modules.Retention.RetentionPurgeEngine>>()));
            services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(sp =>
                new DetachedLoopHostedService(
                    "retention-purge",
                    sp.GetRequiredService<BifrostQL.Core.Modules.Retention.RetentionPurgeEngine>().RunAsync,
                    sp.GetService<ILogger<DetachedLoopHostedService>>()));
        }

        /// <summary>
        /// Registers what a file column's transfers need of the host: the addresses of the
        /// routes <see cref="BifrostQL.Server.Transfers.TransferMiddleware"/> serves (sealed
        /// with Data Protection) and the sweep of uploads nothing used. The sweep looks only at
        /// endpoints this host has loaded and reads nothing for a model that names no upload store.
        /// </summary>
        private static void RegisterTransferServices(IServiceCollection services)
        {
            services.AddDataProtection();
            services.AddHttpContextAccessor();
            services.TryAddSingleton(BifrostQL.Server.Transfers.TransferLimits.Default);
            services.TryAddSingleton(sp => new BifrostQL.Server.Transfers.TransferRoutes(
                sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(),
                sp.GetService<TimeProvider>() ?? TimeProvider.System,
                sp.GetService<Microsoft.AspNetCore.Http.IHttpContextAccessor>()));
            services.TryAddSingleton<BifrostQL.Core.Storage.Transfers.ITransferRoutes>(
                sp => sp.GetRequiredService<BifrostQL.Server.Transfers.TransferRoutes>());
            services.TryAddSingleton(sp => new BifrostQL.Core.Storage.Transfers.UploadSweep(
                sp.GetRequiredService<Core.Schema.PathCache<GraphQL.Inputs>>(),
                new BifrostQL.Core.Storage.FileStorageService(),
                sp.GetService<TimeProvider>(),
                sp.GetService<ILogger<BifrostQL.Core.Storage.Transfers.UploadSweep>>()));
            services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(sp =>
                new DetachedLoopHostedService(
                    "upload-sweep",
                    sp.GetRequiredService<BifrostQL.Core.Storage.Transfers.UploadSweep>().RunAsync,
                    sp.GetService<ILogger<DetachedLoopHostedService>>()));
        }

        /// <summary>
        /// Registers the opt-in S3 endpoint's options and its SigV4 verifier. The verifier
        /// resolves the host-supplied <see cref="BifrostQL.Server.S3.IS3AccessKeyStore"/> and
        /// the shared <see cref="IBifrostAuthContextFactory"/> from DI, so S3 identity is
        /// projected through the same fail-closed seam every other transport gate uses. The
        /// access-key store is deliberately NOT registered here — a deployment enabling the
        /// endpoint must supply one (there is no fallback identity source).
        /// </summary>
        public static void RegisterS3Services(IServiceCollection services, BifrostQL.Server.S3.S3Options options)
        {
            services.AddSingleton(options);
            services.AddSingleton(sp => new BifrostQL.Server.S3.S3SigV4Verifier(
                sp.GetRequiredService<BifrostQL.Server.S3.IS3AccessKeyStore>(),
                sp.GetRequiredService<IBifrostAuthContextFactory>(),
                sp.GetRequiredService<BifrostQL.Server.S3.S3Options>(),
                sp.GetService<TimeProvider>(),
                sp.GetService<ILogger<BifrostQL.Server.S3.S3SigV4Verifier>>()));

            // The list surface reads through the same IQueryIntentExecutor the GraphQL
            // and other adapters use, so tenant/soft-delete/policy filters are unskippable.
            services.AddSingleton(sp => new BifrostQL.Server.S3.S3Listing(
                sp.GetRequiredService<IQueryIntentExecutor>(),
                sp.GetRequiredService<BifrostQL.Server.S3.S3Options>(),
                sp.GetService<BifrostQL.Core.Storage.FileStorageService>(),
                sp.GetService<ILogger<BifrostQL.Server.S3.S3Listing>>(),
                sp.GetService<TimeProvider>()));

            // GetObject/HeadObject resolve the row through the same authorized read seam
            // (the FileObjectSeam) before touching storage, so visibility is decided by
            // the transformer pipeline, never by the adapter. PutObject/DeleteObject route
            // through the same seam's mutation path only when the deployment opts in via
            // S3Options.EnableWrites; the seam constructor logs the startup warning that
            // enabling the write surface is a posture change (invariant 7).
            services.AddSingleton(sp => new BifrostQL.Core.Storage.FileObjectSeam(
                sp.GetRequiredService<IQueryIntentExecutor>(),
                sp.GetRequiredService<IMutationIntentExecutor>(),
                sp.GetService<BifrostQL.Core.Storage.FileStorageService>(),
                new BifrostQL.Core.Storage.FileObjectSeamOptions
                {
                    Endpoint = options.Endpoint,
                    EnableWrites = options.EnableWrites,
                },
                sp.GetService<ILogger<BifrostQL.Core.Storage.FileObjectSeam>>()));
        }

        /// <summary>
        /// Registers the opt-in OData endpoint's options and its authenticator. The
        /// authenticator resolves the shared <see cref="IBifrostAuthContextFactory"/> and the
        /// optional host-supplied <see cref="BifrostQL.Server.OData.IODataBasicCredentialStore"/>
        /// from DI, so OData identity — Bearer or Basic — is projected through the same
        /// fail-closed seam every other transport gate uses. The Basic credential store is
        /// deliberately optional: a Bearer-only deployment registers none and Basic requests
        /// then fail closed with 401 (there is no fallback identity source).
        /// </summary>
        public static void RegisterODataServices(IServiceCollection services, BifrostQL.Server.OData.ODataOptions options)
        {
            services.AddSingleton(options);
            services.AddSingleton(sp => new BifrostQL.Server.OData.ODataAuthenticator(
                sp.GetRequiredService<IBifrostAuthContextFactory>(),
                sp.GetService<BifrostQL.Server.OData.IODataBasicCredentialStore>(),
                sp.GetService<ILogger<BifrostQL.Server.OData.ODataAuthenticator>>(),
                options: options)
            {
                ApiTokens = sp.GetService<BifrostQL.Server.Auth.ApiTokens.ApiTokenAuthenticator>(),
            });
        }

        /// <summary>
        /// Registers personal API tokens (<c>ApiTokens</c>): the token check, the
        /// <see cref="BifrostQL.Server.Auth.ApiTokens.ApiTokenSettings.Scheme"/> authentication
        /// scheme, and a selector that becomes the default authenticate scheme and sends a request
        /// whose bearer token carries the prefix to it, and every other request to the default it
        /// replaced (the bearer-or-cookie selector, the cookie, or the host's own). Runs after
        /// <see cref="RegisterGraphQlAndAuth"/>, so its PostConfigure sees the default that one chose.
        /// </summary>
        internal static void RegisterApiTokenServices(IServiceCollection services, BifrostQL.Server.Auth.ApiTokens.ApiTokenSettings settings)
        {
            services.AddSingleton(settings);
            services.AddSingleton(sp => new BifrostQL.Server.Auth.ApiTokens.ApiTokenAuthenticator(
                settings,
                sp.GetService<ILogger<BifrostQL.Server.Auth.ApiTokens.ApiTokenAuthenticator>>(),
                sp.GetService<TimeProvider>()));
            var forwarding = new ApiTokenSchemeForwarding();
            services.AddAuthentication()
                .AddScheme<BifrostQL.Server.Auth.ApiTokens.ApiTokenAuthenticationOptions,
                    BifrostQL.Server.Auth.ApiTokens.ApiTokenAuthenticationHandler>(
                    BifrostQL.Server.Auth.ApiTokens.ApiTokenSettings.Scheme, _ => { })
                .AddPolicyScheme(BifrostQL.Server.Auth.ApiTokens.ApiTokenSettings.SelectorScheme,
                    "BifrostQL API-token selector", o =>
                    {
                        o.ForwardDefaultSelector = context =>
                        {
                            var header = context.Request.Headers.Authorization.ToString();
                            return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                                   && settings.HasPrefix(header["Bearer ".Length..].Trim())
                                ? BifrostQL.Server.Auth.ApiTokens.ApiTokenSettings.Scheme
                                : forwarding.Inner;
                        };
                    });
            services.PostConfigure<AuthenticationOptions>(options =>
            {
                if (options.DefaultAuthenticateScheme == BifrostQL.Server.Auth.ApiTokens.ApiTokenSettings.SelectorScheme)
                    return;
                forwarding.Inner = options.DefaultAuthenticateScheme ?? options.DefaultScheme
                    ?? CookieAuthenticationDefaults.AuthenticationScheme;
                options.DefaultAuthenticateScheme = BifrostQL.Server.Auth.ApiTokens.ApiTokenSettings.SelectorScheme;
            });
        }

        /// <summary>
        /// Registers provider connections (<c>Connectors</c>): the settings the endpoints read, the
        /// outbound HTTP client (30-second timeout), Data Protection (which seals the OAuth
        /// <c>state</c>), and the envelope key manager the secret columns are sealed with.
        /// </summary>
        internal static void RegisterConnectorServices(IServiceCollection services, BifrostQL.Server.Connectors.ConnectorSettings settings)
        {
            services.AddSingleton(settings);
            services.AddDataProtection();
            services.AddHttpClient(BifrostQL.Server.Connectors.OAuthClient.HttpClientName, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
            });
            AddEnvelopeKeyManager(services);
        }

        /// <summary>
        /// Registers field encryption from the root <c>Encryption</c> section, for a host configured
        /// without code: <c>RootKey</c> (base64, 32 bytes, from the host's secret store) wraps the data
        /// keys, and <c>KeyDirectory</c> persists the wrapped data keys (<see cref="BifrostQL.Core.Crypto.FileDataEncryptionKeyStore"/>).
        /// A root key provider or key store the host registered in code wins. Both keys are required
        /// together: a root key with no durable store would lose every data key on restart.
        /// </summary>
        internal static void RegisterEncryptionFromConfiguration(IServiceCollection services, IConfiguration? configuration)
        {
            var section = configuration?.GetSection("Encryption");
            if (section is null || !section.Exists())
                return;
            var rootKey = section["RootKey"];
            var directory = section["KeyDirectory"];
            if (string.IsNullOrWhiteSpace(rootKey) || string.IsNullOrWhiteSpace(directory))
                throw new InvalidOperationException(
                    "Encryption needs both RootKey (base64, 32 bytes) and KeyDirectory (where the wrapped data keys are kept).");
            BifrostQL.Core.Crypto.ConfigRootKeyProvider provider;
            try
            {
                provider = BifrostQL.Core.Crypto.ConfigRootKeyProvider.FromBase64(rootKey.Trim());
            }
            catch (ArgumentException)
            {
                // The message names the problem, never the value.
                throw new InvalidOperationException("Encryption:RootKey must be 32 bytes, base64-encoded (openssl rand -base64 32).");
            }
            services.TryAddSingleton<BifrostQL.Core.Crypto.IRootKeyProvider>(provider);
            services.TryAddSingleton<BifrostQL.Core.Crypto.IDataEncryptionKeyStore>(
                new BifrostQL.Core.Crypto.FileDataEncryptionKeyStore(directory.Trim()));
            AddEnvelopeKeyManager(services);
        }

        /// <summary>The authenticate scheme the API-token selector forwards every other request to.</summary>
        private sealed class ApiTokenSchemeForwarding
        {
            public string Inner { get; set; } = CookieAuthenticationDefaults.AuthenticationScheme;
        }

        /// <summary>
        /// Registers each protocol adapter type as a singleton plus a dedicated
        /// <see cref="Microsoft.Extensions.Hosting.IHostedService"/> wrapper, so the host
        /// starts/stops every adapter with its own lifecycle. Adapter types resolve their
        /// dependencies (IQueryIntentExecutor, IBifrostAuthContextFactory, …) from DI.
        /// </summary>
        public static void RegisterProtocolAdapterServices(IServiceCollection services, IReadOnlyList<Type> adapterTypes)
        {
            foreach (var adapterType in adapterTypes)
            {
                var type = adapterType;
                services.TryAddSingleton(type);
                services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(sp =>
                    new ProtocolAdapterHostedService((IProtocolAdapter)sp.GetRequiredService(type)));
            }
        }

        /// <summary>
        /// Registers the GraphQL pipeline (System.Text.Json, the bounded depth/complexity
        /// analyzer, error logging) plus, when auth is enabled and JWT settings are bound, the
        /// cookie + OIDC authentication handlers. The complexity guard is applied even when
        /// unconfigured (secure defaults) to bound unauthenticated DoS from nested joins/aggregates.
        /// </summary>
        public static void RegisterGraphQlAndAuth(
            IServiceCollection services,
            bool isAuthEnabled,
            IConfigurationSection? jwtConfig,
            int maxDepth,
            int? maxComplexity,
            IConfigurationSection? loggingConfig)
        {
            // App endpoints await IPolicyGateAccessor.GetAsync for the request's gate. The gate is
            // built lazily, on the endpoint's await, because building it projects the caller (the
            // grant resolver is async) and loads the model (PathCache is async): a scoped
            // IPolicyGate DI factory could only block on both, and only routes that ask for a gate
            // may trigger a model load.
            services.AddScoped<IPolicyGateAccessor, PolicyGateAccessor>();
            // Link requests the login gate admits without sign-in are rate limited per address.
            // TryAdd, so a host registers its own BifrostLinkOptions first to tune it.
            services.TryAddSingleton<BifrostLinkOptions>();
            services.TryAddSingleton(sp => new LinkRateLimiter(sp.GetRequiredService<BifrostLinkOptions>()));
            // Lets the accessor tell the root provider from a scope: a root-resolved accessor throws.
            services.TryAddScoped<ScopeSentinel>();
            services.TryAddSingleton<RootScopeSentinel>();
            // Single identity seam for every transport gate (HTTP, binary WebSocket,
            // protocol frontend, workflow endpoints). TryAdd so a host can substitute
            // its own factory before AddBifrostQL runs.
            services.TryAddSingleton<IBifrostAuthContextFactory, BifrostAuthContextFactory>();

            // The feed front-door identity seam (slice 4 mounts the endpoint over it). It resolves the
            // shared auth factory and the OPTIONAL host-supplied IFeedCredentialStore, so feed identity
            // — Bearer or scoped token — projects through the same fail-closed seam every other
            // transport gate uses. The store is deliberately optional: a deployment that registers none
            // accepts only Bearer identities and every scoped-token feed request fails closed with 401.
            services.TryAddSingleton(sp => new BifrostQL.Server.Feeds.FeedAuthenticator(
                sp.GetRequiredService<IBifrostAuthContextFactory>(),
                sp.GetService<BifrostQL.Server.Feeds.IFeedCredentialStore>(),
                sp.GetService<ILogger<BifrostQL.Server.Feeds.FeedAuthenticator>>()));

            // A write naming a read-only column is refused as read-only, not as an unknown field.
            services.AddSingleton<GraphQL.DI.IConfigureExecution, BifrostQL.Core.Schema.ReadOnlyColumnWriteRefusal>();
            // A read-only caller (a read-only API token, or a user-context row marked read_only)
            // has its mutation operations refused before any field runs.
            services.AddSingleton<GraphQL.DI.IConfigureExecution, BifrostQL.Core.Schema.ReadOnlyCallerRefusal>();
            // Before AddGraphQL, which would register GraphQL.NET's. TryAdd: a host's own provider wins.
            services.TryAddSingleton<GraphQL.Execution.IErrorInfoProvider, BifrostErrorInfoProvider>();
            services.AddGraphQL(b => b
                    // Variables keep a number no decimal or double holds exactly as its own
                    // token, so a JSON column stores it verbatim (ExactNumberInputsJsonConverter).
                    // A NaN or infinity in a float column writes as "NaN"/"Infinity"/"-Infinity" (WireJson).
                    .AddSystemTextJson(o =>
                    {
                        o.Converters.Add(new BifrostQL.Core.Schema.ExactNumberInputsJsonConverter());
                        BifrostQL.Core.Utils.WireJson.Configure(o);
                    })
                    .AddComplexityAnalyzer(c => GraphQlComplexityLimits.Apply(c, maxDepth, maxComplexity))
                    // Only the keys present in BifrostQL:Logging override: a BifrostLoggingConfiguration
                    // the host registered before AddBifrostQL is the starting point (AddBifrostLogging).
                    .AddBifrostErrorLogging(options =>
                    {
                        if (loggingConfig?["EnableQueryLogging"] is not null)
                            options.EnableQueryLogging = loggingConfig.GetValue<bool>("EnableQueryLogging");
                        if (loggingConfig?["SlowQueryThresholdMs"] is not null)
                            options.SlowQueryThresholdMs = loggingConfig.GetValue<int>("SlowQueryThresholdMs");
                        if (loggingConfig?["LogSql"] is not null)
                            options.LogSql = loggingConfig.GetValue<bool>("LogSql");
                    })
            );

            // JwtSettings:Mapper names the built-in OIDC claim mapper for JwtSettings:Authority.
            // Parsed whenever the section is bound, so a typo fails startup even with auth off.
            var configuredMapper = ConfiguredOidcMapper(jwtConfig);
            if (isAuthEnabled && configuredMapper is { } mapperPair)
                BifrostServiceCollectionExtensions.AddOidcIssuerMappers(services, new[] { mapperPair });

            // JwtSettings:Bearer registers bearer-token validation. Parsed whenever the section is
            // bound, like Mapper, so a section that cannot validate tokens safely fails startup.
            var bearer = BifrostQL.Server.Auth.JwtBearerSettings.FromConfiguration(jwtConfig);
            if (isAuthEnabled && bearer is { Mapper: { } bearerMapper })
                BifrostServiceCollectionExtensions.AddOidcIssuerMappers(services, new[]
                {
                    new KeyValuePair<string, BifrostQL.Server.Auth.IOidcClaimMapper>(bearer.MapperIssuer!, bearerMapper),
                });

            // JwtSettings:SignOutPath / SignOutOfProvider: the OIDC login's sign-out route. Parsed
            // whenever the section is bound; UseBifrostQL maps it when the settings are registered.
            var signOut = jwtConfig is null ? null : BifrostQL.Server.Auth.OidcSignOutSettings.FromConfiguration(jwtConfig);
            // JwtSettings:RetainRequestUrl: where the login gate returns a browser after sign-in.
            // Parsed whenever the section is bound, like the sign-out settings.
            var loginReturn = jwtConfig is null ? null : BifrostQL.Server.Auth.LoginReturnSettings.FromConfiguration(jwtConfig);

            if (isAuthEnabled && jwtConfig is not null)
            {
                services.AddSingleton(signOut!);
                services.AddSingleton(loginReturn!);
                var scopes = new HashSet<string>() { "openid" };
                foreach (var scope in (jwtConfig["Scopes"] ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    scopes.Add(scope);
                }
                // Bifrost's cookie/OIDC login fills in the default schemes only where the host
                // chose none, and does it in PostConfigure, after every host Configure. Setting
                // DefaultAuthenticateScheme outright (as this used to) overrode a host's
                // AddAuthentication(JwtBearerDefaults.AuthenticationScheme) whichever came first,
                // so the authentication guide's bearer setup answered every valid token with 401.
                services.AddAuthentication();
                services.PostConfigure<AuthenticationOptions>(options =>
                {
                    // With JwtSettings:Bearer the default is the bearer-or-cookie selector, so one
                    // host answers both a bearer header and the login cookie. A cookie default
                    // (AddBifrostLocalAuth sets one) is what the selector does for every request
                    // without a bearer header, so it gives way to the selector too.
                    var hostDefault = options.DefaultScheme ?? CookieAuthenticationDefaults.AuthenticationScheme;
                    if (bearer is not null && hostDefault == CookieAuthenticationDefaults.AuthenticationScheme)
                        hostDefault = BifrostQL.Server.Auth.JwtBearerSettings.SelectorScheme;
                    options.DefaultAuthenticateScheme ??= hostDefault;
                    options.DefaultChallengeScheme ??= hostDefault;
                    // The OIDC login always signs in to the cookie, whatever the host's default.
                    options.DefaultSignInScheme ??= CookieAuthenticationDefaults.AuthenticationScheme;
                });
                AddCookieScheme(services);
                bearer?.Register(services);
                // The OIDC login exists only when JwtSettings names a client. A bearer-only section
                // registers no OIDC scheme: AuthenticationMiddleware validates every remote scheme's
                // options on each request, so an OIDC scheme with no ClientId answered every
                // request, bearer ones included, with 500. UseUiAuth answers 401 when it is absent.
                if (string.IsNullOrWhiteSpace(jwtConfig["ClientId"]))
                {
                    if (signOut!.SignOutOfProvider)
                        throw new InvalidOperationException(
                            "JwtSettings:SignOutOfProvider is true, but no OIDC login is configured " +
                            "(JwtSettings:ClientId is empty), so there is no provider to sign out of.");
                    return;
                }
                services
                    .AddAuthentication()
                    .AddOpenIdConnect("oauth2", options =>
                    {
                        options.Authority = jwtConfig["Authority"];
                        options.ClientId = jwtConfig["ClientId"];
                        options.ClientSecret = jwtConfig["ClientSecret"];
                        options.ResponseType = OpenIdConnectResponseType.Code;
                        options.Scope.Clear();
                        foreach (var scope in scopes)
                        {
                            options.Scope.Add(scope);
                        }
                        if (!string.IsNullOrWhiteSpace(jwtConfig["Callback"]))
                            options.CallbackPath = new PathString(jwtConfig["Callback"]);
                        if (!string.IsNullOrWhiteSpace(jwtConfig["ClaimsIssuer"]))
                            options.ClaimsIssuer = jwtConfig["ClaimsIssuer"];
                        options.GetClaimsFromUserInfoEndpoint = true;
                        // Keep the id_token's `iss` on the cookie principal. ASP.NET deletes it by
                        // default (a DeleteClaimAction), but UseUiAuth and BifrostContext pick the
                        // claim mapper by it: without it a JwtSettings:Mapper or
                        // AddBifrostOidcClaimMappers mapper never ran on this login, and the
                        // principal was read through the local claim shape instead.
                        options.ClaimActions.Remove("iss");
                        options.TokenValidationParameters = new Microsoft.IdentityModel.Tokens.TokenValidationParameters
                        {
                            NameClaimType = ClaimTypes.NameIdentifier,
                        };
                    });
            }
        }

        /// <summary>
        /// The issuer-to-mapper pair <c>JwtSettings:Mapper</c> asks for, keyed by
        /// <c>JwtSettings:Authority</c> without a trailing slash (the form OIDC providers stamp
        /// into <c>iss</c>), or null when no mapper is configured. An unknown mapper name, or a
        /// mapper with no authority, throws <see cref="InvalidOperationException"/>.
        /// </summary>
        internal static KeyValuePair<string, BifrostQL.Server.Auth.IOidcClaimMapper>? ConfiguredOidcMapper(IConfigurationSection? jwtConfig)
        {
            var name = jwtConfig?["Mapper"];
            if (string.IsNullOrWhiteSpace(name))
                return null;

            if (!BifrostQL.Server.Auth.OidcClaimMapperBuilder.TryCreateNamed(name, out var mapper))
                throw new InvalidOperationException(
                    "JwtSettings:Mapper: " + BifrostQL.Server.Auth.OidcClaimMapperBuilder.UnknownMapperMessage(name));

            var authority = jwtConfig!["Authority"]?.Trim().TrimEnd('/');
            if (string.IsNullOrWhiteSpace(authority))
                throw new InvalidOperationException(
                    "JwtSettings:Mapper is set but JwtSettings:Authority is empty. The mapper is registered for the issuer the authority names.");
            return new KeyValuePair<string, BifrostQL.Server.Auth.IOidcClaimMapper>(authority, mapper!);
        }

        /// <summary>
        /// Adds the <see cref="CookieAuthenticationDefaults.AuthenticationScheme"/> cookie scheme once per
        /// service collection. <c>AddBifrostQL</c> (for its OIDC login) and <c>AddBifrostLocalAuth</c>
        /// both sign in to that scheme; registering it twice failed the host with "Scheme already
        /// exists: Cookies", so each calls this and configures the cookie options on its own.
        /// </summary>
        internal static void AddCookieScheme(IServiceCollection services)
        {
            if (services.Any(d => d.ServiceType == typeof(BifrostCookieSchemeMarker)))
                return;
            services.AddSingleton<BifrostCookieSchemeMarker>();
            services.AddAuthentication().AddCookie();
        }
    }

    /// <summary>Marks the one registration of Bifrost's cookie scheme in a service collection.</summary>
    internal sealed class BifrostCookieSchemeMarker
    {
    }

    /// <summary>
    /// One generic host for every detached background loop (CDC outbox drain, deferred-outbox
    /// release, retention purge): the loop is launched detached on start so a slow first pass
    /// never blocks host start, cancelled on graceful shutdown, and — unlike the per-loop
    /// wrappers it replaces — every loop fault is LOGGED and the loop task is observed at
    /// shutdown, so a faulting loop can never die silently. A cancellation that escapes the
    /// loop body during shutdown (e.g. from a retry delay) is a clean exit, not a fault.
    /// </summary>
    internal sealed class DetachedLoopHostedService : Microsoft.Extensions.Hosting.IHostedService
    {
        private readonly string _name;
        private readonly Func<CancellationToken, Task> _loop;
        private readonly ILogger? _logger;
        private readonly CancellationTokenSource _stopping = new();
        private Task? _loopTask;

        public DetachedLoopHostedService(string name, Func<CancellationToken, Task> loop, ILogger? logger = null)
        {
            _name = name ?? throw new ArgumentNullException(nameof(name));
            _loop = loop ?? throw new ArgumentNullException(nameof(loop));
            _logger = logger;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _loopTask = RunObservedAsync();
            return Task.CompletedTask;
        }

        private async Task RunObservedAsync()
        {
            try
            {
                await _loop(_stopping.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
                // Graceful shutdown: a cancellation escaping the loop body (e.g. from a retry
                // delay) is a clean exit.
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Detached loop {LoopName} faulted.", _name);
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            _stopping.Cancel();
            if (_loopTask is null)
                return;

            // Await the loop's exit, but do not hang shutdown if it is mid-delay: give up when
            // the host's own shutdown token trips. RunObservedAsync captures and logs every
            // fault, so awaiting the completed task can never throw — the fault is observed.
            var completed = await Task.WhenAny(_loopTask, Task.Delay(Timeout.Infinite, cancellationToken));
            if (completed == _loopTask)
                await _loopTask;
        }
    }

    /// <summary>
    /// The deferred-outbox release loop body: periodically releases expired deferred CDC holds.
    /// Non-shutdown faults are logged and retried after a delay; a cancellation escaping the
    /// retry delay during shutdown is treated as a clean exit by
    /// <see cref="DetachedLoopHostedService"/>.
    /// </summary>
    internal static class DeferredOutboxReleaseLoop
    {
        public static async Task RunAsync(
            Core.Schema.PathCache<GraphQL.Inputs> paths, ILogger? logger, CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var inputs = await paths.GetFirstValueAsync();
                    if (inputs is not null
                        && inputs.TryGetValue("model", out var modelValue) && modelValue is BifrostQL.Core.Model.IDbModel model
                        && inputs.TryGetValue("connFactory", out var factoryValue) && factoryValue is BifrostQL.Core.Model.IDbConnFactory factory)
                        await new BifrostQL.Core.Modules.Cdc.DeferredOutboxReleaseEngine(model, factory)
                            .ReleaseOnceAsync(DateTimeOffset.UtcNow, cancellationToken);
                    await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Core.Schema.ConnectionNotConfiguredException)
                {
                    // A host started without a connection (the desktop UI before the user
                    // connects): idle, not a failure. Logging it at Error put a stack trace in
                    // the log every 5 s before any database was chosen (UI-029).
                    logger?.LogDebug("Deferred outbox release idle: no database connection configured yet.");
                    await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
                }
                catch (Exception ex)
                {
                    logger?.LogError(ex, "Deferred outbox release pass failed; retrying.");
                    await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
                }
            }
        }
    }
}
