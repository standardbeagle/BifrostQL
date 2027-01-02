using BifrostQL.Core.Observers;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.OperationId;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using GraphQL;

namespace BifrostQL.Core.Resolvers;

/// <summary>The mutation verb a <see cref="MutationIntent"/> executes.</summary>
public enum MutationIntentAction
{
    Insert,
    Update,
    Delete,
    Restore,
}

/// <summary>
/// The capability that authorizes a <see cref="MutationIntentAction.Restore"/>
/// intent, and says which kind of restore it is.
///
/// <para><b>Why a capability object, not a bool.</b> A restore lifts the
/// <c>deleted_at IS NULL</c> guard (<see cref="Modules.SoftDeleteMutationTransformerBase"/>)
/// and takes the captured-image re-insert route past the tenant transformer's
/// normal insert pinning (<see cref="Modules.TenantMutationTransformer"/>). Those
/// are undo-engine privileges, not caller privileges: expressed as a public bool,
/// every <see cref="IMutationIntentExecutor"/> caller — an MCP write tool, a
/// protocol adapter, host code — could un-delete rows simply by setting it. This
/// type has no public constructor and no public factory or static instance, so an
/// instance can only be minted from BifrostQL.Core's internals — the deferred undo
/// engine, plus the first-party assemblies on Core's <c>InternalsVisibleTo</c> list
/// (Server, the dialect packages, Benchmarks, Core.Test). BifrostQL.Mcp and every
/// out-of-tree caller are outside that boundary. An external caller can name the
/// property but can never produce a value for it, which makes forgery a
/// compile-time impossibility rather than a runtime check; reflection is not a
/// wire and is not part of the threat model.
/// Same shape as <see cref="Modules.History.HistoryErasure.Marker"/> and
/// <c>ApprovedReplay</c>.</para>
/// </summary>
public sealed class MutationRestoreCapability
{
    /// <summary>Restores a soft-deleted row in place (an update that clears the soft-delete column).</summary>
    internal static readonly MutationRestoreCapability SoftDeleted = new(softDeleted: true);

    /// <summary>Re-inserts a hard-deleted row from its captured before-image.</summary>
    internal static readonly MutationRestoreCapability HardDeleted = new(softDeleted: false);

    private MutationRestoreCapability(bool softDeleted) => IsSoftDeleted = softDeleted;

    internal bool IsSoftDeleted { get; }

    internal static MutationRestoreCapability For(bool softDeleted) => softDeleted ? SoftDeleted : HardDeleted;
}

/// <summary>
/// A protocol-adapter write request expressed as plain data — no GraphQL text.
/// Adapters (OData, gRPC, custom binary ops, …) build the intent from their own
/// wire format and hand it to <see cref="IMutationIntentExecutor"/>, which runs
/// the full mutation transformer chain (policy, state machine, enum mapping,
/// validation, soft delete, tenant isolation, audit, optimistic concurrency)
/// exactly as a GraphQL mutation would.
/// </summary>
public sealed class MutationIntent
{
    /// <summary>
    /// Database table name. A schema-qualified <c>schema.name</c> resolves exactly;
    /// a bare name (e.g. <c>orders</c>) resolves only when unique across schemas —
    /// an ambiguous or unknown name fails fast with the same sanitized error
    /// (finding M11-w).
    /// </summary>
    public required string Table { get; init; }

    /// <summary>
    /// The <see cref="Table"/> value that names exactly <paramref name="table"/>: its schema-qualified
    /// name. A front door that has already resolved an <see cref="IDbTable"/> passes this, never the
    /// bare <see cref="IDbTable.DbName"/>, which a same-named table in another schema makes ambiguous.
    /// </summary>
    public static string TableNameOf(IDbTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        return string.IsNullOrEmpty(table.TableSchema) ? table.DbName : $"{table.TableSchema}.{table.DbName}";
    }

    public required MutationIntentAction Action { get; init; }

    /// <summary>
    /// Required for <see cref="MutationIntentAction.Restore"/>, and it also
    /// distinguishes restoration of a soft-deleted row from re-insertion of a
    /// hard-deleted one. Only the deferred undo engine can mint one — see
    /// <see cref="MutationRestoreCapability"/>; a restore intent without it is
    /// refused before any transformer runs.
    /// </summary>
    public MutationRestoreCapability? Restore { get; init; }

    /// <summary>
    /// Column values, keyed by GraphQL field name or database column name
    /// (case-insensitive). For an update this carries the SET columns (plus the
    /// primary key when <see cref="PrimaryKey"/> is not used); for a delete it
    /// carries the predicate columns. A table with a concurrency token requires
    /// the token's last-read value here on update, exactly like the GraphQL path.
    /// </summary>
    public required IReadOnlyDictionary<string, object?> Data { get; init; }

    /// <summary>
    /// Optional positional primary-key values in declared key-column order — the
    /// composite-key-safe equivalent of the GraphQL <c>_primaryKey</c> argument.
    /// When supplied it wins over any key columns present in <see cref="Data"/>.
    /// Invalid on insert (a new row has no addressed identity).
    /// </summary>
    public IReadOnlyList<object?>? PrimaryKey { get; init; }

    /// <summary>
    /// Authenticated caller context (tenant id, user id, roles, …). Security
    /// mutation transformers read this; a missing tenant context on a
    /// tenant-filtered table fails closed exactly like a GraphQL request.
    /// </summary>
    public IDictionary<string, object?> UserContext { get; init; } = new Dictionary<string, object?>();

    /// <summary>
    /// Module mutation-argument values, keyed by the module's server-side context
    /// key — the programmatic equivalent of a GraphQL delete field's declared
    /// module arguments (e.g. <see cref="Modules.SoftDeleteModuleApi.HardDeleteKey"/>
    /// to route a real DELETE that bypasses the soft-delete rewrite). Empty by
    /// default. Threaded into the mutation transformer chain exactly as the
    /// resolver threads a request's <c>_hardDelete</c>, so an adapter or background
    /// writer reaches the pipeline's DECLARED hard-delete route (role-gated by the
    /// table's <c>soft-delete-hard-role</c>) instead of special-casing soft-delete
    /// itself.
    /// </summary>
    public IReadOnlyDictionary<string, object?> ModuleArguments { get; init; } = ModuleApiRegistry.EmptyArguments;

    /// <summary>
    /// The registered GraphQL endpoint path (e.g. <c>/graphql</c>) whose cached
    /// DbModel/connection the intent executes against. Null selects the single
    /// registered endpoint; with multiple endpoints registered it is required,
    /// and an unknown path fails fast.
    /// </summary>
    public string? Endpoint { get; init; }

    /// <summary>
    /// Lets the intent name one of the endpoint's <c>visibility: hidden</c> tables. Only
    /// BifrostQL.Core's internals can produce a value — see <see cref="Resolvers.HiddenTableAccess"/>;
    /// without it a hidden table is the same sanitized miss as an unknown one.
    /// </summary>
    public HiddenTableAccess? HiddenTableAccess { get; init; }

    /// <summary>
    /// Lets the intent write a <c>visibility: hidden</c> column. Only BifrostQL.Core's engine
    /// writers can produce a value, see <see cref="Resolvers.HiddenColumnWrite"/>; without it a
    /// write naming a hidden column is refused like a policy-denied column.
    /// </summary>
    public HiddenColumnWrite? HiddenColumnWrite { get; init; }

    /// <summary>
    /// Set on the one write that applies an approved change, see <see cref="Modules.Approval.ApprovedReplay"/>.
    /// </summary>
    internal Modules.Approval.ApprovedReplay? ApprovedReplay { get; init; }

    /// <summary>
    /// Set on the update that clears a row's <c>clear-columns</c>, see <see cref="Modules.Retention.FieldClear"/>.
    /// </summary>
    internal Modules.Retention.FieldClear? Clear { get; init; }

    /// <summary>
    /// Set on an engine's own write that no caller makes, see <see cref="Auth.CallerRuleExemption"/>.
    /// </summary>
    internal Auth.CallerRuleExemption? CallerRuleExemption { get; init; }

    /// <summary>
    /// The caller's operation id for this write, as the adapter's wire carried it (gRPC
    /// <c>idempotency-key</c> metadata, an MCP write tool's <c>operation_id</c> argument), or null.
    /// On a table that declares <c>operation-id</c> the write runs as a GraphQL write with an id
    /// does: claimed and recorded in the operation-id store with the write, so a retry with the
    /// same id and the same write returns the recorded result without writing again, a different
    /// write under the id is refused with <c>OPERATION_ID_REUSED</c>, and a caller without a user
    /// id is refused with <c>OPERATION_ID_ANONYMOUS</c>. On a table that does not opt in it is
    /// ignored, as the <c>Idempotency-Key</c> header is.
    ///
    /// <para>Records are owned by the caller and keyed by the table's GraphQL field name, as
    /// GraphQL keys its own. An intent's record is bound to the intent wire, so an id recorded by
    /// a GraphQL write and sent again by an adapter (or the other way round) is refused as reused
    /// rather than replayed in the other wire's result shape.</para>
    /// </summary>
    public string? OperationId { get; init; }
}

/// <summary>
/// Result of a mutation intent, mirroring the GraphQL mutation fields' scalar
/// returns: an insert yields the generated identity, a single-key update yields
/// the key value, a composite-key update and a delete yield the affected row
/// count (0 when a tenant/policy scope made the write a no-op).
/// </summary>
public sealed class MutationIntentResult
{
    public object? Value { get; init; }

    /// <summary>
    /// The real number of rows the write affected, or null when the pipeline does
    /// not report one for this action.
    ///
    /// <para>Use this — never <see cref="Value"/> — to decide whether the write
    /// actually changed a row. On a single-key update <see cref="Value"/> is the
    /// KEY, not a count, so testing it for zero is inert for every nonzero key and
    /// misfires on key value 0. Zero here means the write was scoped away by a
    /// tenant/policy/soft-delete filter, or the row vanished between the read and
    /// the write; an adapter that reports that as success is lying to its caller.</para>
    ///
    /// <para>Populated for every action. An Insert reports 0 when a trigger dropped
    /// the row (and then <see cref="Value"/>, the generated identity, is null).</para>
    /// </summary>
    public int? AffectedRows { get; init; }
}

/// <summary>
/// A multi-row write request executed as ONE transaction: every action runs the
/// full mutation transformer chain and hook choreography, and a veto anywhere
/// rolls the whole batch back — no partial batch, ever. The plan chat connector's
/// confirmed writes and multi-row protocol adapters use this instead of looping
/// <see cref="MutationIntent"/>s, which would commit row-by-row.
/// </summary>
public sealed class MutationBatchIntent
{
    /// <summary>
    /// Database table name. A schema-qualified <c>schema.name</c> resolves exactly;
    /// a bare name resolves only when unique across schemas (finding M11-w).
    /// </summary>
    public required string Table { get; init; }

    /// <summary>The actions, executed in order inside one transaction.</summary>
    public required IReadOnlyList<MutationBatchAction> Actions { get; init; }

    /// <inheritdoc cref="MutationIntent.UserContext"/>
    public IDictionary<string, object?> UserContext { get; init; } = new Dictionary<string, object?>();

    /// <inheritdoc cref="MutationIntent.Endpoint"/>
    public string? Endpoint { get; init; }

    /// <summary>
    /// Declared module arguments (e.g. <c>hard_delete</c>) for the whole batch. They apply to
    /// every action, as the GraphQL <c>_batch</c> field's module arguments apply to every delete
    /// in it. Empty by default.
    /// </summary>
    public IReadOnlyDictionary<string, object?> ModuleArguments { get; init; } = ModuleApiRegistry.EmptyArguments;
}

/// <summary>
/// One action of a <see cref="MutationBatchIntent"/>. <paramref name="Data"/>
/// carries column values keyed by GraphQL field name or database column name
/// (case-insensitive): the full row for an insert, primary key + SET columns for
/// an update, and the key/predicate columns for a delete.
/// </summary>
public sealed record MutationBatchAction(MutationIntentAction Action, IReadOnlyDictionary<string, object?> Data);

/// <summary>Result of a batch intent: the total affected row count, matching the GraphQL batch field.</summary>
public sealed class MutationBatchIntentResult
{
    public required int TotalAffected { get; init; }
}

/// <summary>
/// Write entry point for protocol adapters. Implementations MUST route execution
/// through <see cref="TableMutationPipeline"/> (single row) and
/// <see cref="BatchMutationPipeline"/> (batch) — the seams shared with the GraphQL
/// resolvers — so the mutation transformer chain, before-commit hooks, and
/// parameterized SQL apply unconditionally; an adapter has no API surface to
/// skip them.
/// </summary>
public interface IMutationIntentExecutor
{
    /// <summary>
    /// Executes a mutation intent against the endpoint's cached model and
    /// connection. Unknown endpoint or table throws; there is no fallback.
    /// </summary>
    Task<MutationIntentResult> ExecuteAsync(MutationIntent intent, CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes every action of the batch inside ONE transaction — a transformer
    /// veto or database failure on any action rolls back the entire batch. The
    /// per-table batch size cap (<c>batch-max-size</c>, default 100) applies.
    /// </summary>
    Task<MutationBatchIntentResult> ExecuteBatchAsync(MutationBatchIntent intent, CancellationToken cancellationToken = default);
}

/// <summary>
/// Default <see cref="IMutationIntentExecutor"/>: endpoint resolution reuses the
/// same <see cref="PathCache{T}"/> the HTTP middleware keys its schemas by
/// (shared with <see cref="QueryIntentExecutor"/>), argument shaping reuses
/// <see cref="MutationArgumentBinder"/> (shared with the GraphQL resolver), and
/// execution is delegated to <see cref="TableMutationPipeline"/>, which owns
/// transformer application — this class deliberately has no code path that could
/// run SQL without it.
/// </summary>
public sealed class MutationIntentExecutor : IMutationIntentExecutor
{
    private readonly PathCache<Inputs> _endpoints;
    private readonly IMutationTransformers _transformers;
    private readonly IServiceProvider? _services;

    public MutationIntentExecutor(
        PathCache<Inputs> endpoints,
        IMutationTransformers transformers,
        IServiceProvider? services = null)
    {
        _endpoints = endpoints ?? throw new ArgumentNullException(nameof(endpoints));
        _transformers = transformers ?? throw new ArgumentNullException(nameof(transformers));
        _services = services;
        // Adapter writes never pass through the HTTP middleware, so wire the shared
        // sanitized-error sink from the host's container when it has logging.
        BifrostErrorSink.Attach(
            (_services?.GetService(typeof(Microsoft.Extensions.Logging.ILoggerFactory))
                as Microsoft.Extensions.Logging.ILoggerFactory)?.CreateLogger(nameof(BifrostErrorSink)));
    }

    /// <summary>
    /// The registry an intent is counted in, or null: no scrape surface, or the intent is part of a
    /// request that is already counted (<see cref="EngineWriteMeasurement.OwnsIntents"/>).
    /// </summary>
    private EngineMetrics? RequestMetrics
        => EngineWriteMeasurement.Current is not { OwnsIntents: true }
           && _services?.GetService(typeof(EngineMetrics)) is EngineMetrics { Enabled: true } metrics
            ? metrics
            : null;

    public Task<MutationIntentResult> ExecuteAsync(MutationIntent intent, CancellationToken cancellationToken = default)
        => RequestMetrics is { } metrics
            ? MeasuredAsync(metrics, intent, cancellationToken)
            : ExecuteIntentAsync(intent, cancellationToken);

    private Task<MutationIntentResult> MeasuredAsync(EngineMetrics metrics, MutationIntent intent, CancellationToken cancellationToken)
        => EngineWriteMeasurement.MeasureAsync(metrics, () => ExecuteIntentAsync(intent, cancellationToken));

    // The privileges an intent holds for its one write, which starts its own state with them.
    private static IReadOnlyDictionary<string, object?>? InitialStateOf(MutationIntent intent)
    {
        var state = intent.ApprovedReplay?.ToMutationState() ?? intent.Clear?.ToMutationState();
        return intent.CallerRuleExemption?.AddTo(state) ?? state;
    }

    private async Task<MutationIntentResult> ExecuteIntentAsync(MutationIntent intent, CancellationToken cancellationToken)
    {
        if (intent is null) throw new ArgumentNullException(nameof(intent));

        var inputs = await IntentEndpointResolver.ResolveAsync(_endpoints, intent.Endpoint, _services);
        // The stamped profile's model, as the GraphQL write path resolves it (IntentEndpointResolver.ResolveModel).
        var model = IntentEndpointResolver.ResolveModel(
            inputs, intent.UserContext, intent.Endpoint, nameof(MutationIntentExecutor)).Model;
        var connFactory = IntentEndpointResolver.GetRequired<IDbConnFactory>(inputs, "connFactory", intent.Endpoint);

        // Fail fast on a table outside the resolved endpoint's model (wrong
        // endpoint, or a stale caller after a schema reset). Client-name rule
        // (M11-w): schema-qualified resolves exactly, a bare name resolves only
        // when unique across schemas; an ambiguous name and an unknown name are
        // the SAME sanitized miss — the throwing lookup's message embeds the
        // caller-supplied name, which must never reach the wire (finding M31).
        if (!HiddenTableAccess.TryResolve(model, intent.Table, intent.HiddenTableAccess, out var table))
            throw BifrostErrorSink.LookupMiss(
                "The mutation intent names a table that is not part of the endpoint's model.",
                $"Mutation intent table miss: '{intent.Table}' on endpoint '{intent.Endpoint}'.",
                nameof(MutationIntentExecutor));

        // The restore capability gate runs FIRST — before argument shaping, before
        // any transformer — so a caller without it builds nothing and cannot probe
        // the restore route's behaviour. External code cannot construct a
        // MutationRestoreCapability, so this can only trip on a forged intent.
        var restore = ResolveRestoreCapability(intent);

        // A hidden column is in no published shape, so a client write naming one was not built
        // from what the caller can see; refused before any shaping. Engine writers replaying
        // stored rows carry HiddenColumnWrite (or HiddenTableAccess for a hidden table).
        if (intent.HiddenColumnWrite is null && intent.HiddenTableAccess is null)
            HiddenColumnWrite.Refuse(table, intent.Data.Keys, intent.Endpoint, nameof(MutationIntentExecutor));

        // A write in a workflow transaction belongs to it, as on the GraphQL path (DbTableMutateResolver).
        var ambient = OperationWriteScope.Ambient(intent.UserContext);

        MutationPipelineContext Context(OperationWriteScope? writeScope) => new()
        {
            Model = model,
            ConnFactory = connFactory,
            // Filter by the intent's active profile so a protocol-adapter write applies the
            // same per-profile module set the GraphQL write path does. A transport that never
            // stamped a profile runs under the system default profile, like a GraphQL request
            // that names none: application-band modules off, security modules kept.
            Transformers = BifrostProfileRegistry.FilterBy(_transformers, intent.UserContext),
            UserContext = intent.UserContext,
            // Declared module arguments (e.g. hard_delete) reach the delete path's
            // transformers exactly as the GraphQL resolver's captured arguments do.
            ModuleArguments = intent.ModuleArguments,
            Services = _services,
            RestoreSoftDeleted = restore is { IsSoftDeleted: true },
            RestoreHardDeleted = restore is { IsSoftDeleted: false },
            // Only BifrostQL's own engines hold these capabilities (see the refusal above).
            EnginePredicate = intent.HiddenColumnWrite is not null || intent.HiddenTableAccess is not null,
            InitialMutationState = InitialStateOf(intent),
            WriteScope = writeScope,
            RecordsOperationId = writeScope is not null && !ReferenceEquals(writeScope, ambient),
            CancellationToken = cancellationToken,
        };

        // A write carrying an operation id claims, writes and records in one operation scope,
        // through the same OperationIdExecution the GraphQL resolvers use: replay, REUSED,
        // ANONYMOUS and the deadlock/claim-race handling are theirs, not a copy.
        var operationId = OperationIdExecution.ResolveForIntent(table, intent.OperationId);
        if (operationId is null)
            return await RunAsync(table, intent, Context(ambient), restore);

        if (restore is not null)
            throw new BifrostExecutionError("This mutation cannot record an operation id.")
            { ErrorCode = OperationIdExecution.UnsupportedCode };
        var action = intent.Action switch
        {
            MutationIntentAction.Insert => MutationAction.Insert,
            MutationIntentAction.Update => MutationAction.Update,
            MutationIntentAction.Delete => MutationAction.Delete,
            _ => throw new BifrostExecutionError($"Unsupported mutation intent action '{intent.Action}'."),
        };
        var primaryKey = action == MutationAction.Insert ? null : intent.PrimaryKey;
        var recorded = await OperationIdExecution.ExecuteAsync(
            model, connFactory, intent.UserContext, operationId, table.GraphQlName, IntentFingerprint(table, intent, action),
            () => OperationIdExecution.AuthorizeReplay(table, model.TypeMapper, action, intent.Data, primaryKey, intent.UserContext),
            async scope =>
            {
                var result = await RunAsync(table, intent, Context(scope), restore);
                return new Dictionary<string, object?>
                {
                    [RecordedValue] = result.Value,
                    [RecordedAffectedRows] = result.AffectedRows,
                };
            },
            cancellationToken);
        // A fresh write returns the dictionary above; a replay returns the recorded one, read back
        // with case-insensitive keys and JSON number types.
        var fields = (IReadOnlyDictionary<string, object?>)recorded!;
        return new MutationIntentResult
        {
            Value = fields.TryGetValue(RecordedValue, out var value) ? value : null,
            AffectedRows = fields.TryGetValue(RecordedAffectedRows, out var rows) && rows is not null
                ? Convert.ToInt32(rows, System.Globalization.CultureInfo.InvariantCulture)
                : null,
        };
    }

    private const string RecordedValue = "value";
    private const string RecordedAffectedRows = "affectedRows";

    /// <summary>
    /// The fingerprint an intent's write is recorded under: the verb, its data and positional key
    /// (none on an insert), its module arguments, and the key it addresses, plus a marker that
    /// binds the record to the intent wire (see <see cref="MutationIntent.OperationId"/>).
    /// </summary>
    private static OperationFingerprint IntentFingerprint(IDbTable table, MutationIntent intent, MutationAction action)
    {
        var verb = action.ToString().ToLowerInvariant();
        var primaryKey = action == MutationAction.Insert ? null : intent.PrimaryKey;
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [verb] = new Dictionary<string, object?>(intent.Data, StringComparer.Ordinal),
            ["wire"] = "intent",
        };
        if (primaryKey is not null)
            arguments["_primaryKey"] = primaryKey;
        OperationIdExecution.AddModuleArguments(arguments, intent.ModuleArguments);
        var targetKey = MutationArgumentBinder.SplitProperties(table, intent.Data, primaryKey).keyData;
        return OperationFingerprint.Of(table, verb, targetKey, arguments);
    }

    private static async Task<MutationIntentResult> RunAsync(
        IDbTable table, MutationIntent intent, MutationPipelineContext ctx, MutationRestoreCapability? restore)
    {
        // An update carries a real affected-row count out to the adapter: its own
        // Value is the primary key on a single-key table, which no caller can read
        // as "did this change a row?".
        if (intent.Action == MutationIntentAction.Update || restore is { IsSoftDeleted: true })
        {
            var (updateValue, affectedRows) = await TableMutationPipeline.UpdateWithAffectedRowsAsync(
                table, MutationArgumentBinder.SplitProperties(table, intent.Data, intent.PrimaryKey), ctx);
            return new MutationIntentResult { Value = updateValue, AffectedRows = affectedRows };
        }

        if (intent.Action is MutationIntentAction.Insert or MutationIntentAction.Restore)
        {
            // The real count, not "returned without throwing": a trigger can drop the row.
            var (insertValue, insertedRows) = await InsertAsync(table, intent, ctx);
            return new MutationIntentResult { Value = insertValue, AffectedRows = insertedRows };
        }

        if (intent.Action != MutationIntentAction.Delete)
            throw new BifrostExecutionError($"Unsupported mutation intent action '{intent.Action}'.");
        var value = await TableMutationPipeline.DeleteAsync(table, MergePrimaryKey(table, intent), ctx);
        return new MutationIntentResult
        {
            Value = value,
            AffectedRows = value is int deleteAffectedRows ? deleteAffectedRows : null,
        };
    }

    public Task<MutationBatchIntentResult> ExecuteBatchAsync(
        MutationBatchIntent intent, CancellationToken cancellationToken = default)
        => RequestMetrics is { } metrics
            ? MeasuredBatchAsync(metrics, intent, cancellationToken)
            : ExecuteBatchIntentAsync(intent, cancellationToken);

    private Task<MutationBatchIntentResult> MeasuredBatchAsync(
        EngineMetrics metrics, MutationBatchIntent intent, CancellationToken cancellationToken)
        => EngineWriteMeasurement.MeasureAsync(metrics, () => ExecuteBatchIntentAsync(intent, cancellationToken));

    private async Task<MutationBatchIntentResult> ExecuteBatchIntentAsync(
        MutationBatchIntent intent, CancellationToken cancellationToken)
    {
        if (intent is null) throw new ArgumentNullException(nameof(intent));

        var inputs = await IntentEndpointResolver.ResolveAsync(_endpoints, intent.Endpoint, _services);
        // The stamped profile's model, as the GraphQL write path resolves it (IntentEndpointResolver.ResolveModel).
        var model = IntentEndpointResolver.ResolveModel(
            inputs, intent.UserContext, intent.Endpoint, nameof(MutationIntentExecutor)).Model;
        var connFactory = IntentEndpointResolver.GetRequired<IDbConnFactory>(inputs, "connFactory", intent.Endpoint);
        if (!model.TryGetTableFromClientName(intent.Table, out var table))
            throw BifrostErrorSink.LookupMiss(
                "The mutation intent names a table that is not part of the endpoint's model.",
                $"Mutation batch intent table miss: '{intent.Table}' on endpoint '{intent.Endpoint}'.",
                nameof(MutationIntentExecutor));

        // Batches come only from client-facing surfaces (RESP, plan tools): no engine capability.
        foreach (var action in intent.Actions)
            HiddenColumnWrite.Refuse(table, action.Data.Keys, intent.Endpoint, nameof(MutationIntentExecutor));

        var actions = intent.Actions.Select(action => new BatchMutationPipeline.BatchAction(
            action.Action switch
            {
                MutationIntentAction.Insert => MutationAction.Insert,
                MutationIntentAction.Update => MutationAction.Update,
                MutationIntentAction.Delete => MutationAction.Delete,
                _ => throw new BifrostExecutionError($"Unsupported mutation intent action '{action.Action}'."),
            },
            new Dictionary<string, object?>(action.Data, StringComparer.OrdinalIgnoreCase))).ToList();

        var ctx = new MutationPipelineContext
        {
            Model = model,
            ConnFactory = connFactory,
            // Same per-profile module filtering as the single-row intent path.
            Transformers = BifrostProfileRegistry.FilterBy(_transformers, intent.UserContext),
            UserContext = intent.UserContext,
            ModuleArguments = intent.ModuleArguments,
            Services = _services,
            CancellationToken = cancellationToken,
        };

        var totalAffected = await BatchMutationPipeline.ExecuteBatchAsync(table, actions, ctx);
        return new MutationBatchIntentResult { TotalAffected = totalAffected };
    }

    /// <summary>
    /// Returns the intent's restore capability, refusing a Restore action that
    /// carries none and a capability attached to any other action. Restore is an
    /// undo-engine privilege: it lifts the soft-delete guard and takes the
    /// captured-image re-insert route, so it is not part of the externally
    /// reachable write surface at all.
    /// </summary>
    private static MutationRestoreCapability? ResolveRestoreCapability(MutationIntent intent)
    {
        if (intent.Action != MutationIntentAction.Restore)
        {
            return intent.Restore is null
                ? null
                : throw new BifrostExecutionError(
                    $"A restore capability is only valid on a Restore intent, not on '{intent.Action}'.");
        }

        return intent.Restore ?? throw new BifrostExecutionError(
            "Restore requires the internal restore capability held by the deferred undo engine; " +
            "it is not available to external callers.");
    }

    private static Task<(object? Value, int AffectedRows)> InsertAsync(IDbTable table, MutationIntent intent, MutationPipelineContext ctx)
    {
        // An insert creates a new row; a positional PrimaryKey addresses an
        // existing one. Accepting-and-ignoring it could silently turn an intended
        // update into a duplicate insert, so fail fast instead.
        if (intent.PrimaryKey is { Count: > 0 })
            throw new BifrostExecutionError(
                $"MutationIntent.PrimaryKey is not valid for an insert into '{table.DbName}'; put key values in Data or use Update.");

        return TableMutationPipeline.InsertWithAffectedRowsAsync(
            table, new Dictionary<string, object?>(intent.Data, StringComparer.OrdinalIgnoreCase), ctx);
    }

    /// <summary>
    /// Overlays the positional primary key onto the delete predicate data — the
    /// same merge the GraphQL delete performs for <c>_primaryKey</c>, arity-checked
    /// against the table's key columns (composite-key safe).
    /// </summary>
    private static Dictionary<string, object?> MergePrimaryKey(IDbTable table, MutationIntent intent)
    {
        var data = new Dictionary<string, object?>(intent.Data, StringComparer.OrdinalIgnoreCase);
        var pkKeyData = MutationArgumentBinder.ResolvePrimaryKey(table, intent.PrimaryKey);
        if (pkKeyData != null)
        {
            foreach (var kv in pkKeyData)
                data[kv.Key] = kv.Value;
        }
        return data;
    }
}
