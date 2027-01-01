---
title: "gRPC Schema Contract and Field-Number Manifest"
description: "How BifrostQL numbers gRPC fields from your database and reads a checked-in grpc-manifest.json file to keep them stable across schema changes."
---

Suppose you shipped a gRPC client last month, and a teammate adds `channel` to `dbo.orders` today. Suddenly that client can't read an order.

Protobuf (Protocol Buffers, gRPC's wire format) identifies fields by number on the wire, so when the numbers shift, old clients break. BifrostQL numbers your columns at startup, and a checked-in `grpc-manifest.json` pins them in place. The server reads that file and never writes it. For setup, TLS, auth, and `grpcurl`, see [gRPC Endpoint over Your Database](/BifrostQL/guides/grpc/).

## Pinning field numbers

We'll use `dbo.orders` from the [shop database](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/quickstart/db/shop.sql), where orders belong to `west` or `east`. In the calls below, you sign in as `west` with the token from the [gRPC guide](/BifrostQL/guides/grpc/), so `west` sees only its own orders.

First, let's wire `Program.cs` to read `grpc-manifest.json` on startup and update it when you pass `grpc-manifest`:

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

Run `dotnet run -- grpc-manifest` to export your current field numbers, and commit `grpc-manifest.json`:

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

That snippet shows only `dbo.orders`, though the file holds every visible table. Take this first export before your next table change. If a table has changed since your clients were built, the file would save the shifted numbers.

From here on, every change follows one loop: migrate, re-run `dotnet run -- grpc-manifest`, and commit both together. Let's add `channel`:

```sql
ALTER TABLE dbo.orders ADD channel NVARCHAR(20) NULL;
GO
UPDATE dbo.orders SET channel = 'web' WHERE id = 1;
```

Re-export, commit, and restart to load the change. Because `1` through `4` are pinned, `channel` gets `5`:

```protobuf
message ordersRow {
  int32 customer_id = 1;
  int32 id = 2;
  string region = 3;
  string status = 4;
  optional string channel = 5;
}
```

That's the payoff. Old clients still read order `1`, while new clients also see `channel`. (To test that with an old client contract, see [What happens without the file](#what-happens-without-the-file).) Notice that proto uses `customer_id`, while JSON answers use `customerId`:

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

Ship `grpc-manifest.json` with the host too. If the file is missing where the host runs, this `Program.cs` starts with an empty manifest and numbers the columns alphabetically again.

What if two branches add columns at the same time? Both exports hand the next free number (`5`, in our example) to different columns. Merge the schema first, then export once.

## What happens without the file

Want to see what breaks without a manifest? BifrostQL numbers columns from `1` alphabetically by GraphQL name, ignoring table column order.

On a copy of the shop database with no manifest and no `channel`, save the old contract:

```bash
grpcurl -plaintext -H "Authorization: Bearer $TOKEN" \
  -protoset-out old.protoset localhost:5090 describe bifrostql.BifrostQuery
```

Add `channel` and restart. Because `channel` sorts first, it takes `1` and puts `id` at `3` where the old client expects `region`. Now call `Getorders` with `old.protoset`:

```bash
grpcurl -plaintext -H "Authorization: Bearer $TOKEN" \
  -protoset old.protoset -d '{"id": 1}' localhost:5090 bifrostql.BifrostQuery/Getorders
```

The old client expects `region` at field `3`, hits the wrong wire type, and can't decode it:

```text
ERROR:
  Code: Internal
  Message: grpc: failed to unmarshal the received message: bad input; field bifrostql.ordersRow.region requires length-delimited wire type
```

Drop `channel` before exporting a clean baseline, so you don't freeze the shifted numbers:

```sql
ALTER TABLE dbo.orders DROP COLUMN channel;
```

## Schema change rules

So what does `Reconcile` do for drops, renames, or type changes? It leaves its input unchanged and updates `{Table}Row` like this:

| Change | What `Reconcile` does |
|---|---|
| **Added column** | New columns take `max(used and reserved) + 1` alphabetically; pinned numbers stay put. |
| **Removed column** | Its number and name move to `reserved` and `reservedNames` permanently. |
| **Renamed column** | `Reconcile` reserves the old number and name and picks a new number; old clients decode, though the field arrives missing. |
| **Changed protobuf type** | Mapping a column to another protobuf type fails export and startup with `GrpcSchemaException`. |
| **Added or absent table** | New tables add an entry; absent tables keep theirs in case they return. |
| **No change** | Numbers stay identical regardless of database column order. |

Type changes are where `Reconcile` makes you step in. Suppose you add `qty INT NULL`, export it at `6`, and run `ALTER TABLE dbo.orders ALTER COLUMN qty BIGINT NULL;`. Changing `int32` to `int64` stops export and startup:

```text
BifrostQL.Server.Grpc.GrpcSchemaException: gRPC schema generation failed: field 'ordersRow.qty' is mapped to proto type 'int64' but the manifest pins it to 'int32' at number 6. A field number's wire type cannot change. Reserve number 6 and allocate a new number for the changed column.
```

To fix it, retire number `6`. Remove `qty` from `fields` and add `6` to `reserved`, leaving `reservedNames` for dropped columns:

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

Now run `dotnet run -- grpc-manifest`. `qty` gets `7`, and you can commit the file and regenerate clients.

## Service, messages, and visibility

You never write `.proto` files here. At startup, `AddBifrostGrpc` and `await app.MapBifrostGrpcAsync()` build the `bifrostql.BifrostQuery` service from the database model BifrostQL loaded via [Schema Generation](/BifrostQL/concepts/schema-generation/), running on [Protocol Adapters](/BifrostQL/concepts/protocol-adapters/). Names match GraphQL names, so `dbo.orders` gives you `ordersRow`, `Getorders`, `Listorders`, and `Streamorders`.

Which methods a caller sees depends on their access. Every visible table gets `List` and `Stream`, while `Get`, `Update`, and `Delete` appear only for callers who can read the whole primary key. A caller who can't read the whole primary key still gets `Insert` where writes are enabled.

Writes need `GrpcWireOptions.EnableWrites = true` and a table rule like `dbo.orders { grpc-write: enabled }` (table, then rule in braces); see [the gRPC guide](/BifrostQL/guides/grpc/) and [Metadata Key Reference](/BifrostQL/reference/metadata-keys/). In versions after NuGet `0.4.1326`, if a caller's [profile](/BifrostQL/guides/profiles/) gives the table another `grpc-write` value, they see none of the three write methods, and calling one returns `UNIMPLEMENTED`. Writes return `int64 affected_rows = 1` and `string returned_key = 2`, which `Insert` sets on generated keys.

Request messages follow fixed field-numbering rules too. `Get` and `Delete` requests number primary-key columns from `1`, and the `Get` response puts `row` at field `1`.

`Insert` requests use `{Table}Row`'s numbers, while `Update` requests put primary-key columns first and other columns in row order. With a manifest, adds and drops move no other fields (leaving gaps for drops), while key changes renumber keys.

**Primary keys.** `Get`, `Update`, and `Delete` handle single, composite, and `bigint` keys alike. Each key is `optional` so `0` or `""` reaches the wire, and missing keys fail with `INVALID_ARGUMENT` (`Required primary-key field is missing.`).

What about tables without a primary key? They stop startup with `GrpcSchemaException`, so add a primary key or hide them with `visibility: hidden` in their metadata rule:

```text
gRPC schema generation failed: table 'auditLog' (dbo.AuditLog) has no primary key, so a Get RPC cannot identify a row. Define a primary key on the table or hide it from the gRPC surface.
```

**Reflection and visibility.** Server reflection (runtime schema discovery) shows each caller only what their [request profile](/BifrostQL/guides/profiles/) and read policy allow, leaving gaps for hidden columns. A profile applies a schema overlay to the request, and a read policy controls which tables and columns the caller can read. Reflection reads the loaded schema live, even while a reflection call stays open: hiding tables or columns applies immediately, while additions need a restart. Hidden tables return `UNIMPLEMENTED`.

Need one caller's descriptors without going through reflection? Pass the server's manifest to `GrpcSchemaGenerator.Generate(model, manifest, userContext)`. In versions after NuGet `0.4.1326`, it numbers the whole model as the server does and returns the caller's part, so every field keeps the same number it has on the server. Its `Manifest` names only what that caller can see, reserving each withheld column's number without a name. Don't load that manifest into the server.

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

`List` and `Stream` share the same four request fields. Check [the gRPC guide](/BifrostQL/guides/grpc/) for filters and sorting, and [Host Options Reference](/BifrostQL/reference/host-options/) for defaults.

| Field | # | Type | Behavior |
|---|---|---|---|
| `filter` | `1` | `string` | The server validates this JSON predicate against visible columns and binds SQL parameters. |
| `order_by` | `2` | `string` | Comma-separated `<field> [asc\|desc]` clauses sort rows. |
| `page_size` | `3` | `int32` | Values of `0` or less use `ListPageSize`, and larger values cap at `MaxStreamRows`. |
| `page_token` | `4` | `string` | This opaque `List` cursor holds at most `4096` characters. |

`List` always returns `rows = 1`, setting `next_page_token = 2` only when more rows remain. Tokens are HMAC-SHA256 signed, bound to table, filter, sort, page size, and caller, and expire after `PageTokenTtl`. A bad, expired, tampered, or cross-context token fails with `INVALID_ARGUMENT` (`The page token provided is not valid.`).

`Stream` works a bit differently. It takes a `page_token` as a starting point and streams `{Table}Row` messages back, though it never returns a token. When rows remain, trailer `bifrost-truncated: true` tells you so; use `List` to page.

## Type mapping and presence

Every column in `grpc-manifest.json` stores its proto3 type, mapped from SQL like this. We ran the walk-through above on SQL Server; the PostgreSQL, MySQL, and SQLite rows come from the code and its tests.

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

**PostgreSQL dates.** From the code and its tests, `timestamptz` carries its instant, while zone-less `timestamp` and `date` travel as UTC wall-clock instants (`2024-03-10 02:30` becomes `2024-03-10T02:30:00Z`, on reads and writes alike). Because `google.protobuf.Timestamp` spans `0001-01-01` to `9999-12-31`, `infinity`, `-infinity`, and BC dates can't be read.

**Presence.** To separate SQL `NULL` from `0`, `""`, or `false`, nullable `{Table}Row` columns and `Insert`/`Update` fields are `optional`. Non-nullable row columns aren't `optional`.

<details>
<summary>Client codegen and scope limits</summary>

Codegen reads an exported descriptor set, the file `-protoset-out` writes. Go needs an `M` import-path flag (see [the gRPC guide](/BifrostQL/guides/grpc/)). gRPC-Web, client or bidirectional streaming, and shipped SDKs aren't supported.

</details>

## Related

- [gRPC Endpoint over Your Database](/BifrostQL/guides/grpc/): hosting, TLS, auth, descriptor export, `grpcurl`, and writes.
- [Protocol Adapters](/BifrostQL/concepts/protocol-adapters/): shared query, mutation, and fail-closed auth pipeline.
- [Schema Generation](/BifrostQL/concepts/schema-generation/): how `IDbModel` caches metadata.
- [Request Profiles](/BifrostQL/guides/profiles/): per-profile schema overlays.
- [Host Options Reference](/BifrostQL/reference/host-options/): `GrpcWireOptions` defaults.
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/): `grpc-write`, `visibility`, and read-policy keys.
