---
title: "Protocol Adapters: One Secure Query Pipeline"
description: "How BifrostQL protocol adapters (pgwire, RESP, LDAP, gRPC, OData, S3, MCP) share one query pipeline so tenant filters and policy guards always apply."
---

BifrostQL can expose the same database through front doors other than GraphQL-over-HTTP: OData, gRPC, a custom binary framing, an in-process pipe — anything that can be decoded into a read or write request. Each front door is a **protocol adapter**. This page explains the architectural rule that makes adapters safe: *there is exactly one query pipeline, and no adapter is ever allowed to own a second one*.

```
   GraphQL / HTTP ─┐
   Binary WS       │
   OData           │
   S3              │
   gRPC            ├──►  auth-context factory  ──►  intent executors ──► transformer
   pgwire          │     (one identity seam,        (one execution        pipeline ──► SQL
   RESP            │      fail closed)               seam)                (unskippable)
   LDAP            │
   MCP            ─┘
```

If you want to build an adapter, see the [Protocol Adapter Authoring guide](/BifrostQL/guides/protocol-adapters/). This page covers why the seam is shaped the way it is.

| Adapter | Default port / route | Default bind / posture | Guide |
|---|---|---|---|
| OData v4 | `/odata` (`RoutePrefix`) | Host Kestrel HTTP; disabled by default (`Enabled = false`) | [OData v4 endpoint](/BifrostQL/guides/odata/) |
| S3 | `/s3` (`PathPrefix`) | Host Kestrel HTTP; disabled by default (`Enabled = false`) | [S3 object endpoint](/BifrostQL/guides/s3/) |
| gRPC | `5090` | Loopback (`127.0.0.1`, `GrpcWireOptions.BindAddress`) | [gRPC endpoint](/BifrostQL/guides/grpc/) |
| pgwire | `5432` | Loopback (`127.0.0.1`, `PgWireOptions.BindAddress`) | [pgwire](/BifrostQL/guides/pgwire/) |
| RESP | `6379` | Loopback (`127.0.0.1`, `RespWireOptions.BindAddress`) | [RESP](/BifrostQL/guides/resp/) |
| LDAP / LDAPS | `389` (`LdapsPort` null = off) | Loopback (`127.0.0.1`, `LdapWireOptions.BindAddress`) | [LDAP directory endpoint](/BifrostQL/guides/ldap/) |
| MCP | stdio, or `/mcp` on host HTTP | stdio process or host Kestrel HTTP (`McpAuthMode.FailClosed` default) | [MCP server](/BifrostQL/guides/mcp-server/) |

## Why protocol adapters share one pipeline

Every security promise BifrostQL makes — tenant isolation, soft-delete invisibility, policy row scope, column read guards, audit stamping, optimistic concurrency — is implemented as a transformer that runs *inside* the query and mutation pipeline. A protocol front end that opened its own database connection, or built its own SQL, would sit **beside** that pipeline instead of behind it. Every one of those promises would then need to be re-implemented, re-tested, and kept in sync inside the adapter — and the first time it drifted, the adapter would be a tenant-data leak with a novel wire format.

Five decisions prevent a second data path.

## Five protocol adapter design decisions

### 1. Adapters own the wire and the codec

An adapter's whole job is listening for requests in its own protocol and translating between that wire format and Bifrost's programmatic surface. Execution always crosses the shared seam: reads go through `IQueryIntentExecutor`, writes through `IMutationIntentExecutor`. An adapter never touches `SqlExecutionManager`, a `DbConnection`, or SQL text. The seam is deliberately the *only* execution surface handed to adapters, so "take a shortcut into core" is not an available API call.

The public hosting and intent contract, abridged (both intents also carry a `HiddenTableAccess` member, and `MutationIntent` a `Restore` capability, that only BifrostQL's own assemblies can populate):

```csharp
public interface IProtocolAdapter
{
    Task StartAsync(CancellationToken cancellationToken);
    Task StopAsync(CancellationToken cancellationToken);
}

public sealed class QueryIntent
{
    public required GqlObjectQuery Query { get; init; }
    public IDictionary<string, object?> UserContext { get; init; } = new Dictionary<string, object?>();
    public string? Endpoint { get; init; }
}

public sealed class MutationIntent
{
    public required string Table { get; init; }
    public required MutationIntentAction Action { get; init; } // Insert, Update, Delete (Restore is internal-only)
    public required IReadOnlyDictionary<string, object?> Data { get; init; }
    public IReadOnlyList<object?>? PrimaryKey { get; init; }
    public IDictionary<string, object?> UserContext { get; init; } = new Dictionary<string, object?>();
    public IReadOnlyDictionary<string, object?> ModuleArguments { get; init; } = ModuleApiRegistry.EmptyArguments;
    public string? Endpoint { get; init; }
}
```

Registering an adapter and executing one read through the seam:

```csharp
// Register the adapter (single-database or multi-database options):
builder.Services.AddBifrostQL(o => o.AddProtocolAdapter<MyAdapter>());

// Inside the adapter's read handler:
await using var scope = _services.CreateAsyncScope();
var carrier = new DefaultHttpContext { RequestServices = scope.ServiceProvider, User = principal };
var userContext = await _authFactory.CreateUserContextAsync(carrier, carrier.RequestServices, ct);

var model = await _queryExecutor.GetModelAsync(endpoint);
if (!model.TryGetTableFromDbName(tableName, out var table))
    throw BifrostErrorSink.LookupMiss(
        "The requested table was not found.",
        $"Table lookup miss: '{tableName}'.",
        nameof(MyAdapter));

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

var result = await _queryExecutor.ExecuteAsync(
    new QueryIntent { Query = query, UserContext = userContext, Endpoint = endpoint }, ct);
```

See the [Protocol Adapter Authoring guide](/BifrostQL/guides/protocol-adapters/) for the full read, write, and hosting walkthrough.

### 2. Transformers apply inside the pipeline, where they cannot be bypassed

Filter transformers (tenant isolation, soft-delete, policy row scope, column read guards) are applied inside `SqlExecutionManager`; mutation transformers (tenant pinning, soft-delete rewrite, validation, audit, optimistic concurrency) inside `TableMutationPipeline`. The intent executors are thin compositions that delegate to exactly those two components — `QueryIntentExecutor` and `MutationIntentExecutor` deliberately have no code path that could run SQL without them. A request that reaches SQL has, by construction, already been transformed. There is no flag, parameter, or alternative overload that skips the chain.

### 3. Identity is projected through one shared, fail-closed factory

Every transport gate — the HTTP GraphQL middleware, the binary WebSocket middleware, and every protocol adapter — resolves caller identity through the single `IBifrostAuthContextFactory` service. One projection of principal → user context means the fail-closed semantics can never drift between front doors:

- an authenticated principal yields the full claim projection;
- an unauthenticated request yields an empty context — which downstream tenant transformers then refuse on tenant-filtered tables (`Tenant context required`), exactly as for an unauthenticated GraphQL request;
- once `AddBifrostOidcClaimMappers` is registered, a token from an OIDC issuer with no claim mapper **throws** rather than yielding a degraded identity. Without that registration no issuer is rejected: every authenticated principal is read through the local-auth claim shape (`NameIdentifier`, then `sub`, then `Name`).

Adapters must not invent their own claim mapping; identity arrives on the adapter's wire and is projected through the factory. Because `IBifrostAuthContextFactory.CreateUserContextAsync` takes an `HttpContext`, a raw-wire adapter constructs a `DefaultHttpContext` carrying the authenticated `ClaimsPrincipal` and a per-call `AsyncServiceScope` as `RequestServices`, then awaits `CreateUserContextAsync` so any registered `IGrantResolver` runs asynchronously.

### 4. Shipped raw-wire adapters share one admitted-session lifecycle

A raw-wire front door owes two guarantees on a port an unauthenticated peer can reach: an admission slot counted at **accept** — ahead of any read, TLS handshake or credential lookup — and a **pre-auth deadline** that reclaims it from a peer that never authenticates. A slot taken at accept is only reclaimable by a deadline, because a silent socket costs the peer nothing.

`ProtocolSessionHost` owns that lifecycle — acquire, arm, run, release — and `ProtocolPreAuthDeadline` owns the rule itself. Only a *credentialed* action retires the deadline; every free action (an anonymous bind, an unauthenticated ping, StartTLS, version negotiation, a cancel request) leaves an armed deadline exactly where it is, because none of them is rate limited and none proves who sent it. A deadline any of them could move is renewable at will, which is the same as no deadline.

All shipped raw-wire adapters (pgwire, RESP, and LDAP) share this implementation. `ProtocolSessionHost`, `ProtocolPreAuthDeadline`, `ProtocolConnectionLimiter`, and `AdapterIdentityProjection` are `internal` to `BifrostQL.Server`, so third-party raw-wire adapters cannot inherit from them and must implement admission-at-accept and a pre-auth deadline in their own connection middleware. The public seams for third-party authors are `IProtocolAdapter`, `IBifrostAuthContextFactory`, `IQueryIntentExecutor`, and `IMutationIntentExecutor`.

### 5. Non-HTTP hosting goes through Kestrel connection handlers

Adapters are hosted as `IHostedService` instances (one wrapper per adapter): the host starts them during startup and stops them during graceful shutdown, and a `StartAsync` failure **aborts host startup** — a bind error never produces a host that looks healthy while its front door is dead. Raw TCP protocols bind their port through Kestrel's connection middleware (`Listen(options.BindAddress, port, l => l.UseConnectionHandler<T>())`, where `BindAddress` defaults to loopback) rather than a hand-rolled `Socket` accept loop, so Kestrel owns accept, backpressure, and shutdown draining. `IProtocolAdapter`, `IQueryIntentExecutor`, and `IMutationIntentExecutor` take no `HttpContext` — the intent APIs accept plain data plus a user context dictionary, so the same execution APIs work for protocols with no HTTP request. Only `IBifrostAuthContextFactory` takes an `HttpContext`; raw-wire adapters pass a synthetic `DefaultHttpContext` carrying `User` and `RequestServices`.

## Guarantees every protocol adapter inherits

For any adapter — including ones written by third parties — the following hold without the adapter doing anything beyond using the seam:

- Tenant-filtered tables only ever return the caller's tenant rows; the tenant predicate is injected by the pipeline, not the adapter's codec.
- Soft-deleted rows never surface on reads; deletes on soft-delete tables become stamped updates.
- Inserts pin the caller's tenant even when the wire request claims another; cross-tenant updates and deletes match nothing (the same silent no-op the GraphQL path produces).
- Policy-denied columns are rejected whether selected *or* used as a filter (no boolean-oracle leak).
- All caller values bind as SQL parameters — the intent API accepts data structures, not SQL fragments, so there is nothing to concatenate.
- Missing identity fails closed instead of widening scope.

Because the guarantee is a property of the seam, it can be asserted as a reusable test suite: every adapter derives `ProtocolAdapterConformanceTests` from the in-repo test library at `tests/BifrostQL.AdapterConformance` (not a published NuGet package) and proves, over its *real* wire path, that tenant isolation, parameterization, policy guards, and the mutation transformer chain all hold. A new adapter passes the same conformance tests as every shipped one; run your derived test project with `dotnet test`; see the [conformance kit section of the authoring guide](/BifrostQL/guides/protocol-adapters/#proving-safety-the-conformance-kit).

A new security transformer, a bug fix in tenant scoping, or an added audit rule lands once in the pipeline and applies to every front door simultaneously. Adapters never need a coordinated release to stay safe.

## What intent-based adapters do not get

- **Operation IDs for idempotent writes.** `MutationIntent` has no operation-id field; operation IDs are only accepted on GraphQL mutations (`_operationId`) or via the HTTP `Idempotency-Key` header. A write through an intent-based adapter to a table declaring `operation-id: required` is refused with `OPERATION_ID_REQUIRED` before any transformer runs.
- **GraphQL-only query resolvers.** `IQueryIntentExecutor` runs `GqlObjectQuery` reads, including `GroupedAggregate` queries, while resolvers that require `IBifrostFieldContext` — such as pivot (`ResolvePivotAsync`) and history trail reads (`ResolveHistoryTrailAsync`) — are GraphQL-only.
- **GraphQL-only write shapes and internal restore.** `IMutationIntentExecutor` supports single-row `Insert`, `Update`, and `Delete` plus single-table transactional batches (`ExecuteBatchAsync`). The `Restore` action requires the internal `MutationRestoreCapability` reserved for the deferred undo engine and is refused for external callers.

## Related

- [Authoring a Custom Protocol Adapter](/BifrostQL/guides/protocol-adapters/) — full walkthrough of `IProtocolAdapter`, identity projection, read/write intents, and Kestrel hosting.
- [Proving safety: the conformance kit](/BifrostQL/guides/protocol-adapters/#proving-safety-the-conformance-kit) — how to derive `ProtocolAdapterConformanceTests` and run it against your adapter.
- [GraphQL API Authentication and OIDC](/BifrostQL/guides/authentication/) — how `AppIdentity` and `IdentityContextMapper` build the user context every adapter shares.
- [Row and Column Authorization Policies](/BifrostQL/guides/authorization/) — the metadata-driven policy evaluator enforced across every front door.
