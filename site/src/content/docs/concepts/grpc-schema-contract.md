---
title: "gRPC Schema Contract and Field-Number Manifest"
description: "How BifrostQL numbers gRPC fields from your database and reads a checked-in grpc-manifest.json file to keep them stable across schema changes."
---

Suppose a teammate adds `channel` to `dbo.orders`, and last month's gRPC client can't read an order. Protobuf (Protocol Buffers, gRPC's wire format) identifies fields by number, so shifted numbers break old clients. BifrostQL numbers columns at startup, and a checked-in `grpc-manifest.json` keeps them still; the server reads it and never writes it. See [gRPC Endpoint over Your Database](/BifrostQL/guides/grpc/) for setup, TLS, auth, and `grpcurl`.

## Pinning field numbers

These examples use `dbo.orders` from the [shop database](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/quickstart/db/shop.sql), where orders belong to `west` or `east`. The caller signs in as `west` using the [gRPC guide](/BifrostQL/guides/grpc/) token, so `west` sees only its own orders.

Wire `Program.cs` to read `grpc-manifest.json` and update it when you pass `grpc-manifest`:

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server;
using BifrostQL.Server.Grpc;
using BifrostQL.SqlServer;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);

// The saved field numbers. Commit this file with your code.
var manifestFile = Path.Combine(builder.Environment.ContentRootPath, "grpc-manifest.json");
var manifest = File.Exists(manifestFile)
    ? GrpcFieldNumberManifest.FromJson(await File.ReadAllTextAsync(manifestFile))
    : GrpcFieldNumberManifest.Empty();

builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration));
builder.Services.AddBifrostGrpc(grpc =>
{
    grpc.Port = builder.Configuration.GetValue("Grpc:Port", 5090);
    grpc.Manifest = manifest;
});

var app = builder.Build();
app.UseBifrostQL();

// dotnet run -- grpc-manifest: bring the file up to date with the tables, then stop.
if (args.Contains("grpc-manifest"))
{
    var tables = app.Services.GetRequiredService<IQueryIntentExecutor>();
    var model = await tables.GetModelAsync(null, new Dictionary<string, object?>());
    var updated = manifest.Reconcile(GrpcSchemaVisibility.ProjectAll(model));
    await File.WriteAllTextAsync(manifestFile, updated.ToJson());
    return;
}

await app.MapBifrostGrpcAsync();
await app.RunAsync();
```

Run `dotnet run -- grpc-manifest` to export the current field numbers, and commit `grpc-manifest.json`:

```json
{
  "manifestVersion": 1,
  "messages": {
    "ordersRow": {
      "fields": {
        "customer_id": { "number": 1, "type": "int32" },
        "id": { "number": 2, "type": "int32" },
        "region": { "number": 3, "type": "string" },
        "status": { "number": 4, "type": "string" }
      },
      "reserved": [],
      "reservedNames": []
    }
  }
}
```

The JSON above shows only `dbo.orders`; the file holds every visible table. Do this first export before your next table change. If a table has changed since your clients were built, the file would save the shifted numbers.

On each change, migrate, re-run `dotnet run -- grpc-manifest`, and commit both together. Add `channel`:

```sql
ALTER TABLE dbo.orders ADD channel NVARCHAR(20) NULL;
GO
UPDATE dbo.orders SET channel = 'web' WHERE id = 1;
```

Re-export, commit, and restart to load the change. With `1` through `4` pinned, `channel` gets `5`:

```protobuf
message ordersRow {
  int32 customer_id = 1;
  int32 id = 2;
  string region = 3;
  string status = 4;
  optional string channel = 5;
}
```

Old clients still read order `1`, while new clients also see `channel`. [What happens without the file](#what-happens-without-the-file) shows how to save an old client's contract and call with it. Proto uses `customer_id`, while JSON answers use `customerId`:

```json
{
  "row": {
    "customerId": 1,
    "id": 1,
    "region": "west",
    "status": "open",
    "channel": "web"
  }
}
```

The server never writes `grpc-manifest.json`, so export after every change. Without saving `channel`, it gets `5` in memory only; adding `aisle` next gives `aisle` `5` and shifts `channel` to `6`.

Ship `grpc-manifest.json` with the host. If the file is missing where the host runs, this `Program.cs` starts with an empty manifest and numbers the columns alphabetically again.

On separate branches, two exports give the next free number to different columns. For example, both exports would give `5` to their own new column. Merge the schema first, then export once.

## What happens without the file

Without a manifest, BifrostQL numbers columns from `1` alphabetically by GraphQL name, ignoring column order.

On a copy of the shop database with no manifest or `channel`, save the old contract:

```bash
grpcurl -plaintext -H "Authorization: Bearer $TOKEN" \
  -protoset-out old.protoset localhost:5090 describe bifrostql.BifrostQuery
```

Add `channel` and restart. `channel` sorts first, taking `1` and putting `id` at `3` where the old client expects `region`. Call `Getorders`:

```bash
grpcurl -plaintext -H "Authorization: Bearer $TOKEN" \
  -protoset old.protoset -d '{"id": 1}' localhost:5090 bifrostql.BifrostQuery/Getorders
```

The old client can't decode it:

```text
ERROR:
  Code: Internal
  Message: grpc: failed to unmarshal the received message: bad input; field bifrostql.ordersRow.region requires length-delimited wire type
```

Drop `channel` before exporting a clean baseline, or you'll freeze the shifted numbers:

```sql
ALTER TABLE dbo.orders DROP COLUMN channel;
```

## Schema change rules

`Reconcile` leaves its input unchanged and updates `{Table}Row` like this:

| Change | What `Reconcile` does |
|---|---|
| **Added column** | New columns take `max(used and reserved) + 1` alphabetically; pinned numbers stay put. |
| **Removed column** | Its number and name move to `reserved` and `reservedNames` permanently. |
| **Renamed column** | `Reconcile` reserves the old number and name and picks a new number; old clients decode, though the field arrives missing. |
| **Changed protobuf type** | Mapping a column to another protobuf type fails export and startup with `GrpcSchemaException`. |
| **Added or absent table** | New tables add an entry; absent tables keep theirs in case they return. |
| **No change** | Numbers stay identical regardless of database column order. |

Suppose you add `qty INT NULL`, export it at `6`, and run `ALTER TABLE dbo.orders ALTER COLUMN qty BIGINT NULL;`. Mapping `int32` to `int64` stops export and startup:

```text
BifrostQL.Server.Grpc.GrpcSchemaException: gRPC schema generation failed: field 'ordersRow.qty' is mapped to proto type 'int64' but the manifest pins it to 'int32' at number 6. A field number's wire type cannot change. Reserve number 6 and allocate a new number for the changed column.
```

Remove `qty` from `fields` and add `6` to `reserved` (leave `reservedNames` for dropped columns):

```json
"ordersRow": {
  "fields": {
    "customer_id": { "number": 1, "type": "int32" },
    "id": { "number": 2, "type": "int32" },
    "region": { "number": 3, "type": "string" },
    "status": { "number": 4, "type": "string" },
    "channel": { "number": 5, "type": "string" }
  },
  "reserved": [6],
  "reservedNames": []
}
```

Run `dotnet run -- grpc-manifest` so `qty` gets `7`, commit the file, and regenerate clients.

## Service, messages, and visibility

`AddBifrostGrpc` and `await app.MapBifrostGrpcAsync()` build the `bifrostql.BifrostQuery` service at startup from the database model BifrostQL has loaded, so there are no `.proto` files to write. It uses the model from [Schema Generation](/BifrostQL/concepts/schema-generation/) and runs on [Protocol Adapters](/BifrostQL/concepts/protocol-adapters/). Names match GraphQL names (`dbo.orders` gives `ordersRow`, `Getorders`, `Listorders`, `Streamorders`).

Every visible table has `List` and `Stream`; `Get`, `Update`, and `Delete` appear only for callers who can read the whole primary key. A caller who can't read the whole primary key still gets `Insert` where writes are enabled. Writes need `GrpcWireOptions.EnableWrites = true` and `dbo.orders { grpc-write: enabled }` (table, then rule in braces); see [the gRPC guide](/BifrostQL/guides/grpc/) and [Metadata Key Reference](/BifrostQL/reference/metadata-keys/). In versions after NuGet `0.4.1326`, a caller whose [profile](/BifrostQL/guides/profiles/) gives the table another `grpc-write` value sees none of the three write methods, and calling one returns `UNIMPLEMENTED`. Writes return `int64 affected_rows = 1` and `string returned_key = 2`, set by `Insert` on generated keys.

Request messages follow fixed field-numbering rules. `Get` and `Delete` requests number primary-key columns from `1`. The `Get` response puts `row` at field `1`. `Insert` requests use `{Table}Row`'s numbers. `Update` requests put primary-key columns first, then other columns in row order. With a manifest, adds and drops move no other fields, leaving gaps for drops; key changes renumber keys.

**Primary keys.** `Get`, `Update`, and `Delete` handle single, composite, and `bigint` keys alike, marking each key `optional` so `0` or `""` reaches the wire. Missing keys fail with `INVALID_ARGUMENT` (`Required primary-key field is missing.`). Keyless tables stop startup with `GrpcSchemaException`, so add a primary key or hide them with `visibility: hidden` in their metadata rule:

```text
gRPC schema generation failed: table 'auditLog' (dbo.AuditLog) has no primary key, so a Get RPC cannot identify a row. Define a primary key on the table or hide it from the gRPC surface.
```

**Reflection and visibility.** Server reflection (runtime schema discovery) lists only what the caller's [request profile](/BifrostQL/guides/profiles/) and read policy allow, leaving gaps for hidden columns. A profile applies a schema overlay to the request, and a read policy controls which tables and columns the caller can read. Reflection reads the loaded schema live, even while a reflection call stays open: hiding tables or columns applies immediately, while additions need a restart. Hidden tables return `UNIMPLEMENTED`.

To export the descriptors one caller can see without going through reflection, pass the server's manifest to `GrpcSchemaGenerator.Generate(model, manifest, userContext)`. In versions after NuGet `0.4.1326`, it numbers the whole model as the server does and returns the caller's part, so every field keeps the same number it has on the server. Its `Manifest` names only what that caller can see, reserving each withheld column's number without a name. Don't load that manifest into the server.

<details>
<summary>Full generated .proto for dbo.orders</summary>

With writes off and `channel` added, BifrostQL emits:

```protobuf
syntax = "proto3";

package bifrostql;

message GetordersRequest {
  optional int32 id = 1;
}

message GetordersResponse {
  ordersRow row = 1;
}

message ListordersRequest {
  string filter = 1;
  string order_by = 2;
  int32 page_size = 3;
  string page_token = 4;
}

message ListordersResponse {
  repeated ordersRow rows = 1;
  string next_page_token = 2;
}

message StreamordersRequest {
  string filter = 1;
  string order_by = 2;
  int32 page_size = 3;
  string page_token = 4;
}

message ordersRow {
  int32 customer_id = 1;
  int32 id = 2;
  string region = 3;
  string status = 4;
  optional string channel = 5;
}

service BifrostQuery {
  rpc Getorders (GetordersRequest) returns (GetordersResponse);
  rpc Listorders (ListordersRequest) returns (ListordersResponse);
  rpc Streamorders (StreamordersRequest) returns (stream ordersRow);
}
```

</details>

## Pagination and streaming

`List` and `Stream` share four fields; see [the gRPC guide](/BifrostQL/guides/grpc/) for filters and sorting and [Host Options Reference](/BifrostQL/reference/host-options/) for defaults.

| Field | # | Type | Behavior |
|---|---|---|---|
| `filter` | `1` | `string` | The server validates this JSON predicate against visible columns and binds SQL parameters. |
| `order_by` | `2` | `string` | Comma-separated `<field> [asc\|desc]` clauses sort rows. |
| `page_size` | `3` | `int32` | Values of `0` or less use `ListPageSize`, and larger values cap at `MaxStreamRows`. |
| `page_token` | `4` | `string` | This opaque `List` cursor holds at most `4096` characters. |

`List` always returns `rows = 1`, and sets `next_page_token = 2` only when more rows remain. Tokens are HMAC-SHA256 signed, bound to table, filter, sort, page size, and caller, and expire after `PageTokenTtl`; bad, expired, tampered, or cross-context tokens fail with `INVALID_ARGUMENT` (`The page token provided is not valid.`).

`Stream` takes a `page_token` as a starting point and sends `{Table}Row` messages, but never returns a token. When rows remain, trailer `bifrost-truncated: true` says so; use `List` to page.

## Type mapping and presence

The table below shows how each SQL type maps to a proto3 type, and `grpc-manifest.json` stores the proto3 type of each column. The walk-through ran on SQL Server; PostgreSQL, MySQL, and SQLite rows come from the code and its tests.

| Effective SQL type | proto3 type |
|---|---|
| `int`, `smallint`, `tinyint`; PostgreSQL `integer` (`int4`), `int2`; MySQL `tinyint`/`smallint`/`mediumint unsigned` | `int32` (`int64` on SQLite, 8-byte integers) |
| `bigint`; PostgreSQL `int8`; MySQL `int unsigned`, `bit(2)`…`bit(63)` | `int64` |
| MySQL `bigint unsigned`, `bit(64)` | `uint64` |
| `decimal`, `numeric`, `money`, `smallmoney` | `string` (canonical decimal text) |
| `float`, `double`, `double precision` (`float8`) | `double` |
| `real`; PostgreSQL `float4` | `float` (`double` on SQLite, 8-byte `REAL`) |
| `bit`; PostgreSQL/SQLite `boolean`; MySQL `tinyint(1)` / `bool`, `bit(1)` | `bool` |
| `datetime`, `datetime2`, `datetimeoffset`, `smalldatetime`, `date`; PostgreSQL `timestamp`/`timestamptz`; non-SQL-Server `timestamp` | `google.protobuf.Timestamp` |
| `binary`, `varbinary`, `image`, `rowversion`, SQL Server `timestamp`; PostgreSQL `bytea` | `bytes` |
| Other types (`varchar`, `nvarchar`, `uniqueidentifier`, `time`; PostgreSQL `uuid`, `text`, `json`/`jsonb`, `interval`, enums, arrays) | `string` |

**PostgreSQL dates.** From the code and its tests, `timestamptz` carries its instant, while zone-less `timestamp` and `date` travel as UTC wall-clock instants (`2024-03-10 02:30` becomes `2024-03-10T02:30:00Z`, reads and writes alike). `google.protobuf.Timestamp` spans `0001-01-01` to `9999-12-31`, so `infinity`, `-infinity`, and BC dates can't be read.

**Presence.** Nullable `{Table}Row` columns and `Insert`/`Update` fields are `optional`, separating SQL `NULL` from `0`, `""`, or `false`. Non-nullable row columns aren't `optional`.

<details>
<summary>Client codegen and scope limits</summary>

Codegen reads an exported descriptor set, which is the file `-protoset-out` writes. Go needs an `M` import-path flag ([the gRPC guide](/BifrostQL/guides/grpc/)). gRPC-Web, client or bidirectional streaming, and shipped SDKs aren't supported.

</details>

## Related

- [gRPC Endpoint over Your Database](/BifrostQL/guides/grpc/): hosting, TLS, auth, descriptor export, `grpcurl`, and writes.
- [Protocol Adapters](/BifrostQL/concepts/protocol-adapters/): shared query, mutation, and fail-closed auth pipeline.
- [Schema Generation](/BifrostQL/concepts/schema-generation/): how `IDbModel` caches metadata.
- [Request Profiles](/BifrostQL/guides/profiles/): per-profile schema overlays.
- [Host Options Reference](/BifrostQL/reference/host-options/): `GrpcWireOptions` defaults.
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/): `grpc-write`, `visibility`, and read-policy keys.
