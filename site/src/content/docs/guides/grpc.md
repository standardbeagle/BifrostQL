---
title: "gRPC API for a SQL Database with Server Reflection"
description: "Expose SQL tables as typed Get, List, Stream, and write gRPC methods with server reflection and no .proto file. Setup, clients, limits, and errors."
---

Another team's Go or Python service wants orders from your shop's SQL database as typed messages. Usually you'd write a `.proto` file, a gRPC service, and its mapping code, then keep all three in step as tables change. BifrostQL builds that gRPC contract from your live schema, publishes it over server reflection (runtime service discovery for gRPC clients), and applies the same tenant, soft-delete, and read-policy rules as GraphQL.

The adapter serves `Get`, `List`, and `Stream` per table, plus opt-in `Insert`, `Update`, and `Delete`. For browsers or nested queries, use the [GraphQL API](/BifrostQL/getting-started/) instead, or see [Protocol Adapters](/BifrostQL/concepts/protocol-adapters/) for other front doors.

## Set up on the shop database

You need the .NET SDK and a SQL Server database loaded from [shop.sql](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/quickstart/db/shop.sql), plus Bash, OpenSSL, and `grpcurl` for the commands on this page. Every table the endpoint serves needs a primary key or has to be hidden, because startup stops otherwise. These examples use `orders` (`id`, `customer_id`, `region`, `status`) and `customers`; orders belong to region `west` or `east`, and our caller signs in as `west`.

Create an ASP.NET Core web project and add `BifrostQL.Server` plus your dialect package (`BifrostQL.SqlServer`, `BifrostQL.Ngsql` for PostgreSQL, `BifrostQL.MySql`, or `BifrostQL.Sqlite`):

```bash
dotnet new web -n ShopGrpc
cd ShopGrpc
dotnet add package BifrostQL.Server
dotnet add package BifrostQL.SqlServer
```

Add your connection string, bearer settings, and metadata to `appsettings.json`. Each metadata line names a table and puts its rules in braces, so `dbo.orders { tenant-filter: region }` scopes `orders` to the caller's tenant on `region` ([Metadata Keys](/BifrostQL/reference/metadata-keys/)):

```json
{
  "ConnectionStrings": {
    "bifrost": "Server=localhost;Database=shop;User Id=sa;Password=xxx;TrustServerCertificate=True"
  },
  "JwtSettings": {
    "Bearer": {
      "Issuer": "shop-local",
      "Audience": "shop"
    }
  },
  "BifrostQL": {
    "DisableAuth": false,
    "Metadata": [
      "dbo.orders { tenant-filter: region }"
    ]
  }
}
```

Register the dialect, add BifrostQL and the opt-in gRPC adapter, and map the routes in `Program.cs`:

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.Server.Grpc;
using BifrostQL.SqlServer;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration));
builder.Services.AddBifrostGrpc(grpc =>
{
    grpc.Port = builder.Configuration.GetValue("Grpc:Port", 5090);
});

var app = builder.Build();
app.UseBifrostQL();

// Async because the gRPC methods are generated from the live model at mapping time.
await app.MapBifrostGrpcAsync();
await app.RunAsync();
```

Save a local signing key to `shop.key` (keep it out of source control) and start the host in your first terminal. In production, your identity provider signs tokens and you set `JwtSettings:Bearer:Authority` instead; see [Authentication](/BifrostQL/guides/authentication/#from-configuration-jwtsettingsbearer):

```bash
openssl rand -hex 32 > shop.key
JwtSettings__Bearer__SigningKey="$(cat shop.key)" dotnet run
```

The host listens on port `5090` over cleartext HTTP/2 (h2c) and logs a warning because TLS is off by default.

In a second terminal, load the same key, define a helper that mints a local JWT with the `bifrost:tenant` claim (a raw `tenant_id` claim doesn't scope the caller), and export `TOKEN` for `west`:

```bash
export SHOP_KEY="$(cat shop.key)"

# token <login>: a token for local use, signed with $SHOP_KEY, valid for eight hours
token() {
  local head body
  head=$(printf '{"alg":"HS256","typ":"JWT"}' | openssl base64 -A | tr '+/' '-_' | tr -d =)
  body=$(printf '{"sub":"%s","bifrost:tenant":"%s","iss":"shop-local","aud":"shop","exp":%d}' \
    "$1" "$1" $(( $(date +%s) + 28800 )) | openssl base64 -A | tr '+/' '-_' | tr -d =)
  printf '%s.%s.%s\n' "$head" "$body" "$(printf '%s.%s' "$head" "$body" |
    openssl dgst -sha256 -hmac "$SHOP_KEY" -binary | openssl base64 -A | tr '+/' '-_' | tr -d =)"
}

export TOKEN=$(token west)
```

## Call it with grpcurl

Run [grpcurl](https://github.com/fullstorydev/grpcurl) with `$TOKEN` and `-plaintext` for local h2c. List the services and call `Listorders` to see `west`'s three orders:

```bash
grpcurl -plaintext -H "authorization: Bearer $TOKEN" localhost:5090 list
# -> bifrostql.BifrostQuery
#    grpc.reflection.v1alpha.ServerReflection

grpcurl -plaintext -H "authorization: Bearer $TOKEN" \
  localhost:5090 bifrostql.BifrostQuery/Listorders
```

```json
{
  "rows": [
    { "customerId": 1, "id": 1, "region": "west", "status": "open" },
    { "customerId": 3, "id": 3, "region": "west", "status": "shipped" },
    { "customerId": 1, "id": 4, "region": "west", "status": "open" }
  ]
}
```

A token for `east` returns only orders 2 and 5.

Every RPC lives under `bifrostql.BifrostQuery` using each table's GraphQL name (lowercase first letter), so `orders` gives `Getorders`, `Listorders`, `Streamorders`, and `ordersRow`. Inspect the row shape with `describe`:

```bash
grpcurl -plaintext -H "authorization: Bearer $TOKEN" localhost:5090 describe bifrostql.ordersRow
```

```protobuf
message ordersRow {
  int32 customer_id = 1;
  int32 id = 2;
  string region = 3;
  string status = 4;
}
```

Proto fields use `snake_case`, while `grpcurl` prints camelCase JSON (`customerId`, `nextPageToken`, `affectedRows`, `returnedKey`) and quotes `int64` values as strings; requests accept either spelling.

Fetch order 1 as `west`:

```bash
grpcurl -plaintext -H "authorization: Bearer $TOKEN" \
  -d '{"id": 1}' \
  localhost:5090 bifrostql.BifrostQuery/Getorders
```

```json
{
  "row": { "customerId": 1, "id": 1, "region": "west", "status": "open" }
}
```

Now ask for order 2 (which belongs to `east`) and missing order 999:

```bash
grpcurl -plaintext -H "authorization: Bearer $TOKEN" \
  -d '{"id": 2}' localhost:5090 bifrostql.BifrostQuery/Getorders

grpcurl -plaintext -H "authorization: Bearer $TOKEN" \
  -d '{"id": 999}' localhost:5090 bifrostql.BifrostQuery/Getorders
```

Both return `Code: NotFound` with `No row matches the supplied key.`, so out-of-tenant rows look identical to missing ones. On composite keys, `Get` accepts `0` as a key value, requires every key column, and returns `INVALID_ARGUMENT` (`Required primary-key field is missing.`) if any column is omitted.

<details>
<summary>If startup or the first call fails</summary>

- **Invalid metadata rule**: Because `MapBifrostGrpcAsync` builds RPCs from the loaded model, an invalid rule stops startup and prints `Invalid BifrostQL metadata configuration:` with the table, key, and reason (for example `dbo.orders [tenant-filter]: 'regoin' - column does not exist`).
- **Missing dialect registration**: Startup stops with `No factory registered for provider 'SqlServer'. Add a reference to the appropriate BifrostQL dialect package (e.g., BifrostQL.SqlServer, BifrostQL.Ngsql, BifrostQL.MySql, BifrostQL.Sqlite).` Install the dialect package and add `DbConnFactoryResolver.Register`.
- **Duplicate bearer scheme**: Combining `AddAuthentication().AddJwtBearer(...)` with `JwtSettings:Bearer` stops startup with `Scheme already exists: Bearer`. Keep one or the other.
- **Table without a primary key**: Every exposed table needs a primary key for `Get`, so startup stops with `gRPC schema generation failed: table '<name>' (dbo.<Name>) has no primary key, so a Get RPC cannot identify a row. Define a primary key on the table or hide it from the gRPC surface.` Add a primary key or set `visibility: hidden` in `BifrostQL:Metadata`.
- **Invalid option or busy port**: Startup stops on a port outside `1..65535`, a busy port, a non-positive `MaxStreamRows` such as `gRPC MaxStreamRows must be positive; got 0.`, an unknown endpoint such as `Unknown BifrostQL endpoint '/other'.`, or an omitted `Endpoint` when several endpoints exist.
- **Call errors**: See [Authentication](#authentication) for `UNAUTHENTICATED`, [HTTP/2 and TLS](#http2-and-tls) for remote connection refusals, and [Status codes](#status-codes) for `UNIMPLEMENTED`.

</details>

## Generate a Go or Python client

There's no `.proto` file to distribute. Clients that speak server reflection, such as [Postman] and [Kreya], discover the contract at call time (GUI clients weren't tested here).

Save the [field numbers](#field-numbers-and-the-manifest) first, or a new column can break the client you hand out. Export with a login that can see everything the client needs, because reflection shows each caller only its own part; export again after you turn on writes or change the tables.

To generate typed stubs, first export a binary descriptor set (`.protoset`) over reflection:

```bash
grpcurl -plaintext -H "authorization: Bearer $TOKEN" \
  -protoset-out bifrostql.protoset \
  localhost:5090 describe bifrostql.BifrostQuery
```

Go needs `protoc` with `protoc-gen-go` and `protoc-gen-go-grpc`. Because the descriptor omits `go_package`, pass an `M` mapping to your module path (here `shop`):

```bash
M=Mbifrostql.proto=shop/bifrostql
protoc --descriptor_set_in=bifrostql.protoset \
  --go_out=. --go_opt=$M,module=shop \
  --go-grpc_out=. --go-grpc_opt=$M,module=shop \
  bifrostql.proto
```

That writes `bifrostql/bifrostql.pb.go` and `bifrostql/bifrostql_grpc.pb.go`.

Python needs `grpcio-tools` and no extra mapping:

```bash
python -m grpc_tools.protoc \
  --descriptor_set_in=bifrostql.protoset \
  --python_out=. --grpc_python_out=. \
  bifrostql.proto
```

Save a first call as `client.py` and run it with `python client.py`:

```python
import os, grpc
import bifrostql_pb2 as pb
import bifrostql_pb2_grpc as rpc

channel = grpc.insecure_channel("localhost:5090")
orders = rpc.BifrostQueryStub(channel)
login = [("authorization", "Bearer " + os.environ["TOKEN"])]

open_orders = pb.ListordersRequest(filter='{"status": {"_eq": "open"}}', order_by="id")
for row in orders.Listorders(open_orders, metadata=login).rows:
    print(row.id)
```

It prints `1` and `4`, `west`'s open orders.

[Postman]: https://learning.postman.com/docs/sending-requests/grpc/grpc-request-interface/
[Kreya]: https://kreya.app/

## What a caller sees

Server reflection (`grpc.reflection.v1alpha.ServerReflection`) requires authentication and shows each caller only the methods and fields allowed by the caller's [request profile](/BifrostQL/guides/profiles/) and the table's read policy:

- **Hidden tables and columns**: Tables hidden by metadata or denied by read policy don't appear in reflection, and asking for a denied symbol returns `NotFound` just like an unknown one (for example `Symbol not found: bifrostql.nothingRow`).
- **Field-number gaps**: A column denied by `policy-read-deny` (a metadata rule that names columns callers can't read; see [Metadata Keys](/BifrostQL/reference/metadata-keys/)) is omitted from rows and descriptors, leaving a gap in the remaining field numbers.
- **Partial primary keys**: A caller who can't read every primary-key column sees `List` and `Stream` (plus `Insert` when writes are enabled on that table), not `Get`, `Update`, or `Delete`.
- **Write RPCs**: `Insert`, `Update`, and `Delete` appear only when both write switches in [Opt-in writes and retries](#opt-in-writes-and-retries) are on for that table.
- **Schema reloads**: Reflection reads the live schema even on an open stream, so a reload hides newly restricted symbols right away while added tables and columns appear after a restart.

Putting `policy-read-deny` on a table without `policy-actions` denies all access to that table and logs a warning.

## List, filter, sort, and page

`Listorders` takes four fields: a JSON `filter`, a comma-separated `order_by` list (`<field> [asc|desc]`, default `asc`), `page_size`, and `page_token`. List `west`'s open orders newest first:

```bash
grpcurl -plaintext -H "authorization: Bearer $TOKEN" \
  -d '{"filter": "{\"status\": {\"_eq\": \"open\"}}", "order_by": "id desc", "page_size": 100}' \
  localhost:5090 bifrostql.BifrostQuery/Listorders
```

```json
{
  "rows": [
    { "customerId": 1, "id": 4, "region": "west", "status": "open" },
    { "customerId": 1, "id": 1, "region": "west", "status": "open" }
  ]
}
```

BifrostQL always adds the table's tenant, soft-delete, and read-policy rules on top of `filter`, so filtering `region` for `east` as `west` returns `{}`.

To page, send `nextPageToken` back as `page_token` with the same `filter`, `order_by`, and `page_size`:

```bash
# Page 1: returns orders 1 and 3 plus nextPageToken
grpcurl -plaintext -H "authorization: Bearer $TOKEN" \
  -d '{"order_by": "id asc", "page_size": 2}' \
  localhost:5090 bifrostql.BifrostQuery/Listorders

# Page 2: returns order 4 and omits nextPageToken
grpcurl -plaintext -H "authorization: Bearer $TOKEN" \
  -d '{"order_by": "id asc", "page_size": 2, "page_token": "<nextPageToken>"}' \
  localhost:5090 bifrostql.BifrostQuery/Listorders
```

BifrostQL appends the full primary key ascending as a tiebreak (composite keys included) and omits `nextPageToken` on the final page. When `max-query-rows` cuts a page short, the response still includes `nextPageToken` so no row is skipped; see [Queries](/BifrostQL/guides/queries/).

Page tokens are HMAC-signed, bound to table, filter, sort, page size, and caller, and carry position only. Changing parameters, switching callers, or waiting past `PageTokenTtl` returns `INVALID_ARGUMENT` (`The page token provided is not valid.`). Set `grpc.PageTokenSecret` from configuration inside `AddBifrostGrpc` so tokens survive restarts and scaled instances; otherwise BifrostQL generates a random key and logs a warning on the first `List` call:

```csharp
grpc.PageTokenSecret = builder.Configuration["Grpc:PageTokenSecret"];
```

Filter literals bind as SQL parameters, and unknown or `policy-read-deny` fields return `INVALID_ARGUMENT` (`Invalid request field '<name>': Unknown or unreadable field.`) with a `google.rpc.BadRequest` violation. Combine conditions with `and` or `or`, such as customer 1's open or shipped orders:

```json
{
  "and": [
    { "customer_id": { "_eq": 1 } },
    { "status": { "_in": ["open", "shipped"] } }
  ]
}
```

| Operator | Behavior |
|----------|----------|
| `_eq`, `_neq` | The column equals or differs from the value. |
| `_lt`, `_lte`, `_gt`, `_gte` | The column compares less than or greater than the value. |
| `_contains` | A string column contains the substring. |
| `_in` | The column matches 1 to 200 values. |
| `_between` | The column sits within an inclusive two-value range. |
| `_null` | The column is null (`true`) or non-null (`false`). |
| `and`, `or` | An array of filter nodes matches all (`and`) or any (`or`). |

<details>
<summary>Filter and sort validation messages (all INVALID_ARGUMENT)</summary>

- **Malformed JSON**: `The filter is not valid JSON.`
- **Unknown operator**: `Unsupported filter operator '_like'.`
- **`_contains` on a non-string**: `Operator '_contains' is only supported on string columns; 'id' is not one.`
- **Mismatched literal type**: `Operator '_eq' on 'id' requires an integer.`
- **Empty or over-cap `_in`**: `Operator '_in' on 'id' requires at least 1 value(s).` or `Operator '_in' list is too large (more than 200 items).`
- **Nesting past 32 levels**: `The filter is nested too deeply (more than 32 levels).`
- **Invalid sort direction**: `Invalid sort direction 'sideways'; expected 'asc' or 'desc'.`

</details>

## Stream matching rows

`Streamorders` takes the same four fields as `Listorders` and streams `ordersRow` messages. A stream has no continuation token and emits at most one page, capped by `page_size` and `MaxStreamRows`. Pass `-v` to `grpcurl` to inspect trailers:

```bash
grpcurl -v -plaintext -H "authorization: Bearer $TOKEN" \
  -d '{"page_size": 2}' \
  localhost:5090 bifrostql.BifrostQuery/Streamorders
```

When more matching rows remain past the cap, the stream ends with `bifrost-truncated: true`; complete streams omit it:

```text
Response trailers received:
bifrost-truncated: true
```

## Opt-in writes and retries

Writes are off by default. Exposing `Insert`, `Update`, and `Delete` on a table requires both `grpc.EnableWrites = true` in `AddBifrostGrpc` (which logs a startup warning) and `grpc-write: enabled` on the table in `BifrostQL:Metadata`. Without both, those RPCs aren't registered. When a method isn't there, `grpcurl` itself reports that the service doesn't include the method because it asks reflection first, while other clients get `UNIMPLEMENTED`.

In versions after NuGet `0.4.1326`, BifrostQL reads the `grpc-write` opt-in on each call from the endpoint's metadata and the caller's [profile](/BifrostQL/guides/profiles/). Both must have it. A profile with `dbo.orders { grpc-write: disabled }` closes the three write methods to callers on that profile, both when they call and in reflection. A profile can't open writes that the endpoint's metadata doesn't.

First, add a decimal `total` column on `orders` and a soft-delete column on `customers`:

```sql
ALTER TABLE dbo.orders ADD total DECIMAL(10, 2) NULL;
ALTER TABLE dbo.customers ADD deleted_at DATETIME2 NULL;
```

Next, enable writes on both tables in `appsettings.json`:

```json
{
  "BifrostQL": {
    "Metadata": [
      "dbo.orders { tenant-filter: region; grpc-write: enabled }",
      "dbo.customers { soft-delete: deleted_at; grpc-write: enabled }"
    ]
  }
}
```

Turn on the global switch in `Program.cs`:

```csharp
builder.Services.AddBifrostGrpc(grpc =>
{
    grpc.Port = builder.Configuration.GetValue("Grpc:Port", 5090);
    grpc.EnableWrites = true;
});
```

Restart the host with the same command as before (`JwtSettings__Bearer__SigningKey="$(cat shop.key)" dotnet run`) so it rebuilds the gRPC contract with the new columns and write RPCs.

Writes run through the same mutation pipeline as GraphQL under the caller's identity, so tenant scoping and soft-delete apply. A write reaches a table if the caller can read it or if the table's policy grants that write action (such as `policy-actions: update` without `read`); otherwise it answers `UNIMPLEMENTED` before decoding. A read-only caller gets `PERMISSION_DENIED`, also before decoding.

Write responses return `affectedRows` and, on `Insert`, `returnedKey`. Insert a `west` order (decimal and money columns take canonical decimal text):

```bash
grpcurl -plaintext -H "authorization: Bearer $TOKEN" \
  -d '{"customer_id": 1, "region": "west", "status": "open", "total": "49.95"}' \
  localhost:5090 bifrostql.BifrostQuery/Insertorders
# -> { "affectedRows": "1", "returnedKey": "6" }
```

Inserting an order with `"region": "east"` as `west` still succeeds and stores `west`, because the tenant value overrides it silently.

Update non-key columns by full primary key:

```bash
grpcurl -plaintext -H "authorization: Bearer $TOKEN" \
  -d '{"id": 1, "status": "shipped"}' \
  localhost:5090 bifrostql.BifrostQuery/Updateorders
# -> { "affectedRows": "1" }
```

An `id` you can't see (like `east`'s order 2) or that doesn't exist answers `{}` and changes nothing, because proto3 JSON omits zero values.

Soft-delete a customer by key (sets `deleted_at`, so `Getcustomers` then answers `NotFound`):

```bash
grpcurl -plaintext -H "authorization: Bearer $TOKEN" \
  -d '{"id": 3}' \
  localhost:5090 bifrostql.BifrostQuery/Deletecustomers
# -> { "affectedRows": "1" }
```

Refused writes save nothing and return a fixed message naming no table, column, or value (see [Status codes](#status-codes)).

### Retrying a write with an operation id

Add `operation-id: required` to `dbo.orders` in `appsettings.json` and restart to enable [operation ids](/BifrostQL/guides/mutations/#operation-ids):

```json
"dbo.orders { tenant-filter: region; grpc-write: enabled; operation-id: required }"
```

Send the key in `idempotency-key` metadata (the lowercase gRPC form of `Idempotency-Key`):

```bash
grpcurl -plaintext -H "authorization: Bearer $TOKEN" \
  -H 'idempotency-key: 7b0c1f0e-checkout-1' \
  -d '{"customer_id": 1, "region": "west", "status": "open", "total": "49.95"}' \
  localhost:5090 bifrostql.BifrostQuery/Insertorders
```

Send the same write again with the same key and you get the first answer back; the order exists once. Keep separate keys for GraphQL and gRPC because records are tracked per write call.

- **Same key for another write**: The server refuses it with `ALREADY_EXISTS`.
- **Missing key when required**: A table with `operation-id: required` refuses it with `FAILED_PRECONDITION`.
- **Blank or over-200-char key, or a key sent twice in one request**: The server refuses it with `INVALID_ARGUMENT`.

A table without `operation-id` ignores the header.

## Authentication

Every RPC, including reflection, resolves identity through [`IBifrostAuthContextFactory`](/BifrostQL/concepts/protocol-adapters/) before checking methods or tables, reading `authorization: Bearer <token>` from request metadata.

There's no anonymous switch. Missing or anonymous credentials, unmapped issuers, and subject-less principals return `UNAUTHENTICATED` with `The request could not be authenticated.` An `authorization` header over 8 KB is rejected before parsing with the same error, and that check runs even on non-existent methods or when `app.UseBifrostQL()` shares the host.

## HTTP/2 and TLS

gRPC needs HTTP/2 framing and trailers, so BifrostQL binds a dedicated HTTP/2-only Kestrel listener on `Port` alongside your hosting URLs (`UseUrls`, `ASPNETCORE_URLS`, `--urls`). Isolation checks the accepting socket's local port instead of the `Host` header: gRPC routes on other listeners get HTTP 404 over HTTP/2 or a protocol error on HTTP/1.1, and non-gRPC routes such as `/graphql` get HTTP 404 on the gRPC port.

By default the listener binds `IPAddress.Loopback` (`127.0.0.1`). For containers or remote clients, set `BindAddress` to `IPAddress.Any` or an interface address and turn on TLS or place a TLS-terminating proxy in front of it.

Cleartext HTTP/2 is the default for local work or behind a TLS-terminating proxy. To terminate TLS at BifrostQL, point `TlsCertificatePath` at a PKCS#12 (`.pfx`) file containing the private key and set `RequireTls = true`:

```csharp
builder.Services.AddBifrostGrpc(grpc =>
{
    grpc.Port = builder.Configuration.GetValue("Grpc:Port", 5090);
    grpc.RequireTls = true;
    grpc.TlsCertificatePath = builder.Configuration["Grpc:TlsCertificatePath"];
    grpc.TlsCertificatePassword = builder.Configuration["Grpc:TlsCertificatePassword"];
});
```

Call the TLS listener with `-cacert` instead of `-plaintext`:

```bash
grpcurl -cacert ca.crt -H "authorization: Bearer $TOKEN" localhost:5090 list
```

With `RequireTls = true`, cleartext h2c clients fail to dial, and a missing, unreadable, or wrongly passworded file aborts startup instead of falling back (logging `gRPC RequireTls is set but no TlsCertificatePath was configured; refusing to bind port N as cleartext.` or that the certificate couldn't be loaded).

## Field numbers and the manifest

Without a saved manifest file, BifrostQL numbers columns alphabetically by GraphQL name at startup, so adding a column that sorts earlier can shift later numbers and break old clients.

To freeze field numbers across schema changes, save a JSON manifest in source control, re-export and commit it after each change (the server never writes it), and pass the loaded `GrpcFieldNumberManifest` to `grpc.Manifest`. Removing a column reserves its number, renaming treats it as a remove plus add, and changing a column to an incompatible type stops startup. The [gRPC Schema Contract](/BifrostQL/concepts/grpc-schema-contract/) shows the manifest format, request numbering rules, and how to export and load the file.

## Reference

### Options (`GrpcWireOptions`)

| Option | Default | Behavior |
|--------|---------|----------|
| `Port` | `5090` | The TCP port it listens on. Invalid ports or bind failures stop startup. |
| `BindAddress` | `IPAddress.Loopback` | The IP address it listens on. |
| `MaxConcurrentConnections` | `100` | The most connections at once; more are closed. |
| `Endpoint` | `null` | The BifrostQL endpoint it reads. Required when the host registers more than one. |
| `RequireTls` | `false` | When `true`, the listener serves HTTPS and refuses cleartext h2c. |
| `TlsCertificatePath` | `null` | The PKCS#12 (`.pfx`) file containing the certificate and private key. |
| `TlsCertificatePassword` | `null` | The password for `TlsCertificatePath`, or `null` if the file isn't protected. |
| `MaxStreamRows` | `10000` | The most rows one `List` page or `Stream` returns. Must be positive. |
| `ListPageSize` | `1000` | The default `List` page size, clamped to `MaxStreamRows`. Must be positive. |
| `PageTokenSecret` | `null` | The HMAC key for `nextPageToken`. When unset, it uses a random per-instance key and warns on the first `List`. |
| `PageTokenTtl` | `15 min` | How long a page token stays valid before it's rejected. |
| `EnableWrites` | `false` | The global switch for `Insert`, `Update`, and `Delete` RPCs. |
| `Manifest` | empty | The `GrpcFieldNumberManifest` that pins field numbers across schema changes. |

### RPC surface

Per visible table `T` (its GraphQL name), under `bifrostql.BifrostQuery`:

| RPC | Kind | Request | Response |
|-----|------|---------|----------|
| `GetT` | unary | `GetTRequest` (key columns, all required) | `GetTResponse` (`row`) |
| `ListT` | unary | `ListTRequest` (`filter`, `order_by`, `page_size`, `page_token`) | `ListTResponse` (`rows`, `next_page_token`) |
| `StreamT` | server-streaming | `StreamTRequest` (same four read fields) | Stream of `TRow`; `bifrost-truncated: true` when cut |
| `InsertT` † | unary | `InsertTRequest` (all columns, optional) | `InsertTResponse` (`affected_rows`, `returned_key`) |
| `UpdateT` † | unary | `UpdateTRequest` (key columns, all required, plus optional SET columns) | `UpdateTResponse` (`affected_rows`, empty `returned_key`) |
| `DeleteT` † | unary | `DeleteTRequest` (key columns, all required) | `DeleteTResponse` (`affected_rows`, empty `returned_key`) |

† See [Opt-in writes and retries](#opt-in-writes-and-retries).

### SQL to proto3 type mapping

Nullable columns use proto3 `optional` fields so SQL `NULL` stays distinct from defaults (`0`, `""`, `false`); non-nullable columns use implicit presence. The examples above ran on SQL Server, while PostgreSQL, MySQL, and SQLite rows come from the dialect code and its tests.

| SQL type | proto3 type |
|----------|-------------|
| `int`, `smallint`, `tinyint`; PostgreSQL `integer` (`int4`), `int2`; MySQL `tinyint unsigned`, `smallint unsigned`, `mediumint unsigned` | `int32` (`int64` on SQLite) |
| `bigint`; PostgreSQL `int8`; MySQL `int unsigned`, `bit(2)` through `bit(63)` | `int64` |
| MySQL `bigint unsigned`, `bit(64)` | `uint64` |
| `decimal`, `numeric`, `money`, `smallmoney` | `string` (canonical decimal text, never lossy `double`) |
| `float`, `double`, `double precision` (`float8`) | `double` |
| `real`; PostgreSQL `float4` | `float` (`double` on SQLite) |
| `bit`; PostgreSQL and SQLite `boolean`; MySQL `tinyint(1)` / `bool`, `bit(1)` | `bool` |
| `datetime`, `datetime2`, `datetimeoffset`, `smalldatetime`, `date`; PostgreSQL `timestamp without time zone`, `timestamp with time zone` (`timestamptz`); `timestamp` on every engine except SQL Server | `google.protobuf.Timestamp` |
| `binary`, `varbinary`, `image`, `rowversion`, SQL Server `timestamp`; PostgreSQL `bytea` | `bytes` |
| Anything else (SQL Server `nvarchar`, `varchar`, `uniqueidentifier`, `time`; PostgreSQL `uuid`, `text`, `json`/`jsonb`, `time`, `interval`, enums, arrays) | `string` |

### Limits and scope

Request bounds are checked before running SQL and return `INVALID_ARGUMENT` when exceeded; an over-cap `page_size` clamps to `MaxStreamRows` instead.

| Limit | Value |
|-------|-------|
| Filter nesting depth (`and`/`or`) | 32 levels |
| Filter conditions | 500 |
| `_in` list size | 1 to 200 values |
| `_between` range size | Exactly 2 values |
| Caller-supplied sort keys | 32 |
| Page-token length | 4096 characters |
| Default page size | `ListPageSize` (1000) |
| Maximum page size or stream rows | `MaxStreamRows` (10000) |

This adapter omits four gRPC features by design:

- **gRPC-Web**: Browser-facing gRPC-Web framing isn't served.
- **Client and bidirectional streaming**: `StreamT` is the only streaming RPC.
- **Arbitrary SQL**: The read surface accepts only `filter`, `order_by`, and paging, with no raw-query RPC.
- **Cross-RPC transactions**: Each RPC runs as its own unit of work.

### Status codes

| Condition | gRPC status | Detail |
|-----------|-------------|--------|
| Missing, anonymous, unmapped, or oversized credential | `UNAUTHENTICATED` | `The request could not be authenticated.` The server checks this before resolving the method. |
| Malformed request, bad filter or sort, over-cap limit, or missing `Get` key | `INVALID_ARGUMENT` | The server returns a curated message (`Required primary-key field is missing.` on `Get`) plus `google.rpc.BadRequest` in `grpc-status-details-bin` for field violations. |
| Unparseable write value, missing required column, text too long, validation failure, or blank/over-200-char `idempotency-key` | `INVALID_ARGUMENT` | `A value in the request is not valid.` |
| Write setting a read-only column (such as identity) | `INVALID_ARGUMENT` | `The request sets a column that is read-only.` |
| Write omitting part of the primary key | `INVALID_ARGUMENT` | `The request does not carry the whole primary key.` |
| `Update` setting no non-key column | `INVALID_ARGUMENT` | `An update must set at least one non-key column.` |
| Duplicate `idempotency-key` metadata | `INVALID_ARGUMENT` | `The idempotency-key metadata must carry exactly one value.` |
| `Get` on a missing row, an out-of-scope row, or a table with a `tenant-filter` and a caller without a tenant | `NOT_FOUND` | `No row matches the supplied key.` All three cases return the same text. |
| Unknown, hidden, or denied table, disabled writes, or `List`, `Stream`, or a write on a table with a `tenant-filter` and a caller without a tenant | `UNIMPLEMENTED` | `Method is unimplemented.` The server refuses these before decoding the request. |
| Read-only caller, database login lacking permission, `policy-self-deny`, or `policy-write-scope` | `PERMISSION_DENIED` | The caller can't run that write; read-only callers fail before decoding. |
| Write breaking stored data rules (foreign key, check constraint, disallowed state change) | `FAILED_PRECONDITION` | `The write breaks a rule the stored data must meet.` Retrying won't help until the data changes. |
| Missing `idempotency-key` on an `operation-id: required` table | `FAILED_PRECONDITION` | `OPERATION_ID_REQUIRED: this write requires an operation id.` |
| Reused `idempotency-key` on a different write | `ALREADY_EXISTS` | `OPERATION_ID_REUSED: this operation id was already used for a different write.` |
| Write conflict (unique key, version mismatch, in-flight conflict, or deadlock) | `ABORTED` | `The write conflicts with the current state of the row; reload and retry.` |
| Client cancelled the call | `CANCELLED` | The client cancelled the request before it finished. |
| Client deadline elapsed or database statement timeout | `DEADLINE_EXCEEDED` | The deadline or statement time limit ran out; statement timeouts may be retried. |
| Read overtaken by a [schema reload](/BifrostQL/concepts/schema-generation/) | `UNAVAILABLE` | The schema reloaded mid-request; retry (`UNAVAILABLE` fits gRPC retry policies, while `ABORTED` stays for write conflicts). |
| Any other fault (including [a change waiting for approval](/BifrostQL/guides/approval-workflows/)) | `INTERNAL` | `The gRPC request could not be completed.` The server log holds the reason. |

## Related

- [Protocol Adapters](/BifrostQL/concepts/protocol-adapters/): shared auth and execution across adapters.
- [gRPC Schema Contract](/BifrostQL/concepts/grpc-schema-contract/): field-number compatibility, manifest format, and export code.
- [Authentication](/BifrostQL/guides/authentication/): JWT bearer setup and `JwtSettings:Bearer`.
- [Mutations](/BifrostQL/guides/mutations/): write rules and operation ids.
- [Queries](/BifrostQL/guides/queries/): filtering, sorting, and `max-query-rows`.
- [Schema Generation](/BifrostQL/concepts/schema-generation/): cached model load and reload behavior.
- [Metadata Keys](/BifrostQL/reference/metadata-keys/): table rules like `tenant-filter`, `grpc-write`, and `visibility`.
- [Host Options Reference](/BifrostQL/reference/host-options/): server-level configuration options.
