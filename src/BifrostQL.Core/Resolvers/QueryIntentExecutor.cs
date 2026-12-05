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
    /// returned by <see cref="IQueryIntentExecutor.GetModelAsync"/> for the same
    /// endpoint, so <see cref="GqlObjectQuery.DbTable"/> references the cached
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
    /// Executes a read intent: resolves the endpoint's cached model/connection,
    /// applies all registered filter transformers and column read guards, then
    /// runs the parameterized SQL. Unknown endpoint or table throws; there is no
    /// fallback. A query built against a model the endpoint no longer serves (a schema
    /// reload or reset landed after <see cref="GetModelAsync"/>) throws a
    /// <see cref="BifrostExecutionError"/> with <see cref="QueryIntentExecutor.StaleModelMessage"/>
    /// rather than run under the replaced model's rules; build the query again and resend it.
    /// </summary>
    Task<QueryIntentResult> ExecuteAsync(QueryIntent intent, CancellationToken cancellationToken = default);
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
    /// (a schema reload or reset landed between <see cref="GetModelAsync"/> and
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

    public async Task<IDbModel> GetModelAsync(string? endpoint = null)
    {
        var inputs = await IntentEndpointResolver.ResolveAsync(_endpoints, endpoint);
        return IntentEndpointResolver.GetRequired<IDbModel>(inputs, "model", endpoint);
    }

    public async Task<QueryIntentResult> ExecuteAsync(QueryIntent intent, CancellationToken cancellationToken = default)
    {
        if (intent is null) throw new ArgumentNullException(nameof(intent));

        var inputs = await IntentEndpointResolver.ResolveAsync(_endpoints, intent.Endpoint);
        var model = IntentEndpointResolver.GetRequired<IDbModel>(inputs, "model", intent.Endpoint);
        var schema = IntentEndpointResolver.GetRequired<ISchema>(inputs, "dbSchema", intent.Endpoint);
        var connFactory = IntentEndpointResolver.GetRequired<IDbConnFactory>(inputs, "connFactory", intent.Endpoint);

        var query = intent.Query;
        if (query.DbTable is null)
            throw new BifrostExecutionError("Query intent has no table: GqlObjectQuery.DbTable must be set.");

        // Fail fast when the intent's table is not part of the resolved endpoint's
        // model (wrong endpoint, or a stale model after a schema reset). Positive
        // resolve with no fallback — and no caller-supplied name in the error text
        // (finding M31).
        IDbTable? liveTable;
        var tableFound = intent.HiddenTableAccess is null
            ? model.TryGetTableFromDbName(query.DbTable.TableSchema, query.DbTable.DbName, out liveTable)
            : HiddenTableAccess.TryResolve(
                model, $"{query.DbTable.TableSchema}.{query.DbTable.DbName}", intent.HiddenTableAccess, out liveTable);
        if (!tableFound)
            throw BifrostErrorSink.LookupMiss(
                "The query intent's table is not part of the endpoint's model.",
                $"Query intent table miss: '{query.DbTable.DbName}' on endpoint '{intent.Endpoint}'.",
                nameof(QueryIntentExecutor));

        // One request, one model. The query was built against the model GetModelAsync returned;
        // a schema reload between that call and this one swapped in a new model, whose tables are
        // new instances carrying the reloaded metadata. Running the old table under the new model
        // would apply the OLD table's policy, tenant and soft-delete metadata (the transformers
        // read query.DbTable) to a request served after a tightening reload, so the stale query is
        // refused and the caller builds it again against the current model.
        if (!ReferenceEquals(liveTable, query.DbTable))
            throw BifrostErrorSink.Sanitized(
                StaleModelMessage,
                $"Query intent for '{query.DbTable.TableSchema}.{query.DbTable.DbName}' on endpoint " +
                $"'{intent.Endpoint}' was built against a model the endpoint no longer serves (schema reload or reset).",
                nameof(QueryIntentExecutor),
                StaleModelCode);

        // Engine self-metrics (Prometheus slice-5): resolve the singleton when a scrape surface is
        // registered so intent (adapter) reads record their outcome + transformer duration; null
        // otherwise (no scrape surface configured) and the manager records nothing.
        // The same module set a GraphQL read gets: the stamped profile, or the system default
        // profile when the transport stamped none (application-band modules off).
        var transformers = _transformerService.ForProfile(
            BifrostProfile.FromUserContext(intent.UserContext) ?? BifrostProfile.SystemDefault);
        var manager = new SqlExecutionManager(model, schema, transformers, _observers, _engineMetrics.Value);
        // The key manager (when registered) lets the seam's decrypt/mask projector
        // resolve encrypted columns per the caller's roles — same policy as GraphQL
        // reads. Absent, encrypted values redact; ciphertext never leaves the seam.
        return await manager.ExecuteIntentAsync(query, intent.UserContext, connFactory, cancellationToken, _keyManager.Value);
    }

}
