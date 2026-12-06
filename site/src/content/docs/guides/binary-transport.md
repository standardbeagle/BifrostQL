---
title: "Protobuf over WebSocket Transport for GraphQL Queries"
description: "Mount the BifrostQL WebSocket endpoint, run concurrent GraphQL queries from TypeScript, and handle chunked JSON responses, timeouts and reconnects."
---

BifrostQL ships an alternative WebSocket transport that exchanges GraphQL queries and responses as protobuf-encoded binary frames over a single connection. Each request frame carries a `request_id`, the query text, and any variables, allowing multiple in-flight requests to multiplex over one socket. Responses carry the UTF-8 GraphQL JSON payload (`{"data": ...}`) in either a single `Result` frame or a sequence of CRC32-checksummed `Chunk` frames with ACK-windowed backpressure. After a dropped connection, the TypeScript client reconnects automatically and re-sends in-flight queries; see [Auto-reconnect](#auto-reconnect) for what happens to mutations and streams.

## When to use it

| Situation | JSON / HTTP | Binary / WebSocket |
|---|---|---|
| Small, interactive queries from a page load | Standard request/response, easy to cache | Adds WebSocket handshake overhead |
| Large responses (exports, generated reports, rows with blob columns) | Single HTTP response buffered before parsing; blob columns are base64 in JSON | Chunked delivery with CRC32 verification and backpressure so the client can consume chunks incrementally; blob columns remain base64 in the JSON payload |
| Long-lived clients running many concurrent queries (desktop, mobile, services) | Separate HTTP requests (or HTTP/2 streams) with per-request headers | One persistent connection with up to 16 concurrent multiplexed requests |
| Networks with frequent transient drops | Each request fails on its own | Automatic reconnect; queries are re-sent, mutations and started streams fail |
| Public APIs consumed by curl or a generic GraphQL client | Universal tooling | Requires the binary client |

For small interactive queries from a browser tab, stay on JSON over HTTP. Choose WebSocket when the client needs concurrent requests on one connection or wants to consume response chunks incrementally.

## Server setup

Register `IBifrostEngine` with `AddBifrostEngine()` during service configuration, then map the WebSocket endpoint with `UseBifrostBinary()` after `UseWebSockets()` and after the middleware that authenticates requests (`UseBifrostQL()` and `UseBifrostEndpoints()` add `UseAuthentication()` when auth is enabled). The mount's identity gate reads the principal that authentication middleware populates; mounted ahead of it, the gate sees every caller as anonymous and closes every connection on an auth-required endpoint. The default path is `/bifrost-ws`.

```csharp
using BifrostQL.Server;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddBifrostQL(o => o
    .BindStandardConfig(builder.Configuration));
builder.Services.AddBifrostEngine();

var app = builder.Build();

app.UseWebSockets();
app.UseBifrostQL();        // standard JSON endpoint; adds UseAuthentication when auth is on
app.UseBifrostBinary();    // mounts WebSocket endpoint at /bifrost-ws, after authentication

app.Run();
```

The JSON `/graphql` endpoint and the binary `/bifrost-ws` endpoint run side-by-side on the same server, sharing the same schema and module pipeline.

`UseBifrostBinary` accepts these optional parameters:

| Parameter | Type | Default | Range and behavior |
|---|---|---|---|
| `path` | `string` | `"/bifrost-ws"` | Path prefix where the WebSocket middleware is mapped. |
| `chunkThreshold` | `int` | `64 * 1024` (64 KB) | Must be `> 0`. `Result` payloads larger than this are split into `Chunk` frames. |
| `ackWindow` | `int` | `8` | Must be `> 0`. Max unacknowledged chunks in flight before the server pauses sending. Sending more than `4 * ackWindow` unconsumed acks closes the socket with `ProtocolError`. |
| `allowedOrigins` | `string[]?` | `null` | Origins permitted for cross-origin browser handshakes (case-insensitive exact match). `null` or empty restricts browser clients to same-origin; rejected origins receive HTTP 403 before upgrade. |
| `graphqlPath` | `string?` | `null` | Registered GraphQL endpoint path whose schema and auth requirement this mount serves. Required when multiple GraphQL endpoints are registered; `InvalidOperationException` is thrown at mount time if null with multiple endpoints or if the path is not registered. |
| `requireAuthentication` | `bool?` | `null` | Overrides the auth requirement inherited from the served GraphQL endpoint. Leave `null` to inherit; pass `false` to allow anonymous connections or `true` to require an authenticated identity. |
| `maxConnections` | `int` | `100` | Concurrent WebSocket limit for this mount, acquired before upgrade and auth. Upgrades over the cap are refused with HTTP 503. |
| `firstFrameTimeout` | `TimeSpan?` | `30 s` | Must not be negative. Deadline for the first frame after upgrade. Expiry sends a `PolicyViolation` close frame. |
| `idleTimeout` | `TimeSpan?` | `10 min` | Must not be negative. Deadline between frames on an established connection. Expiry sends a `PolicyViolation` close frame. |
| `ackTimeout` | `TimeSpan?` | `60 s` | Must be `> 0` or `ChunkSender.NoAckTimeout`. Time a chunked response waits for the next ack when its window is full. Expiry abandons only that response with an `Error` frame (`CHUNK_ACK_TIMEOUT`). |
| `writeTimeout` | `TimeSpan?` | `30 s` | Must not be negative. Deadline for each frame the server writes. Expiry aborts the socket and releases its admission slot. |

### Authentication

The binary endpoint serves the same schema as a GraphQL endpoint. When `requireAuthentication` is `null` (the default), the mount inherits the authentication requirement of the endpoint it serves — the one named by `graphqlPath`, or the single registered endpoint. Passing an explicit `true` or `false` for `requireAuthentication` overrides that inherited setting. Serving anonymous callers requires an explicit choice: set `DisableAuth` on the endpoint, or pass `requireAuthentication: false` on the mount. A mount that cannot identify the endpoint it serves fails closed and requires authentication.

How an unauthenticated handshake is rejected depends on middleware placement:

- **Behind `UseBifrostQL()` (default `BifrostAuthGateScope.AllRoutes`):** the outer login gate (`UseUiAuth`) runs before `UseBifrostBinary()` and rejects the HTTP upgrade request itself — returning HTTP 401 for non-HTML API requests (such as bearer or JSON clients) or an OIDC login challenge for browser requests — so the socket is never upgraded.
- **Behind `UseBifrostQL(BifrostAuthGateScope.BifrostRoutes)`, `UseBifrostEndpoints()`, or custom auth middleware:** the HTTP upgrade reaches `UseBifrostBinary()`, which accepts the socket, checks the caller through the shared `IBifrostAuthContextFactory`, and immediately closes an anonymous or unprojectable connection with WebSocket close status `PolicyViolation` (`"Authentication required"`) before reading a frame. Nothing executes on that connection.

Set `graphqlPath` whenever more than one GraphQL endpoint is registered. `UseBifrostBinary` throws `InvalidOperationException` at startup when `graphqlPath` is null with several endpoints registered, or names a path no endpoint is registered under.

### Cross-origin browser clients

Browser WebSocket handshakes bypass HTTP CORS checks, so configuring ASP.NET Core CORS alone does not permit a cross-origin browser page to open `/bifrost-ws`. To prevent Cross-Site WebSocket Hijacking (CSWSH) on cookie-authenticated sessions, `BifrostBinaryMiddleware` validates the `Origin` header before upgrading:

- Requests with no `Origin` header (non-browser clients such as Node.js or backend services) are allowed.
- When `allowedOrigins` is `null` or empty, only same-origin browser requests (matching scheme, host, and port) are allowed.
- When `allowedOrigins` is non-empty, the `Origin` header must match one of the configured origins case-insensitively.
- Any disallowed `Origin` is rejected with HTTP `403 Forbidden` before the WebSocket upgrade runs.

```csharp
app.UseBifrostBinary(
    allowedOrigins: new[] { "https://app.example.com" },
    graphqlPath: "/graphql");
```

### Connection limits and deadlines

Each mount has its own admission counter. A connection acquires a slot before the WebSocket upgrade and before the authentication check, because an accepted socket allocates a receive buffer and reassembly budget. Upgrades over `maxConnections` receive HTTP `503 Service Unavailable`.

| Deadline | Default | Scope | On expiry |
|---|---|---|---|
| `firstFrameTimeout` | 30 s | Time from upgrade to the first client frame | Sends `PolicyViolation` close; aborts socket if peer does not echo close within 5 s |
| `idleTimeout` | 10 min | Time between subsequent client frames (acks included) | Sends `PolicyViolation` close; aborts socket if peer does not echo close within 5 s |
| `writeTimeout` | 30 s | Each frame the server sends (results, chunks, upload acks, error and close frames) | Aborts socket immediately and frees the admission slot |
| `ackTimeout` | 60 s | Wait for the next `ChunkAck` while a transfer's ack window is full | Abandons only that response with an `Error` frame (`CHUNK_ACK_TIMEOUT`); connection stays open |

A client that sends more than `4 * ackWindow` unconsumed acks, or a `ChunkNack` for a sequence past the last chunk, is closed with `ProtocolError`. A client that NACKs the same chunk sequence more than `ChunkSender.DefaultMaxRetransmitsPerSequence` (5) times receives an `Error` frame and is closed with `PolicyViolation`. The read, write, close-handshake, and ack deadlines run on the host's registered `TimeProvider`; upload-reassembly and retransmit-buffer expiry use the system tick count.

## Client install

The TypeScript client is `@bifrostql/binary-client` (`0.1.0`):

```bash
pnpm add @bifrostql/binary-client
```

Connect, run two paged table queries concurrently over the same socket, check for errors, and close:

```ts
import { BifrostBinaryClient } from "@bifrostql/binary-client";

const client = new BifrostBinaryClient({
  url: "ws://localhost:5000/bifrost-ws", // use wss:// in production
  requestTimeoutMs: 10_000,
  onOpen: () => console.log("Connected"),
  onClose: (code, reason) => console.log(`Disconnected: ${code} ${reason}`),
  onError: (err) => console.error("Error:", err),
});

await client.connect();

const [users, orders] = await Promise.all([
  client.query("{ users { data { id name email } } }"),
  client.query("{ orders { data { id total status } } }"),
]);

if (users.errors.length > 0) {
  console.error("Users errors:", users.errors);
} else {
  console.log("Users:", users.data);
  // { users: { data: [{ id: 1, name: "Alice", email: "alice@example.com" }] } }
}

if (orders.errors.length > 0) {
  console.error("Orders errors:", orders.errors);
} else {
  console.log("Orders:", orders.data);
}

client.close();
```

### Authenticating from browsers and Node.js

On an auth-required server, an unauthenticated connection is rejected during the HTTP handshake (HTTP 401 or login redirect) or closed with `PolicyViolation`:

- **Browser clients:** the browser sends same-origin session cookies automatically with the WebSocket handshake. Browser `WebSocket` cannot set custom upgrade headers, so `options.headers` is ignored in browsers. Use `wss://` in production and add the SPA's origin to `allowedOrigins` if the browser app runs on a different origin.
- **Node.js and CLI clients:** pass credentials in `headers` (forwarded to `ws` or Node's undici `WebSocket`). In Node.js runtimes without a global `WebSocket`, pass the `ws` constructor as well:

```ts
import WebSocket from "ws";
import { BifrostBinaryClient } from "@bifrostql/binary-client";

const client = new BifrostBinaryClient({
  url: "wss://api.example.com/bifrost-ws",
  headers: { Authorization: `Bearer ${process.env.API_TOKEN}` },
  WebSocket,
});

await client.connect();
```

### Mutations

Mutations use `client.mutate()` with variables:

```ts
const result = await client.mutate(
  `mutation ($input: Insert_users!) {
    users(insert: $input)
  }`,
  { input: { name: "Alice", email: "alice@example.com" } }
);

if (result.errors.length > 0) {
  console.error("Mutation errors:", result.errors);
} else {
  console.log("Inserted:", result.data);
}
```

`result.errors` holds the same messages the HTTP GraphQL endpoint returns, as plain strings. `result.errorCodes` holds each error's code, index for index: the value the HTTP endpoint puts in that error's `extensions.code` for the same request and identity, such as `ACCESS_DENIED` or `OPERATION_ID_REQUIRED`, or `""` for an error with no code. Branch on the code, never on the text. A write refused for its [operation id](/BifrostQL/guides/mutations/#operation-ids) is one the client must act on rather than retry:

```ts
const result = await client.mutate(mutation, variables);
const i = result.errorCodes.indexOf("OPERATION_ID_REQUIRED");
if (i >= 0) {
  // Resend with an _operationId; retrying as is can never succeed.
}
```

On the wire, the codes travel in the envelope's `error_codes` field (protobuf field 14, a repeated string aligned with `errors`, field 6). The server writes the field only when at least one error has a code, so a frame from a server older than field 14 decodes with every code `""`. When a result has data and errors, the payload's own `errors` carry `extensions.code` and `path` as well, as the HTTP endpoint's errors do.

### Retrying a write with an operation id

A binary request has no HTTP headers of its own: the WebSocket upgrade's headers belong to the connection, not to any one message. So a write's [operation id](/BifrostQL/guides/mutations/#operation-ids) travels in the frame, and the server feeds it to the same code path the HTTP `Idempotency-Key` header reaches. A retry with the same id gets the recorded result and writes nothing, and every refusal (`OPERATION_ID_REQUIRED`, `OPERATION_ID_REUSED`, `OPERATION_ID_UNSUPPORTED`, `OPERATION_ID_ANONYMOUS`, `INVALID_VALUE` for a blank or over-long id) reads exactly as it does over HTTP:

```ts
const operationId = crypto.randomUUID();
const send = () => client.mutate(
  `mutation ($input: Insert_orders!) { orders(insert: $input) }`,
  { input: { total: 42 } },
  { operationId },               // or: { headers: { "Idempotency-Key": operationId } }
);

let result;
try {
  result = await send();
} catch {
  result = await send();         // the answer never arrived: the retry replays, it does not insert twice
}
```

The third argument of `query()` and `mutate()` is either an `AbortSignal` (as before) or an options object `{ signal, operationId, operationName, headers }`; `stream()` and `streamMutation()` take the same object without `signal`. `headers` exists so code written for an HTTP fetcher keeps working: `Idempotency-Key` (any case) becomes `operationId`, `Content-Type` and `Accept` (which describe an HTTP body) are ignored, and any other header is refused with a `TypeError` before anything is sent, because the transport could not deliver it. A header and an `operationId` that disagree are refused the same way. The BifrostQL desktop UI's binary transport sends a write's `Idempotency-Key` as the operation id and leaves out the other headers `@bifrostql/react` hands it, since identity and profile already ride the connection.

On the wire, the id is the envelope's `operation_id` field (protobuf field 15, a string) and the GraphQL operation name is `operation_name` (field 16, a string), which picks one operation from a document holding several, like `operationName` in an HTTP body. The server never takes the id from the upgrade request's headers, so one id cannot cover every write on a connection. An empty `operation_id` is sent and refused as blank; leave the field out to send none.

Some parts of an HTTP request have no per-message slot on this transport:

| HTTP request feature | Binary transport |
|---|---|
| `query`, `variables`, `operationName` | Per message (fields 3, 4, 16) |
| `Idempotency-Key` header | Per message (field 15) |
| `Authorization`, cookies, `X-BifrostQL-Profile` header, `?profile=` | Per connection: read from the upgrade request, so they apply to every message. Reconnect to change them. |
| `Accept` | Not used: results are protobuf frames |
| GraphQL `extensions`, persisted `documentId` | Not supported (the HTTP endpoint does not honour them either) |

`BinaryTransportParityGuardTests` pins this table: a request header or query-string key the HTTP endpoint starts reading fails that test until it is carried on the frame or listed as per-connection.

### Cancellation and timeouts

`query()` and `mutate()` accept an optional `AbortSignal` as their third argument. Aborting rejects the promise with an `AbortError`; exceeding `requestTimeoutMs` rejects with `Request <id> timed out`. Because the wire protocol has no cancel frame, an aborted or timed-out request keeps its concurrency slot until the server's final response frame arrives (the client ack-drops late chunks automatically).

```ts
const controller = new AbortController();
const timer = setTimeout(() => controller.abort(), 5_000);

try {
  const result = await client.query(
    "{ orders { data { id total status } } }",
    undefined,
    controller.signal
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

### Client options

`BifrostClientOptions` supports these properties:

| Option | Type | Default | Description |
|---|---|---|---|
| `url` | `string` | *(required)* | WebSocket endpoint URL (`ws://` or `wss://`). |
| `headers` | `Record<string, string>` | `undefined` | Extra HTTP headers for the WebSocket upgrade handshake. Honored by Node `ws` and undici `WebSocket`; ignored by browser `WebSocket`. |
| `requestTimeoutMs` | `number` | `30_000` | Per-request timeout in ms. For `stream()`, acts as an idle timeout reset on each chunk received or acked and paused while unread chunks await the consumer. |
| `WebSocket` | `IWebSocketConstructor` | `globalThis.WebSocket` | Custom WebSocket constructor for runtimes without a global implementation. |
| `onOpen` | `() => void` | `undefined` | Called when the socket opens. |
| `onClose` | `(code: number, reason: string) => void` | `undefined` | Called on normal close or after reconnect attempts are exhausted. |
| `onError` | `(error: Error) => void` | `undefined` | Called on connection or protocol errors. |
| `onChunkProgress` | `(requestId: number, received: number, total: number) => void` | `undefined` | Called once per received chunk while `query()` or `mutate()` reassembles a chunked response. Not called for single-frame responses. |
| `maxChunkedResponseBytes` | `number` | `67_108_864` (64 MiB) | Maximum declared `total_bytes` accepted for a chunked unary response; larger responses reject before allocating a buffer. |
| `autoReconnect` | `boolean` | `true` | Reconnect automatically after abnormal closes. |
| `maxReconnectAttempts` | `number` | `Infinity` | Maximum reconnect retries before rejecting pending requests and calling `onReconnectFailed`. |
| `backoff` | `BackoffPolicy` | `new ExponentialBackoff()` | Reconnect delay policy (defaults to 100 ms initial, factor 2, 30 s cap, 25% jitter). |
| `onReconnect` | `(attempt: number) => void` | `undefined` | Called after a successful reconnect with the succeeding attempt number. |
| `onReconnectFailed` | `(attempts: number, error: Error) => void` | `undefined` | Called when `maxReconnectAttempts` is exhausted. |

### Concurrency limits and error codes

Requests on one connection run concurrently. One reader takes every frame off the socket and hands each `ChunkAck` or `ChunkNack` to the transfer whose `request_id` it names; every frame the server sends goes through one serialized writer. A slow query or a large chunked response does not hold up the requests behind it: their frames interleave, and the client matches them by `request_id`.

A connection runs at most 16 requests at once (`BifrostBinaryMiddleware.MaxConcurrentRequestsPerConnection`). A request past that is refused with an `Error` frame rather than queued, so resend it when one completes. `@bifrostql/binary-client` does this for you: it sends at most 16 requests at once (`MAX_CONCURRENT_REQUESTS_PER_CONNECTION`), holds the rest in a first-in, first-out queue, and resends a request the server refused this way. A request the caller aborts keeps its slot until the server's response ends, because the server keeps running it. A `request_id` must be unique among the requests in flight; a request reusing one is refused the same way. Once the client has acked every chunk of a response, that id is free again.

The transport's own refusals carry a machine-readable code in the `Error` frame's `error_code` field (protobuf field 13, a string). Branch on the code, never on the frame's text:

| `error_code` | Meaning |
|---|---|
| `TOO_MANY_CONCURRENT_REQUESTS` | The connection already runs 16 requests. The request never ran; resend it when one completes. |
| `REQUEST_ID_IN_FLIGHT` | The `request_id` names a request still in flight. The request never ran; resend it under a fresh id. |
| `CHUNK_ACK_TIMEOUT` | The client did not ack the next chunk of this response within the mount's `ackTimeout` (60 s by default). Only this response was abandoned; the request ran, so resending re-runs it. |

The codes are public as `BinaryErrorCode` in both `BifrostQL.Server` and `@bifrostql/binary-client`. GraphQL execution errors carry no `error_code`: they arrive in `errors` (field 6) with their GraphQL codes in `error_codes` (field 14), as described under [Mutations](#mutations).

## Streaming

On the server, database execution and GraphQL JSON serialization finish before the first chunk is sent. When the serialized UTF-8 JSON exceeds `chunkThreshold`, the server splits it into `Chunk` frames. Calling `client.stream()` instead of `client.query()` returns an `AsyncIterableIterator<StreamChunk>` that yields each chunk as soon as it arrives and passes CRC32 verification, so your client can pipe or write the GraphQL JSON bytes incrementally without holding the entire reassembled response in memory.

Because each chunk's `bytes` is a slice of the UTF-8 GraphQL JSON response (`{"data": ...}`), write chunks directly to disk if you want to save the JSON document, or decode the assembled JSON and base64-decode a blob column if you need the raw file bytes:

```ts
import { createWriteStream } from "node:fs";
import { writeFile } from "node:fs/promises";

// Option 1: stream the GraphQL JSON response directly to disk without full reassembly
const out = createWriteStream("./orders-export.json");
for await (const chunk of client.stream("{ orders { data { id total status } } }")) {
  console.log(`chunk ${chunk.sequence + 1}/${chunk.totalChunks} (${chunk.bytes.length} bytes)`);
  out.write(chunk.bytes);
  if (chunk.isLast) console.log("download complete");
}
out.end();

// Sample console output:
// chunk 1/4 (65524 bytes)
// chunk 2/4 (65536 bytes)
// chunk 3/4 (65536 bytes)
// chunk 4/4 (18420 bytes)
// download complete

// Option 2: collect the JSON chunks and decode a base64 blob column to a file
const parts: Uint8Array[] = [];
for await (const chunk of client.stream('{ documents(filter: { id: { _eq: 42 } }) { data { content } } }')) {
  parts.push(chunk.bytes);
}
const jsonText = Buffer.concat(parts).toString("utf8");
const envelope = JSON.parse(jsonText) as { data: { documents: { data: Array<{ content: string }> } } };
const rawFileBytes = Buffer.from(envelope.data.documents.data[0].content, "base64");
await writeFile("./document-42.pdf", rawFileBytes);
```

Each `StreamChunk` carries:

| Field | Description |
|---|---|
| `requestId` | The request id of the originating query. |
| `sequence` | 0-based chunk index, always emitted in ascending order. |
| `totalChunks` | Total number of chunks in this transfer. |
| `bytes` | This chunk's share of the response payload, the GraphQL response JSON (`{"data": ...}`). |
| `isLast` | True only when `sequence === totalChunks - 1`. |

Chunks arrive in sequence even if the wire delivered them out of order — the client buffers and reorders internally. Concatenating `bytes` across all chunks gives the same payload whether or not the server chunked the response: a chunk frame carries a slice of the whole serialized protobuf message, and the client strips that message's envelope, so the first chunk is a few bytes shorter than the rest. If the envelope carries errors, the iterator throws with their text before yielding any payload, as it does for an unchunked `Result` with errors. Mutations have a streaming counterpart, `client.streamMutation()`, with the same shape.

`query()` and `mutate()` ack each chunk as it arrives and reassemble the response in memory. With `stream()`, the client acks a chunk only when your loop takes it, so the server's ack window paces the transfer to your consumer and the client buffers about one window (8 chunks, 512 KB at defaults). A full window is backpressure with a deadline: the server waits up to the mount's `ackTimeout` (60 s by default) for the next ack. Three limits apply:

- A consumer that holds one chunk longer than `ackTimeout` loses that response. The server abandons it and sends an `Error` frame coded `CHUNK_ACK_TIMEOUT`; the connection and its other requests carry on. The query already ran, so resending re-runs it.
- The connection's `idleTimeout` (10 min by default) counts every frame the client sends, acks included. A connection that sends nothing that long is closed by it.
- End an iterator you stop reading with `break` (or `iterator.return()`), never by leaving it suspended. Ending it acks every chunk it still holds, and the client ack-drops the rest of the response. A suspended iterator holds its share of the server's buffered response until the connection ends.

A mount sets `ackTimeout` to change how long one response waits on a full window. Pass `ChunkSender.NoAckTimeout` to opt out and wait as long as the consumer takes; only `idleTimeout` then bounds a stalled response, and its buffered chunks stay pinned until the connection ends.

The client's own idle timeout (`requestTimeoutMs`) restarts on every chunk received or acked, and does not fire while the consumer still holds chunks it has not taken: that silence is the consumer's, not the server's.

## Auto-reconnect

When the WebSocket drops, the client opens a fresh socket using an exponential backoff (100 ms → 30 s with 25% jitter).

The server keeps sent chunks per connection, so another connection can never replay them, and a fresh socket has none of the old one's. Nothing resumes across a reconnect, so the client never sends a `Resume` frame. On the new socket it:

- re-sends each in-flight query from the start, dropping any partial chunked response;
- rejects each in-flight mutation, because it may already have committed and re-running it could apply it twice;
- fails each stream whose consumer has already received chunks, because a re-run would deliver them again. A stream that had received nothing is re-sent like a query (or rejected like a mutation).

Reconnect behavior is controlled through `BifrostClientOptions`:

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

A normal close (code 1000) or an explicit `client.close()` call never triggers reconnect. When the server closes with `ProtocolError` (code 1002), the client rejects all in-flight requests without replaying them (to avoid looping on a malformed frame) while still reconnecting the socket. When reconnects are exhausted, all pending requests reject with the last connect error and `onReconnectFailed` fires.

## Server internals

### Request context for hooks and resolvers

Each request runs in its own DI scope, so scoped services are not shared between the requests of one connection. The scope covers the local-auth session check, identity projection, and execution; it is disposed once the response is serialized, before the first frame is sent, so a chunked response waiting on acks holds no scoped service (such as a `DbContext` or its connection).

Each request also receives its own `HttpContext`, seen by `IBifrostAuthContextFactory`, grant resolvers, hooks, and `IHttpContextAccessor`. It is built from a snapshot of the upgrade request taken once when the connection opens, so concurrent messages never touch the non-thread-safe upgrade `HttpContext`:

| Copied from the upgrade request | Not copied / per-request |
|---|---|
| Method, scheme, protocol, path, path base, query string, headers | `HttpContext.Response` (writes go to `Stream.Null`) |
| Connection id, local/remote IP addresses and ports, client certificate | `HttpContext.Session` (throws if accessed — `ISession` is not thread-safe) |
| TLS handshake (`ITlsHandshakeFeature`), trace identifier | Custom host features added to the upgrade request |
| `GetEndpoint()` and per-request copy of `RouteValues` (only what middleware before the mount set) | `RequestServices` (set to the request's own DI scope) |
| Shallow copy of `Items` | `User` (set to the connection's principal, refreshed on local-auth session revalidation) and `RequestAborted` |

Two rules apply to `Items` and session state:

- `Items` is a new dictionary per request, so keys added or replaced by one request are isolated, but the values are the upgrade request's objects shared by reference — any mutable object stored in `Items` at upgrade time must be thread-safe or left unmodified.
- `HttpContext.Session` throws inside a request.

Requests do not run under the upgrade request's execution context, so `AsyncLocal` state set before the upgrade does not reach them: OpenTelemetry `Baggage.Current`, host tenant or impersonation `AsyncLocal`s, and logging scopes pushed on the upgrade request are all absent. That execution context carries the upgrade request in ASP.NET Core's `IHttpContextAccessor`, which cannot be repointed for one message without clearing it for the upgrade request too. The trace parent (`Activity.Current`, with its Activity baggage) and the current cultures are carried over. Put per-connection state a request needs in `Items` at upgrade time, or derive it from the request's `HttpContext` (`User`, route values, headers).

### Request size limits and chunked uploads

Chunked uploads grow from the bytes that actually arrive. The `total_bytes` a client declares bounds the transfer and feeds the admission caps (64 MiB per transfer, 128 MiB across one connection), but the server never allocates from it: a transfer that declares 64 MiB and delivers 40 bytes holds 40 bytes and is rejected when its last chunk arrives short. Each chunk the server holds while a transfer is incomplete also counts 64 bytes of bookkeeping against the connection cap, so a stream of empty chunks still runs into it; that charge is released when the transfer assembles or is dropped. A reassembled request keeps counting against the 128 MiB connection cap until it finishes running, so two 64 MiB requests in flight use up the cap and the next upload chunk is refused until one of them ends. A first chunk the server refuses opens no transfer.

`@bifrostql/binary-client` uses this for large requests. A request frame over the server's 4 MiB frame limit is split into 1 MiB `Chunk` frames, sent back to back, and the server runs the reassembled request as if it had arrived whole (it takes a concurrency slot only once the last chunk is in). The server acks each upload chunk; the client needs no ack to proceed and ignores them. A request over 64 MiB, the reassembly limit, is rejected by the client before anything is sent.

## Codegen

`@bifrostql/codegen` (`0.1.0`) reads a BifrostQL `.proto` schema and emits typed TypeScript interfaces — one file per message plus a barrel `index.ts`. Run it as a one-shot CLI from a checked-in proto file:

```bash
pnpm dlx @bifrostql/codegen --proto-file ./schema/bifrost.proto --out ./generated
```

CLI flags:

| Flag | Description |
|---|---|
| `--proto-file <path>` | Path to a local `.proto` file. |
| `--grants <path>` | Saved GraphQL response carrying `_policyGrants`; emits `grants.ts` (`Grant` union and `GRANTS` constant) and re-exports them from `index.ts`. Requires `--proto-file` or `--endpoint`. |
| `--endpoint <ws-url>` | WebSocket endpoint URL for a running BifrostQL server (see note below). |
| `--out <dir>` | Output directory for generated `.ts` files (default `./generated`). |
| `--header <key=value>` | HTTP header to send on the WebSocket handshake (repeatable; applies only with `--endpoint`). |
| `-h`, `--help` | Show help and exit. |

Each message is named after the table's GraphQL name plus `Row`, so a table exposed as `Users` gives `UsersRow` and one exposed as `users` gives `usersRow`. Example generated output for a `Users` table (`UsersRow.ts` and `index.ts`):

```ts
// AUTO-GENERATED by @bifrostql/codegen — do not edit

export interface UsersRow {
  id: number;
  name: string;
  email: string | null;
}
```

```ts
// AUTO-GENERATED by @bifrostql/codegen — do not edit

export type { UsersRow } from "./UsersRow.js";
export type { BifrostMessage } from "./BifrostMessage.js";
```

The interfaces describe rows as they arrive in JSON, over GraphQL or in a binary `Result` payload. A 64-bit integer (`int64`, a `bigint` column) is a `string`, because the server's `BigInt` scalar writes every value as a decimal string, so a value past 2^53 keeps every digit. A `decimal` column is a proto `string` for the same reason: the `Decimal` scalar writes its exact decimal text, never a double. A `bytes` field (a `binary`, `varbinary` or `image` column) is a base64 `string`, because that is how the server writes blob values into JSON; decode it yourself when you need the bytes. Members of a `oneof`, such as the per-table `<table>_row` fields of `BifrostMessage`, are optional properties, since at most one is set.

The server does not publish its `.proto` text, so the CLI reads it only from a file. Generate it from your `IDbModel` with `BifrostQL.Core.Schema.ProtoSchemaGenerator.GenerateProto(model)`, check it in, and pass it with `--proto-file`. The old `--endpoint` and `--header` flags are refused with exit code 2.

## HTTP and WebSocket close statuses

| Status / code | Phase | Cause |
|---|---|---|
| HTTP `401 Unauthorized` or login redirect | Handshake (before upgrade) | Outer `UseBifrostQL()` (`AllRoutes`) blocked an anonymous request. |
| HTTP `403 Forbidden` | Handshake (before upgrade) | Browser `Origin` header is not same-origin and not listed in `allowedOrigins`. |
| HTTP `503 Service Unavailable` | Handshake (before upgrade) | Mount reached its `maxConnections` limit. |
| WS `1008 PolicyViolation` | After upgrade | Authentication required, local session ended or requires MFA, `firstFrameTimeout` / `idleTimeout` exceeded, or per-chunk NACK retransmission limit (5) exceeded. |
| WS `1002 ProtocolError` | Connected | Message exceeded 4 MiB frame cap, malformed frame, invalid `ChunkNack` sequence, ack flood (`> 4 * ackWindow`), or unhandled request fault. |
| WS `1003 InvalidMessageType` | Connected | Client sent a text WebSocket frame instead of a binary frame. |
| WS `1001 EndpointUnavailable` | Connected | Socket error while writing a response frame. |
| `Error` frame (`CHUNK_ACK_TIMEOUT`) | Connected | Consumer did not ack the next chunk within `ackTimeout`; only that response is abandoned. |

## Troubleshooting

### Cross-origin browser connection fails with HTTP 403

The server rejected the browser's `Origin` header before upgrading. Add the SPA's exact origin (scheme, host, and port) to `allowedOrigins` on `UseBifrostBinary()`. Configuring HTTP CORS middleware alone does not allow cross-origin WebSocket connections.

### Connection closes immediately with `PolicyViolation` (1008)

Check the close reason and authentication order:

- `"Authentication required"`: the caller had no projected Bifrost identity. Ensure `UseBifrostBinary()` is mounted after `UseAuthentication()` (or `UseBifrostQL()` / `UseBifrostEndpoints()`), and that the client sends its session cookie or `Authorization: Bearer` header.
- `"Session ended"` or `"Second factor required"`: the local-auth session was revoked, expired, or still requires MFA enrollment.
- `"Read deadline exceeded"`: the connection sent no frame within `firstFrameTimeout` (30 s) or `idleTimeout` (10 min).
- `"Chunk retransmission limit exceeded"`: the client sent more than 5 `ChunkNack` frames for the same chunk sequence.

### Upgrade fails with HTTP 503

The mount's `maxConnections` cap (default 100) is full. Reuse one `BifrostBinaryClient` per process or tab rather than opening a socket per query, or raise `maxConnections` on `UseBifrostBinary()`.

### Stream fails with `CHUNK_ACK_TIMEOUT`

Your `for await` loop held a chunk longer than the mount's `ackTimeout` (60 s default) while the ack window was full. Process each chunk faster, increase `ackTimeout`, or pass `ChunkSender.NoAckTimeout` on the mount if slow consumers are expected.

### What happens if the server is down when I call `connect()`?

`connect()` rejects with the connect error on the first attempt. After a successful connect, if the server later drops the socket, the client enters the auto-reconnect cycle and pending requests wait until the socket is back, where they are handled as [Auto-reconnect](#auto-reconnect) describes (or until `maxReconnectAttempts` is hit, at which point they reject with the last error).

### How do I force a fresh connection?

Call `client.close()` to drop the current socket, error any active streams with a `"Connection closed: client closed"` error, and stop the reconnect controller. Then construct a new `BifrostBinaryClient` and call `connect()` on it. The previous instance is permanently closed and cannot be reopened.

:::note
The BifrostQL.UI desktop header toggle switches the embedded `@standardbeagle/edit-db` editor between HTTP/JSON and the binary WebSocket. The shell passes the editor a `fetcher` that delegates to the selected transport, so schema introspection, table data, mutations, and stats, plus the forms, reports, charts, pivot, dashboards, and ERD panes, use `/bifrost-ws` while binary is selected. Toggling remounts the editor on the new transport.
:::

## Related links

- [GraphQL API Authentication and OIDC](/BifrostQL/guides/authentication/)
- [GraphQL Insert, Update, Upsert, Delete](/BifrostQL/guides/mutations/)
- [Protocol Adapters: One Secure Query Pipeline](/BifrostQL/concepts/protocol-adapters/)
- [Authoring a Custom Protocol Adapter](/BifrostQL/guides/protocol-adapters/)
