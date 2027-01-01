---
title: "Protocol Adapters: One Shared Query Pipeline"
description: "How BifrostQL front doors and protocol adapters (pgwire, RESP, LDAP, gRPC, OData, S3, MCP) share one pipeline so tenant and policy rules always apply."
---

Picture one SQL Server shop database ([`shop.sql`](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/quickstart/db/shop.sql)) with `customers`, `products`, `orders`, and `order_items`, where orders belong to `west` or `east`. Four tools query it over four protocols: shop owner Mia's web app speaks GraphQL, an analyst's tool the Postgres protocol, an old service the Redis protocol, and the bookkeeper's Excel OData.

BifrostQL puts all four front doors over one database and one rule set, so you don't rebuild permissions per tool. Jump to [Shipped front doors](#shipped-front-doors) for built-in doors, or [Building your own adapter](#building-your-own-adapter) to build one.

## One rule across every door

Access rules live in the `Metadata` list of `appsettings.json`, naming a table and its rules in braces ([metadata keys](/BifrostQL/reference/metadata-keys/)). Here are two rules for the shop:

```text
dbo.orders { tenant-filter: region }
dbo.customers { policy-actions: read; policy-read-deny: email }
```

The first rule isolates `dbo.orders` by tenant (each region's slice of data) on the `region` column. The second blocks callers from reading or filtering on `email` in `dbo.customers`.

A caller's region comes from a claim on the login, not from the user name itself. Your login store puts the region in the tenant claim (`"bifrost:tenant"`, `LocalAuthClaims.Tenant`), and BifrostQL reads that claim without guessing from the user name.

Because those rules run in the shared pipeline, RESP (the Redis wire protocol) enforces the same isolation as GraphQL. Here's `redis-cli` over TLS fetching orders 1, 2, and 3 for `west` and `east`:

```text
# Signed in with tenant west
> MGET orders:1 orders:2 orders:3
1) "{\"id\":1,\"region\":\"west\",\"status\":\"open\",...}"
2) (nil)
3) "{\"id\":3,\"region\":\"west\",\"status\":\"shipped\",...}"

# Signed in with tenant east
> MGET orders:1 orders:2 orders:3
1) (nil)
2) "{\"id\":2,\"region\":\"east\",\"status\":\"shipped\",...}"
3) (nil)
```

Each hit returns the order row as JSON, shortened with `...`, while another region's order returns `(nil)`. Filtering `orders` by `region = east` as `west` returns zero rows.

## How the front doors meet

A **protocol adapter** is a class that BifrostQL starts and stops with the host (`IProtocolAdapter`): **pgwire**, the Postgres wire protocol, along with RESP, LDAP, gRPC, and MCP. OData, S3, feeds, and Prometheus are HTTP middleware on the host's web server instead.

OData, S3, and the protocol adapters decode requests into **intents** (structured read or write objects carrying data and identity, with no SQL text) for shared executors; Binary WebSocket isn't one of them and hands GraphQL to `IBifrostEngine`. Every door then crosses one **transformer** pipeline, the hooks that rewrite reads and writes before SQL runs:

```text
GraphQL/HTTP ─► auth-context factory ─► GraphQL middleware ─┐
Binary WS    ─► auth-context factory ─► IBifrostEngine     ─┤
                                                            ├─► transformer pipeline ─► SQL
OData        ─┐                                             │   (security & data
S3            │                                             │    filters always run)
gRPC          ├─► auth-context factory ─► intent executors ─┘
pgwire        │
RESP          │
LDAP          │
MCP          ─┘
```

## Shipped front doors

None of these doors expose data out of the box. OData and S3 are HTTP middleware (`UseBifrostOData`, `UseBifrostS3`) with `Enabled = false`. gRPC, pgwire, RESP, LDAP, and MCP exist only if `Program.cs` adds them, and the four TCP doors bind loopback `127.0.0.1`. MCP defaults to `McpAuthMode.FailClosed`, so it answers nobody until you pick an auth mode.

| Front door | Who uses it | Where it listens by default |
|---|---|---|
| Binary WebSocket | WebSocket GraphQL clients | Host WebSocket via `IBifrostEngine` |
| [OData v4](/BifrostQL/guides/odata/) | Excel and BI tools | `/odata` on host HTTP (`RoutePrefix`) |
| [S3](/BifrostQL/guides/s3/) | S3 object clients | `/s3` on host HTTP (`PathPrefix`) |
| [gRPC](/BifrostQL/guides/grpc/) | Typed HTTP/2 services | `127.0.0.1:5090` (`GrpcWireOptions.BindAddress`) |
| [pgwire](/BifrostQL/guides/pgwire/) | `psql` and Postgres BI tools | `127.0.0.1:5432` (`PgWireOptions.BindAddress`) |
| [RESP](/BifrostQL/guides/resp/) | Legacy services and `redis-cli` | `127.0.0.1:6379` (`RespWireOptions.BindAddress`) |
| [LDAP / LDAPS](/BifrostQL/guides/ldap/) | Directory clients | `127.0.0.1:389` (`LdapWireOptions.BindAddress`; `LdapsPort` null, off) |
| [MCP](/BifrostQL/guides/mcp-server/) | AI and MCP tools | `stdio` or HTTP, whichever the host sets up (neither is default) |

## What every door shares

Security and data rules always run in the shared pipeline; a door can't turn them off. Optional application modules (priority 200+) follow the active **profile**, the setting that selects which optional modules run, and stay off under the system default profile.

- **Own rows only**: Because the pipeline adds the tenant filter, callers on `dbo.orders` see only their region's rows, and caller values bind as SQL parameters (`WHERE [orders].[region] = @p0`), never inline SQL.
- **Tenant pinned on inserts**: Inserts on `dbo.orders` stamp the caller's tenant even when a request sends another region, so `west` inserting `region: east` stores `west`.
- **Other tenants' rows look absent**: Cross-tenant reads, updates, and deletes act as if those rows weren't there. When `west` updates or deletes `east`'s order 2, the write reports zero affected rows, though a single-key update's `value` field still returns the key, here `2`.
- **Soft-deleted rows stay gone**: On soft-delete tables, deleted rows never appear in reads, and deletes become stamped updates.
- **Denied columns are refused**: To block filter probes, selecting or filtering `email` in `dbo.customers` fails with `ACCESS_DENIED` (`The query references a field that is not permitted by authorization policy.`). Doors that always return whole rows may omit denied columns; see their guides.
- **Anonymous callers get an empty context**: The pipeline doesn't reject anonymous callers globally. On `dbo.orders`, the tenant filter refuses them with `ACCESS_DENIED`, while `dbo.customers` has no tenant filter and returns every row, so blocking anonymous callers is each door's job.
- **Unmapped logins fail closed**: With OIDC claim mappers registered, an unmapped issuer throws instead of degrading identity. Without them, a signed-in caller's user ID comes from `NameIdentifier`, `sub`, or `Name` in order, and callers with none are refused.
- **Reads share a row limit**: To stop one query from dumping a table, every door caps reads at `max-query-rows`, defaulting to 10,000 rows.
- **Retried writes don't double-write**: On doors that carry an operation ID, retrying a single-row write with the same operation ID returns the first result without writing again. GraphQL uses `_operationId`, gRPC uses `idempotency-key`, and MCP uses `operation_id`. Batch writes lack operation IDs, and omitting one on an `operation-id: required` table fails with `OPERATION_ID_REQUIRED`.
- **Invalid metadata stops the endpoint**: With a bad metadata rule, the host still starts, but GraphQL requests on that endpoint get HTTP 200 with `The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem.` The other doors serve no data on that endpoint until the rule is corrected, and the log names the table, key, and problem.

## What stays GraphQL-only

History trail reads need a GraphQL-specific resolver and don't have an intent equivalent, so callers read change history over GraphQL. Restoring a soft-deleted row requires an internal capability reserved for BifrostQL's undo engine, so non-GraphQL callers are refused when they ask for a restore.

## Building your own adapter

A custom adapter owns its wire framing, codec, and listener as a hosted `IProtocolAdapter`, whose startup failure aborts the host so a bad port never hides behind a healthy server. It leaves identity and execution to BifrostQL: project credentials through `IBifrostAuthContextFactory`, send reads and pivots to `IQueryIntentExecutor`, and send single-row or single-table transactional batch writes to `IMutationIntentExecutor`. Because .NET won't stop third-party code from opening a database connection, staying on those executors keeps the shared rules intact. BifrostQL's raw-wire session host is internal, so a raw-TCP adapter also owns its connection limit at accept and a pre-auth login deadline against silent sockets. A listener added in code can replace the addresses from `--urls` or `ASPNETCORE_URLS` and silently drop GraphQL, so follow the [Protocol Adapter Authoring guide](/BifrostQL/guides/protocol-adapters/) for contracts, registration, and hosting. Test your wire path with `ProtocolAdapterConformanceTests` in [Proving safety: the conformance kit](/BifrostQL/guides/protocol-adapters/#proving-safety-the-conformance-kit) (used by every shipped door except S3 in `tests/BifrostQL.AdapterConformance`).

## Related

- [Authoring a Custom Protocol Adapter](/BifrostQL/guides/protocol-adapters/): The guide covers `IProtocolAdapter`, identity projection, intents, and Kestrel hosting.
- [Proving safety: the conformance kit](/BifrostQL/guides/protocol-adapters/#proving-safety-the-conformance-kit): It shows how to run `ProtocolAdapterConformanceTests` against your adapter.
- [GraphQL API Authentication and OIDC](/BifrostQL/guides/authentication/): The guide configures `AppIdentity` and `IdentityContextMapper` for the shared context.
- [Row and Column Authorization Policies](/BifrostQL/guides/authorization/): It explains the metadata rules enforced across every door.
