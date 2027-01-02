---
title: "Binary WebSocket Transport for GraphQL"
description: "Mount /bifrost-ws, run concurrent GraphQL queries and safe write retries from TypeScript, stream large responses, and handle reconnects."
---

Suppose you're building a warehouse app. One screen stays open all day, pulling `customers` and `orders` over and over. Then someone walks into the back aisle, and the Wi-Fi drops right after they hit submit.

That's the problem BifrostQL's binary WebSocket transport solves. It sends GraphQL queries and responses as protobuf (Protocol Buffers, a binary format) frames over one persistent socket. One connection carries concurrent requests, reconnects after a drop, and lets an interrupted write retry safely without creating a second order when the table accepts operation ids.

If you only need small browser-tab queries or a generic GraphQL client, stay on JSON over HTTP in [Queries](/BifrostQL/guides/queries/).

## Mount and run your first two queries

Let's wire up `/bifrost-ws` on the sample `shop` database from [`shop.sql`](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/quickstart/db/shop.sql) and run two queries over one socket as a bearer-authenticated caller. That database holds `customers`, `products`, `orders` (split across the `west` and `east` regions), and `order_items`.

Before you start, you need:

- An ASP.NET Core project with the `BifrostQL.Server` and `BifrostQL.SqlServer` packages (the [Quickstart](/BifrostQL/getting-started/) makes one).
- The `shop` database loaded from `shop.sql` into your SQL Server.
- Bash with `openssl`, Git, pnpm, and Node.js 24 or newer, which runs `.ts` files as they are.

### 1. Mount the server

First, we'll add the binary WebSocket endpoint to your ASP.NET Core host. `UseBifrostBinary()` serves `/graphql`'s schema at `/bifrost-ws` and reads the signed-in user attached by ASP.NET Core authentication.

Middleware order matters here. With `JwtSettings` filled in, `UseBifrostQL()` checks the bearer token. If you mount `UseBifrostBinary()` before authentication, every caller looks anonymous, so call `UseWebSockets()`, `UseBifrostQL()`, and then `UseBifrostBinary()` in `Program.cs`:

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

Next, configure `appsettings.json`. The metadata rule `dbo.orders { tenant-filter: region }` names the table, then what holds for it in braces: each caller gets only the orders whose `region` is the `bifrost:tenant` value in their token. See [Metadata keys](/BifrostQL/reference/metadata-keys/) for more rules.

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

Now generate a signing key and start the host on port 5000. Keep a shared key to tests and development only; in production, set `JwtSettings:Bearer:Authority` to your identity provider:

```bash
export SHOP_KEY=$(openssl rand -hex 32)
echo "$SHOP_KEY"
JwtSettings__Bearer__SigningKey="$SHOP_KEY" dotnet run --urls http://localhost:5000
```

### 2. Mint a local token

Leave the server running and open a second terminal. That shell doesn't have `SHOP_KEY` yet, so export the same value that `echo "$SHOP_KEY"` printed in the first terminal (`export SHOP_KEY="<that value>"`). A new random key would make a token the host refuses.

This key is for a local try only. Define the helper and sign an eight-hour bearer token for `west`:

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

With the host up and a token ready, let's get the TypeScript client. Neither `@bifrostql/binary-client` nor `@bifrostql/codegen` is published on npm yet; both live in the repository under `packages/bifrost-binary-client` and `packages/bifrost-codegen`. Clone, build, and pack the client into an app folder:

```bash
git clone https://github.com/standardbeagle/BifrostQL.git
cd BifrostQL
pnpm install
pnpm --filter @bifrostql/binary-client run build
mkdir -p ../warehouse-app
pnpm --filter @bifrostql/binary-client pack --pack-destination ../warehouse-app
```

Now set up that folder and install the tarball alongside `ws`:

```bash
cd ../warehouse-app
npm init -y
npm pkg set type=module
npm install ./bifrostql-binary-client-*.tgz ws
```

### 4. Run two queries on one socket

Let's send `customers` and `orders` at the same time and watch them share one socket. The client puts both queries on the same connection so several requests run side by side and each answer finds its own request; `Promise.all` only waits for both answers.

In Node.js, we pass the `ws` package so the token travels with the connection. In browsers, leave out `WebSocket` and `headers`, because a browser can't send headers on a WebSocket; it sends same-origin cookies by itself. Production addresses use `wss://`.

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

That's `west`'s view: all three customers, and only the three `west` orders. Now let's check the same query as `east`. Switch with `export TOKEN=$(token east)` and run `node first.ts` again:

```json
{"customers":{"data":[{"id":1,"name":"Ada Park"},{"id":2,"name":"Ben Ortiz"},{"id":3,"name":"Chloe Webb"}]}}
{"orders":{"data":[{"id":2,"region":"east","status":"shipped"},{"id":5,"region":"east","status":"open"}]}}
```

Same customers, and now you only see orders `2` and `5` from `east`. Both queries rode one socket, and `/bifrost-ws` enforced the same `tenant-filter` rule as `/graphql`.

What happens if you drop the token? `connect()` fails with `Error: WebSocket connection failed` because the server refuses the upgrade with HTTP `401`. Also note how `first.ts` ends: calling `client.close()` permanently closes that instance, stops auto-reconnect, and fails active streams with `"Connection closed: client closed"`, so create a new `BifrostBinaryClient` for a fresh socket.

When a query hits a GraphQL error, messages arrive in `result.errors` alongside index-aligned codes in `result.errorCodes` (matching HTTP's `extensions.code`, or `""` when absent). Branch on `result.errorCodes`, never the message text. For instance, a field typo like `nope` on `customers` returns `"Cannot query field 'nope' on type 'customers'. Did you mean 'name'?"` with `FIELDS_ON_CORRECT_TYPE`, and writing to a read-only table returns `"Access denied by authorization policy."` with `ACCESS_DENIED`.

## Mutations

Reads are easy to repeat, so what happens when Wi-Fi drops right after you submit an order? The client rejects the in-flight write because it can't tell whether your database committed it.

To make retries safe, give each write an operation id (a unique key per write). After your app reconnects, it resends with that same key. If the first attempt already committed, the server replays that result instead of inserting a duplicate. See [Operation ids](/BifrostQL/guides/mutations/#operation-ids).

First, create the table where BifrostQL stores completed operation ids:

<details>
<summary>Table required for operation ids</summary>

Create `operation_ids` in `shop`:

```sql
CREATE TABLE operation_ids (
  tenant NVARCHAR(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
  caller NVARCHAR(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
  operation_id NVARCHAR(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
  field_name NVARCHAR(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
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

Next, wire that table into `appsettings.json`. Update `Metadata` to enable `operation-id`, point the root store at `dbo.operation_ids`, and hide that table, then restart the host:

```json
"Metadata": [
  "dbo.orders { tenant-filter: region; operation-id: optional }",
  ":root { operation-id-store: dbo.operation_ids }",
  "dbo.operation_ids { visibility: hidden }"
]
```

Keep an eye on the server log after editing rules. If a metadata rule is invalid, the host still starts, and every GraphQL request to that endpoint returns HTTP 200 with `The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem.` The server log names the table, key, and reason.

Let's try a write loop as `west`. Switch back with `export TOKEN=$(token west)` and save `retry.ts`:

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

On a steady line, `node retry.ts` succeeds on attempt 1 and prints the new order id:

```json
{"orders":6}
```

You won't see `Try 1` when the network behaves. To see the drop path in action, we ran a small relay that cut the line after the order went out and before the answer returned. Attempt 1 rejected, and attempt 2 reconnected and replayed the committed result without inserting a second row:

```text
Try 1: Mutation for request 1 was interrupted by a reconnect and was not automatically retried to avoid double execution.
{"orders":7}
```

Checking SQL confirms there are only those two new orders (`6 west open`, `7 west open`) and `2` rows in `operation_ids`:

```sql
SELECT id, region, status FROM orders WHERE id > 5;
SELECT COUNT(*) FROM operation_ids;
```

One catch for production: this sample keeps the id in memory, so after a restart of the app a new call is a new order. An app that must survive restarts stores the id with the order.

Refusals match HTTP: `OPERATION_ID_REQUIRED` returns `"This write requires an operation id."`, and `OPERATION_ID_REUSED` returns `"This operation id was already used for a different write."` For other cases, `OPERATION_ID_UNSUPPORTED`, `OPERATION_ID_ANONYMOUS`, and `INVALID_VALUE` cover unsupported tables, anonymous callers, and blank or over-long ids.

### Per-request options

That `{ operationId }` object in `retry.ts` is the per-request options argument. On `query()` and `mutate()`, the third argument takes an `AbortSignal` or an options object; `stream()` and `streamMutation()` take the object without `signal`.

| Option | Methods | Behavior |
|---|---|---|
| `signal` | `query`, `mutate` | Aborting it rejects the call with `AbortError`; with no wire cancel frame, the server finishes the work and the slot stays busy until the last frame arrives. |
| `operationId` | all four | Per-write replay key that lets retries deduplicate; omit it to send none, because an empty string fails with `INVALID_VALUE`. |
| `operationName` | all four | Selects which operation to run from a multi-operation GraphQL document. |
| `headers` | all four | `Idempotency-Key` (any case) maps to `operationId`, `Content-Type` and `Accept` are ignored, and any other header or conflicting `operationId` throws `TypeError` before sending. |

If you pass an unsupported header, the client throws before sending, for example: `The binary transport cannot carry the "X-Trace" request header: only Idempotency-Key has a per-request field. Identity and profile are read from the WebSocket upgrade request.` Because `Authorization`, cookies, `X-BifrostQL-Profile`, and `?profile=` are read once on upgrade, reconnect whenever you need to change them.

The client also can't send GraphQL request `extensions` or a persisted `documentId`, because the binary transport doesn't support either.

## Streaming a file

Now suppose a query returns a large export or a file blob. The server finishes database execution and JSON serialization before sending, then splits payloads over `chunkThreshold` (64 KB default) into verified chunks.

`query()` and `mutate()` acknowledge chunks right away and reassemble JSON in memory. When you want backpressure, use `client.stream()` or `client.streamMutation()`. Both return an `AsyncIterableIterator<StreamChunk>` with `requestId`, 0-based `sequence`, `totalChunks`, `bytes`, and `isLast`. They reorder out-of-order chunks and acknowledge each one only as your loop consumes it.

Let's add a 200 KB file to `shop` and watch it arrive chunk by chunk:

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

Each chunk's `bytes` is a slice of UTF-8 GraphQL JSON (`{"data": ...}`), so you can write JSON exports directly to disk or base64-decode a blob column. Here, `document.ts` keeps all chunks in memory because it decodes the whole answer at once. Save `document.ts`:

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

Notice those five chunks add up to more than 200,000 bytes. Blobs stay base64 in JSON, which makes the JSON larger than the raw file. Either way, concatenating `bytes` gives identical JSON whether chunked or not, and envelope errors throw before yielding any chunk.

What if your consumer slows down? Once `ackWindow` chunks are unacknowledged (8 by default, about 512 KB), the server pauses for up to `ackTimeout`. If that 60 s default expires, the server abandons only that response with `CHUNK_ACK_TIMEOUT` and keeps the socket open. With a 2 s timeout, the message is `No chunk acknowledgement within 2 seconds; the response was abandoned.` Resending re-runs the query.

If you stop reading a stream early, always exit with `break` or `iterator.return()` instead of leaving it suspended. That lets the client acknowledge held chunks and discard the rest rather than pinning server memory until close. On streams, `requestTimeoutMs` resets per chunk received or acknowledged and pauses while unread chunks wait for your loop, while `idleTimeout` counts every client frame including acknowledgements.

## Sign-in

You didn't have to set up auth separately for `/bifrost-ws` because it inherits authentication from its GraphQL endpoint. With multiple GraphQL endpoints, pass `graphqlPath` so it knows which one to use; a null or unregistered path throws `InvalidOperationException` at mount time, and an unmatched mount fails closed.

By default, `UseBifrostQL()` guards every route under `BifrostAuthGateScope.AllRoutes`, so it rejects an anonymous upgrade with HTTP `401` for API clients or an OIDC redirect for browsers before `/bifrost-ws` runs. To allow anonymous callers, either set `DisableAuth` on the GraphQL endpoint, or set `requireAuthentication: false` on `UseBifrostBinary()` and move `UseBifrostQL()` off `AllRoutes` (such as `BifrostAuthGateScope.BifrostRoutes` or `UseBifrostEndpoints()`).

Behind `BifrostRoutes`, `UseBifrostEndpoints()`, or custom auth, `UseBifrostBinary()` accepts the upgrade and checks the identity before reading a frame. Callers without a valid Bifrost identity close with `1008` (`"Authentication required"`). Revoked or expired local sessions close with `1008` (`"Session ended"`), and sessions awaiting MFA enrollment close with `"Second factor required"`.

### Cross-origin browsers

One browser quirk to watch for: WebSocket handshakes bypass HTTP CORS, so ASP.NET Core CORS alone won't permit another origin on `/bifrost-ws`. To prevent Cross-Site WebSocket Hijacking (CSWSH, where another site opens a socket with the user's cookies), the server checks `Origin` before upgrading:

- **No `Origin` header**: Non-browser clients like Node.js pass.
- **`allowedOrigins` is `null` or empty**: Only same-origin browser requests (matching scheme, host, and port) pass.
- **`allowedOrigins` is set**: `Origin` must match case-insensitively; unlisted origins get HTTP `403`, including the server's own origin unless listed too.

```csharp
app.UseBifrostBinary(
    allowedOrigins: new[] { "https://app.example.com", "https://api.example.com" },
    graphqlPath: "/graphql");
```

## Auto-reconnect

Back to that warehouse screen in the back aisle. After an abnormal drop, the client opens a new socket with exponential backoff (100 ms start, factor 2, 30 s cap, 25% jitter). After a host restart, reconnects succeed, logging messages such as `Reconnected on attempt 4`, and queries started while down are answered once back.

Sent chunks stay per connection, so nothing resumes across a reconnect. Here's what happens to work already in flight:

- **In-flight queries** re-send from the start, dropping partial chunks.
- **In-flight mutations** reject because they may have committed; retry with the same `operationId` as in `retry.ts`.
- **In-flight streams** fail if they already yielded chunks; otherwise they re-send like queries or reject like mutations.

You can tune the retry limit and wire up reconnect callbacks when constructing the client:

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

A few edge cases are worth knowing. Auto-reconnect starts only after the first open, so if the host is down on the initial `connect()`, it rejects right away. Normal close `1000` or `client.close()` never reconnects. On `1002` (`ProtocolError`), the client rejects in-flight requests without replay while still reconnecting. When `maxReconnectAttempts` runs out, pending requests reject with the last error and `onReconnectFailed` fires.

## Limits, concurrency, and cancellation

How much work can one socket handle at once? One socket runs up to 16 concurrent requests. `@bifrostql/binary-client` queues extras first-in, first-out (45 concurrent queries all succeed) and resends requests refused with `TOO_MANY_CONCURRENT_REQUESTS`.

To cancel a slow request on your own deadline, pass an `AbortSignal`. Aborting rejects with `AbortError`, and exceeding `requestTimeoutMs` rejects with `Request 1 timed out` (naming the request id):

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

Two server caps apply across sockets and payloads:

- **Concurrent sockets**: Each open socket takes one of the mount's `maxConnections` slots (100 default) before upgrade and auth, returning HTTP `503` past the cap. Reuse one client per browser tab, or per signed-in user in a server process, or raise `maxConnections`. Because the identity is fixed when the socket opens, never share one client between users.
- **Frame and request size**: Frames over 4 MiB close with `1002` and `"Malformed frame"`. The client chunks larger requests, such as a 6 MB write, up to 64 MiB (`67,108,864` bytes) per request and 128 MiB per connection. Requests over 64 MiB fail before sending, for example: `Request is 68157535 bytes, over the server's 67108864-byte reassembly limit; it was not sent.`

## Codegen

If you want TypeScript types for your tables, `@bifrostql/codegen` reads a local `.proto` file and writes one interface per message plus `index.ts`. The server doesn't publish its `.proto` text, so the CLI has no `--endpoint` flag; passing `--endpoint` or `--header` exits with code 2.

Generate `.proto` from your host by putting the two `using` lines at the top of `Program.cs`, adding the rest after `builder.Build()`, and checking the file in:

```csharp
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;

var reads = app.Services.GetRequiredService<IQueryIntentExecutor>();
var model = await reads.GetModelAsync(null, new Dictionary<string, object?>());
Directory.CreateDirectory("schema");
await File.WriteAllTextAsync("schema/bifrost.proto", ProtoSchemaGenerator.GenerateProto(model));
```

Then build and run the CLI from the cloned repository. `./schema/bifrost.proto` is the file the host just wrote in its own folder, so copy that `schema` folder into the clone first, or pass its path to `--proto-file`:

```bash
pnpm --filter @bifrostql/codegen run build
node packages/bifrost-codegen/dist/cli.js --proto-file ./schema/bifrost.proto --out ./generated
```

| Flag | Behavior |
|---|---|
| `--proto-file <path>` | Reads this local `.proto` file. |
| `--grants <path>` | Reads authorization grants from a saved `_policyGrants` response; requires `--proto-file` and emits `grants.ts` (`Grant` and `GRANTS`), re-exported from `index.ts`. |
| `--out <dir>` | Writes generated files to this directory (default `./generated`). |
| `-h`, `--help` | Prints usage help. |

Each table interface appends `Row` to the GraphQL name, so `customers` gives `customersRow` and `Users` gives `UsersRow`. On `shop`, codegen emits one file per table (`customersRow.ts`, `productsRow.ts`, `ordersRow.ts`, `order_itemsRow.ts`), `BifrostMessage.ts`, and `index.ts`. Here's `customersRow.ts`:

```ts
// AUTO-GENERATED by @bifrostql/codegen — do not edit

export interface customersRow {
  id: number;
  name: string;
  email: string;
}
```

Generated fields match what comes back in JSON rows:

- `int64` (`bigint`) and `decimal` columns such as `products.price` become `string` to preserve exact precision.
- `bytes` columns (`binary`, `varbinary`, `image`) become base64 `string` values.
- `oneof` members (a protobuf union where at most one field is set, like `<table>_row` on `BifrostMessage`) become optional properties.

## Reference

### `UseBifrostBinary` options

| Parameter | Type | Default | Behavior |
|---|---|---|---|
| `path` | `string` | `"/bifrost-ws"` | The endpoint mounts at this path prefix. |
| `chunkThreshold` | `int` | `64 * 1024` | Payloads over this positive byte limit split into chunks. |
| `ackWindow` | `int` | `8` | The server pauses after this positive cap of unacknowledged chunks. |
| `allowedOrigins` | `string[]?` | `null` | Browser origins allowed to connect; `null` allows same-origin only. |
| `graphqlPath` | `string?` | `null` | The served GraphQL path; required with multiple endpoints. |
| `requireAuthentication` | `bool?` | `null` | Auth override (`null` inherits, `true` forces sign-in, `false` allows anonymous callers when `UseBifrostQL` is off `AllRoutes`). |
| `maxConnections` | `int` | `100` | The most sockets one mount holds at once; the next one gets HTTP `503`. |
| `firstFrameTimeout` | `TimeSpan?` | `30 s` | Non-negative first-frame wait limit. |
| `idleTimeout` | `TimeSpan?` | `10 min` | Non-negative inter-frame wait limit. |
| `ackTimeout` | `TimeSpan?` | `60 s` | Positive full-window wait before `CHUNK_ACK_TIMEOUT`; disabling it leaves `idleTimeout` to bound stalled responses. |
| `writeTimeout` | `TimeSpan?` | `30 s` | Non-negative per-write limit; expiry aborts the socket and frees its slot. |

When either `firstFrameTimeout` or `idleTimeout` expires, the server sends `1008` and aborts the socket if close isn't echoed in 5 s.

### `BifrostClientOptions`

| Option | Type | Default | Behavior |
|---|---|---|---|
| `url` | `string` | *(required)* | Endpoint URL (`ws://` or `wss://`). |
| `headers` | `Record<string, string>` | `undefined` | Upgrade headers; pair with `ws` in Node.js (ignored in browsers). |
| `requestTimeoutMs` | `number` | `30_000` | Per-request timeout in ms; it resets per chunk on streams. |
| `WebSocket` | `IWebSocketConstructor` | `globalThis.WebSocket` | Custom constructor; pass `ws` in Node.js for headers. |
| `onOpen` | `() => void` | `undefined` | Fires when the socket opens. |
| `onClose` | `(code: number, reason: string) => void` | `undefined` | Fires on normal close or when retries run out. |
| `onError` | `(error: Error) => void` | `undefined` | Fires on a connection or protocol error. |
| `onChunkProgress` | `(requestId: number, received: number, total: number) => void` | `undefined` | Fires per chunk for `query()`/`mutate()` (skipped on single frames). |
| `maxChunkedResponseBytes` | `number` | `67_108_864` | Caps declared `total_bytes` for chunked unary responses. |
| `autoReconnect` | `boolean` | `true` | Reconnects automatically after abnormal closes. |
| `maxReconnectAttempts` | `number` | `Infinity` | Caps reconnect tries before rejecting pending requests. |
| `backoff` | `BackoffPolicy` | `new ExponentialBackoff()` | Retry delay policy (100 ms start, factor 2, 30 s cap, 25% jitter). |
| `onReconnect` | `(attempt: number) => void` | `undefined` | Fires on reconnect with the succeeding attempt number. |
| `onReconnectFailed` | `(attempts: number, error: Error) => void` | `undefined` | Fires when `maxReconnectAttempts` runs out. |

<details>
<summary>How the bytes travel</summary>

If you're writing a custom binary client, here's the wire contract.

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
- Requests over 4 MiB split into 1 MiB `Chunk` frames. The server grows upload buffers only from arrived bytes (never `total_bytes`), rejects short final chunks, and charges 64 bytes per held chunk against the 128 MiB cap until assembled or dropped. Reassembled requests stay counted until execution finishes; the server takes a concurrency slot on the last chunk, opens no transfer on a refused first chunk, and sends upload acks that `@bifrostql/binary-client` ignores.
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

Each request runs in its own DI scope covering local-auth checks, identity projection, and execution. That scope disposes after serialization before the first frame sends, so chunked responses hold no `DbContext` or database connection.

Each request also gets its own `HttpContext` (seen by `IBifrostAuthContextFactory`, grant resolvers, hooks, and `IHttpContextAccessor`) built from a one-time upgrade snapshot:

- **Copied from upgrade**: Method, scheme, protocol, path, path base, query string, headers, connection id, local and remote IPs and ports, client certificate, `ITlsHandshakeFeature`, trace id, `GetEndpoint()`, pre-mount `RouteValues`, and a shallow copy of `Items` whose shared mutable values must be thread-safe or unmodified.
- **Per-request or unavailable**: `RequestServices` uses the request DI scope, `User` holds the connection principal refreshed on local-auth revalidation, `RequestAborted` is per request, `Response` writes go to `Stream.Null`, `Session` throws because `ISession` isn't thread-safe, and custom upgrade features are omitted.

Pre-upgrade `AsyncLocal` values (`Baggage.Current`, tenant or impersonation `AsyncLocal`s, and logging scopes) don't flow into requests; `Activity.Current` with its Activity baggage and current cultures carry over. Store per-connection state in `Items` at upgrade time or derive it from `HttpContext`.

</details>

## Related

- [GraphQL API Authentication and OIDC](/BifrostQL/guides/authentication/): configure JWT tokens, cookies, or OIDC before deploying.
- [GraphQL Insert, Update, Upsert, Delete](/BifrostQL/guides/mutations/): configure `operation-id` rules and log tables for safe retries.
- [Protocol Adapters: One Secure Query Pipeline](/BifrostQL/concepts/protocol-adapters/): see how front doors share one auth and query pipeline.
- [Authoring a Custom Protocol Adapter](/BifrostQL/guides/protocol-adapters/): build a custom wire protocol on BifrostQL.
