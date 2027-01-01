---
title: "gRPC API for a SQL Database with Server Reflection"
description: "Expose SQL tables as Get, List and Stream gRPC methods with server reflection, so grpcurl and generated clients need no .proto file. Setup, limits, errors."
---

BifrostQL can expose your tables through a gRPC (HTTP/2) front door so any gRPC
client — grpcurl, a generated stub, or an SDK — can discover your tables through
server reflection and read them with typed messages. As a
[protocol adapter](/BifrostQL/concepts/protocol-adapters/), it executes every
read through the same transformer pipeline as GraphQL. Tenant isolation,
soft-delete invisibility, and policy read guards apply on every call, including
on what server reflection returns.

The message and service shape is generated at runtime from your live `DbModel`,
while field numbers come from a checked-in manifest so the wire contract
survives schema drift. No `.proto` file is compiled into the server or required
by clients; see the
[gRPC Schema Contract ADR](/BifrostQL/concepts/grpc-schema-contract/) for the
design rationale.

The endpoint serves `Get`, `List`, and `Stream` per table, plus opt-in `Insert`,
`Update`, and `Delete`. Requests outside that surface return a gRPC status (see
[Non-goals](#non-goals)).

## Enabling the endpoint

Install the `BifrostQL.Server` NuGet package, import `BifrostQL.Server.Grpc`,
register the adapter with `AddBifrostGrpc`, and map its routes with
`await app.MapBifrostGrpcAsync()`. The endpoint is opt-in and defaults off,
matching the OData, pgwire, RESP, and S3 adapters. `AddBifrostGrpc` binds a
dedicated HTTP/2 Kestrel listener on the configured port and registers the
dynamic dispatch service alongside the identity-filtered reflection service. A
bind failure or invalid configuration aborts host startup so the adapter never
starts half-configured.

Because every RPC (including server reflection) requires an authenticated
caller, register an authentication scheme such as JWT bearer authentication and
call `app.UseAuthentication()` before mapping gRPC routes:

```csharp
using System.Net;
using BifrostQL.Server;
using BifrostQL.Server.Grpc;
using Microsoft.AspNetCore.Authentication.JwtBearer;

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o => builder.Configuration.Bind("JwtSettings", o));

builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration));

builder.Services.AddBifrostGrpc(grpc =>
{
    grpc.Port = 5090;                               // dedicated HTTP/2 listener port; default 5090
    // grpc.BindAddress = IPAddress.Loopback;       // 127.0.0.1 by default; set IPAddress.Any to widen
    // grpc.MaxConcurrentConnections = 100;         // per-listener connection cap, enforced at accept
    // grpc.Endpoint = null;                        // registered BifrostQL endpoint to read; null = the single one
    // grpc.RequireTls = true;                      // require TLS; TlsCertificatePath must resolve to a .pfx with private key
    // grpc.TlsCertificatePath = "/etc/certs/grpc.pfx";
    // grpc.MaxStreamRows = 10_000;                 // hard ceiling on rows a List page or Stream may emit
    // grpc.ListPageSize = 1_000;                   // default unary List page size (clamped to MaxStreamRows)
    // grpc.PageTokenSecret = "…";                  // stable HMAC secret so page tokens survive restarts / a scaled fleet
    // grpc.EnableWrites = false;                   // global opt-in for Insert/Update/Delete; default false
    // grpc.Manifest = GrpcFieldNumberManifest.FromJson(File.ReadAllText("grpc-manifest.json"));
});

var app = builder.Build();

// Bearer identity is read off the HTTP/2 request, so the host's authentication
// middleware must run before the gRPC routes are reached.
app.UseAuthentication();

// Loads the model, then maps the dynamic Get/List/Stream service + reflection.
// Async because the gRPC method set is generated from the model at mapping time.
await app.MapBifrostGrpcAsync();
app.Run();
```

### `GrpcWireOptions`

| Option | Default | Meaning |
|--------|---------|---------|
| `Port` | `5090` | TCP port the dedicated HTTP/2 listener binds. A value outside `1..65535` is a startup error, and a bind failure aborts startup. |
| `BindAddress` | `IPAddress.Loopback` (`127.0.0.1`) | IP address the HTTP/2 listener binds. Loopback-only by default; set `IPAddress.Any` or a specific interface address to accept remote connections. |
| `MaxConcurrentConnections` | `100` | Maximum concurrent connections accepted on the gRPC listener. Enforced per listener at socket accept, before the TLS handshake or any HTTP/2 frame; connections past the cap are aborted. |
| `Endpoint` | `null` | Registered BifrostQL endpoint whose cached model and connection gRPC reads against. `null` selects the single registered endpoint; when multiple endpoints are registered, this option is required. |
| `RequireTls` | `false` | When `true`, the listener serves `TlsCertificatePath` over HTTPS and refuses cleartext h2c. A missing, unreadable, or wrongly passworded certificate aborts startup. Cleartext (h2c) is the default for local or in-proxy deployments; production should terminate TLS. |
| `TlsCertificatePath` | `null` | Path to the PKCS#12 (`.pfx`) certificate served when `RequireTls` is `true`. It must contain the private key. |
| `TlsCertificatePassword` | `null` | Password protecting `TlsCertificatePath`, or `null` for an unprotected file. A wrong password aborts startup. |
| `MaxStreamRows` | `10000` | Hard upper bound on rows a unary `List` page or a server-streaming `Stream` may emit. The read limit is clamped to this value, so a full-table stream is always bounded by configuration. Must be positive. |
| `ListPageSize` | `1000` | Page size a unary `List` returns when the request omits `page_size`. Clamped to `MaxStreamRows`. Must be positive. |
| `PageTokenSecret` | `null` | HMAC secret keying the opaque `next_page_token`. When set, page tokens survive restarts and resolve across a scaled fleet; when unset, a per-instance random key is generated (a startup warning is logged) and tokens live only for the process lifetime. The token carries position only and is never the authorization boundary. |
| `PageTokenTtl` | `15 min` | How long a page token stays valid before failing closed like a forged token. |
| `EnableWrites` | `false` | Global opt-in for the write RPCs (`Insert`, `Update`, `Delete`). Off by default. See [Write RPCs](#write-rpcs-opt-in). |
| `Manifest` | empty | The `GrpcFieldNumberManifest` pinning row field numbers. Empty allocates deterministic numbers from the live schema; a checked-in manifest keeps numbers stable across schema drift. See [Field-number lifecycle](#field-number-lifecycle). |

## RPC matrix

Per visible table `T` (using its `GraphQlName`), under service
`bifrostql.BifrostQuery`:

| RPC | Kind | Request | Response |
|-----|------|---------|----------|
| `GetT` | unary | `GetTRequest` (one `optional` field per key column) | `GetTResponse` (`row`) |
| `ListT` | unary | `ListTRequest` (`filter`, `order_by`, `page_size`, `page_token`) | `ListTResponse` (`rows`, `next_page_token`) |
| `StreamT` | server-streaming | `StreamTRequest` (same read fields) | stream of `TRow`; trailer `bifrost-truncated: true` when cut |
| `InsertT` † | unary | `InsertTRequest` (all columns, optional) | `InsertTResponse` (`affected_rows`, `returned_key`) |
| `UpdateT` † | unary | `UpdateTRequest` (required keys + optional SET columns) | `UpdateTResponse` (`affected_rows`, `returned_key` left empty) |
| `DeleteT` † | unary | `DeleteTRequest` (required keys only) | `DeleteTResponse` (`affected_rows`, `returned_key` left empty) |

† Present only when `EnableWrites` is `true` and the table carries
`grpc-write: enabled`. `InsertTResponse`, `UpdateTResponse`, and
`DeleteTResponse` share the two-field mutation response shape (`int64 affected_rows`,
`string returned_key`); `Update` and `Delete` leave `returned_key` empty.

## HTTP/2 and TLS

gRPC requires HTTP/2 for framing and trailers, so the adapter binds its own
HTTP/2-only listener instead of sharing your GraphQL HTTP port. The split holds
in both directions: gRPC routes answer only on `Port` (requests for them on any
other listener get HTTP 404), and `Port` serves only `bifrostql.BifrostQuery`
and reflection (`/graphql`, OData, S3, and other routes get HTTP 404 there).
Listener isolation checks the accepting socket's local port, never the `Host`
header. Your hosting URLs (`UseUrls`, `ASPNETCORE_URLS`, `--urls`) continue to
bind alongside it.

### Exposure

`BindAddress` defaults to `IPAddress.Loopback` (`127.0.0.1`), so the gRPC port
accepts connections only from the local host until you widen it explicitly. If
the server runs in a container or serves remote clients, set `grpc.BindAddress`
(for example to `IPAddress.Any` or a specific interface address) and pair that
widening with `RequireTls = true` or a TLS-terminating reverse proxy.
`MaxConcurrentConnections` (default `100`) caps concurrent sockets on this
listener at accept time without throttling your main HTTP port.

Cleartext HTTP/2 (h2c) is the default for local development or deployments where
a reverse proxy or service mesh terminates TLS in front of BifrostQL. Because
bearer credentials travel in request metadata, the adapter logs a startup
warning naming the port whenever `RequireTls` is `false`.

To terminate TLS at BifrostQL itself, set `RequireTls = true`, point
`TlsCertificatePath` at a PKCS#12 (`.pfx`) file containing the private key, and
set `TlsCertificatePassword` if the file is protected. The listener then serves
that certificate and stops answering h2c. A missing, unreadable, or wrongly
passworded certificate aborts startup; the port is never bound as cleartext
instead.

## Authentication

Each RPC resolves caller identity before building a read or write request, using
the shared [`IBifrostAuthContextFactory`](/BifrostQL/concepts/protocol-adapters/)
that OData, MCP, and S3 also use. Clients send a bearer token in the gRPC
`authorization` request metadata:

```
authorization: Bearer <token>
```

The adapter does not map claims itself. It delegates to the shared factory and
rejects any request that does not produce a mapped, non-empty identity:

- a missing or anonymous credential (empty user context);
- an unmapped issuer or a subject-less principal (factory throws);
- an oversized `authorization` header beyond the 8 KB cap (rejected before any
  parse).

All three return `UNAUTHENTICATED` with the fixed message
`The request could not be authenticated.` while the server logs the specific
failure. There is no "allow anonymous" switch; an unauthenticated call never
reaches the query or mutation executor.

## Discovering the schema with server reflection

The adapter serves server reflection (`grpc.reflection.v1alpha.ServerReflection`)
so clients learn message and service shapes from the running server without
local `.proto` files. Reflection runs through the same identity gate as data
RPCs, so an unauthenticated caller receives `UNAUTHENTICATED`. For authenticated
callers, this custom reflection service filters descriptors per caller using the
same read policy as queries: any table, RPC, or column the caller may not read
is omitted. A denied symbol returns `NotFound`, the same answer as an unknown
symbol.

List the services and describe the surface with
[grpcurl](https://github.com/fullstorydev/grpcurl):

```bash
# List services (plaintext h2c). Drop -plaintext when TLS is terminated at the server.
# The bearer credential is REQUIRED: reflection without one is UNAUTHENTICATED.
grpcurl -plaintext -H 'authorization: Bearer <token>' localhost:5090 list

# → bifrostql.BifrostQuery
#   grpc.reflection.v1alpha.ServerReflection

# List the RPCs on the query service
grpcurl -plaintext -H 'authorization: Bearer <token>' localhost:5090 list bifrostql.BifrostQuery

# Describe a message
grpcurl -plaintext -H 'authorization: Bearer <token>' localhost:5090 describe bifrostql.usersRow
```

All generated RPCs live under service `bifrostql.BifrostQuery` (package
`bifrostql`, service `BifrostQuery`), with one set of RPCs per visible table. RPC and
message names use each table's GraphQL name, which lowercases the first character: a
`Users` table is served as `Getusers`, `Listusers`, `Streamusers`, and `usersRow`.
These names don't follow proto's PascalCase style, and that is deliberate: they are part
of every RPC path and the keys of a checked-in field-number manifest, so they stay as
they are to keep existing clients working.

### Reading a row and a page

Proto3 JSON output (used by `grpcurl`) formats `snake_case` proto fields in
camelCase (`nextPageToken`) and quotes `int64` values as strings.

```bash
# Get one row by its full primary key (all key columns; composite keys included)
grpcurl -plaintext -H 'authorization: Bearer <token>' \
  -d '{"id": 42}' \
  localhost:5090 bifrostql.BifrostQuery/Getusers
```

Example response:

```json
{
  "row": {
    "id": 42,
    "name": "Sam",
    "age": 29,
    "active": true
  }
}
```

List a page with a JSON filter, an `order_by`, and a `page_size`:

```bash
grpcurl -plaintext -H 'authorization: Bearer <token>' \
  -d '{"filter": "{\"age\": {\"_gte\": 18}}", "order_by": "name asc", "page_size": 100}' \
  localhost:5090 bifrostql.BifrostQuery/Listusers
```

Example response when more rows remain:

```json
{
  "rows": [
    {
      "id": 42,
      "name": "Sam",
      "age": 29,
      "active": true
    }
  ],
  "nextPageToken": "MTAwfDE3MDAwMDAwMDA.a1b2c3..."
}
```

Pass `nextPageToken` back as `page_token` with the same `filter`, `order_by`,
and `page_size` to fetch the next page (changing any of those parameters
invalidates the token's MAC):

```bash
grpcurl -plaintext -H 'authorization: Bearer <token>' \
  -d '{"filter": "{\"age\": {\"_gte\": 18}}", "order_by": "name asc", "page_size": 100, "page_token": "MTAwfDE3MDAwMDAwMDA.a1b2c3..."}' \
  localhost:5090 bifrostql.BifrostQuery/Listusers
```

Stream matching rows with `-v` to inspect trailers. When the stream stops at
`page_size`, `MaxStreamRows`, or `max-query-rows` while more matching rows
exist, the server sends the `bifrost-truncated: true` response trailer:

```bash
grpcurl -v -plaintext -H 'authorization: Bearer <token>' \
  -d '{"filter": "{\"active\": {\"_eq\": true}}"}' \
  localhost:5090 bifrostql.BifrostQuery/Streamusers
```

When truncated, the verbose output ends with:

```text
Response trailers received:
bifrost-truncated: true
```

## Generating a client (no local protos)

Because the shape is discovered from the live database, there is no checked-in
`.proto` file to distribute. Two reflection-first workflows are supported:

1. **Reflection at call time (no codegen).** grpcurl, [Postman], [Kreya], and
   most gRPC GUIs speak reflection directly. Point them at the port with a
   bearer token and they build request forms from the live descriptors.

2. **Export descriptors, then compile a stub.** Have grpcurl write the visible
   descriptor set to a file via reflection, then feed that `FileDescriptorSet`
   straight to `protoc` (it accepts a descriptor set as input without `.proto`
   source):

   ```bash
   # Fetch the caller-visible descriptor set over reflection
   grpcurl -plaintext -H 'authorization: Bearer <token>' \
     -protoset-out bifrostql.protoset \
     localhost:5090 describe bifrostql.BifrostQuery

   # Generate a client stub from the descriptor set (example: Go)
   protoc --descriptor_set_in=bifrostql.protoset \
     --go_out=. --go-grpc_out=. \
     bifrostql.proto
   ```

Because reflection is filtered per caller, the exported descriptor set contains
only the tables and columns that credential may read. The data RPCs match that
shape: `Get`, `List`, and `Stream` select only the columns the caller may read,
so a column under `policy-read-deny` is omitted from each row instead of
refusing the whole read.

[Postman]: https://learning.postman.com/docs/sending-requests/grpc/grpc-request-interface/
[Kreya]: https://kreya.app/

## Type mapping (DbModel → proto3)

Each column's effective SQL type maps to a proto3 wire type. `decimal`,
`numeric`, and `money` map to a proto `string` holding canonical decimal text
(never a lossy `double`), and `bigint` stays `int64`.

| SQL type | proto3 type |
|----------|-------------|
| `int`, `smallint`, `tinyint`; PostgreSQL `integer` (`int4`), `int2`; MySQL `tinyint unsigned`, `smallint unsigned`, `mediumint unsigned` | `int32` (`int64` on SQLite, which stores every integer as 8 bytes) |
| `bigint`; PostgreSQL `int8`; MySQL `int unsigned`, `bit(2)`…`bit(63)` | `int64` |
| MySQL `bigint unsigned`, `bit(64)` | `uint64` |
| `decimal`, `numeric`, `money`, `smallmoney` | `string` (canonical decimal text) |
| `float`, `double`, `double precision` (`float8`) | `double` |
| `real`; PostgreSQL `float4` | `float` (`double` on SQLite, which stores `REAL` as 8 bytes) |
| `bit`; PostgreSQL and SQLite `boolean`; MySQL `tinyint(1)` / `bool`, `bit(1)` | `bool` |
| `datetime`, `datetime2`, `datetimeoffset`, `smalldatetime`, `date`; PostgreSQL `timestamp without time zone`, `timestamp with time zone` (`timestamptz`); `timestamp` on every engine but SQL Server | `google.protobuf.Timestamp` |
| `binary`, `varbinary`, `image`, `rowversion`, SQL Server `timestamp`; PostgreSQL `bytea` | `bytes` |
| anything else (PostgreSQL `uuid`, `text`, `json`/`jsonb`, `time`, `interval`, enums, arrays, …) | `string` |

Nullable columns are emitted with proto3 explicit presence (`optional`) so a
database `NULL` stays wire-distinguishable from a typed default (`0`, `""`,
`false`). Non-nullable columns use implicit presence.

## Field-number lifecycle

Field numbers come from the checked-in manifest, never from a column's ordinal
position in the current database read, so the wire contract survives column
reordering, addition, and removal. At startup the full model is reconciled
against the manifest once, and dynamic dispatch and identity-filtered reflection
share the result so they can never disagree on a number.

| Schema change | Field-number behavior |
|---------------|----------------------|
| Additive column | Gets the next free number; every existing number is preserved. |
| Column removal | Its number moves to `reserved` and its name to `reservedNames`; never reused. |
| Column rename | Treated as remove + add: old number is reserved and the renamed column gets a new number. |
| Incompatible type change on an existing number | Generation fails at startup (`GrpcSchemaException`). Reserve the old number and allocate a new one. |
| Column hidden by a profile | Absent from that caller's projected surface, while its number stays reserved. |
| No structural change | Numbers are byte-stable across builds regardless of DB column read order. |

An empty manifest (the default) allocates deterministic numbers sorted by field
name from the live schema on each startup. To freeze field numbers across schema
changes, generate a JSON manifest, check it into source control, and load it
into `GrpcWireOptions.Manifest`.

### Manifest format, export, and loading

`GrpcFieldNumberManifest` serializes to JSON with `manifestVersion` and a
`messages` map keyed by `{Table.GraphQlName}Row`:

```json
{
  "manifestVersion": 1,
  "messages": {
    "usersRow": {
      "fields": {
        "id": { "number": 1, "type": "int32" },
        "name": { "number": 2, "type": "string" },
        "email": { "number": 4, "type": "string" }
      },
      "reserved": [3],
      "reservedNames": ["phoneNumber"]
    }
  }
}
```

Generate or update the manifest file against the live model using
`IQueryIntentExecutor`, `GrpcSchemaVisibility.ProjectAll`, and
`GrpcFieldNumberManifest.Reconcile`:

```csharp
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Grpc;

var manifestPath = "grpc-manifest.json";
var existing = File.Exists(manifestPath)
    ? GrpcFieldNumberManifest.FromJson(await File.ReadAllTextAsync(manifestPath))
    : GrpcFieldNumberManifest.Empty();

var executor = app.Services.GetRequiredService<IQueryIntentExecutor>();
var model = await executor.GetModelAsync();
var reconciled = existing.Reconcile(GrpcSchemaVisibility.ProjectAll(model));
await File.WriteAllTextAsync(manifestPath, reconciled.ToJson());
```

Load the checked-in manifest at startup:

```csharp
builder.Services.AddBifrostGrpc(grpc =>
{
    grpc.Manifest = GrpcFieldNumberManifest.FromJson(File.ReadAllText("grpc-manifest.json"));
});
```

A table with no primary key fails generation at startup (`GrpcSchemaException`)
because `Get` requires a primary key to address a row. Add a primary key or
exclude the table from the endpoint model with `visibility: hidden` in
`BifrostQL:Metadata` (shown in [Write RPCs](#write-rpcs-opt-in)). See the
[gRPC Schema Contract ADR](/BifrostQL/concepts/grpc-schema-contract/) for full
compatibility rules.

## Read surface: filter, sort, and paging

`List` and `Stream` share one request shape and one compiler, so the same
request yields identical, identically ordered rows on both. Each read request
carries four fields:

| Field | Type | Meaning |
|-------|------|---------|
| `filter` | `string` | A JSON predicate (see below). Omitted or empty means no filter. |
| `order_by` | `string` | Comma-separated `<field> [asc\|desc]` clauses; direction defaults to `asc`. |
| `page_size` | `int32` | Rows per page. `0` or negative means the endpoint default; a positive value is clamped to the maximum. |
| `page_token` | `string` | Opaque continuation token from a previous page's `next_page_token`. |

`List` returns a `next_page_token` only when more rows exist. A page that ends
at the last row carries none, so a client never makes an extra round trip for an
empty final page. The endpoint's `max-query-rows` ceiling can narrow a page
below `page_size`: the page is then at most one row below the ceiling, the token
still appears while rows remain, and following every token returns all matching
rows.

`Stream` has no continuation. It emits at most one page, and when matching rows
remain past that page it ends with the response trailer
`bifrost-truncated: true`. A stream that returned all matching rows carries no
such trailer, so check for it before treating a stream as complete.

### Filter JSON

The `filter` is a JSON object matching the GraphQL/OData filter shape. Every
literal binds as a SQL parameter (never interpolated), and field and operator
names are validated against the caller's readable columns and the operator set
below. An unknown or unreadable field returns `INVALID_ARGUMENT` with the same
message for both (`Invalid request field '<name>': Unknown or unreadable field.`),
plus a `google.rpc.BadRequest` field violation for `<name>` whose description is
`Unknown or unreadable field.`.

```json
{ "and": [
  { "age":  { "_gte": 18 } },
  { "name": { "_contains": "sam" } },
  { "status": { "_in": ["active", "trial"] } }
] }
```

Supported operators:

| Operator | Meaning | Notes |
|----------|---------|-------|
| `_eq`, `_neq` | equal / not equal | |
| `_lt`, `_lte`, `_gt`, `_gte` | ordered comparisons | |
| `_contains` | substring match | string columns only |
| `_in` | value in list | 1..200 values |
| `_between` | inclusive range | exactly 2 values |
| `_null` | is / is not null | boolean argument |
| `and`, `or` | boolean combiners | arrays of filter nodes |

The compiled filter is AND-composed downstream with the pipeline's tenant,
soft-delete, and policy filters; it can neither replace nor bypass them.

### Sorting and deterministic paging

`order_by` is a comma-separated list, e.g. `"name asc, created desc"`. The
compiler appends the table's full primary key ascending as a tiebreak so a page
boundary never splits rows that compare equal on the requested keys. Composite
keys are emitted in full, never reduced to a first column.

### Limits

Request bounds are checked before parsing or execution; an over-cap request
fails closed with `INVALID_ARGUMENT` rather than recursing or allocating without
bound.

| Limit | Value |
|-------|-------|
| Filter nesting depth (`and`/`or` tree) | 32 |
| Filter predicates + combiners, total | 500 |
| `_in` / `_between` list size | 200 |
| Caller-supplied sort keys | 32 |
| Page-token length the adapter will decode | 4096 chars |
| Default page size | `ListPageSize` (1000) |
| Maximum page size / stream rows | `MaxStreamRows` (10000) |

## Write RPCs (opt-in)

Writes are off by default. Exposing `Insert`, `Update`, and `Delete` requires
both gates:

1. **Global switch:** set `GrpcWireOptions.EnableWrites = true`. Enabling it
   logs a startup warning.
2. **Per-table allow-list:** add `grpc-write: enabled` to the table in
   `BifrostQL:Metadata`.

A table failing either gate generates no mutation RPCs in dispatch or
reflection, so calling `Insert`, `Update`, or `Delete` on a non-writable table
returns `UNIMPLEMENTED` (`Method is unimplemented.`), identical to an unknown
method. When `EnableWrites` is `false`, no write request is ever built.

In versions after NuGet `0.4.1326`, the opt-in is read on each call from the endpoint's
metadata and from the caller's [profile](/BifrostQL/guides/profiles/), and both must have it. A profile with
`dbo.orders { grpc-write: disabled }` closes the three methods to its callers, in
dispatch and in reflection. A profile cannot open writes the endpoint's metadata
does not.

Configure the per-table opt-in (and hide any primary-key-less table that should
not be exposed on the endpoint) under `BifrostQL:Metadata` in `appsettings.json`:

```json
{
  "BifrostQL": {
    "Metadata": [
      "dbo.orders { grpc-write: enabled }",
      "dbo.legacy_log { visibility: hidden }"
    ]
  }
}
```

Writes execute through `TableMutationPipeline` under the caller's identity, so
tenant scoping, audit actor stamping, soft-delete, field encryption on write,
CDC and history hooks, validation, and optimistic concurrency all apply. The
adapter supplies only the positional primary key (all key columns for composite
keys) plus the caller's identity and builds no predicate of its own. An
out-of-tenant key matches zero rows and returns `affected_rows: 0`, the same
answer as a missing row. `Delete` sends a delete request and lets the pipeline
apply hard or soft delete based on table metadata.

Each write response carries `affected_rows` (`int64`, the pipeline's affected
row count) and, for `Insert`, `returned_key` (`string`, the generated identity).
In `grpcurl` JSON output these appear as `affectedRows` (formatted as a string
because it is `int64`) and `returnedKey`:

```bash
# Insert a row (decimal/money columns take canonical decimal text)
grpcurl -plaintext -H 'authorization: Bearer <token>' \
  -d '{"customer_id": 42, "status": "open", "total": "49.95"}' \
  localhost:5090 bifrostql.BifrostQuery/Insertorders
# → { "affectedRows": "1", "returnedKey": "101" }

# Update one or more non-key columns by full primary key
grpcurl -plaintext -H 'authorization: Bearer <token>' \
  -d '{"id": 101, "status": "shipped"}' \
  localhost:5090 bifrostql.BifrostQuery/Updateorders
# → { "affectedRows": "1" }

# Delete by full primary key
grpcurl -plaintext -H 'authorization: Bearer <token>' \
  -d '{"id": 101}' \
  localhost:5090 bifrostql.BifrostQuery/Deleteorders
# → { "affectedRows": "1" }
```

### Retrying a write with an operation id

On a table that opts in to [operation ids](/BifrostQL/guides/mutations/#operation-ids), send the
id as `idempotency-key` request metadata (the HTTP `Idempotency-Key` header under gRPC's
lowercase key rule). A retry of the same write with the same id returns the recorded response and
writes nothing; the same id on a different write answers `ALREADY_EXISTS`. Sending the key twice on
one call is `INVALID_ARGUMENT`, and so is a blank id or one longer than 200 characters.

```bash
grpcurl -plaintext -H 'authorization: Bearer <token>' \
  -H 'idempotency-key: 7b0c1f0e-checkout-1' \
  -d '{"customer_id": 42, "status": "open", "total": "49.95"}' \
  localhost:5090 bifrostql.BifrostQuery/Insertorders
```

The record belongs to the gRPC write, so the same id sent first through GraphQL answers
`ALREADY_EXISTS` here. Metadata on a table without `operation-id` is ignored.

## Status-code matrix

All RPC handlers map faults through `GrpcStatusMapper`, so the same underlying
condition produces the same gRPC status on every RPC.

| Condition | gRPC status | Detail |
|-----------|-------------|--------|
| Missing, anonymous, unmapped, or oversized credential | `UNAUTHENTICATED` | Fixed message: `The request could not be authenticated.` Checked before method resolution, so an anonymous call to a non-existent method answers the same as one to a real table. |
| Malformed request (including invalid protobuf framing), bad operator, over-cap filter/sort/page token, bad key value | `INVALID_ARGUMENT` | Curated request message with no internal diagnostics. Faults carrying field violations also attach `google.rpc.BadRequest` in the `grpc-status-details-bin` trailer; other request faults omit that trailer. An over-cap `page_size` is clamped rather than rejected. |
| `Get`, `List`, or `Stream` on a table the caller may not read | `UNIMPLEMENTED` | `Method is unimplemented.`, identical to a table with no method, refused before decoding the request. |
| `Get` on a missing or authorization-denied row | `NOT_FOUND` | `No row matches the supplied key.`, byte-identical for both cases. |
| Authorization denial on `List`, `Stream`, or writes (missing tenant context, policy write deny) | `UNIMPLEMENTED` | `Method is unimplemented.`, the same answer as a table the caller cannot see. Table and tenant details never reach the wire. |
| Write refused by `policy-self-deny` or `policy-write-scope` | `PERMISSION_DENIED` | `The caller may not change these fields on their own row.` or `The write is outside the caller's write scope.`, the same fixed text GraphQL returns. They are judged only on a row inside the scope the write already runs under (tenant, row policy, soft delete), so a row outside it is a zero-row write, not a refusal. |
| Write conflict (unique-key collision or concurrent operation in flight) | `ABORTED` | `The write conflicts with the current state of the row; reload and retry.` Reload and retry. |
| `Update` that sets no non-key column | `INVALID_ARGUMENT` | `An update must set at least one non-key column.` |
| Write to an `operation-id: required` table without `idempotency-key` metadata ([operation ids](#retrying-a-write-with-an-operation-id)) | `FAILED_PRECONDITION` | `OPERATION_ID_REQUIRED: this write requires an operation id.` `OPERATION_ID_ANONYMOUS` (an id from a caller without a user id) maps the same way, and `OPERATION_ID_REUSED` maps to `ALREADY_EXISTS`, each with a fixed `<code>: ...` message. |
| A blank or over-long `idempotency-key`, or a value the column cannot hold (`INVALID_VALUE`) | `INVALID_ARGUMENT` | `A value in the request is not valid.` Earlier releases answered `INTERNAL`. |
| `idempotency-key` metadata sent more than once | `INVALID_ARGUMENT` | `The idempotency-key metadata must carry exactly one value.` |
| Client cancel | `CANCELLED` | `The call was cancelled.` |
| Client deadline elapsed | `DEADLINE_EXCEEDED` | `The deadline was exceeded.` |
| Read overtaken by a [schema reload](/BifrostQL/concepts/schema-generation/) (`SCHEMA_RELOADED`) | `UNAVAILABLE` | `The schema was reloaded while this request ran; send the request again.` Nothing ran; retry the call. `UNAVAILABLE` is the status gRPC retry policies retry; `ABORTED` stays reserved for write conflicts. |
| Database statement timeout (`STATEMENT_TIMEOUT`) | `DEADLINE_EXCEEDED` | `The database cancelled the statement at its time limit.` The transaction rolls back and the caller may retry. |
| Internal or unhandled `BifrostExecutionError` fault | `INTERNAL` | `The gRPC request could not be completed.` Full detail is logged server-side only. |

## Security

The gRPC adapter runs every call through `IQueryIntentExecutor` and
`IMutationIntentExecutor` — it has no direct access to `SqlExecutionManager`, a
`DbConnection`, or SQL text — so tenant isolation, soft-delete, policy guards,
and mutation hooks apply by construction:

- **Identity gate:** see [Authentication](#authentication) for fail-closed
  bearer projection and the 8 KB header cap.
- **Filtered introspection:** see
  [Discovering the schema with server reflection](#discovering-the-schema-with-server-reflection)
  for per-caller descriptor filtering.
- **Request bounds:** see [Limits](#limits) for filter, sort, cursor, and row
  caps, and [Exposure](#exposure) for the loopback default and connection cap.
- **Sanitized responses:** see [Status-code matrix](#status-code-matrix) for
  fixed status messages that avoid distinguishing denied tables, columns, or
  rows from missing ones.

## Troubleshooting

- **Connection refused from a container or remote host:** `BindAddress` defaults
  to `IPAddress.Loopback` (`127.0.0.1`). Set `grpc.BindAddress` explicitly (for
  example `IPAddress.Any`) and enable TLS or place a TLS-terminating proxy in
  front of it.
- **`UNAUTHENTICATED` (`The request could not be authenticated.`) on `list` or
  any RPC:** Register an authentication scheme (`AddAuthentication().AddJwtBearer(...)`,
  or a [`JwtSettings:Bearer`](/BifrostQL/guides/authentication/#from-configuration-jwtsettingsbearer) section),
  call `app.UseAuthentication()` before `await app.MapBifrostGrpcAsync()`, send
  `authorization: Bearer <token>`, and confirm the token's issuer is mapped so
  `IBifrostAuthContextFactory` produces a non-empty user context.
- **`UNIMPLEMENTED` (`Method is unimplemented.`) for a table that exists:**
  Check whether the caller's read policy denies the table or `visibility: hidden`
  excludes it. For `Insert`, `Update`, or `Delete`, verify both
  `grpc.EnableWrites = true` and `grpc-write: enabled` on the table.
- **Startup fails with `GrpcSchemaException` naming a table with no primary
  key:** Every exposed table must have a primary key so `Get` can address rows.
  Add a primary key to the table or hide it with `visibility: hidden` in
  `BifrostQL:Metadata`.

## Non-goals

The gRPC endpoint omits:

- **gRPC-Web.** Browser-facing gRPC-Web framing is not served.
- **Client-streaming and bidirectional streaming.** The only streaming RPC is
  server-streaming `Stream{Table}`.
- **Arbitrary SQL.** Only the bounded `filter`, `order_by`, and paging surface
  is accepted; there is no raw-query RPC.
- **Cross-RPC transactions.** Each RPC is its own unit of work; multiple RPCs
  cannot share one transaction.

## See also

- [Protocol Adapters](/BifrostQL/concepts/protocol-adapters/)
- [gRPC Schema Contract](/BifrostQL/concepts/grpc-schema-contract/)
- [Authentication](/BifrostQL/guides/authentication/)
- [Mutations](/BifrostQL/guides/mutations/)
- [Host Options Reference](/BifrostQL/reference/host-options/)
