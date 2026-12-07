---
title: "Build a Custom BifrostQL Protocol Adapter in .NET"
description: "Implement IProtocolAdapter to add a non-GraphQL front door to BifrostQL using intent executors, Kestrel TCP hosting, and the conformance test kit."
---

A protocol adapter lets BifrostQL answer requests on a wire that isn't GraphQL-over-HTTP — OData, gRPC, a custom binary framing, an in-process pipe. Reference the `BifrostQL.Server` NuGet package (which brings in `BifrostQL.Core`) in your adapter project.

Read [Protocol Adapters: One Secure Query Pipeline](/BifrostQL/concepts/protocol-adapters/) first if you haven't: an adapter owns only its wire and codec. Reads execute through `IQueryIntentExecutor`, writes through `IMutationIntentExecutor`, and identity is projected through `IBifrostAuthContextFactory` — never through your own claim mapping, `SqlExecutionManager`, or a database connection.

## The contract

`IProtocolAdapter` lives in the `BifrostQL.Server` namespace:

```csharp
public interface IProtocolAdapter
{
    /// Begins accepting protocol requests. Called once by the host during
    /// startup; a thrown exception aborts host startup.
    Task StartAsync(CancellationToken cancellationToken);

    /// Stops accepting protocol requests and drains in-flight work. Called
    /// once by the host during graceful shutdown.
    Task StopAsync(CancellationToken cancellationToken);
}
```

Each registered adapter is wrapped in its own `IHostedService`, so its lifecycle is the host's lifecycle. Two rules follow:

- **Fail fast in `StartAsync`.** A port bind failure, bad certificate, or missing dependency must throw — that aborts host startup instead of leaving a healthy-looking host with a dead front door.
- **No `HttpContext` dependency.** The contract has none on purpose; identity arrives on your wire and is projected via the auth-context factory (below).

## Registration

Register the adapter type on the setup options. It is registered as a singleton in DI (constructor injection works) and started/stopped by the host.

Single database:

```csharp
builder.Services.AddBifrostQL(o => o
    .AddProtocolAdapter<MyProtocolAdapter>());
```

Multi-database endpoints:

```csharp
builder.Services.AddBifrostEndpoints(o =>
{
    o.AddEndpoint(e => { e.ConnectionString = "..."; e.Path = "/graphql"; });
    o.AddEndpoint(e => { e.ConnectionString = "..."; e.Path = "/reporting"; });
    o.AddProtocolAdapter<MyProtocolAdapter>();
});
```

Both `BifrostSetupOptions.AddProtocolAdapter<T>()` and `BifrostMultiDbOptions.AddProtocolAdapter<T>()` are additive and idempotent per type.

With multiple endpoints registered, every intent must name its target endpoint path (`Endpoint = "/reporting"`); with a single endpoint, `null` selects it. An unknown path fails fast — there is no fallback to a different database.

## Identity: the auth-context factory

Resolve `IBifrostAuthContextFactory` from DI (`BifrostQL.Server`) and project every request's principal through it. It is the same seam the HTTP GraphQL and binary WebSocket gates use, so fail-closed semantics (including the unmapped-OIDC-issuer throw) hold identically on your wire.

Because `IProtocolAdapter` instances are registered as singletons, an injected `IServiceProvider` is the root provider, whereas `AddBifrostGrantResolver` registers `IGrantResolver` as scoped. Create an `AsyncServiceScope` per login or request and pass its `ServiceProvider` to `CreateUserContextAsync` so scoped grant resolvers do not fail ASP.NET Core scope validation or get captured on the root provider:

```csharp
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

// The HttpContext here is only the carrier the factory contract requires —
// no HTTP request exists. Create a scope per login or request because
// IGrantResolver is registered scoped, and set RequestServices so OIDC
// claim-mapper resolution (and its fail-closed unmapped-issuer path) works
// as on HTTP gates.
await using var scope = _services.CreateAsyncScope();
var identityCarrier = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
if (principal is not null)
    identityCarrier.User = principal;
var userContext = await _authFactory.CreateUserContextAsync(
    identityCarrier, scope.ServiceProvider, cancellationToken);
```

Await `CreateUserContextAsync`, the projection every Bifrost gate awaits: the default factory runs a registered `IGrantResolver` there, resolving it from the `services` argument. The synchronous `CreateUserContext` cannot run the resolver without blocking a thread, so while one is registered the default factory refuses an authenticated principal on that call (it throws `InvalidOperationException`). Treat any throw from either call as a refused login.

An authenticated principal yields the full claim projection; an unauthenticated request yields an empty context, which the tenant transformers downstream refuse on tenant-filtered tables. If you are building an `IBifrostEngine` frontend (such as the binary WebSocket transport) rather than a `QueryIntent`/`MutationIntent` adapter, pass non-identity entries parsed from the wire through `BifrostRequest.WireContext`: after resolving the model, the engine merges them with `WireContextMerger`, where identity-derived keys always win and identity-owned and security-context keys are excluded even when the identity did not supply them. `QueryIntent` and `MutationIntent` do not carry `WireContext`; intent-based adapters pass only `UserContext`.

Never map claims yourself or add tenant or user keys to the user context; the shared factory is the only source of them.

## Reads: the query intent API

`IQueryIntentExecutor` (`BifrostQL.Core.Resolvers`) executes a programmatic `GqlObjectQuery` — no GraphQL text, no parser:

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

public interface IQueryIntentExecutor
{
    Task<IDbModel> GetModelAsync(string? endpoint = null);
    Task<QueryIntentResult> ExecuteAsync(QueryIntent intent, CancellationToken cancellationToken = default);
}
```

Build the query tree against the model returned by `GetModelAsync` for the **same endpoint**, so `GqlObjectQuery.DbTable` references the cached model the intent executes against.

For multi-schema databases, resolve tables with the two-argument `TryGetTableFromDbName(schema, dbName, out table)` overload when your wire carries a schema. The single-argument `TryGetTableFromDbName(name, out table)` returns `false` both on a miss and when a bare table name exists in more than one schema. `TableFilter.FromObject` requires a concrete `Dictionary<string, object?>` (an `IReadOnlyDictionary<string, object?>` must be copied into one):

```csharp
var model = await _executor.GetModelAsync(request.Endpoint);
// Positive resolve: the throwing GetTableFromDbName embeds the queried name in
// its exception message, which must never reach the client. TryGetTableFromDbName
// (and TryGetTableByFullGraphQlName) let the adapter map a miss onto a sanitized
// error. Use the shared BifrostErrorSink seam so the raw name is logged
// server-side in the same call that produces the sanitized wire error:
IDbTable? table;
var found = request.Schema is not null
    ? model.TryGetTableFromDbName(request.Schema, request.Table, out table)
    : model.TryGetTableFromDbName(request.Table, out table);
if (!found || table is null)
    throw BifrostErrorSink.LookupMiss(
        "The requested table was not found.",
        $"Table lookup miss: '{request.Schema}.{request.Table}'.",
        "MyAdapter");

var query = new GqlObjectQuery
{
    DbTable = table,
    SchemaName = table.TableSchema,
    TableName = table.DbName,
    GraphQlName = table.GraphQlName,
    Path = table.GraphQlName,
    Limit = request.Limit,                    // null defaults to 100; clamped to max-query-rows
    Offset = request.Offset,
    Sort = request.Sort?.ToList() ?? new(),   // e.g. ["id_asc", "name_desc"]
};
foreach (var column in request.Columns)
    query.ScalarColumns.Add(new GqlObjectColumn(column));
if (request.Filter is not null)
    query.Filter = TableFilter.FromObject(
        request.Filter.ToDictionary(kv => kv.Key, kv => kv.Value), table);

var result = await _executor.ExecuteAsync(new QueryIntent
{
    Query = query,
    UserContext = userContext,
    Endpoint = request.Endpoint,
}, cancellationToken);
```

Row limits and sorting are enforced in SQL by `GqlObjectQuery.ResolveRowWindow`:

- **`Limit`** — when `null`, defaults to `GqlObjectQuery.DefaultRowWindow` (`100`). Any value above the model's `max-query-rows` metadata ceiling (default `10,000`, read via `GqlObjectQuery.MaxQueryRows(model)`) or any negative value (such as `-1`) is clamped to that ceiling. An explicit `0` yields an empty result set.
- **`Sort`** — accepts tokens ending in `_asc` or `_desc` (for example, `"createdAt_desc"`). Paged reads automatically append the table's primary-key columns ascending as a deterministic tie-break.

`QueryIntentResult` carries:

- `Rows` — the root result set as column-name → value dictionaries, converted with the same coercions GraphQL responses get;
- `TotalCount` — unpaged count, populated only when the intent set `GqlObjectQuery.IncludeResult`;
- `Sql` — the executed parameterized SQL text (placeholders, never inlined values) for diagnostics and auditing.

Execution routes through `SqlExecutionManager.ExecuteIntentAsync`, so every registered filter transformer and column read guard applies unconditionally — your adapter has no API surface to skip them.

## Writes: the mutation intent API

`IMutationIntentExecutor` (`BifrostQL.Core.Resolvers`) is the write counterpart. Intents are plain data:

```csharp
var result = await _mutationExecutor.ExecuteAsync(new MutationIntent
{
    Table = "orders",                         // database table name; unknown → throws
    Action = MutationIntentAction.Update,     // Insert | Update | Delete
    Data = values,                            // column values, GraphQL-field or db-column
                                              // names, case-insensitive
    PrimaryKey = new object?[] { id },        // optional positional PK values,
                                              // declared key-column order (composite-safe)
    UserContext = userContext,
    Endpoint = request.Endpoint,
}, cancellationToken);
```

`MutationIntent.Table` accepts a schema-qualified `schema.name` (which resolves unambiguously) or a bare table name (which resolves only when unique across schemas). An ambiguous or unknown name fails fast with the same sanitized error.

Semantics mirror the GraphQL mutation fields:

- **Insert** — `Data` carries the new row. `PrimaryKey` is *invalid* on insert and fails fast (accepting-and-ignoring it could silently turn an intended update into a duplicate insert). Returns the generated identity.
- **Update** — `Data` carries the SET columns; address the row via `PrimaryKey` (wins over key columns present in `Data`). A table with a concurrency token requires the token's last-read value in `Data`. Returns the key (single-key) or affected count (composite-key).
- **Delete** — `Data` carries predicate columns, `PrimaryKey` overlays them (the same merge GraphQL's `_primaryKey` performs, arity-checked). Returns the affected row count — `0` when a tenant or policy scope made the write a no-op.

`MutationIntent.ModuleArguments` passes declared module arguments keyed by the module's server-side context key — for example, `SoftDeleteModuleApi.HardDeleteKey` (`"hard_delete"`, in `BifrostQL.Core.Modules`) to reach a role-gated hard delete on a soft-delete table configured with `soft-delete-hard-role`.

`MutationIntentResult` carries:

- `Value` — the scalar return matching GraphQL mutations: generated identity on insert, key value on a single-key update, or affected row count on a composite-key update or delete.
- `AffectedRows` (`int?`) — the actual number of rows the write changed. Always check `AffectedRows` — never `Value` — to decide whether a write changed a row. On a single-key update, `Value` holds the primary key rather than a count, so checking `Value` for zero fails for nonzero keys and misfires on key `0`. On an insert, `AffectedRows` is `0` (and `Value` is `null`) when a trigger drops the row.

To execute multiple writes on one table inside a single transaction, call `IMutationIntentExecutor.ExecuteBatchAsync` with a `MutationBatchIntent` instead of looping single intents:

```csharp
var batchResult = await _mutationExecutor.ExecuteBatchAsync(new MutationBatchIntent
{
    Table = "dbo.orders",
    Actions = new[]
    {
        new MutationBatchAction(MutationIntentAction.Insert, new Dictionary<string, object?> { ["name"] = "first" }),
        new MutationBatchAction(MutationIntentAction.Update, new Dictionary<string, object?> { ["id"] = 42, ["name"] = "updated" }),
    },
    UserContext = userContext,
    Endpoint = request.Endpoint,
}, cancellationToken);
// batchResult.TotalAffected is the total affected row count.
```

Every action in the batch runs the full mutation transformer chain and in-transaction hooks; a veto or database failure on any action rolls back the entire batch. The table's `batch-max-size` cap (default `100`) applies.

How the batch intent differs from the single-row intent and from GraphQL `_batch`:

- **Actions:** `Insert`, `Update` and `Delete`. `Restore` and upsert are not batch actions; `Restore` fails the call with `Unsupported mutation intent action 'Restore'.` before anything runs.
- **Table name:** resolved as a client name, schema-qualified or unique bare, like `MutationIntent.Table`. There is no `HiddenTableAccess` on a batch.
- **Module arguments:** `MutationBatchIntent.ModuleArguments` (since `v0.4.33`, NuGet `0.4.867`) takes the same keys as `MutationIntent.ModuleArguments` and applies them to every delete in the batch. Earlier releases had no way to pass them, so a batch delete on a soft-delete table was always soft.
- **No operation id:** a batch intent records no idempotency id. Retry-safe batches go through GraphQL `_batch` with `_operationId`. A single `MutationIntent` carries one in `OperationId`, recorded and replayed by the same code as GraphQL's `_operationId`; set it from your wire's own slot (gRPC uses `idempotency-key` metadata, MCP an `operation_id` argument).
- Duplicate keys, the no-op actions and the [set-based fast path](/BifrostQL/reference/bulk-batch-performance/) behave as on GraphQL `_batch` (see [Batch mutations](/BifrostQL/guides/mutations/#batch-mutations)).

Execution routes through `TableMutationPipeline` (single row) and `BatchMutationPipeline` (batch) — the seams shared with the GraphQL resolvers — so the full mutation transformer chain (policy, state machine, enum mapping, validation, soft delete, tenant isolation, audit, optimistic concurrency) applies unconditionally.

A read-only adapter does not inject `IMutationIntentExecutor`.

## Error mapping

Route every execution exception through one central error funnel on your adapter so every operation class maps the same condition to the same wire error. Never forward raw exception text (`Exception.Message`) onto a non-GraphQL wire — it can carry table names, column names, or driver details. Match `BifrostExecutionError.ErrorCode` (`BifrostQL.Core.Resolvers`) and return fixed, adapter-authored wire text, logging the full exception server-side:

| `ErrorCode` | Constant | Condition |
|---|---|---|
| `ACCESS_DENIED` | `BifrostExecutionError.AccessDeniedCode` | Missing tenant context or row/column policy denial. Map to the same wire shape across reads and writes, and match missing-table responses where your wire hides unauthorized tables. |
| `NOT_FOUND` | `BifrostExecutionError.NotFoundCode` | Unknown or out-of-scope target address. |
| `CONFLICT` | `BifrostExecutionError.ConflictCode` | Unique/primary-key violation or stale optimistic concurrency token; caller should reload and retry. |
| `EXCLUSION_VIOLATION` | `BifrostExecutionError.ExclusionViolationCode` | Exclusion constraint violation. |
| `FOREIGN_KEY_VIOLATION` | `BifrostExecutionError.ForeignKeyViolationCode` | Referenced row missing or still referenced. |
| `INVALID_VALUE` | `BifrostExecutionError.InvalidValueCode` | Caller value could not be read as its column type. |
| `STATEMENT_TIMEOUT` | `BifrostExecutionError.StatementTimeoutCode` | Database or driver cancelled the statement at its time limit (retryable). |
| `PERMISSION_DENIED` | `BifrostExecutionError.PermissionDeniedCode` | The database login lacks the privilege, such as a read-only login writing. Terminal, never retried (pgwire `42501`, gRPC `PERMISSION_DENIED`). |
| `NO_UPDATE_COLUMNS` | `MutationArgumentBinder.NoUpdateColumnsCode` | Update supplied no non-key column to set. |
| `PARTIAL_PRIMARY_KEY` | `MutationArgumentBinder.PartialPrimaryKeyCode` | Composite primary key supplied only a subset of key columns. |
| `OPERATION_ID_REQUIRED`, `OPERATION_ID_REUSED`, `OPERATION_ID_UNSUPPORTED`, `OPERATION_ID_ANONYMOUS` | *(string codes)* | Operation-id refusals; surface the code in fixed wire text with no table name so clients do not retry as a server fault. |
| `DATABASE_ERROR` or any other exception | `BifrostExecutionError.DatabaseErrorCode` | Log server-side and return one generic error on the wire. |

## Hosting a raw (non-HTTP) TCP protocol

Do not open a bare `Socket` accept loop. Bind the port through Kestrel's connection middleware and let a connection handler decode frames and delegate to the adapter:

```csharp
webBuilder.ConfigureKestrel(kestrel =>
    kestrel.Listen(IPAddress.Loopback, 9090, listen =>
        listen.UseConnectionHandler<MyProtocolConnectionHandler>()));
```

Bind loopback unless the operator has declared a wider exposure. The shipped adapters take the address from a `BindAddress` option that defaults to `IPAddress.Loopback` (`PgWireOptions`, `RespWireOptions`, `LdapWireOptions`, `GrpcWireOptions`); a new adapter should do the same rather than hard-code an address. `ListenAnyIP` publishes the port on every interface.

Kestrel then owns socket accept, backpressure, and shutdown draining; your adapter's `StartAsync`/`StopAsync` manage only protocol-level state (codec tables, session registries, …).

For any listening port an unauthenticated peer can reach, bound every admitted connection in your connection handler:

- **Connection admission cap at accept** — reserve a concurrent-connection slot before reading bytes, starting a TLS handshake, or running authentication, and release it in a `finally` block. Refuse over-cap peers before doing handshake work.
- **Cumulative pre-auth deadline** — arm one deadline when the connection is admitted so a silent or slow unauthenticated peer cannot hold a slot. Never reset it on unauthenticated traffic; retire it only after a credentialed authentication succeeds.
- **Idle and write timeouts** — bound post-auth idle time (where the protocol allows) and per-write stalls so a peer that stops reading cannot hold a slot indefinitely.

(Inside the BifrostQL repository, the first-party adapters in `BifrostQL.Server` share the internal `ProtocolSessionHost` base class for admission capping and pre-auth deadlines; external adapters implement the same pattern in their connection handler.)

## Worked example: minimal adapter and Echo reference

A minimal compilable `IProtocolAdapter` brings registration, scoped identity projection, query intents, and mutation intents together:

```csharp
using System.Security.Claims;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

public sealed class MinimalProtocolAdapter : IProtocolAdapter
{
    private readonly IQueryIntentExecutor _queries;
    private readonly IMutationIntentExecutor _mutations;
    private readonly IBifrostAuthContextFactory _authFactory;
    private readonly IServiceProvider _services;
    private volatile bool _running;

    public MinimalProtocolAdapter(
        IQueryIntentExecutor queries,
        IMutationIntentExecutor mutations,
        IBifrostAuthContextFactory authFactory,
        IServiceProvider services)
    {
        _queries = queries;
        _mutations = mutations;
        _authFactory = authFactory;
        _services = services;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _running = true;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _running = false;
        return Task.CompletedTask;
    }

    public async Task<QueryIntentResult> ReadAsync(
        string? schema,
        string tableName,
        IReadOnlyList<string> columns,
        IReadOnlyDictionary<string, object?>? filter,
        ClaimsPrincipal? principal,
        string? endpoint = null,
        CancellationToken cancellationToken = default)
    {
        if (!_running)
            throw new InvalidOperationException("Adapter is not running.");

        var userContext = await ProjectIdentityAsync(principal, cancellationToken);
        var model = await _queries.GetModelAsync(endpoint);

        IDbTable? table;
        var found = schema is not null
            ? model.TryGetTableFromDbName(schema, tableName, out table)
            : model.TryGetTableFromDbName(tableName, out table);
        if (!found || table is null)
            throw BifrostErrorSink.LookupMiss(
                "The requested table was not found.",
                $"Table lookup miss: '{schema}.{tableName}'.",
                nameof(MinimalProtocolAdapter));

        var query = new GqlObjectQuery
        {
            DbTable = table,
            SchemaName = table.TableSchema,
            TableName = table.DbName,
            GraphQlName = table.GraphQlName,
            Path = table.GraphQlName,
        };
        foreach (var column in columns)
            query.ScalarColumns.Add(new GqlObjectColumn(column));
        if (filter is not null)
            query.Filter = TableFilter.FromObject(
                filter.ToDictionary(kv => kv.Key, kv => kv.Value), table);

        return await _queries.ExecuteAsync(new QueryIntent
        {
            Query = query,
            UserContext = userContext,
            Endpoint = endpoint,
        }, cancellationToken);
    }

    public async Task<MutationIntentResult> WriteAsync(
        string table,
        MutationIntentAction action,
        IReadOnlyDictionary<string, object?> data,
        IReadOnlyList<object?>? primaryKey,
        ClaimsPrincipal? principal,
        string? endpoint = null,
        CancellationToken cancellationToken = default)
    {
        if (!_running)
            throw new InvalidOperationException("Adapter is not running.");

        var userContext = await ProjectIdentityAsync(principal, cancellationToken);
        return await _mutations.ExecuteAsync(new MutationIntent
        {
            Table = table,
            Action = action,
            Data = data,
            PrimaryKey = primaryKey,
            UserContext = userContext,
            Endpoint = endpoint,
        }, cancellationToken);
    }

    private async Task<IDictionary<string, object?>> ProjectIdentityAsync(
        ClaimsPrincipal? principal,
        CancellationToken cancellationToken)
    {
        await using var scope = _services.CreateAsyncScope();
        var carrier = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        if (principal is not null)
            carrier.User = principal;
        return await _authFactory.CreateUserContextAsync(
            carrier, scope.ServiceProvider, cancellationToken);
    }
}
```

The repository also ships `EchoProtocolAdapter` in `tests/BifrostQL.Server.Test/ProtocolAdapterTests.cs`, a reference adapter with zero wire code. Its request objects carry table, columns, filter, principal, and endpoint; `ProtocolAdapterTests` verifies the hosting contract (started once, stopped once, `StartAsync` failure aborts host startup) and end-to-end tenant isolation. A real adapter adds a listener and a codec to this shape.

## Proving safety: the conformance kit

Every adapter must pass the shared security-conformance suite in `tests/BifrostQL.AdapterConformance` instead of copying its tests. `BifrostQL.AdapterConformance` is not published as a NuGet package (`IsPackable` is `false`); adapter authors outside the BifrostQL repository can reference or copy the `tests/BifrostQL.AdapterConformance` project directly from the BifrostQL repository into their test solution (it uses xUnit, `Xunit.SkippableFact`, FluentAssertions, `Microsoft.AspNetCore.TestHost`, `BifrostQL.Server`, and `BifrostQL.Sqlite`).

A passing suite proves the adapter is not a security hole around the GraphQL pipeline: security transformers apply, SQL is parameterized, policy read guards hold (including the filter-as-oracle case), missing identity fails closed, and — for write-capable adapters — mutations run the transformer chain.

Derive the suite in your adapter's test project:

```csharp
public sealed class MyAdapterConformanceTests : ProtocolAdapterConformanceTests
{
    // Register the adapter on the fixture's endpoint options.
    protected override void RegisterAdapter(BifrostMultiDbOptions options)
        => options.AddProtocolAdapter<MyAdapter>();

    // Encode the request in YOUR wire format, send it through the adapter's
    // real request path, decode the rows. Server-side rejections must
    // propagate as exceptions carrying the server's error text — a suite
    // that swallows errors cannot prove fail-closed behavior.
    protected override Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ExecuteReadAsync(
        ConformanceReadRequest request) { ... }

    // Write-capable adapters only:
    protected override bool AdapterSupportsMutations => true;
    protected override Task<object?> ExecuteMutationAsync(
        ConformanceMutationRequest request) { ... }
}
```

The base class owns the fixture: a per-suite in-memory SQLite database, security metadata rules (`tenant-filter`, `soft-delete`, `policy-read-deny`), the test host, and a SQL-capture observer. Your derivation supplies only the wire translation.

The base class also provides virtual hooks for adapters whose hosting or schema rules differ from the default:

- `ConfigureAdapterServices(IServiceCollection)` — register extra DI services beyond the endpoint (such as `AddBifrostEngine()` or a test auth scheme).
- `ConfigureAdapterPipeline(IApplicationBuilder)` — mount HTTP middleware for HTTP-hosted front doors; empty by default.
- `MetadataRules` — add adapter-specific per-table metadata opt-ins (for example, a write allow-list) to the default `orders` and `documents` rules without removing tenant, soft-delete, or policy rules.
- `DeniedColumnSelection` — defaults to `Reject` (`documents` has `policy-actions: read` with `body` denied, so column-guard tests reach the column guard); override to `Omit` only if your wire hides denied columns by construction (such as LDAP omitting the attribute).
- `ExpectedRejectionFragment` (plus `ExpectedSelectRejectionFragment`, `ExpectedFilterRejectionFragment`, and `ExpectedWriteRejectionFragment`) — adapt the expected wire text when your adapter sanitizes rejections to generic wire text; the throw assertion stays enforced.

Leave `AdapterSupportsMutations` at `false` only when the adapter has no write surface. An adapter that exposes *any* write surface must return `true` and override `ExecuteMutationAsync`; opting out while shipping writes leaves the write path unproven against tenant isolation and soft-delete semantics.

Opt-in capability flags bind only adapters that expose each surface:

| Flag | Default | Opt in when | Override | What the suite asserts |
|---|---|---|---|---|
| `AdapterSupportsMutations` | `false` | The adapter exposes any write surface | `ExecuteMutationAsync` | Tenant pinning on insert, cross-tenant update/delete no-ops, soft-delete rewrite, fail-closed missing identity, and read/write wire parity on missing tenant identity. |
| `AdapterSupportsInserts` | `true` | Set to `false` when a write-capable adapter only supports update/delete (for example, key-addressed protocols like RESP) | *(none)* | Skips the two insert-specific tests while keeping the remaining mutation tests active. |
| `AdapterSupportsTableExistenceProbe` | `false` | The adapter answers reads by table name | `ProbeTableReadAsync` (optionally `ReadDeniedTableRule`) | Adds read-denied table `vault` and asserts `vault` and nonexistent `ghost` return byte-identical wire responses. |
| `AdapterSupportsAuthRateLimit` | `false` | The credential handshake (LDAP bind, RESP AUTH, pgwire password) has a per-source/per-account pre-auth limiter | `AuthAttemptBudget`, `AttemptAuthAsync` | Burns the budget, then asserts over-cap attempts are refused before credential resolution with byte-identical wire text for known and unknown accounts. |
| `AdapterSupportsFrameLimit` | `false` | The wire decoder bounds total bytes of one top-level frame | `ProbeFrameLimitAsync` | Drives an oversized frame through a counting stream; asserts refusal happens before pulling the declared payload and the budget resets at top-level frame boundaries. |
| `AdapterSupportsMalformedFrameProbe` | `false` | The adapter owns a connection handler decoding an unauthenticated peer's bytes | `ProbeMalformedFrameAsync` (can use `ProbeAsync`) | Feeds a deterministic corpus (empty, NUL, truncated length, high bytes, printable garbage, deeply nested aggregate/BER headers, and five pinned PRNG seeds); asserts no exception escapes and no connection hangs. |
| `AdapterSupportsTlsAdmissionProbe` | `false` | The adapter terminates TLS on its own listener | `ProbeTlsAdmissionAsync` | Binds a real port at a 1-connection cap; asserts a silent peer holds a slot and a second peer is closed without completing a TLS handshake. |
| `AdapterSupportsContinuationTokens` | `false` | Paged reads carry an opaque, MAC'd continuation token (LDAP cookie, OData `$skiptoken`, gRPC page token, RESP cursor) | `ReplayContinuationAsync` | Replays forged, tampered, cross-context (same key arity), cross-identity, expired, and unparseable tokens; asserts every tamper is refused explicitly with byte-identical wire text and never restarts from the start. |
| `AdapterSupportsOperationIdRefusal` | `false` | The adapter has a write surface (requires `AdapterSupportsMutations`) | *(none; optionally `OperationIdLedgerRule`)* | Adds an `operation-id: required` `ledger` table and hidden `operation_ids` store; asserts a write without an id surfaces `OPERATION_ID_REQUIRED` in fixed wire text with no table name and writes nothing. |
| `AdapterCarriesOperationId` | `false` | The wire can carry an [operation id](/BifrostQL/guides/mutations/#operation-ids) (requires `AdapterSupportsOperationIdRefusal`) | Send `ConformanceMutationRequest.OperationId` | Asserts a retry with the same id replays the recorded result without writing again, and `OPERATION_ID_REUSED` and `OPERATION_ID_ANONYMOUS` reach the wire named with no table name. |
| `AdapterAdmitsAnonymousWrites` | `true` | An unauthenticated caller's write reaches the pipeline | *(none)* | With `AdapterCarriesOperationId`, asserts `OPERATION_ID_ANONYMOUS` reaches the wire named. gRPC turns it off: it answers `UNAUTHENTICATED` first. |
| `AdapterSupportsUnrecordableWrite` | `AdapterCarriesOperationId` | The wire has a write that cannot record an id (GraphQL `sync:`) | Override `ExecuteUnrecordableMutationAsync` | Asserts `OPERATION_ID_UNSUPPORTED` reaches the wire named. Intent adapters (gRPC, MCP) turn it off: every write they send records an id. |

The TLS admission probe must bind a real port because the ordering under test is the listener's connection-middleware registration order, which an in-process stream harness cannot observe.

Adapters without a surface (such as HTTP front doors using Kestrel's limits or read-only adapters) leave the defaults alone; those tests return on their first line and report as passed, not skipped. The one exception is the operation-id tests on an adapter that sets `AdapterSupportsMutations` and `AdapterSupportsOperationIdRefusal` but whose wire has no slot for an id (RESP, echo), the `OPERATION_ID_UNSUPPORTED` test on one with no unrecordable write (gRPC, MCP), and the `OPERATION_ID_ANONYMOUS` test on one that refuses unauthenticated calls (gRPC): they report as skipped with the reason stated.

`EchoProtocolAdapterConformanceTests` in `tests/BifrostQL.Server.Test` is the reference derivation — 66 lines, since the base class supplies every test.

For a production adapter built on this surface, see the [Postgres Wire Protocol Emulation](/BifrostQL/guides/pgwire/) guide — a read-only postgres front door that reads through `IQueryIntentExecutor`, projects identity through `IBifrostAuthContextFactory`, hosts raw TCP under a Kestrel connection handler, and derives the conformance kit over the wire.

## Checklist

- [ ] `IProtocolAdapter` implemented; `StartAsync` throws on bind/listen failure.
- [ ] Registered via `AddProtocolAdapter<T>()` (single or multi-db options).
- [ ] Identity projected through `IBifrostAuthContextFactory.CreateUserContextAsync` inside a per-login/per-request `AsyncServiceScope` — no custom claim mapping.
- [ ] Reads only via `IQueryIntentExecutor`, writes only via `IMutationIntentExecutor`.
- [ ] No reference to `SqlExecutionManager`, `DbConnection`, or SQL text anywhere in the adapter.
- [ ] Errors mapped in one central funnel by `BifrostExecutionError.ErrorCode` without forwarding raw exception text.
- [ ] Raw TCP hosted under a Kestrel connection handler, not a bare socket loop, with a connection admission cap at accept and a cumulative pre-auth deadline (in-repo `BifrostQL.Server` adapters route this through the internal `ProtocolSessionHost`).
- [ ] Conformance suite derived and green; `AdapterSupportsMutations` matches the adapter's real write surface.

## See also

- [Protocol Adapters: One Secure Query Pipeline](/BifrostQL/concepts/protocol-adapters/)
- [Postgres Wire Protocol Emulation](/BifrostQL/guides/pgwire/)
- [Redis Wire Protocol for SQL Rows](/BifrostQL/guides/resp/)
- [OData v4 Endpoint for SQL Tables](/BifrostQL/guides/odata/)
- [Authentication: Local Login, MFA, OIDC, and JWT](/BifrostQL/guides/authentication/)
