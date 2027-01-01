---
title: "gRPC Schema Contract and Field-Number Manifest"
description: "How BifrostQL derives a gRPC contract from a live database and keeps protobuf field numbers stable across column adds, drops, and renames with a manifest."
---

:::note[Status]
Implemented. The gRPC front door ships in `BifrostQL.Server` with `Get`, `List`, and `Stream` reads, identity-filtered server reflection, and opt-in `Insert`, `Update`, and `Delete` writes. For hosting, authentication, TLS, and `grpcurl` examples, see [gRPC Endpoint over Your Database](/BifrostQL/guides/grpc/).
:::

BifrostQL derives its gRPC service and message definitions at runtime from the live database schema (`IDbModel`) and pins `{Table}Row` protobuf field numbers through a JSON manifest (`GrpcFieldNumberManifest`). Because protobuf identifies wire fields by number rather than name, decoupling field numbers from column ordinal position lets clients survive column additions, removals, and renames without compiled `.proto` stubs.

## How the descriptor is built

BifrostQL reads the database metadata at startup into a cached `IDbModel` (see [Schema Generation](/BifrostQL/concepts/schema-generation/)). When a host enables the gRPC adapter with `AddBifrostGrpc` and `await app.MapBifrostGrpcAsync()`:

1. `GrpcContractProvider` loads the endpoint's `IDbModel` through `IQueryIntentExecutor.GetModelAsync`.
2. It reconciles `GrpcWireOptions.Manifest` once against the full model (`GrpcSchemaVisibility.ProjectAll`) so dynamic RPC dispatch and per-caller server reflection agree on every field number.
3. `GrpcSchemaGenerator` builds an intermediate `GrpcContract`, which renders to both `.proto` text (`GrpcProtoTextWriter`) and a binary `FileDescriptorSet` (`GrpcDescriptorSetWriter`).
4. `BifrostGrpcServiceMethodProvider` registers each RPC dynamically on `Grpc.AspNetCore`'s `IServiceMethodProvider<TService>` seam using raw `byte[]` marshallers and a contract-driven protobuf codec (`GrpcMessageCodec`), with no compiled `.proto` stubs.
5. `GrpcReflectionService` serves per-caller descriptors projected through `SchemaReadVisibility.Project` against the shared reconciled manifest, omitting tables and columns the caller may not read while keeping the remaining field numbers unchanged.

All data execution still crosses `IQueryIntentExecutor`, `IMutationIntentExecutor`, and `IBifrostAuthContextFactory` (see [Protocol Adapters](/BifrostQL/concepts/protocol-adapters/)).

The gRPC listener defaults in `GrpcWireOptions` are:

- **Port:** `5090`, bound to `IPAddress.Loopback` (`127.0.0.1`)
- **Transport:** cleartext HTTP/2 (`RequireTls = false`); set `RequireTls = true` with a PKCS#12 `.pfx` certificate in `TlsCertificatePath` to require TLS
- **Admission cap:** `MaxConcurrentConnections = 100`
- **Read bounds:** `ListPageSize = 1000`, `MaxStreamRows = 10000`, `PageTokenTtl = 15 minutes`
- **Writes:** `EnableWrites = false` (off by default)
- **Manifest:** `GrpcFieldNumberManifest.Empty()`

See [Host Options Reference](/BifrostQL/reference/host-options/) for the full `GrpcWireOptions` table.

## Generated service and message contract

All generated RPCs live under package `bifrostql` and service `BifrostQuery`. Names derive from each table's and column's deduplicated `GraphQlName` (`ColumnDto.DeduplicateGraphQlNames`), ordered by `GraphQlName` rather than database read order.

| Element | Name | Numbering source |
|---------|------|------------------|
| Row message | `{Table}Row` | `GrpcFieldNumberManifest` (sorted by field number) |
| Read-one RPC | `Get{Table}` (`Get{Table}Request` → `Get{Table}Response`) | Key columns in Row manifest order, each `optional`, numbered locally `1..n`; response field `1` is `row` |
| Read-page RPC | `List{Table}` (`List{Table}Request` → `List{Table}Response`) | Fixed request fields `1..4`; response fields `rows = 1`, `next_page_token = 2` |
| Read-stream RPC | `Stream{Table}` (`Stream{Table}Request` → `stream {Table}Row`) | Fixed request fields `1..4`; streams `{Table}Row` messages |
| Insert RPC (opt-in) | `Insert{Table}` (`Insert{Table}Request` → `Insert{Table}Response`) | All visible columns in Row manifest order, all `optional`, numbered locally `1..n` |
| Update RPC (opt-in) | `Update{Table}` (`Update{Table}Request` → `Update{Table}Response`) | Required key columns then non-key columns in Row manifest order, all `optional`, numbered locally `1..n` |
| Delete RPC (opt-in) | `Delete{Table}` (`Delete{Table}Request` → `Delete{Table}Response`) | Required key columns in Row manifest order, each `optional`, numbered locally `1..n` |

The manifest pins `{Table}Row` columns only. Request and response wrapper messages use local `1..n` numbering, with key and column fields ordered by their `{Table}Row` manifest number.

Write RPCs (`Insert`, `Update`, `Delete`) are generated only when both `GrpcWireOptions.EnableWrites` is `true` and the table carries `grpc-write: enabled` metadata. In versions after NuGet `0.4.1326`, a caller whose profile gives the table another `grpc-write` value is described none of them, and calling one answers `UNIMPLEMENTED`. Every mutation response carries `int64 affected_rows = 1` and `string returned_key = 2` (populated on insert when the database generates a key).

### Primary-key addressing

A row is identified by every primary-key column (`Table.KeyColumns`), in Row manifest order. Single-column, composite, and `bigint` keys use the same message shape. `Get`, `Update`, and `Delete` requests include one field per key column. Each key field is declared `optional` (explicit presence), so a key of `0` or `""` reaches the wire: under implicit presence a generated client never writes a default value, and the server would read the key as missing. The server still requires every key field; omitting one fails with `INVALID_ARGUMENT` (`Required primary-key field is missing.`).

A table with no primary key cannot generate a `Get` RPC and aborts startup with `GrpcSchemaException`:

```text
gRPC schema generation failed: table 'auditLog' (dbo.AuditLog) has no primary key, so a Get RPC cannot identify a row. Define a primary key on the table or hide it from the gRPC surface.
```

### Sample generated `.proto`

Message, RPC, and field names use each table's and column's GraphQL name, which lowercases the first character. For a `Users` table with columns `Id` (`int`, primary key, `NOT NULL`), `Name` (`nvarchar`, `NOT NULL`), and `Email` (`nvarchar`, `NULL`), pinned by the manifest in [Field-number manifest](#field-number-manifest) with writes disabled, `GrpcProtoTextWriter` emits:

```protobuf
syntax = "proto3";

package bifrostql;

message GetusersRequest {
  optional int32 id = 1;
}

message GetusersResponse {
  usersRow row = 1;
}

message ListusersRequest {
  string filter = 1;
  string order_by = 2;
  int32 page_size = 3;
  string page_token = 4;
}

message ListusersResponse {
  repeated usersRow rows = 1;
  string next_page_token = 2;
}

message StreamusersRequest {
  string filter = 1;
  string order_by = 2;
  int32 page_size = 3;
  string page_token = 4;
}

message usersRow {
  int32 id = 1;
  string name = 2;
  optional string email = 4;
}

service BifrostQuery {
  rpc Getusers (GetusersRequest) returns (GetusersResponse);
  rpc Listusers (ListusersRequest) returns (ListusersResponse);
  rpc Streamusers (StreamusersRequest) returns (stream usersRow);
}
```

When any column maps to `google.protobuf.Timestamp`, the output adds `import "google/protobuf/timestamp.proto";` and `GrpcDescriptorSetWriter` bundles the well-known `google/protobuf/timestamp.proto` file descriptor ahead of `bifrostql.proto`.

## Pagination and streaming contract

`List{Table}` and `Stream{Table}` share the same four request fields (`GrpcReadRequestCompiler`):

| Field | Number | Type | Behavior |
|-------|--------|------|----------|
| `filter` | `1` | `string` | JSON filter predicate validated against caller-visible columns; parameters bind as SQL parameters. |
| `order_by` | `2` | `string` | Comma-separated `<field> [asc\|desc]` clauses. The table's full primary key is appended ascending as a tiebreak. |
| `page_size` | `3` | `int32` | `0` or negative uses `ListPageSize`; positive values clamp to `MaxStreamRows` and the endpoint's `max-query-rows`. |
| `page_token` | `4` | `string` | Opaque continuation cursor from a previous `List` response (max `4096` characters). |

`List{Table}` probes one row past the page window and populates `next_page_token` only when additional rows exist. The token encodes `base64url(offset|issuedAtUnix).base64url(mac)`, signed with HMAC-SHA256 using `GrpcWireOptions.PageTokenSecret` (or a per-instance random key if unset). The MAC binds the table name, filter and sort hash, page size, and caller identity fingerprint. Any malformed, expired (past `PageTokenTtl`), tampered, or cross-context token fails with `INVALID_ARGUMENT` (`The page token provided is not valid.`). The token carries position only; every page re-executes through `IQueryIntentExecutor` under the caller's live identity.

`Stream{Table}` emits up to one bounded page of `{Table}Row` messages with no continuation token. If more matching rows remain past the page or ceiling, the server adds response trailer `bifrost-truncated: true`.

## Type mapping and presence

`GrpcProtoTypeMapper` maps each column's `EffectiveDataType` to its proto3 wire type and records that proto type token in the manifest:

| Effective SQL type | proto3 type |
|--------------------|-------------|
| `int`, `smallint`, `tinyint`; PostgreSQL `integer` (`int4`), `int2`; MySQL `tinyint unsigned`, `smallint unsigned`, `mediumint unsigned` | `int32` (`int64` on SQLite, which stores every integer as 8 bytes) |
| `bigint`; PostgreSQL `int8`; MySQL `int unsigned`, `bit(2)`…`bit(63)` | `int64` |
| MySQL `bigint unsigned`, `bit(64)` | `uint64` |
| `decimal`, `numeric`, `money`, `smallmoney` | `string` (canonical decimal text) |
| `float`, `double`, `double precision` (`float8`) | `double` |
| `real`; PostgreSQL `float4` | `float` (`double` on SQLite, which stores `REAL` as 8 bytes) |
| `bit`; PostgreSQL and SQLite `boolean`; MySQL `tinyint(1)` / `bool`, `bit(1)` | `bool` |
| `datetime`, `datetime2`, `datetimeoffset`, `smalldatetime`, `date`; PostgreSQL `timestamp without time zone`, `timestamp with time zone` (`timestamptz`); `timestamp` on every engine but SQL Server | `google.protobuf.Timestamp` |
| `binary`, `varbinary`, `image`, `rowversion`, SQL Server `timestamp`; PostgreSQL `bytea` | `bytes` |
| Any other type (`varchar`, `nvarchar`, `uniqueidentifier`, `time`; PostgreSQL `uuid`, `text`, `json`/`jsonb`, `time`, `interval`, enums, arrays, etc.) | `string` |

**Exact numerics.** `decimal`, `numeric`, `money`, and `smallmoney` map to `string` carrying canonical decimal text rather than `double`, preserving exact scale on monetary and high-precision values. `bigint` stays `int64`, which is exact on the protobuf wire.

**PostgreSQL date/time.** A `timestamptz` is carried as its instant. A `timestamp` (without time zone) or `date` has no zone, so it is carried as the UTC instant of its wall-clock value: `2024-03-10 02:30` arrives as `2024-03-10T02:30:00Z`, and a write takes the same reading. A `google.protobuf.Timestamp` holds 0001-01-01 to 9999-12-31 only, so a row holding `infinity`, `-infinity` or a BC date cannot be read over gRPC.

**proto3 presence.** Nullable columns use proto3 explicit presence (`optional`, emitted with `Proto3Optional` and a synthetic `oneof` in the `FileDescriptorSet`), so a SQL `NULL` is distinguishable on the wire from a typed default (`0`, `""`, `false`). Non-nullable columns use implicit presence in `{Table}Row`. Request fields that address or write a column (key fields on `Get`/`Update`/`Delete`, every field on `Insert`/`Update`) always use explicit presence.

## Field-number manifest

`GrpcWireOptions.Manifest` is optional and defaults to `GrpcFieldNumberManifest.Empty()`. With an empty manifest, `Reconcile` allocates numbers starting at `1` in ordinal alphabetical order of each column's `GraphQlName`. That order does not depend on how the database returns columns, but adding or renaming a column whose name sorts before existing columns shifts later numbers on the next restart.

To keep wire field numbers stable across schema changes, check in a JSON manifest and load it into `GrpcWireOptions.Manifest`. JSON diffs cleanly in code review and tools parse it without a custom parser.

### Manifest JSON schema

`GrpcFieldNumberManifest` contains two top-level properties: `manifestVersion` (default `1`) and `messages` (keyed by `{Table}Row`). Each field entry records both its wire `number` and its proto `type` token:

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

### Creating, loading, and updating a manifest

Generate the initial manifest—or reconcile an existing one after a schema migration—using `GrpcFieldNumberManifest.Reconcile` and `GrpcSchemaVisibility.ProjectAll`. `Reconcile` is pure and returns a new manifest without mutating its input:

```csharp
using BifrostQL.Server.Grpc;

var visible = GrpcSchemaVisibility.ProjectAll(model);
var existing = File.Exists("grpc-field-manifest.json")
    ? GrpcFieldNumberManifest.FromJson(File.ReadAllText("grpc-field-manifest.json"))
    : GrpcFieldNumberManifest.Empty();

var reconciled = existing.Reconcile(visible);
File.WriteAllText("grpc-field-manifest.json", reconciled.ToJson());
```

To export the descriptors one caller may see without going through reflection, pass the same manifest to `GrpcSchemaGenerator.Generate(model, manifest, userContext)`. In versions after NuGet `0.4.1326` it numbers the whole model, as the server does, and returns the caller's part, so a field has the same number there as on the server. Its `Manifest` names only what that caller may see (a withheld column's number is reserved without a name), so do not load it into the server.

Pass the checked-in file to `AddBifrostGrpc` at host startup:

```csharp
builder.Services.AddBifrostGrpc(grpc =>
{
    grpc.Manifest = GrpcFieldNumberManifest.FromJson(
        File.ReadAllText("grpc-field-manifest.json"));
});
```

## Schema-drift rules

`GrpcFieldNumberManifest.Reconcile` enforces how schema changes affect `{Table}Row` field numbers:

| Schema change | Field-number behavior |
|---------------|----------------------|
| **Added column** | Assigned `max(used ∪ reserved) + 1` in ordinal alphabetical order of `GraphQlName`; every existing number is preserved unchanged. |
| **Removed column** | Removed from `fields`; its number moves to `reserved` and its name moves to `reservedNames`. `Reconcile` never reuses a reserved number. |
| **Renamed column** | Treated as remove + add: the old number and name move to `reserved` / `reservedNames`, and the renamed column receives a new number. |
| **Incompatible type change** (a manifest field pinned to one proto type token now maps to a different token) | Reconciliation fails with `GrpcSchemaException`. Resolve the break explicitly by moving the old number to `reserved` and allocating a new number. |
| **New or removed table** | A new table adds a `{Table}Row` entry under `messages`. A table absent from the current visible set keeps its existing `messages` entry untouched so it retains its numbers if it returns. |
| **Column hidden by read policy** | Omitted from that caller's reflected descriptor (`SchemaReadVisibility.Project`), while the startup full-model manifest keeps its number pinned so no other column reuses it. |
| **No structural change** | Numbers are identical across builds regardless of database column read order. |

When an existing field changes to an incompatible proto type, `Reconcile` throws `GrpcSchemaException` with this diagnostic:

```text
gRPC schema generation failed: field 'usersRow.id' is mapped to proto type 'string' but the manifest pins it to 'int32' at number 1. A field number's wire type cannot change. Reserve number 1 and allocate a new number for the changed column.
```

To accept the change, move the number to the message's `reserved` list, delete the field's entry from `fields`, and reconcile again: the column gets a new number. Commit the manifest and regenerate clients.

## Design history

<details>
<summary>Original ADR context, options considered, and evolution from the seed generator</summary>

### Why `GrpcSchemaGenerator` replaced positional numbering

`src/BifrostQL.Core/Schema/ProtoSchemaGenerator.cs` already existed in the tree to emit standalone `proto3` text (including a `BifrostMessage` `oneof` envelope) for TypeScript codegen via `@bifrostql/codegen` (see [Protobuf over WebSocket Transport](/BifrostQL/guides/binary-transport/)). That generator assigns field numbers positionally:

```csharp
var fieldNumber = 1;
foreach (var column in table.Columns) {
    // ...
    sb.AppendLine($"  {optional}{protoType} {column.GraphQlName} = {fieldNumber};");
    fieldNumber++;
}
```

Positional numbering ties every field's wire identity to its ordinal position in the current schema read: inserting or dropping a column shifts every subsequent field number. `ProtoSchemaGenerator` remains in `BifrostQL.Core` for that standalone `.proto` text output (and also maps `decimal` to `string`), while the gRPC adapter uses `GrpcSchemaGenerator` in `BifrostQL.Server.Grpc` backed by `GrpcFieldNumberManifest`.

### Options considered

- **Option A — Dynamic descriptor generation from `IDbModel` (adopted).** Build the `FileDescriptorSet` at runtime from the cached `IDbModel` and serve it via server reflection, pinning wire numbers in a JSON manifest. No build-time codegen step is needed, the descriptor stays aligned with the live schema, and per-caller projections omit denied columns while preserving field numbers. Standard gRPC codegen clients fetch descriptors via reflection rather than compiling a checked-in `.proto`.
- **Option B — Build-time snapshot `.proto` generation (rejected).** Emitting compiled `.proto` stubs at BifrostQL build time does not match runtime database introspection: every deployment has its own database schema, any table alteration causes drift until stubs are regenerated and re-shipped, and a manifest is still required to keep numbers stable across regenerations.

### Differences between the initial ADR and the shipped adapter

- **Runtime hosting:** The initial ADR predated the server implementation and assumed avoiding `Grpc.AspNetCore`. The shipped adapter in `BifrostQL.Server` uses `Grpc.AspNetCore` (`IServiceMethodProvider<BifrostDynamicGrpcService>`) and `Grpc.AspNetCore.Server.Reflection` types for HTTP/2 hosting and reflection while keeping execution on `IQueryIntentExecutor`, `IMutationIntentExecutor`, and `IBifrostAuthContextFactory` with no `HttpContext` in the core seam.
- **Manifest scope and envelope:** The shipped `GrpcFieldNumberManifest` tracks `{Table}Row` messages only, with `{ "number", "type" }` field entries and no `BifrostMessage` envelope block. `GrpcWireOptions.Manifest` defaults to an empty manifest rather than requiring one at startup.
- **RPC surface:** In addition to `Get{Table}`, the shipped contract includes `List{Table}`, server-streaming `Stream{Table}`, and opt-in `Insert{Table}`, `Update{Table}`, and `Delete{Table}` RPCs.
- **Remaining non-goals:** gRPC-Web framing, client-streaming and bidirectional streaming RPCs, and BifrostQL-shipped generated client SDKs remain out of scope.

</details>

## Related

- [gRPC Endpoint over Your Database](/BifrostQL/guides/grpc/): hosting, TLS, bearer auth, reflection, `grpcurl`, and opt-in writes.
- [Protocol Adapters](/BifrostQL/concepts/protocol-adapters/): the shared intent-executor and fail-closed identity architecture.
- [Schema Generation](/BifrostQL/concepts/schema-generation/): how `IDbModel` is built and cached from database metadata.
- [Request Profiles](/BifrostQL/guides/profiles/): per-profile schema overlays.
- [Host Options Reference](/BifrostQL/reference/host-options/): `GrpcWireOptions` defaults and registration methods.
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/): `grpc-write` and policy metadata keys.
