---
title: "Binary WebSocket Transport for GraphQL"
description: "Mount /bifrost-ws, run concurrent GraphQL queries and safe write retries from TypeScript, stream large responses, and handle reconnects."
---

Picture a warehouse app that keeps one screen open all day, asks for `customers` and `orders` over and over, and loses Wi-Fi in the back aisle. BifrostQL's binary WebSocket transport sends GraphQL queries and responses as protobuf (Protocol Buffers, a binary format) frames over one persistent socket. One connection carries concurrent requests, reconnects after a drop, and lets an interrupted write retry safely without creating a second order when the table accepts operation ids. For small browser-tab queries or generic GraphQL clients, stay on JSON over HTTP in [Queries](/BifrostQL/guides/queries/).

## Mount and run your first two queries

These steps use the sample `shop` database from [`shop.sql`](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/quickstart/db/shop.sql), which holds `customers`, `products`, `orders` (split across the `west` and `east` regions), and `order_items`, with a bearer-authenticated caller.

Before you start, you need:

- An ASP.NET Core project with the `BifrostQL.Server` and `BifrostQL.SqlServer` packages (the [Quickstart](/BifrostQL/getting-started/) makes one).
- The `shop` database loaded from `shop.sql` into your SQL Server.
- Bash with `openssl`, Git, pnpm, and Node.js 24 or newer, which runs `.ts` files as they are.

### 1. Mount the server

`UseBifrostBinary()` serves `/graphql`'s schema at `/bifrost-ws` and reads the signed-in user attached by ASP.NET Core authentication. With `JwtSettings` filled in, `UseBifrostQL()` checks the bearer token. Mounting `UseBifrostBinary()` before authentication makes every caller anonymous, so call `UseWebSockets()`, `UseBifrostQL()`, and then `UseBifrostBinary()` in `Program.cs`:

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.SqlServer;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration));
builder.Services.AddBifrostEngine();

var app = builder.Build();
app.UseWebSockets();
app.UseBifrostQL();
app.UseBifrostBinary();
app.Run();
```

Configure `appsettings.json`. The metadata rule `dbo.orders { tenant-filter: region }` names the table, then what holds for it in braces: each caller gets only the orders whose `region` is the `bifrost:tenant` value in their token. See [Metadata keys](/BifrostQL/reference/metadata-keys/) for more rules.

```json
{
  "ConnectionStrings": {
    "bifrost": "Server=localhost;Database=shop;User Id=sa;Password=xxx;TrustServerCertificate=True"
  },
  "BifrostQL": {
    "Path": "/graphql",
    "Metadata": [
      "dbo.orders { tenant-filter: region }"
    ]
  },
  "JwtSettings": {
    "Bearer": {
      "Issuer": "shop-local",
      "Audience": "shop"
    }
  }
}
```

Generate a signing key and start the host on port 5000. A shared key is for tests and development only; in production, set `JwtSettings:Bearer:Authority` to your identity provider.

```bash
export SHOP_KEY=$(openssl rand -hex 32)
echo "$SHOP_KEY"
JwtSettings__Bearer__SigningKey="$SHOP_KEY" dotnet run --urls http://localhost:5000
```

### 2. Mint a local token

A second terminal doesn't have `SHOP_KEY` yet. Export the same value that `echo "$SHOP_KEY"` printed in the first terminal (`export SHOP_KEY="<that value>"`); a new random key would make a token the host refuses. This key is for a local try only. Then sign an eight-hour bearer token for `west`:

```bash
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

### 3. Build, pack, and install the client

Neither `@bifrostql/binary-client` nor `@bifrostql/codegen` is published on npm yet; both live in the repository under `packages/bifrost-binary-client` and `packages/bifrost-codegen`. Clone, build, and pack the client into an app folder:

```bash
git clone https://github.com/standardbeagle/BifrostQL.git
cd BifrostQL
pnpm install
pnpm --filter @bifrostql/binary-client run build
mkdir -p ../warehouse-app
pnpm --filter @bifrostql/binary-client pack --pack-destination ../warehouse-app
```

Install the tarball and `ws` in that app:

```bash
cd ../warehouse-app
npm init -y
npm pkg set type=module
npm install ./bifrostql-binary-client-*.tgz ws
```

### 4. Run two queries on one socket

The client puts both queries on the one socket, so several requests share the connection and each answer finds its own request; `Promise.all` only waits for both answers. Pass the `ws` package, so the token travels with the connection. In browsers, leave out `WebSocket` and `headers`, because a browser can't send headers on a WebSocket; it sends same-origin cookies by itself. Production addresses use `wss://`.

Save `first.ts`:

```ts
import WebSocket from "ws";
import { BifrostBinaryClient } from "@bifrostql/binary-client";

const client = new BifrostBinaryClient({
  url: process.env.SHOP_URL ?? "ws://localhost:5000/bifrost-ws",
  headers: { Authorization: `Bearer ${process.env.TOKEN}` },
  WebSocket,
});
await client.connect();

const [customers, orders] = await Promise.all([
  client.query("{ customers { data { id name } } }"),
  client.query("{ orders { data { id region status } } }"),
]);
console.log(JSON.stringify(customers.data));
console.log(JSON.stringify(orders.data));

client.close();
```

Run `node first.ts` as `west`:

```json
{"customers":{"data":[{"id":1,"name":"Ada Park"},{"id":2,"name":"Ben Ortiz"},{"id":3,"name":"Chloe Webb"}]}}
{"orders":{"data":[{"id":1,"region":"west","status":"open"},{"id":3,"region":"west","status":"shipped"},{"id":4,"region":"west","status":"open"}]}}
```

Switch with `export TOKEN=$(token east)` and run `node first.ts` again:

```json
{"customers":{"data":[{"id":1,"name":"Ada Park"},{"id":2,"name":"Ben Ortiz"},{"id":3,"name":"Chloe Webb"}]}}
{"orders":{"data":[{"id":2,"region":"east","status":"shipped"},{"id":5,"region":"east","status":"open"}]}}
```

Without a token, `connect()` fails with `Error: WebSocket connection failed` because the server refuses the upgrade with HTTP `401`. Calling `client.close()` permanently closes that instance, stops auto-reconnect, and fails active streams with `"Connection closed: client closed"`, so create a new `BifrostBinaryClient` for a fresh socket.

GraphQL errors arrive in `result.errors` alongside index-aligned codes in `result.errorCodes` (matching HTTP's `extensions.code`, or `""` when absent). Branch on `result.errorCodes`, never the message text: a field typo like `nope` on `customers` returns `"Cannot query field 'nope' on type 'customers'. Did you mean 'name'?"` with `FIELDS_ON_CORRECT_TYPE`, and writing to a read-only table returns `"Access denied by authorization policy."` with `ACCESS_DENIED`.

## Mutations

When Wi-Fi drops after submitting an order, the client rejects the in-flight write because it can't tell whether your database committed it. An operation id (a unique key per write) lets your app resend safely after reconnecting; if the first attempt committed, the server replays that result instead of inserting a duplicate. See [Operation ids](/BifrostQL/guides/mutations/#operation-ids).

<details>
<summary>Table required for operation ids</summary>

Create `operation_ids` in `shop`:

```sql
CREATE TABLE operation_ids (
  tenant NVARCHAR(200) NOT NULL,
  caller NVARCHAR(200) NOT NULL,
  operation_id NVARCHAR(200) NOT NULL,
  field_name NVARCHAR(128) NOT NULL,
  table_name NVARCHAR(200) NOT NULL,
  action NVARCHAR(50) NOT NULL,
  target_key NVARCHAR(400) NOT NULL,
  input_hash NVARCHAR(100) NOT NULL,
  result NVARCHAR(MAX) NULL,
  created_at DATETIME2 NOT NULL,
  PRIMARY KEY (tenant, caller, operation_id, field_name)
);
```

</details>

Update `Metadata` in `appsettings.json` to enable `operation-id`, point the root store at `dbo.operation_ids`, and hide that table, then restart the host:

```json
"Metadata": [
  "dbo.orders { tenant-filter: region; operation-id: optional }",
  ":root { operation-id-store: dbo.operation_ids }",
  "dbo.operation_ids { visibility: hidden }"
]
```

If a metadata rule is invalid, the host still starts, but every GraphQL request to that endpoint returns HTTP 200 with `The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem.` and the server log names the table, key, and reason.

Switch back with `export TOKEN=$(token west)` and save `retry.ts`:

```ts
import { setTimeout as wait } from "node:timers/promises";
import WebSocket from "ws";
import { BifrostBinaryClient } from "@bifrostql/binary-client";

const client = new BifrostBinaryClient({
  url: process.env.SHOP_URL ?? "ws://localhost:5000/bifrost-ws",
  headers: { Authorization: `Bearer ${process.env.TOKEN}` },
  WebSocket,
  requestTimeoutMs: 10_000,
});

async function placeOrder(input: object) {
  const operationId = crypto.randomUUID(); // one id for the order, the same on every try
  for (let attempt = 1; ; attempt++) {
    try {
      await client.connect(); // returns at once when the socket is open
      return await client.mutate(
        "mutation ($input: Insert_orders!) { orders(insert: $input) }",
        { input },
        { operationId },
      );
    } catch (error) {
      console.log(`Try ${attempt}: ${(error as Error).message}`);
      if (attempt === 5) throw error;
      await wait(attempt * 500);
    }
  }
}

const result = await placeOrder({ customer_id: 1, region: "west", status: "open" });
console.log(result.errors.length > 0 ? result.errors : JSON.stringify(result.data));
client.close();
```

On a steady line, `node retry.ts` prints:

```json
{"orders":6}
```

You won't see `Try 1` on a good line. We tested the drop with a small relay that cut the line after the order was sent and before the answer returned; attempt 1 rejected, and attempt 2 replayed the committed result without inserting a second row:

```text
Try 1: Mutation for request 1 was interrupted by a reconnect and was not automatically retried to avoid double execution.
{"orders":7}
```

Checking SQL shows only those two new orders (`6 west open`, `7 west open`) and `2` rows in `operation_ids`:

```sql
SELECT id, region, status FROM orders WHERE id > 5;
SELECT COUNT(*) FROM operation_ids;
```

This sample keeps the id in memory, so after a restart of the app a new call is a new order. An app that must survive that stores the id with the order.

Refusals match HTTP: `OPERATION_ID_REQUIRED` returns `"This write requires an operation id."`, `OPERATION_ID_REUSED` returns `"This operation id was already used for a different write."`, and `OPERATION_ID_UNSUPPORTED`, `OPERATION_ID_ANONYMOUS`, and `INVALID_VALUE` cover unsupported tables, anonymous callers, and blank or over-long ids.

### Per-request options

The third argument of `query()` and `mutate()` takes an `AbortSignal` or an options object; `stream()` and `streamMutation()` take the object without `signal`.

| Option | Methods | Behavior |
|---|---|---|
| `signal` | `query`, `mutate` | Cancellation signal that rejects with `AbortError`; with no wire cancel frame, the server finishes the work and the slot stays busy until the last frame arrives. |
| `operationId` | all four | Per-write replay key; omit it to send none, because an empty string fails with `INVALID_VALUE`. |
| `operationName` | all four | Operation name selected from a multi-operation GraphQL document. |
| `headers` | all four | Per-request headers: `Idempotency-Key` (any case) maps to `operationId`, `Content-Type` and `Accept` are ignored, and any other header or conflicting `operationId` throws `TypeError` before sending. |

Unsupported headers throw before sending, for example: `The binary transport cannot carry the "X-Trace" request header: only Idempotency-Key has a per-request field. Identity and profile are read from the WebSocket upgrade request.` Because `Authorization`, cookies, `X-BifrostQL-Profile`, and `?profile=` are read once on upgrade, reconnect to change them.

The client can't send GraphQL request `extensions` or a persisted `documentId`, because the binary transport doesn't support either.

## Streaming a file

The server finishes database execution and JSON serialization before sending, splitting payloads over `chunkThreshold` (64 KB default) into verified chunks. `query()` and `mutate()` acknowledge chunks immediately and reassemble JSON in memory. `client.stream()` and `client.streamMutation()` return an `AsyncIterableIterator<StreamChunk>` with `requestId`, 0-based `sequence`, `totalChunks`, `bytes`, and `isLast`; they reorder out-of-order chunks and acknowledge each one only as your loop consumes it.

<details>
<summary>Table and seed row for the file-streaming sample</summary>

Add `documents` with one 200,000-byte row to `shop`, then restart the host:

```sql
CREATE TABLE documents (
  id INT IDENTITY PRIMARY KEY,
  content VARBINARY(MAX) NOT NULL
);
INSERT INTO documents (content)
VALUES (CAST(REPLICATE(CAST('A' AS VARCHAR(MAX)), 200000) AS VARBINARY(MAX)));
```

</details>

Each chunk's `bytes` is a slice of UTF-8 GraphQL JSON (`{"data": ...}`), so you can write JSON exports directly to disk or base64-decode a blob column. `document.ts` itself keeps all chunks in memory, because it decodes the whole answer at once. Save `document.ts`:

```ts
import { writeFile } from "node:fs/promises";
import WebSocket from "ws";
import { BifrostBinaryClient } from "@bifrostql/binary-client";

const client = new BifrostBinaryClient({
  url: process.env.SHOP_URL ?? "ws://localhost:5000/bifrost-ws",
  headers: { Authorization: `Bearer ${process.env.TOKEN}` },
  WebSocket,
});
await client.connect();

const parts: Uint8Array[] = [];
for await (const chunk of client.stream("{ documents(filter: { id: { _eq: 1 } }) { data { content } } }")) {
  console.log(`chunk ${chunk.sequence + 1} of ${chunk.totalChunks}: ${chunk.bytes.length} bytes`);
  parts.push(chunk.bytes);
}
const answer = JSON.parse(Buffer.concat(parts).toString("utf8"));
const file = Buffer.from(answer.data.documents.data[0].content, "base64");
await writeFile("./document.bin", file);
console.log(`document.bin: ${file.length} bytes`);

client.close();
```

Running `node document.ts` prints:

```text
chunk 1 of 5: 65528 bytes
chunk 2 of 5: 65536 bytes
chunk 3 of 5: 65536 bytes
chunk 4 of 5: 65536 bytes
chunk 5 of 5: 4580 bytes
document.bin: 200000 bytes
```

Blobs stay base64 in JSON, making the JSON larger than the raw file. Concatenating `bytes` gives identical JSON whether chunked or not, and envelope errors throw before yielding any chunk.

Once `ackWindow` chunks are unacknowledged (8 by default, about 512 KB), the server pauses for up to `ackTimeout`. If that 60 s default expires, the server abandons only that response with `CHUNK_ACK_TIMEOUT` and keeps the socket open; with a 2 s timeout, the message is `No chunk acknowledgement within 2 seconds; the response was abandoned.` Resending re-runs the query.

Always end a stream early with `break` or `iterator.return()` instead of leaving it suspended, so the client acknowledges held chunks and discards the rest rather than pinning server memory until close. On streams, `requestTimeoutMs` resets per chunk received or acknowledged and pauses while unread chunks wait for your loop, while `idleTimeout` counts every client frame including acknowledgements.

## Sign-in

`/bifrost-ws` inherits authentication from its GraphQL endpoint. With multiple GraphQL endpoints, pass `graphqlPath`; a null or unregistered path throws `InvalidOperationException` at mount time, and an unmatched mount fails closed.

`UseBifrostQL()` guards every route by default under `BifrostAuthGateScope.AllRoutes`, so it turns an anonymous upgrade away with HTTP `401` for API clients or an OIDC redirect for browsers before `/bifrost-ws` runs. To allow anonymous callers, either set `DisableAuth` on the GraphQL endpoint, or set `requireAuthentication: false` on `UseBifrostBinary()` and move `UseBifrostQL()` off `AllRoutes` (such as `BifrostAuthGateScope.BifrostRoutes` or `UseBifrostEndpoints()`).

Behind `BifrostRoutes`, `UseBifrostEndpoints()`, or custom auth, `UseBifrostBinary()` accepts the upgrade and closes callers without a valid Bifrost identity with `1008` (`"Authentication required"`) before reading a frame. Revoked or expired local sessions close with `1008` (`"Session ended"`), and sessions awaiting MFA enrollment close with `"Second factor required"`.

### Cross-origin browsers

Browser WebSocket handshakes bypass HTTP CORS, so ASP.NET Core CORS alone won't permit another origin on `/bifrost-ws`. To prevent Cross-Site WebSocket Hijacking (CSWSH, where another site opens a socket with the user's cookies), the server checks `Origin` before upgrading:

- **No `Origin` header**: Non-browser clients like Node.js pass.
- **`allowedOrigins` is `null` or empty**: Only same-origin browser requests (matching scheme, host, and port) pass.
- **`allowedOrigins` is set**: `Origin` must match case-insensitively; unlisted origins get HTTP `403`, including the server's own origin unless listed too.

```csharp
app.UseBifrostBinary(
    allowedOrigins: new[] { "https://app.example.com", "https://api.example.com" },
    graphqlPath: "/graphql");
```

## Auto-reconnect

After an abnormal drop, the client opens a new socket with exponential backoff (100 ms start, factor 2, 30 s cap, 25% jitter). After a host restart, reconnects succeed, logging messages such as `Reconnected on attempt 4`, and queries started while down are answered once back.

Sent chunks stay per connection, so nothing resumes across a reconnect:

- **In-flight queries** re-send from the start, dropping partial chunks.
- **In-flight mutations** reject because they may have committed; retry with the same `operationId` as in `retry.ts`.
- **In-flight streams** fail if they already yielded chunks; otherwise they re-send like queries or reject like mutations.

```ts
const client = new BifrostBinaryClient({
  url: "ws://localhost:5000/bifrost-ws",
  autoReconnect: true,            // default
  maxReconnectAttempts: 10,       // default Infinity
  onReconnect: (attempt) => console.log(`Reconnected on attempt ${attempt}`),
  onReconnectFailed: (attempts, err) =>
    console.error(`Gave up after ${attempts} attempts: ${err.message}`),
});
```

If the host is down on the initial `connect()`, it rejects right away; auto-reconnect starts only after the first open. Normal close `1000` or `client.close()` never reconnects. On `1002` (`ProtocolError`), the client rejects in-flight requests without replay while still reconnecting. When `maxReconnectAttempts` runs out, pending requests reject with the last error and `onReconnectFailed` fires.

## Limits, concurrency, and cancellation

One socket runs up to 16 concurrent requests. `@bifrostql/binary-client` queues extras first-in, first-out (45 concurrent queries all succeed) and resends requests refused with `TOO_MANY_CONCURRENT_REQUESTS`.

Pass an `AbortSignal` to cancel a slow request; aborting rejects with `AbortError`, and exceeding `requestTimeoutMs` rejects with `Request 1 timed out` (naming the request id):

```ts
const controller = new AbortController();
const timer = setTimeout(() => controller.abort(), 5_000);

try {
  const result = await client.query(
    "{ orders { data { id region status } } }",
    undefined,
    controller.signal,
  );
  console.log(result.data);
} catch (err) {
  if (err instanceof Error && err.name === "AbortError") {
    console.warn("Query aborted by caller");
  } else {
    console.error("Query failed or timed out:", err);
  }
} finally {
  clearTimeout(timer);
}
```

- **Concurrent sockets**: Each open socket takes one of the mount's `maxConnections` slots (100 default) before upgrade and auth, returning HTTP `503` past the cap. Reuse one client per browser tab, or per signed-in user in a server process, or raise `maxConnections`. The identity is fixed when the socket opens, so never share one client between users.
- **Frame and request size**: Frames over 4 MiB close with `1002` and `"Malformed frame"`. The client chunks larger requests, such as a 6 MB write, up to 64 MiB (`67,108,864` bytes) per request and 128 MiB per connection. Requests over 64 MiB fail before sending, for example: `Request is 68157535 bytes, over the server's 67108864-byte reassembly limit; it was not sent.`

## Codegen

`@bifrostql/codegen` reads a local `.proto` file and writes one TypeScript interface per message plus `index.ts`. The server doesn't publish its `.proto` text, so the CLI has no `--endpoint` flag (passing `--endpoint` or `--header` exits with code 2).

Generate `.proto` by adding this to `Program.cs` after `builder.Build()`, check the file in, then build and run the CLI from the cloned repository:

```csharp
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;

var reads = app.Services.GetRequiredService<IQueryIntentExecutor>();
var model = await reads.GetModelAsync(null, new Dictionary<string, object?>());
Directory.CreateDirectory("schema");
await File.WriteAllTextAsync("schema/bifrost.proto", ProtoSchemaGenerator.GenerateProto(model));
```

```bash
pnpm --filter @bifrostql/codegen run build
node packages/bifrost-codegen/dist/cli.js --proto-file ./schema/bifrost.proto --out ./generated
```

| Flag | Behavior |
|---|---|
| `--proto-file <path>` | Local `.proto` file to read. |
| `--grants <path>` | Saved `_policyGrants` query response for authorization grants; requires `--proto-file` and emits `grants.ts` (`Grant` and `GRANTS`), re-exported from `index.ts`. |
| `--out <dir>` | Output directory (default `./generated`). |
| `-h`, `--help` | Usage help. |

Each table interface appends `Row` to the GraphQL name, so `customers` gives `customersRow` and `Users` gives `UsersRow`. On `shop`, codegen emits one file per table (`customersRow.ts`, `productsRow.ts`, `ordersRow.ts`, `order_itemsRow.ts`), `BifrostMessage.ts`, and `index.ts`. Here is `customersRow.ts`:

```ts
// AUTO-GENERATED by @bifrostql/codegen — do not edit

export interface customersRow {
  id: number;
  name: string;
  email: string;
}
```

Generated fields match JSON rows:

- `int64` (`bigint`) and `decimal` columns such as `products.price` become `string` to preserve exact precision.
- `bytes` columns (`binary`, `varbinary`, `image`) become base64 `string` values.
- `oneof` members (a protobuf union where at most one field is set, like `<table>_row` on `BifrostMessage`) become optional properties.

## Reference

### `UseBifrostBinary` options

| Parameter | Type | Default | Behavior |
|---|---|---|---|
| `path` | `string` | `"/bifrost-ws"` | Mount path prefix. |
| `chunkThreshold` | `int` | `64 * 1024` | Positive byte limit above which payloads chunk. |
| `ackWindow` | `int` | `8` | Positive unacknowledged-chunk cap before pausing. |
| `allowedOrigins` | `string[]?` | `null` | Allowed browser origins; `null` allows same-origin only. |
| `graphqlPath` | `string?` | `null` | Served GraphQL path; required with multiple endpoints. |
| `requireAuthentication` | `bool?` | `null` | Auth override (`null` inherits, `true` forces sign-in, `false` allows anonymous callers when `UseBifrostQL` is off `AllRoutes`). |
| `maxConnections` | `int` | `100` | Concurrent socket cap per mount before HTTP `503`. |
| `firstFrameTimeout` | `TimeSpan?` | `30 s` | Non-negative first-frame limit. |
| `idleTimeout` | `TimeSpan?` | `10 min` | Non-negative inter-frame limit. |
| `ackTimeout` | `TimeSpan?` | `60 s` | Positive full-window wait before `CHUNK_ACK_TIMEOUT`; disabling it leaves `idleTimeout` to bound stalled responses. |
| `writeTimeout` | `TimeSpan?` | `30 s` | Non-negative per-write limit; expiry aborts the socket and frees its slot. |

When either `firstFrameTimeout` or `idleTimeout` expires, the server sends `1008` and aborts the socket if close isn't echoed in 5 s.

### `BifrostClientOptions`

| Option | Type | Default | Behavior |
|---|---|---|---|
| `url` | `string` | *(required)* | Endpoint URL (`ws://` or `wss://`). |
| `headers` | `Record<string, string>` | `undefined` | Upgrade headers (pair with `ws` in Node.js; ignored in browsers). |
| `requestTimeoutMs` | `number` | `30_000` | Per-request timeout in ms; resets per chunk on streams. |
| `WebSocket` | `IWebSocketConstructor` | `globalThis.WebSocket` | Custom constructor (pass `ws` in Node.js for headers). |
| `onOpen` | `() => void` | `undefined` | Socket-open callback. |
| `onClose` | `(code: number, reason: string) => void` | `undefined` | Normal-close or retry-exhausted callback. |
| `onError` | `(error: Error) => void` | `undefined` | Connection or protocol error callback. |
| `onChunkProgress` | `(requestId: number, received: number, total: number) => void` | `undefined` | Per-chunk callback for `query()`/`mutate()` (skipped on single frames). |
| `maxChunkedResponseBytes` | `number` | `67_108_864` | Max declared `total_bytes` for chunked unary responses. |
| `autoReconnect` | `boolean` | `true` | Automatic reconnect after abnormal closes. |
| `maxReconnectAttempts` | `number` | `Infinity` | Reconnect ceiling before rejecting pending requests. |
| `backoff` | `BackoffPolicy` | `new ExponentialBackoff()` | Retry delay policy (100 ms start, factor 2, 30 s cap, 25% jitter). |
| `onReconnect` | `(attempt: number) => void` | `undefined` | Reconnect callback with succeeding attempt number. |
| `onReconnectFailed` | `(attempts: number, error: Error) => void` | `undefined` | Callback when `maxReconnectAttempts` runs out. |

<details>
<summary>How the bytes travel</summary>

This section covers the wire contract for custom binary clients.

**Envelope fields:**

- Requests send `query` in protobuf field 3, `variables` in field 4, `operation_id` in field 15, and `operation_name` in field 16. The server ignores `operation_id` on upgrade headers.
- Responses send GraphQL `errors` in field 6 and aligned `error_codes` in field 14 (omitted when none carry a code, so older servers decode `""`). Replies with both data and errors keep `extensions.code` and `path` inside the JSON payload.
- Transport refusals send `error_code` in field 13, exposed as `BinaryErrorCode` in `BifrostQL.Server` and `@bifrostql/binary-client`:

| `BinaryErrorCode` | Meaning |
|---|---|
| `TOO_MANY_CONCURRENT_REQUESTS` | All 16 slots are busy; the request didn't run, so resend when one finishes. |
| `REQUEST_ID_IN_FLIGHT` | Another active request owns that `request_id`; resend with a fresh id. |
| `CHUNK_ACK_TIMEOUT` | The consumer missed `ackTimeout` on a full window; only that response failed, and resending re-runs it. |

**Chunking, acks, and NACKs:**

- Every active `request_id` must stay unique until all chunks of its response are acknowledged.
- Single-frame answers arrive in a `Result` frame; larger payloads split into `Chunk` frames with a CRC32 checksum (a 32-bit checksum catching corruption). Each chunk slices the serialized protobuf message, and stripping its envelope makes chunk 1 slightly shorter than subsequent 65,536-byte chunks.
- Requests over 4 MiB split into 1 MiB `Chunk` frames. The server grows upload buffers only from arrived bytes (never `total_bytes`), rejects short final chunks, charges 64 bytes per held chunk against the 128 MiB cap until assembled or dropped, keeps reassembled requests counted until execution finishes, takes a concurrency slot on the last chunk, and opens no transfer on a refused first chunk. The server sends upload acks that `@bifrostql/binary-client` ignores.
- Sending more than `4 * ackWindow` unconsumed `ChunkAck` frames, or a `ChunkNack` past the last chunk, closes the socket with `1002` (`ProtocolError`).
- Sending more than 5 `ChunkNack` frames on one chunk sequence sends an `Error` frame and closes the socket with `1008` (`PolicyViolation`, `"Chunk retransmission limit exceeded"`).
- Read, write, close-handshake, and ack deadlines use `TimeProvider`; upload-reassembly and retransmit-buffer expiry use the system tick count.

**HTTP and WebSocket close statuses:**

| Status / code | Phase | Cause |
|---|---|---|
| HTTP `401` or redirect | Handshake | Outer `UseBifrostQL()` (`AllRoutes`) blocked an anonymous upgrade. |
| HTTP `403` | Handshake | Browser `Origin` wasn't same-origin or in `allowedOrigins`. |
| HTTP `503` | Handshake | Mount reached `maxConnections`. |
| WS `1008 PolicyViolation` | Post-upgrade | `"Authentication required"`, `"Session ended"`, `"Second factor required"`, `"Read deadline exceeded"`, or `"Chunk retransmission limit exceeded"`. |
| WS `1002 ProtocolError` | Connected | Frame over 4 MiB (`"Malformed frame"`), decode failure, bad `ChunkNack`, over `4 * ackWindow` unconsumed acks, or unhandled fault. |
| WS `1003 InvalidMessageType` | Connected | Client sent a text frame (`"Only binary frames are supported"`). |
| WS `1001 EndpointUnavailable` | Connected | Socket error during a server write. |
| `Error` frame (`CHUNK_ACK_TIMEOUT`) | Connected | Consumer missed `ackTimeout` on a full ack window; only that response failed. |

</details>

<details>
<summary>Server internals for hook and resolver authors</summary>

Each request runs in its own DI scope covering local-auth checks, identity projection, and execution. The scope disposes after serialization before the first frame sends, so chunked responses hold no `DbContext` or database connection.

Each request gets its own `HttpContext` (seen by `IBifrostAuthContextFactory`, grant resolvers, hooks, and `IHttpContextAccessor`) built from a one-time upgrade snapshot:

- **Copied from upgrade**: Method, scheme, protocol, path, path base, query string, headers, connection id, local and remote IPs and ports, client certificate, `ITlsHandshakeFeature`, trace id, `GetEndpoint()`, pre-mount `RouteValues`, and a shallow copy of `Items` whose shared mutable values must be thread-safe or unmodified.
- **Per-request or unavailable**: `RequestServices` uses the request DI scope, `User` holds the connection principal refreshed on local-auth revalidation, `RequestAborted` is per request, `Response` writes go to `Stream.Null`, `Session` throws because `ISession` isn't thread-safe, and custom upgrade features are omitted.

Pre-upgrade `AsyncLocal` values (`Baggage.Current`, tenant or impersonation `AsyncLocal`s, and logging scopes) don't flow into requests; `Activity.Current` with its Activity baggage and current cultures carry over. Store per-connection state in `Items` at upgrade time or derive it from `HttpContext`.

</details>

## Related

- [GraphQL API Authentication and OIDC](/BifrostQL/guides/authentication/): configure JWT tokens, cookies, or OIDC before deploying.
- [GraphQL Insert, Update, Upsert, Delete](/BifrostQL/guides/mutations/): configure `operation-id` rules and log tables for safe retries.
- [Protocol Adapters: One Secure Query Pipeline](/BifrostQL/concepts/protocol-adapters/): see how front doors share one auth and query pipeline.
- [Authoring a Custom Protocol Adapter](/BifrostQL/guides/protocol-adapters/): build a custom wire protocol on BifrostQL.
