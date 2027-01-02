using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Schema;
using GraphQL;
using GraphQL.Types;

namespace BifrostQL.Core.Resolvers;

/// <summary>
/// A protocol-adapter read request expressed directly as a programmatic
/// <see cref="GqlObjectQuery"/> — no GraphQL text, no <see cref="SqlVisitor"/>.
/// Adapters (OData, gRPC, custom binary ops, …) build the query tree from their
/// own wire format and hand it to <see cref="IQueryIntentExecutor"/>.
/// </summary>
public sealed class QueryIntent
{
    /// <summary>
    /// The programmatic query tree to execute. Build it against the model
    /// returned by <see cref="IQueryIntentExecutor.GetModelAsync(string?, IDictionary{string, object?}?)"/> for the same
    /// endpoint and the same <see cref="UserContext"/> (its profile picks the model),
    /// so <see cref="GqlObjectQuery.DbTable"/> references the cached
    /// model the intent executes against.
    /// </summary>
    public required GqlObjectQuery Query { get; init; }

    /// <summary>
    /// Authenticated caller context (tenant id, user id, roles, …). Security
    /// filter transformers read this; an intent with a missing tenant context on
    /// a tenant-filtered table fails closed exactly like a GraphQL request.
    /// </summary>
    public IDictionary<string, object?> UserContext { get; init; } = new Dictionary<string, object?>();

    /// <summary>
    /// The registered GraphQL endpoint path (e.g. <c>/graphql</c>) whose cached
    /// DbModel/schema/connection the intent executes against. Null selects the
    /// single registered endpoint; with multiple endpoints registered it is
    /// required, and an unknown path fails fast — never a silent fallback to a
    /// different database.
    /// </summary>
    public string? Endpoint { get; init; }

    /// <summary>
    /// Lets the intent read one of the endpoint's <c>visibility: hidden</c> tables. Only
    /// BifrostQL.Core's internals can produce a value — see <see cref="Resolvers.HiddenTableAccess"/>;
    /// without it a hidden table is the same sanitized miss as an unknown one.
    /// </summary>
    public HiddenTableAccess? HiddenTableAccess { get; init; }

    /// <summary>
    /// Set on an engine's own read that no caller makes, see <see cref="Auth.CallerRuleExemption"/>.
    /// </summary>
    internal Auth.CallerRuleExemption? CallerRuleExemption { get; init; }
}

/// <summary>
/// Materialized result of a query intent: the root result set's rows (column
/// name → value, converted with the same <see cref="ReaderEnum.DbConvert"/>
/// coercions GraphQL responses get) plus the executed parameterized SQL text
/// for diagnostics/auditing.
/// </summary>
public sealed class QueryIntentResult
{
    public required IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows { get; init; }

    /// <summary>
    /// Unpaged total row count; populated only when the intent set
    /// <see cref="GqlObjectQuery.IncludeResult"/>.
    /// </summary>
    public int? TotalCount { get; init; }

    /// <summary>
    /// The executed SQL (parameter placeholders, never inlined values).
    /// </summary>
    public required string Sql { get; init; }
}

/// <summary>
/// A pivot (cross-tab) read for a programmatic caller: the request
/// <see cref="PivotRequest.Create"/> builds from columns of <see cref="Table"/>, which must
/// come from the model <see cref="IQueryIntentExecutor.GetModelAsync(string?, IDictionary{string, object?}?)"/>
/// returned for the same endpoint and user context, as for a <see cref="QueryIntent"/>.
/// </summary>
public sealed class PivotIntent
{
    /// <summary>The table to pivot, from the model the intent executes against.</summary>
    public required IDbTable Table { get; init; }

    /// <summary>The pivot: row keys, pivot and value columns, aggregate, filter and row limit.</summary>
    public required PivotRequest Request { get; init; }

    /// <inheritdoc cref="QueryIntent.UserContext"/>
    public IDictionary<string, object?> UserContext { get; init; } = new Dictionary<string, object?>();

    /// <inheritdoc cref="QueryIntent.Endpoint"/>
    public string? Endpoint { get; init; }
}

/// <summary>
/// Read-only execution entry point for protocol adapters. Implementations MUST
/// route execution through <see cref="ISqlExecutionManager.ExecuteIntentAsync"/>
/// so the security transformer pipeline (tenant isolation, soft-delete, policy
/// row scope, column read guards) is applied unconditionally — an adapter has no
/// API surface to skip it. Mutations are out of scope by design.
/// </summary>
public interface IQueryIntentExecutor
{
    /// <summary>
    /// Resolves the cached <see cref="IDbModel"/> for an endpoint so an adapter
    /// can build <see cref="GqlObjectQuery"/> trees against the same model
    /// instance the intent will execute with. Fails fast on unknown endpoints.
    /// </summary>
    Task<IDbModel> GetModelAsync(string? endpoint = null);

    /// <summary>
    /// Resolves the model an intent carrying <paramref name="userContext"/> executes against: the
    /// model of the profile stamped in it (<see cref="BifrostProfile.UserContextKey"/>), or the
    /// endpoint's base model when none is stamped. Build the query for
    /// <see cref="ExecuteAsync"/> against this model with the same user context: a query built
    /// against a different profile's model is refused, never run under the wrong profile's
    /// metadata. A stamped profile the endpoint cannot serve throws a
    /// <see cref="BifrostExecutionError"/> with constant text.
    /// </summary>
    Task<IDbModel> GetModelAsync(string? endpoint, IDictionary<string, object?>? userContext)
        => GetModelAsync(endpoint);

    /// <summary>
    /// Executes a read intent: resolves the endpoint's cached model/connection,
    /// applies all registered filter transformers and column read guards, then
    /// runs the parameterized SQL. Unknown endpoint or table throws; there is no
    /// fallback. A query built against a model the endpoint no longer serves (a schema
    /// reload or reset landed after <see cref="GetModelAsync(string?, IDictionary{string, object?}?)"/>) throws a
    /// <see cref="BifrostExecutionError"/> with <see cref="QueryIntentExecutor.StaleModelMessage"/>
    /// rather than run under the replaced model's rules; build the query again and resend it.
    /// </summary>
    Task<QueryIntentResult> ExecuteAsync(QueryIntent intent, CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes a pivot intent through <see cref="ISqlExecutionManager.ResolvePivotIntentAsync"/>:
    /// the GraphQL <c>&lt;table&gt;Pivot</c> field's execution, with the same model resolution,
    /// stale-model and hidden-column refusals as <see cref="ExecuteAsync"/>. Returns the
    /// <c>{ pivotColumn, rowKeys, columns, nullColumn, rows, truncated }</c> payload. Implementations that
    /// predate the pivot seam throw <see cref="NotSupportedException"/>.
    /// </summary>
    Task<IReadOnlyDictionary<string, object?>> ExecutePivotAsync(PivotIntent intent, CancellationToken cancellationToken = default)
        => throw new NotSupportedException($"{GetType().Name} does not execute pivot intents.");
}

/// <summary>
/// Default <see cref="IQueryIntentExecutor"/>: a thin composition over the
/// existing plumbing. Endpoint resolution reuses the same <see cref="PathCache{T}"/>
/// the HTTP middleware and binary transport key their schemas by; execution is
/// delegated to <see cref="SqlExecutionManager"/>, which owns transformer
/// application — this class deliberately has no code path that could run SQL
/// without it.
/// </summary>
public sealed class QueryIntentExecutor : IQueryIntentExecutor
{
    /// <summary>
    /// Client-safe text of a read whose query was built against a model the endpoint replaced
    /// (a schema reload or reset landed between <see cref="GetModelAsync(string?, IDictionary{string, object?}?)"/> and
    /// <see cref="ExecuteAsync"/>). Sending the request again builds it against the current model.
    /// </summary>
    public const string StaleModelMessage =
        "The schema was reloaded while this request ran; send the request again.";

    /// <summary>
    /// The <see cref="BifrostExecutionError.ErrorCode"/> of the <see cref="StaleModelMessage"/>
    /// refusal. Every front door answers it as retryable rather than as an internal error:
    /// OData 503 with <c>Retry-After</c>, pgwire SQLSTATE 40001, RESP <c>-TRYAGAIN</c>, LDAP busy,
    /// gRPC UNAVAILABLE, MCP <c>schema_reloaded</c>.
    /// </summary>
    public const string StaleModelCode = "SCHEMA_RELOADED";

    private readonly PathCache<Inputs> _endpoints;
    private readonly IQueryTransformerService _transformerService;
    private readonly IQueryObservers? _observers;
    private readonly IServiceProvider? _services;
    // Both services are singletons (or absent) and this executor is itself a singleton,
    // so resolve each once — adapters call ExecuteAsync per wire command, and two
    // container lookups per read showed up in the RESP benchmark profile.
    private readonly Lazy<BifrostQL.Core.Observers.EngineMetrics?> _engineMetrics;
    private readonly Lazy<BifrostQL.Core.Crypto.EnvelopeKeyManager?> _keyManager;

    public QueryIntentExecutor(
        PathCache<Inputs> endpoints,
        IQueryTransformerService transformerService,
        IQueryObservers? observers = null,
        IServiceProvider? services = null)
    {
        _endpoints = endpoints ?? throw new ArgumentNullException(nameof(endpoints));
        _transformerService = transformerService ?? throw new ArgumentNullException(nameof(transformerService));
        _observers = observers;
        _services = services;
        // Adapter reads never pass through the HTTP middleware, so wire the shared
        // sanitized-error sink from the host's container when it has logging.
        BifrostErrorSink.Attach(
            (_services?.GetService(typeof(Microsoft.Extensions.Logging.ILoggerFactory))
                as Microsoft.Extensions.Logging.ILoggerFactory)?.CreateLogger(nameof(BifrostErrorSink)));
        _engineMetrics = new Lazy<BifrostQL.Core.Observers.EngineMetrics?>(() =>
            _services?.GetService(typeof(BifrostQL.Core.Observers.EngineMetrics))
                as BifrostQL.Core.Observers.EngineMetrics);
        _keyManager = new Lazy<BifrostQL.Core.Crypto.EnvelopeKeyManager?>(() =>
            (BifrostQL.Core.Crypto.EnvelopeKeyManager?)_services?.GetService(
                typeof(BifrostQL.Core.Crypto.EnvelopeKeyManager)));
    }

    public Task<IDbModel> GetModelAsync(string? endpoint = null) => GetModelAsync(endpoint, null);

    public async Task<IDbModel> GetModelAsync(string? endpoint, IDictionary<string, object?>? userContext)
    {
        var inputs = await IntentEndpointResolver.ResolveAsync(_endpoints, endpoint, _services);
        return IntentEndpointResolver.ResolveModel(inputs, userContext, endpoint, nameof(QueryIntentExecutor)).Model;
    }

    public async Task<QueryIntentResult> ExecuteAsync(QueryIntent intent, CancellationToken cancellationToken = default)
    {
        if (intent is null) throw new ArgumentNullException(nameof(intent));

        var query = intent.Query;
        if (query.DbTable is null)
            throw new BifrostExecutionError("Query intent has no table: GqlObjectQuery.DbTable must be set.");
        var (model, schema, connFactory) = await ResolveTargetAsync(
            intent.Endpoint, intent.UserContext, query.DbTable, intent.HiddenTableAccess);

        // A `visibility: hidden` column is not part of any published shape (GraphQL types, _dbSchema,
        // SchemaReadVisibility), so a query that names one was not built from what the caller can
        // see. It is refused here, at the seam, so an adapter that skips the read projection cannot
        // read, filter, sort or aggregate it; the answer is the pipeline's column-denial answer
        // (invariant 9). Engine reads of hidden tables carry HiddenTableAccess and are exempt.
        // Runs before the transformers, so the columns they add (tenant, soft-delete) are not checked.
        if (intent.HiddenTableAccess is null)
            RefuseHiddenColumns(query, intent.Endpoint);

        // Engine self-metrics (Prometheus slice-5): resolve the singleton when a scrape surface is
        // registered so intent (adapter) reads record their outcome + transformer duration; null
        // otherwise (no scrape surface configured) and the manager records nothing.
        // The same module set a GraphQL read gets: the stamped profile, or the system default
        // profile when the transport stamped none (application-band modules off).
        var transformers = _transformerService.ForProfile(
            BifrostProfile.FromUserContext(intent.UserContext) ?? BifrostProfile.SystemDefault);
        if (intent.CallerRuleExemption is not null)
            transformers = transformers.WithoutCallerRules();
        var manager = new SqlExecutionManager(model, schema, transformers, _observers, _engineMetrics.Value);
        // The key manager (when registered) lets the seam's decrypt/mask projector
        // resolve encrypted columns per the caller's roles — same policy as GraphQL
        // reads. Absent, encrypted values redact; ciphertext never leaves the seam.
        return await manager.ExecuteIntentAsync(query, intent.UserContext, connFactory, cancellationToken, _keyManager.Value);
    }

    public async Task<IReadOnlyDictionary<string, object?>> ExecutePivotAsync(
        PivotIntent intent, CancellationToken cancellationToken = default)
    {
        if (intent is null) throw new ArgumentNullException(nameof(intent));
        if (intent.Table is null || intent.Request is null)
            throw new BifrostExecutionError("Pivot intent has no table or request.");

        var (model, schema, connFactory) = await ResolveTargetAsync(
            intent.Endpoint, intent.UserContext, intent.Table, hiddenTableAccess: null);

        // The pivot's columns in the positions its execution puts them (filter, predicate),
        // checked by the same walker as a query intent: a hidden column is refused at the seam.
        RefuseHiddenColumns(new GqlObjectQuery
        {
            DbTable = intent.Table,
            TableName = intent.Table.DbName,
            SchemaName = intent.Table.TableSchema,
            GraphQlName = intent.Table.GraphQlName,
            Filter = intent.Request.Filter,
            PredicateColumns = intent.Request.ReferencedColumns.ToList(),
        }, intent.Endpoint);

        var transformers = _transformerService.ForProfile(
            BifrostProfile.FromUserContext(intent.UserContext) ?? BifrostProfile.SystemDefault);
        var manager = new SqlExecutionManager(model, schema, transformers, _observers, _engineMetrics.Value);
        return await manager.ResolvePivotIntentAsync(
            intent.Table, intent.Request, intent.UserContext, connFactory, _services, cancellationToken);
    }

    /// <summary>
    /// The endpoint, model, schema and connection an intent on <paramref name="dbTable"/> runs
    /// against, with the table-miss and stale-model refusals every intent kind shares.
    /// </summary>
    private async Task<(IDbModel Model, ISchema Schema, IDbConnFactory ConnFactory)> ResolveTargetAsync(
        string? endpoint, IDictionary<string, object?> userContext, IDbTable dbTable, HiddenTableAccess? hiddenTableAccess)
    {
        var inputs = await IntentEndpointResolver.ResolveAsync(_endpoints, endpoint, _services);
        // The stamped profile's model, as the GraphQL path resolves it: its metadata (hidden
        // tables, policy, tenant and soft-delete keys) is the metadata the transformers read.
        var (model, resolvedSchema) = IntentEndpointResolver.ResolveModel(
            inputs, userContext, endpoint, nameof(QueryIntentExecutor));
        var schema = resolvedSchema ?? IntentEndpointResolver.GetRequired<ISchema>(inputs, "dbSchema", endpoint);
        var connFactory = IntentEndpointResolver.GetRequired<IDbConnFactory>(inputs, "connFactory", endpoint);

        // Fail fast when the intent's table is not part of the resolved endpoint's
        // model (wrong endpoint, or a stale model after a schema reset). Positive
        // resolve with no fallback — and no caller-supplied name in the error text
        // (finding M31).
        IDbTable? liveTable;
        var tableFound = hiddenTableAccess is null
            ? model.TryGetTableFromDbName(dbTable.TableSchema, dbTable.DbName, out liveTable)
            : HiddenTableAccess.TryResolve(
                model, $"{dbTable.TableSchema}.{dbTable.DbName}", hiddenTableAccess, out liveTable);
        if (!tableFound)
            throw BifrostErrorSink.LookupMiss(
                "The query intent's table is not part of the endpoint's model.",
                $"Query intent table miss: '{dbTable.DbName}' on endpoint '{endpoint}'.",
                nameof(QueryIntentExecutor));

        // One request, one model. The query was built against the model GetModelAsync returned;
        // a schema reload between that call and this one swapped in a new model, whose tables are
        // new instances carrying the reloaded metadata. Running the old table under the new model
        // would apply the OLD table's policy, tenant and soft-delete metadata (the transformers
        // read dbTable) to a request served after a tightening reload, so the stale query is
        // refused and the caller builds it again against the current model.
        if (!ReferenceEquals(liveTable, dbTable))
        {
            // A query built against the endpoint's base model while the intent carries a profile
            // with a model of its own is a caller bug (GetModelAsync without the user context), not
            // a reload: resending cannot fix it, so it is a server fault rather than the retryable
            // refusal. Either way the query never runs under the base model's metadata.
            var baseModel = IntentEndpointResolver.GetRequired<IDbModel>(inputs, "model", endpoint);
            if (!ReferenceEquals(model, baseModel)
                && baseModel.TryGetTableFromDbName(dbTable.TableSchema, dbTable.DbName, out var baseTable)
                && ReferenceEquals(baseTable, dbTable))
                throw BifrostErrorSink.ServerFault(
                    IntentEndpointResolver.ProfileUnavailableMessage,
                    $"Query intent for '{dbTable.TableSchema}.{dbTable.DbName}' on endpoint " +
                    $"'{endpoint}' was built against the base model, and the intent carries a profile " +
                    "with a model of its own: resolve the model with GetModelAsync(endpoint, userContext).",
                    nameof(QueryIntentExecutor));
            throw BifrostErrorSink.Sanitized(
                StaleModelMessage,
                $"Query intent for '{dbTable.TableSchema}.{dbTable.DbName}' on endpoint " +
                $"'{endpoint}' was built against a model the endpoint no longer serves (schema reload or reset).",
                nameof(QueryIntentExecutor),
                StaleModelCode);
        }

        return (model, schema, connFactory);
    }

    // Every node of the caller's tree (nested links and joins included), through the column
    // walker the read guards use, so the two cannot disagree about what a query references.
    private static void RefuseHiddenColumns(GqlObjectQuery node, string? endpoint)
    {
        void Check(IDbTable table, string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return;
            if (!table.ColumnLookup.TryGetValue(name, out var column)
                && !table.GraphQlLookup.TryGetValue(name, out column))
                return;
            if (column.CompareMetadata(MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden))
                throw BifrostErrorSink.Sanitized(
                    PolicyFilterTransformer.ColumnReadDeniedMessage,
                    $"Query intent on endpoint '{endpoint}' names hidden column '{table.DbName}.{column.DbName}'.",
                    nameof(QueryIntentExecutor),
                    BifrostExecutionError.AccessDeniedCode);
        }

        QueryTransformerService.CollectNodeColumns(node, Check, Check);
        foreach (var link in node.Links)
            RefuseHiddenColumns(link, endpoint);
        foreach (var join in node.Joins)
            RefuseHiddenColumns(join.ConnectedTable, endpoint);
    }
}
