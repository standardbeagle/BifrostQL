---
title: "Redis Wire Protocol (RESP) Adapter for SQL Tables"
description: "Expose SQL tables to redis-cli and StackExchange.Redis over RESP2/RESP3 with TLS AUTH, key-addressed GET/HGETALL/SCAN reads, and opt-in pipeline writes."
---

BifrostQL can answer the Redis serialization protocol (RESP2 and RESP3) on a TCP
port, so any tool that speaks Redis — `redis-cli`, StackExchange.Redis, any Redis
client library — can read your tables as key-addressed rows. It is a
[protocol adapter](/BifrostQL/concepts/protocol-adapters/): the wire is Redis, and
every read executes through the same transformer pipeline as GraphQL, so tenant
isolation, soft-delete, and policy read guards are enforced on the wire.

BifrostQL exposes a read-first key-space command surface over your relational rows
and rejects unsupported Redis commands with `-ERR unknown command`. Writes exist
but are off by default (see [Optional writes](#optional-writes)).

> Already have a running endpoint and want to validate `redis-cli` or a real
> StackExchange.Redis app end to end? Jump to the
> [RESP Smoke Runbook](/BifrostQL/guides/resp-smoke/).

## Enabling the front door

Register the adapter with `AddBifrostResp` from the `BifrostQL.Server` NuGet
package (`using BifrostQL.Server.Resp;`). Registering an `IRespCredentialStore`
is required and resolved fail-fast at startup, so an auth-required port can never
come up without an identity source.

```csharp
using System.Net;
using System.Security.Cryptography.X509Certificates;
using BifrostQL.Server.Resp;

builder.Services.AddBifrostResp(o =>
{
    o.Port = 6379;                                                    // default 6379 (the Redis port)
    o.BindAddress = IPAddress.Loopback;                               // default 127.0.0.1; set IPAddress.Any to accept remote clients
    o.RequireAuthentication = true;                                   // default; AUTH required before any identity-bearing command
    o.ServerCertificate = X509CertificateLoader.LoadPkcs12FromFile(   // required when RequireAuthentication is true (unless AllowCleartextAuth is set)
        "/etc/bifrost/resp.pfx", pfxPassword);
    o.Endpoint = "/graphql";                                          // which BifrostQL endpoint to read; null = the only one
    // o.AllowCleartextAuth = true;                                   // development only, behind a TLS-terminating proxy (default false)
    // o.EnableWrites = true;                                         // opt-in: SET/HSET/MSET/DEL through the mutation pipeline (default false)
});

// REQUIRED — the identity source AUTH authenticates against. No default registration.
builder.Services.AddSingleton<IRespCredentialStore, MyCredentialStore>();
```

The RESP port is a listener of its own. Your hosting URLs (`UseUrls`, `ASPNETCORE_URLS`, `--urls`) continue to bind alongside it.

`RespWireOptions` (also listed in the [Host Options Reference](/BifrostQL/reference/host-options/#respwireoptions)):

| Option | Default | Meaning |
|--------|---------|---------|
| `Port` | `6379` | TCP port the front door listens on. |
| `BindAddress` | `IPAddress.Loopback` (`127.0.0.1`) | IP address the listener binds. Set `IPAddress.Any` or a specific interface address to accept remote clients. |
| `RequireAuthentication` | `true` | When `true`, a connection must complete `AUTH` (or inline `HELLO … AUTH`) before any identity-bearing command runs; until then those commands return `NOAUTH Authentication required.`. |
| `ServerCertificate` | `null` | TLS certificate Kestrel presents on this listener. Required when `RequireAuthentication` is `true` unless `AllowCleartextAuth` is set; leaving both unset throws `InvalidOperationException` at startup. |
| `AllowCleartextAuth` | `false` | Development-only override that allows `AUTH` / `HELLO … AUTH` over plain TCP (for loopback use behind a TLS-terminating proxy). Logs a startup warning when enabled. |
| `Endpoint` | `null` | Registered BifrostQL endpoint path to read and write against; `null` selects the single registered endpoint. Unset with several endpoints registered, or a path none is registered under, refuses to start. |
| `EnableWrites` | `false` | Master gate for the write surface (`SET`/`HSET`/`MSET`/`DEL`). While `false`, every write returns `-ERR write commands are disabled` and executes nothing. |
| `MaxBulkLength` | `1048576` (1 MiB) | Maximum byte length of a single bulk string, verbatim string, or inline line. Exceeding it returns a protocol error and closes the connection. |
| `MaxFrameLength` | `1048576` (1 MiB) | Maximum total consumed byte length of one top-level frame, including nested aggregate elements. Exceeding it returns `ERR Protocol error: frame exceeds maximum length <cap>.` and closes the connection. |
| `MaxPreAuthFrameLength` | `4096` (4 KiB) | Maximum byte length of one frame before `AUTH` succeeds. Must be between `512` and `MaxFrameLength`, or startup fails. Violating size or shape returns `ERR Protocol error: unauthenticated command frame refused.` and closes the connection. Does not apply when `RequireAuthentication` is `false`. |
| `MaxAggregateElements` | `1048576` | Maximum declared element count of any array, set, push, or map. Exceeding it returns a protocol error and closes the connection. |
| `MaxNestingDepth` | `32` | Maximum nesting depth for aggregates (array, set, push, map). Exceeding it returns `ERR Protocol error: nesting depth exceeds cap <cap>.` and closes the connection. |
| `MaxConnections` | `100` | Concurrent connections admitted. On a cleartext listener, excess connections receive `-ERR max number of clients reached` and close; on a TLS listener, they are aborted before the handshake. |
| `AuthenticationTimeout` | `30s` | Cumulative deadline from accept for a connection to authenticate, never reset by traffic. Does not apply after authentication or when `RequireAuthentication` is `false`. |
| `IdleTimeout` | `10m` | Maximum time an authenticated connection may sit with no command before closing. `Timeout.InfiniteTimeSpan` disables it. |
| `WriteTimeout` | `1m` | Maximum time a single reply write or flush may stall on a peer that is not reading. Must be positive and finite, or startup fails. Applies even when `IdleTimeout` is disabled. |
| `MaxAuthAttemptsPerSource` | `100` | Authentication attempts admitted from one source per `AuthRateLimitWindow`. Peers with no known address share one bucket, so reconnecting never buys a fresh budget. |
| `MaxAuthAttemptsPerAccount` | `10` | Authentication attempts admitted against one account name per `AuthRateLimitWindow`, across all sources. |
| `AuthRateLimitWindow` | `1m` | Fixed window both authentication-attempt caps count over. Over either cap, the attempt returns `-ERR too many authentication attempts; try again later.` before any credential lookup. |
| `ScanCursorSecret` | `null` | HMAC secret for `SCAN` cursors. Set it to keep cursors valid across restarts and instances; when `null`, a per-instance random key is generated and a startup warning notes that cursors will not survive a restart or resolve on another instance. |
| `ScanCursorTtl` | `10m` | How long an issued `SCAN` cursor stays valid. An expired cursor returns `-ERR invalid cursor`, identical to a forged one. |

### Limits

Frame and admission limits run on the unauthenticated path to bound memory and sockets before a caller proves identity:

- **Frame budget (`MaxFrameLength`).** Per-element caps (`MaxBulkLength` and `MaxAggregateElements`) bound only single parts; without a total frame cap, a frame built from individually valid parts could reach roughly 1 TiB while retained until completion. Every consumed byte is charged before payload allocation, and the budget resets only at top-level frames.
- **Pre-auth frame shape (`MaxPreAuthFrameLength`).** Before `AUTH` succeeds, a frame must be a flat array of at most seven bulk strings (`HELLO 3 AUTH user pass SETNAME name` is the longest valid command); nested aggregates, other element types, and inline commands are refused. Length prefixes past the remaining budget are rejected before payload bytes are read.
- **Admission and stalled writers (`MaxConnections`, `AuthenticationTimeout`, `WriteTimeout`).** Connection slots are reserved at TCP accept before the TLS handshake so an unauthenticated peer cannot hold work outside the cap. While `AuthenticationTimeout` is armed, reply writes are also cut at that remaining pre-auth budget.

> **TLS and `AUTH`.** RESP has no `STARTTLS` command. By default, the listener refuses
> every credential-bearing `AUTH` and `HELLO … AUTH` over cleartext with
> `-ERR a credentialed AUTH requires a confidential transport (configure ServerCertificate on the listener, or set AllowCleartextAuth for development)`,
> and `RespWireAdapter` throws `InvalidOperationException` at startup if
> `RequireAuthentication` is `true` with neither `ServerCertificate` nor
> `AllowCleartextAuth` configured. Set `ServerCertificate` to terminate TLS on the
> listener; use `AllowCleartextAuth = true` only for loopback development behind a
> TLS-terminating proxy.

## Connecting clients

### redis-cli

```bash
redis-cli --tls -h localhost -p 6379 --user <login> --pass <secret>
```

```text
> PING
PONG
> GET users:42
"{\"id\":42,\"display_name\":\"Ada\",\"tenant_id\":\"tenant-a\"}"
> HGETALL users:42
1) "id"
2) "42"
3) "display_name"
4) "Ada"
5) "tenant_id"
6) "tenant-a"
> SCAN 0 MATCH users:* COUNT 100
1) "0"
2) 1) "users:42"
   2) "users:43"
> LPUSH x y
(error) ERR unknown command 'LPUSH', with args beginning with: 'x', 'y'
```

### StackExchange.Redis

```csharp
var config = new ConfigurationOptions
{
    EndPoints = { { "localhost", 6379 } },
    User = "<login>",
    Password = "<secret>",
    Ssl = true,
    AbortOnConnectFail = false,
};
await using var mux = await ConnectionMultiplexer.ConnectAsync(config);
var db = mux.GetDatabase();

Console.WriteLine(db.Ping());                                // round-trips
foreach (var e in await db.HashGetAllAsync("users:42"))      // your tenant's row
    Console.WriteLine($"{e.Name}={e.Value}");
var scan = (RedisResult[])await db.ExecuteAsync("SCAN", "0", "MATCH", "users:*", "COUNT", "100");
```

The full step-by-step validation — including confirming tenant isolation with a second
login — is in the [RESP Smoke Runbook](/BifrostQL/guides/resp-smoke/).

## Authentication and identity mapping

A client authenticates with `AUTH <user> <pass>` (or `AUTH <pass>`, which resolves
the Redis-default `default` user), or inline via `HELLO <proto> AUTH <user> <pass>`.
`IRespCredentialStore.FindAsync(username, cancellationToken)` resolves the username
to a `RespLogin(PasswordHash, Principal)`:

- **`PasswordHash`** — a one-way ASP.NET Core `PasswordHasher<string>` hash of the
  shared secret (API key, client secret, password), produced with the username as the
  user argument: `new PasswordHasher<string>().HashPassword(username, secret)`. The
  store never holds the plaintext secret; the `AUTH` password is verified against the
  hash.
- **`Principal`** — the `ClaimsPrincipal` that login maps to. This is the *candidate*
  identity only: it is still projected through
  [`IBifrostAuthContextFactory`](/BifrostQL/guides/protocol-adapters/#identity-the-auth-context-factory),
  the same fail-closed seam the HTTP GraphQL and pgwire gates use. A subject-less or
  unmapped-issuer principal is rejected there.

An unknown username resolves to `null` and authentication fails. A store must not
return a fallback or anonymous identity for a failed lookup. There is no default
`IRespCredentialStore` registration, so a host with `RequireAuthentication = true`
cannot start without an identity source. A verified password only unlocks the
*candidate* principal; the session becomes authenticated only if that principal
projects to a non-empty Bifrost user context. The tenant and policy claims on the
mapped principal scope every subsequent read and write. There is no anonymous access
unless a deployment explicitly sets `RequireAuthentication = false`.

The connection handler runs password verification against a precomputed dummy hash
for an unknown username, so an unknown user and a wrong password perform the same
hash work. Production stores backed by a database should keep `FindAsync` lookup
cost uniform for missing and present usernames so lookup latency does not reveal
whether an account exists.

Example in-memory `IRespCredentialStore`:

```csharp
using System.Collections.Concurrent;
using System.Security.Claims;
using BifrostQL.Server.Auth;
using BifrostQL.Server.Resp;
using Microsoft.AspNetCore.Identity;

public sealed class InMemoryRespCredentialStore : IRespCredentialStore
{
    private readonly PasswordHasher<string> _hasher = new();
    private readonly ConcurrentDictionary<string, RespLogin> _logins = new(StringComparer.Ordinal);

    public InMemoryRespCredentialStore Add(string username, string secret, string userId, string tenantId)
    {
        var hash = _hasher.HashPassword(username, secret);
        // Pass an authenticationType ("resp") so ClaimsIdentity.IsAuthenticated is true.
        var identity = new ClaimsIdentity(
            new[]
            {
                new Claim(ClaimTypes.NameIdentifier, userId),
                new Claim(LocalAuthClaims.Tenant, tenantId),
            },
            authenticationType: "resp");
        _logins[username] = new RespLogin(hash, new ClaimsPrincipal(identity));
        return this;
    }

    public Task<RespLogin?> FindAsync(string username, CancellationToken cancellationToken) =>
        Task.FromResult(_logins.TryGetValue(username, out var login) ? login : null);
}
```

## The supported command map

### Connection plumbing

| Command | Behavior |
|---------|----------|
| `PING [msg]` | `+PONG`, or echoes `msg` as a bulk string. Requires auth. |
| `HELLO [proto [AUTH user pass] [SETNAME name]]` | Negotiates RESP `2` or `3`, optionally authenticates inline, returns the server-info reply as a RESP3 map or a RESP2 flat pair array. On an auth-required front door, `HELLO` without an established identity and without inline `AUTH` returns `NOAUTH` — the protocol is not switched. |
| `AUTH <pass>` / `AUTH <user> <pass>` | Authenticates the session (see above). A failed `AUTH` keeps the connection usable so the client can retry. |
| `SELECT <index>` | BifrostQL exposes a single logical namespace rather than Redis' 16 numbered databases. Index `0` is accepted; any other index returns `ERR DB index is out of range`. Requires auth. |
| `INFO` | A minimal, parseable `# Server` section (`redis_version`, `server_name`, `redis_mode`, `role`, `connected_client_id`, `proto`). Requires auth. |
| `ECHO <message>` | Returns the message verbatim (binary-safe — StackExchange.Redis uses `ECHO` as its connection tracer). Requires auth. |
| `QUIT` | `+OK`, then closes the connection. |
| `RESET` | Resets session state, `+RESET`. |
| `COMMAND …` | Minimal empty-array reply so `redis-cli`'s `COMMAND DOCS` probe on connect proceeds. Requires auth. |
| `CLIENT …` | Minimal `+OK` so `redis-cli`'s `CLIENT SETINFO`/`SETNAME` after `HELLO` is acknowledged. Requires auth. |

The server identifies itself as `bifrostql` in `HELLO` and `INFO`.

### Key format

A data-command key addresses one row:

- Single-column primary key: `<table>:<pk>` — e.g. `users:42`.
- Composite primary key: `<table>:<pk1>:<pk2>[:<pk3>…]` — the primary-key values in
  **schema primary-key order**, e.g. `order_items:1001:5`.

The first segment is the table, matched case-insensitively against its database name
or its GraphQL name. The remaining segments must match the primary-key column count
exactly; a mismatch returns `-ERR key '<rawKey>' supplies <n> value segment(s) but <m> are expected`
without naming columns or database types. Each segment is coerced to its key column's
type (an unparseable integer or decimal segment returns
`-ERR value '<segment>' is not valid for key segment <position>` and is never executed).
Values bind as query parameters — a segment is never concatenated into SQL. A key value
that itself contains `:` cannot be addressed (it splits into the wrong segment count);
callers must encode such values.

Typed key parts have a canonical spelling, which `SCAN` emits and every read command
accepts:

| Column type | Canonical segment | Example |
|---|---|---|
| `datetime2`, `datetime`, `smalldatetime`, `date`, `timestamp without time zone` | ISO 8601 basic form: `yyyyMMddTHHmmss`, then `.` and the fraction when the value has one | `events:20240102T030405.1` |
| `datetimeoffset`, `timestamp with time zone` | the same form plus the zone: `Z`, or `+hhmm` when the database returns an offset | `stamps:20240102T030405.1Z` |
| `uniqueidentifier`, `uuid` | lower-case `8-4-4-4-12` (any case is accepted) | `things:8d3c9a5e-1f2b-4c6d-9e8f-0a1b2c3d4e5f` |
| `decimal`, `numeric` | invariant text with the stored scale | `prices:1.50` |

The datetime form has no `:` and keeps the full fraction, so every key `SCAN` emits reads
back with `GET`, and paging visits sub-second keys exactly once. A read command turns the
segment back into ISO 8601 extended text (`2024-01-02T03:04:05.1`) and binds that, so the
database converts it at the column's own precision.

Where the database keeps a datetime as text (a SQLite `DATETIME` column), the segment keeps
the row's own spelling, with `-` and `:` removed and a space written as `_`.
`2024-01-02 03:04:05.1` is `logs:20240102_030405.1`, and `2024-01-02T03:04:05.100Z` is
`logs:20240102T030405.100Z`. Two rows whose text differs get two keys, and each key reads
exactly its own row. A datetime segment in any other spelling is passed to the database as
text, as before.

On a read (`GET`, `MGET`, `EXISTS`, `TYPE`, `HGET`, `HGETALL`, `SCAN … MATCH`), a table
the caller may not read answers `-ERR unknown table '<name>'`, byte for byte what a
table that does not exist gets, whether or not the rest of the key is well formed. So
a read never reveals that a denied table exists, and the segment-count and segment-type
errors never describe its key.

A name shared by tables in two schemas resolves over the tables the caller may read:
none answers `unknown table`, exactly one is that table, and only two or more readable
tables answer `-ERR table name '<name>' is ambiguous: …` (full text under
[Error replies](#error-replies)). `MGET` reads each table for its
own keys. Writes resolve against the full schema, address the table schema-qualified,
and their error text names only the key and field names the caller sent.

### Reads

| Command | Behavior |
|---------|----------|
| `GET <key>` | The row as a JSON bulk string, or Null when the key resolves to no visible row (missing **or** filtered out by tenant/policy — indistinguishable, so a hidden row's existence never leaks). |
| `MGET <key> [key …]` | A RESP array of JSON bulk strings / Nulls positionally aligned to the requested keys. Keys of one single-PK table are batched into a single `_in` intent; each key is still tenant-filtered. |
| `EXISTS <key> [key …]` | The integer count of keys resolving to a visible row. A row the identity cannot see counts as not-existing, exactly like a missing key. |
| `TYPE <key>` | `string` for a visible row (a Bifrost row is modeled as a JSON string value), or `none` for a missing/invisible key. |

**Batch size.** `MGET` and `EXISTS` read all keys of one table in a single query, so the
distinct keys per table must fit under the model's `max-query-rows` ceiling (default
10 000). A larger batch is refused whole with
`-ERR too many keys for one table: <n> requested, at most <ceiling> per command`;
it is never answered with the keys past the ceiling reported as missing. Split the
keys across several commands.

**Row → JSON shape.** A found row is a JSON object mapping each column's database
name to its value, in schema ordinal order. Only columns the caller may read appear: a
`policy-read-deny` column is left out of the object (and out of `HGETALL`), never sent as `null`. A SQL `NULL` is a JSON `null`. Values
serialize with System.Text.Json Web defaults: numbers/booleans as JSON scalars,
dates as ISO-8601 strings, byte arrays as base64. The JSON text is returned as a
RESP bulk string.

### Hash reads

The hash commands project a row as a Redis field/value hash. They reuse the same
single-row read path, key parser, and composite-PK mapping as `GET` — they differ only
in wire shape and in exposing the **visible column set** (the columns the transformer
pipeline actually returned for this identity; a policy-denied column is absent from the
hash, and a masked column is returned as masked).

| Command | Behavior |
|---------|----------|
| `HGETALL <key>` | The row's visible columns as a field/value hash. **RESP3**: a Map (`%`) of column→value. **RESP2**: a flat array (`*`) of alternating field, value bulk strings (Redis' `HGETALL` wire shape). A missing or tenant-hidden key returns an empty hash — indistinguishable, no leak. |
| `HGET <key> <field>` | A single visible column's value as a bulk string. Returns Null when the key resolves to no visible row, when `<field>` is not a column the pipeline returned for this identity (unknown field or existing-but-denied column — indistinguishable), or when the column's value is SQL `NULL`. |

### RESP2 vs RESP3

The front door speaks both and honors what the client negotiates with `HELLO`:

- **`HGETALL`** returns a native RESP3 **Map** (`%`) when the client sent `HELLO 3`,
  and a RESP2 **flat array** (`*`) of alternating field/value otherwise.
- **Null** is the RESP3 Null (`_`) on a RESP3 session and the RESP2 null bulk (`$-1`)
  otherwise. This holds for every Null reply: a `GET` or `MGET` miss, an `HGET` miss,
  and a `SET` that changed no row.
- **`HELLO`** itself replies as a map (RESP3) or a flat pair array (RESP2).

### SCAN

```text
SCAN <cursor> MATCH <table>:* [COUNT n] [TYPE t]
```

Cursor-paginated primary-key enumeration of one table. The reply is the Redis `SCAN`
2-element array `[<next-cursor>, [<table>:<pk…> keys]]`; iteration begins at cursor
`0` and ends when the returned cursor is `0`.

- **`MATCH` is required**, and only `<table>:*` is supported. A partial glob
  (`users:1*`), a missing `MATCH`, or an unknown table returns `-ERR` — never a
  silent over-broad enumeration.
- **`COUNT`** is a page-size hint, defaulting to `10` and capped at `1000`. A
  non-positive or unparseable `COUNT` is a syntax error. The model's
  `max-query-rows` ceiling narrows the page further, to one below the ceiling,
  because each page reads one extra row to tell a full page from the last. A
  narrowed page still returns a cursor, so iteration reaches every key. The
  ceiling is at least `2` (a smaller `max-query-rows` fails model load), which
  leaves room for that row.
- **`TYPE`** is accepted and ignored — a Bifrost row has no single Redis type, so
  filtering by type does not apply.
- The **cursor** is opaque, integrity-protected, and encodes only a primary-key
  position — never scope, tenant, policy, or row content. Its MAC binds the
  resolved table, the `MATCH` pattern, and the caller's identity, all re-derived
  from the live request, so a cursor cannot be replayed against another table or
  by another principal. Forgery, tampering, cross-context replay, and expiry all
  return `-ERR invalid cursor` and execute nothing — an unusable cursor is
  refused explicitly, never silently restarted from the beginning.

Enumeration runs through the query pipeline under the session identity, so only
primary keys of rows the identity may see are ever emitted — on every page.

## Optional writes

The write surface (`SET`/`HSET`/`MSET`/`DEL`) is off by default. Until a deployment sets
`RespWireOptions.EnableWrites = true`, every write command returns
`-ERR write commands are disabled` and executes nothing — no intent is ever built, and
the disabled surface cannot be probed for schema shape. Enabling it is logged at
startup as a warning.

When enabled, writes route only through `IMutationIntentExecutor` — the full
mutation transformer chain (tenant scoping, the audit actor, soft-delete,
field-encryption-on-write, CDC/history hooks) applies and cannot be skipped. The
adapter supplies only the positional primary key from the key plus the session
identity; it builds no `WHERE` predicate of its own, so the pipeline narrows scope
from the identity and a write targeting a row outside the caller's tenant/policy
scope affects zero rows.

| Command | Behavior |
|---------|----------|
| `SET <key> <json>` | **Update-only.** Sets the addressed row's columns from a JSON object (the same column-name → value shape `GET` returns). It does not insert a missing row — an addressed-but-absent or out-of-scope key is narrowed out by the pipeline and affects zero rows. The primary key comes from the key, not the body; a PK column in the body must equal the key value (a conflict returns `-ERR`) and is never a SET column. Requires at least one non-PK column. Reply is `+OK` when a row was updated (`AffectedRows > 0`), or Null (`_` on a RESP3 session, `$-1` otherwise) when zero rows were affected (missing or out-of-scope row — indistinguishable). |
| `HSET <key> <field> <value> [field value …]` | Updates the named columns of the addressed row. Each field is validated against the table's columns (unknown returns `-ERR`); a primary-key column cannot be set via `HSET` (the PK comes from the key). Reply is the integer count of fields written when a row was updated (`AffectedRows > 0`), or `0` when zero rows were affected (missing or out-of-scope row). |
| `MSET <key> <json> [key json …]` | `SET` semantics for many keys: each pair is an **update-only** write (PK from the key, JSON body of non-PK columns). All pairs are validated up front — one malformed pair rejects the whole command with nothing written. A single pair runs as one update intent; multiple pairs are grouped into one batch transaction per table via `ExecuteBatchAsync` (atomic per table, not across tables), and a batch reaching the table's `bulk-batch-threshold` rides the set-based fast path. Unlike Redis's `+OK`, the reply is the integer count of keys that actually updated a row — a missing or scoped-away key is uncounted, indistinguishable from absent. A key repeated in one `MSET` resolves by the table's `batch-duplicate-policy` (default `last-wins`). |
| `DEL <key> [key …]` | Deletes the addressed rows. Every key is validated up front, so one malformed key rejects the whole command with no partial delete. A single key runs as one delete intent; multiple keys are grouped into one batch transaction per table via `ExecuteBatchAsync` (atomic per table, not across tables). The pipeline decides hard vs soft delete (a table with soft-delete metadata is soft-deleted by its transformer — the adapter never special-cases it). Reply is the integer count of keys that actually deleted a row (a key whose row is missing or out of scope is not counted). |

> **Server-pinned columns.** A `SET`, `HSET` or `MSET` may name the table's
> `tenant-filter` column, and it is not refused: the pipeline overwrites it with the
> caller's own tenant, exactly as it does for a GraphQL `update` or `insert` that
> supplies one (see [Mutation behavior for tenant-owned rows](/BifrostQL/guides/org-model/#mutation-behavior-for-tenant-owned-rows)).
> The row never moves to another tenant. Because a row was updated, the reply still
> counts the field: `HSET orders:42 tenant_id other-tenant` answers `(integer) 1` and
> leaves `tenant_id` as the caller's tenant.

> **Cross-table atomicity.** Multi-key `MSET` and `DEL` commands execute one batch
> transaction per table. A failure or transformer veto rolls back that table's batch,
> not batches already committed for other tables in the same command.

Example write session in `redis-cli` (with `EnableWrites = true`):

```text
> SET users:42 '{"display_name":"Ada Lovelace"}'
OK
> SET users:999 '{"display_name":"Nobody"}'
(nil)
> HSET users:42 display_name "Ada"
(integer) 1
> HSET users:999 display_name "Nobody"
(integer) 0
> MSET users:42 '{"display_name":"Ada"}' users:43 '{"display_name":"Grace"}'
(integer) 2
> DEL users:42 users:999
(integer) 1
```

## Unsupported commands and non-goals

Any command the front door does not implement gets the Redis-compatible unknown-command
error, naming the command and echoing its arguments:

```text
ERR unknown command 'LPUSH', with args beginning with: 'x', 'y'
```

The command name and the echoed argument list are each capped at 128 characters
separately, and CR or LF in a client string is replaced with a space so an
argument cannot forge a second reply line. The command is never dispatched, so an
unsupported command can neither hang the connection loop nor leak internals — the
connection stays usable and you can issue a supported command on the same session.

**Explicit non-goals** (each returns `-ERR unknown command`, never a partial
or faked result): TTL / expiry (`EXPIRE`, `TTL`, `PERSIST`), pub/sub
(`SUBSCRIBE`, `PUBLISH`), Lua scripting (`EVAL`), cluster / sentinel commands,
transactions (`MULTI`/`EXEC`), and the Redis native collection operations
(list `LPUSH`/`LRANGE`, set, sorted-set, stream commands). BifrostQL exposes your
relational rows as key-addressed values, not native Redis data structures.

An authorization policy denial (`ACCESS_DENIED`) is answered with
`-NOPERM this user has no permissions to access the requested resource`, without
naming the denied table or column. An unexpected server-side execution fault is
answered with a sanitized `-ERR internal error`; the underlying exception is logged
server-side and never crosses the wire.

A read that a [schema reload](/BifrostQL/concepts/schema-generation/) overtook (an `MGET`
across tables whose second table was read after the reload swapped models) is answered with
`-TRYAGAIN The schema was reloaded while this request ran; send the request again.` Nothing
ran; sending the command again runs it on the new model.

A write to an `operation-id: required` table is refused, because a RESP write cannot carry an
[operation id](/BifrostQL/guides/mutations/#operation-ids): the command grammar has no slot for
one. Write such a table through GraphQL, the binary transport, gRPC or MCP, which can. The reply names the condition with
its code as the error kind, `-OPERATION_ID_REQUIRED this write requires an operation id.`, so a
client does not retry it as an internal fault. The other `OPERATION_ID_*` refusals are named the
same way.

## Error replies

| Wire reply | Cause |
|------------|-------|
| `-NOAUTH Authentication required.` | An identity-bearing command ran before `AUTH` succeeded (`HELLO` without inline `AUTH` returns the `NOAUTH HELLO …` variant). |
| `-WRONGPASS invalid username-password pair or user is disabled.` | Unknown username, wrong password, or candidate principal failed `IBifrostAuthContextFactory` projection. |
| `-ERR a credentialed AUTH requires a confidential transport (configure ServerCertificate on the listener, or set AllowCleartextAuth for development)` | `AUTH` or `HELLO … AUTH` sent over cleartext while `AllowCleartextAuth` is `false`. |
| `-ERR too many authentication attempts; try again later.` | Per-source (`MaxAuthAttemptsPerSource`) or per-account (`MaxAuthAttemptsPerAccount`) limit reached within `AuthRateLimitWindow`. |
| `-ERR Protocol error: unauthenticated command frame refused.` | Pre-auth frame exceeded `MaxPreAuthFrameLength`, exceeded 7 bulk strings, or used inline/nested framing. Connection closes. |
| `-ERR max number of clients reached` | `MaxConnections` reached on a cleartext listener, followed by close. On a TLS listener, excess connections are aborted before the handshake. |
| `-ERR unknown table '<name>'` | Table does not exist, or on a read command the caller is denied read access to it. |
| `-ERR table name '<name>' is ambiguous: more than one table matches; give the tables distinct names to address them over RESP` | Bare table name matches two or more tables (two or more readable tables on a read). |
| `-ERR write commands are disabled` | `SET`, `HSET`, `MSET`, or `DEL` sent while `EnableWrites` is `false`. |
| `-NOPERM this user has no permissions to access the requested resource` | Authorization policy denied the command (`ACCESS_DENIED`). |
| `-OPERATION_ID_REQUIRED this write requires an operation id.` | Write targeted a table declaring `operation-id: required` (other `OPERATION_ID_*` refusals follow the same `<CODE> <description>` format). |
| `-ERR too many keys for one table: <n> requested, at most <ceiling> per command` | Distinct keys for one table in `MGET` or `EXISTS` exceeded `max-query-rows`. |
| `-ERR a value in the command is not valid for its column` | A value the column cannot hold (text into a number column, a malformed date). Earlier releases answered `-ERR internal error`. |
| `-ERR internal error` | Unexpected server-side execution fault; details are logged server-side. |

## Security guarantees

- **Fail-closed identity.** No credential store means the port does not start; an
  unknown user or unmapped issuer is rejected, never defaulted to an ambient identity.
  No anonymous access unless `RequireAuthentication` is explicitly cleared.
- **Same pipeline as GraphQL.** Reads execute through `IQueryIntentExecutor`, so every
  registered filter transformer and column read guard applies unconditionally — tenant
  filter, soft-delete, and policy read guards hold on the wire. A row the identity
  cannot see is indistinguishable from a missing key, so existence never leaks.
- **Writes fail-closed and pipeline-bound.** Off by default; when enabled they route
  only through `IMutationIntentExecutor`. The adapter never builds its own predicate;
  the pipeline adds the tenant predicate, so a write targeting a row outside the
  caller's scope matches zero rows.
- **Parameterized always.** Table names are validated against the schema and key/column
  values bind as parameters through the intent executors, never concatenated into SQL.
- **Sanitized errors.** An out-of-subset command returns `-ERR unknown command` and
  the connection survives; policy denials return `-NOPERM` without schema names;
  unexpected internal faults return `-ERR internal error` with no DB internals on the
  wire.
- **Bounded decoder.** The codec caps bulk length, aggregate element count, nesting depth,
  and total frame length. Before `AUTH` it accepts only a flat array of at most seven
  bulk strings within `MaxPreAuthFrameLength` (4 KiB), so an unauthenticated peer cannot
  make the server buffer a 1 MiB frame.

## See also

- [Protocol Adapters (concept)](/BifrostQL/concepts/protocol-adapters/) — why an adapter owns only its wire and codec.
- [Authoring a Protocol Adapter](/BifrostQL/guides/protocol-adapters/) — the intent APIs and conformance kit RESP is built on.
- [Host Options Reference — `RespWireOptions`](/BifrostQL/reference/host-options/#respwireoptions) — every option and default generated from code.
- [PostgreSQL Wire Protocol (pgwire)](/BifrostQL/guides/pgwire/) — the sibling read-only SQL front door.
- [RESP Smoke Runbook](/BifrostQL/guides/resp-smoke/) — validate `redis-cli` / StackExchange.Redis end to end.
- [Authentication](/BifrostQL/guides/authentication/) — how principals and claims are mapped.
