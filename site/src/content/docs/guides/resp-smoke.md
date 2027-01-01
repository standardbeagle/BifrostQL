---
title: "Test the Redis (RESP) Endpoint with redis-cli"
description: "Test a running BifrostQL RESP endpoint with redis-cli and StackExchange.Redis: configure TLS or dev auth, run GET/HGETALL/SCAN, and verify tenant isolation."
---

Use this runbook to verify a running BifrostQL host over its Redis RESP wire
endpoint with `redis-cli` and `StackExchange.Redis`. Reads and opt-in writes
travel the same transformer pipeline as GraphQL, so tenant isolation,
soft-delete, and policy guards apply on the wire.

Automated in-process tests cover the `StackExchange.Redis` handshake and
tenant-scoped reads over a loopback socket. Run these steps to verify your
deployed host wiring and external clients cross-process. For the full command
map, key format, and security model, see the
[Redis Wire Protocol (RESP) guide](/BifrostQL/guides/resp/).

## Prerequisites

- A BifrostQL host with `AddBifrostResp` registered, an `IRespCredentialStore`
  supplying logins for two different tenants, and either
  `RespWireOptions.ServerCertificate` (for TLS) or
  `RespWireOptions.AllowCleartextAuth = true` (for loopback development only).
  When `RequireAuthentication` is `true` (the default), the host throws
  `InvalidOperationException` at startup if neither is configured.
- A tenant-scoped table such as `orders` configured with
  `tenant-filter: tenant_id`, containing seed rows for both `tenant-a` (for
  example `id` 1 and 2) and `tenant-b` (for example `id` 3).
- Network reachability to the listener port (default `6379`).
  `RespWireOptions.BindAddress` defaults to `IPAddress.Loopback` (`127.0.0.1`).
  If you test from another host or container, set `BindAddress` to a specific
  interface or `IPAddress.Any` during testing, then narrow it back before
  deploying; otherwise remote clients get connection refused.
- `redis-cli` and/or a .NET console app referencing `StackExchange.Redis`.

Generate a temporary self-signed PKCS#12 (`.pfx`) certificate for local TLS
testing:

```bash
openssl req -x509 -newkey rsa:2048 -nodes -days 7 -subj "/CN=localhost" -keyout resp.key -out resp.crt \
  && openssl pkcs12 -export -out resp.pfx -inkey resp.key -in resp.crt -passout pass:dev-smoke
```

Example server wiring with a two-tenant `IRespCredentialStore`:

```csharp
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using BifrostQL.Server.Auth;
using BifrostQL.Server.Resp;
using Microsoft.AspNetCore.Identity;

builder.Services.AddBifrostResp(o =>
{
    // Defaults to IPAddress.Loopback (127.0.0.1). Set a specific interface or
    // IPAddress.Any only when testing from another host or container.
    o.BindAddress = IPAddress.Loopback;
    o.Port = 6379;
    o.RequireAuthentication = true;   // AUTH required before any identity-bearing command
    o.Endpoint = "/graphql";          // the BifrostQL endpoint to read
    o.ServerCertificate = new X509Certificate2("resp.pfx", "dev-smoke");
    // For loopback development without TLS, omit ServerCertificate and set:
    // o.AllowCleartextAuth = true;   // development only; logs a startup warning
    // o.EnableWrites = true;         // opt-in: SET/HSET/MSET/DEL through the mutation pipeline
});

builder.Services.AddSingleton<IRespCredentialStore, SmokeRespCredentialStore>();

public sealed class SmokeRespCredentialStore : IRespCredentialStore
{
    private static readonly PasswordHasher<string> Hasher = new();

    private static readonly Dictionary<string, RespLogin> Logins = new(StringComparer.Ordinal)
    {
        ["analyst_a"] = CreateLogin("analyst_a", "user-a", "tenant-a", "secret-a"),
        ["analyst_b"] = CreateLogin("analyst_b", "user-b", "tenant-b", "secret-b"),
    };

    public Task<RespLogin?> FindAsync(string username, CancellationToken cancellationToken)
        => Task.FromResult(Logins.TryGetValue(username, out var login) ? login : null);

    private static RespLogin CreateLogin(string username, string userId, string tenantId, string secret)
    {
        var identity = new ClaimsIdentity(
            new[]
            {
                new Claim(ClaimTypes.NameIdentifier, userId),
                new Claim(LocalAuthClaims.Tenant, tenantId),
            },
            authenticationType: "resp");

        return new RespLogin(Hasher.HashPassword(username, secret), new ClaimsPrincipal(identity));
    }
}
```

Replace `SmokeRespCredentialStore` with a constant-time production store before
deploying.

> **No STARTTLS.** RESP has no in-protocol TLS upgrade. Set
> `RespWireOptions.ServerCertificate` to terminate TLS on the listener. Without
> it, `AUTH` and inline `HELLO ... AUTH` are refused before any credential is
> checked with `ERR a credentialed AUTH requires a confidential transport (configure ServerCertificate on the listener, or set AllowCleartextAuth for development)`,
> unless `AllowCleartextAuth = true` is explicitly set for loopback development
> or behind a TLS-terminating proxy.

## Step 1 — redis-cli

Connect as the first tenant login (`analyst_a`, password `secret-a`). For a
TLS-enabled listener using the self-signed certificate above, pass `--tls` and
`--cacert resp.crt` (omit those flags only when `AllowCleartextAuth = true` on
loopback):

```bash
redis-cli --tls --cacert resp.crt -h localhost -p 6379 --user analyst_a --pass secret-a
```

Run these commands at the prompt (replace `orders` and the primary-key values
with a tenant-scoped table in your database):

```text
PING
HGETALL orders:1
GET orders:1
GET orders:3
HGETALL orders:3
SCAN 0 MATCH orders:* COUNT 100
LPUSH x y
PING
```

**Expected output:**

```text
PONG
1) "id"
2) "1"
3) "tenant_id"
4) "tenant-a"
5) "name"
6) "a-first"
"{\"id\":1,\"tenant_id\":\"tenant-a\",\"name\":\"a-first\"}"
(nil)
(empty array)
1) "0"
2) 1) "orders:1"
   2) "orders:2"
(error) ERR unknown command 'LPUSH', with args beginning with: 'x', 'y'
PONG
```

`HGETALL` and `GET` return only rows for `tenant-a`. Requesting `tenant-b`'s key
(`orders:3`) returns `(nil)` on `GET` and `(empty array)` on `HGETALL`,
indistinguishable from a missing key. `SCAN` enumerates only `tenant-a` keys.
Unsupported commands (`LPUSH`, `SUBSCRIBE`, `MULTI`) return `ERR unknown command`
and leave the session usable for the following `PING`.

Reconnect as `analyst_b` (`secret-b`) and repeat `GET orders:1`, `GET orders:3`,
and `SCAN 0 MATCH orders:* COUNT 100`. Confirm `orders:1` returns `(nil)`,
`orders:3` returns `tenant-b`'s JSON row, and `SCAN` returns only `tenant-b`
keys.

## Step 2 — StackExchange.Redis

Run a standalone .NET client referencing `StackExchange.Redis`:

```csharp
using StackExchange.Redis;

var config = new ConfigurationOptions
{
    EndPoints = { { "localhost", 6379 } },
    User = "analyst_a",
    Password = "secret-a",
    Ssl = true, // omit only when AllowCleartextAuth = true on loopback
    AbortOnConnectFail = false,
};
// Local self-signed certificate only; trust the CA certificate in production.
config.CertificateValidation += (_, _, _, _) => true;

await using var mux = await ConnectionMultiplexer.ConnectAsync(config);
var db = mux.GetDatabase();

Console.WriteLine($"PING: {db.Ping()}");

foreach (var e in await db.HashGetAllAsync("orders:1"))
    Console.WriteLine($"{e.Name}={e.Value}");

Console.WriteLine($"GET orders:1: {await db.StringGetAsync("orders:1")}");
Console.WriteLine($"HGETALL orders:3 count: {(await db.HashGetAllAsync("orders:3")).Length}");

var scan = (RedisResult[])await db.ExecuteAsync("SCAN", "0", "MATCH", "orders:*", "COUNT", "100");
Console.WriteLine($"SCAN cursor={scan[0]}, keys={string.Join(", ", (RedisResult[])scan[1]!)}");
```

**Expected:** `ConnectionMultiplexer.ConnectAsync` returns a connected
multiplexer after the `HELLO`/`AUTH`/`CLIENT`/binary-`ECHO` handshake. `Ping()`
prints a positive duration, `HashGetAllAsync("orders:1")` prints `id=1`,
`tenant_id=tenant-a`, and `name=a-first`, `HashGetAllAsync("orders:3")` has
length `0`, and `SCAN` prints cursor `0` with keys `orders:1, orders:2`.

## Step 3 — Optional write surface (`EnableWrites = true`)

Writes are disabled by default. With `EnableWrites = false`, confirm that
`SET orders:1 '{"name":"blocked"}'` returns
`(error) ERR write commands are disabled`.

If your host opts in with `o.EnableWrites = true`, verify `SET`, `HSET`, and
`DEL` through `redis-cli` as `analyst_a`:

```text
SET orders:1 '{"name":"a-updated"}'
HSET orders:1 name a-renamed
SET orders:3 '{"name":"cross-tenant"}'
HSET orders:3 name cross-tenant
DEL orders:2
DEL orders:3
```

**Expected output:**

```text
OK
(integer) 1
(nil)
(integer) 0
(integer) 1
(integer) 0
```

`SET` updates an existing row in the caller's tenant and replies `OK`; it does
not insert missing rows and replies `(nil)` when zero rows are affected (missing
or another tenant). `HSET` replies with the number of fields updated (`1`), or
`0` when the row is missing or outside the caller's tenant. `DEL` replies with
the number of rows deleted (`1` for `orders:2`, `0` for `tenant-b`'s `orders:3`)
and runs soft-delete transformers when configured on the table.

## Verification checklist

Confirm each check passes against your host before signing off:

- `redis-cli` connects with TLS (or explicit loopback `AllowCleartextAuth`) and
  answers `PING` with `PONG`.
- `GET`, `HGETALL`, and `SCAN` return only rows belonging to the authenticated
  tenant.
- Reconnecting with a second-tenant login returns a disjoint set of keys and
  rows.
- An unsupported command (`LPUSH`) returns `ERR unknown command` and the
  connection stays usable.
- `StackExchange.Redis` completes its handshake and returns the same
  tenant-scoped results.
- If `EnableWrites = true`, `SET`, `HSET`, and `DEL` affect only rows in the
  caller's tenant and return `(nil)` or `0` for another tenant's key.

If any step fails, capture the command, wire reply, and server log output to
diagnose the cause.

## Troubleshooting

- **Host throws `InvalidOperationException` at startup mentioning a confidential
  transport:** `RequireAuthentication` is `true` (the default) with neither
  `ServerCertificate` nor `AllowCleartextAuth = true`. Configure
  `RespWireOptions.ServerCertificate`, or set `AllowCleartextAuth = true` for
  loopback development only.
- **Connection refused from another host or container:**
  `RespWireOptions.BindAddress` defaults to `IPAddress.Loopback` (`127.0.0.1`).
  Bind a specific interface or `IPAddress.Any` during testing, then narrow it
  back before deploying.
- **`ERR a credentialed AUTH requires a confidential transport ...`:** The
  client sent `AUTH` or `HELLO ... AUTH` over plain TCP while
  `AllowCleartextAuth` is `false`. An auth-required host refuses to start in that
  configuration, so this reply appears only when `RequireAuthentication` is `false`
  and no `ServerCertificate` is set. Configure `ServerCertificate` and connect
  with TLS (`redis-cli --tls`, `Ssl = true`), or set `AllowCleartextAuth = true`
  for loopback development only.
- **`NOAUTH Authentication required.`:** An identity-bearing command ran before
  `AUTH` (or inline `HELLO ... AUTH`) succeeded. Pass `--user` and `--pass` to
  `redis-cli` or configure `User` and `Password` on `ConfigurationOptions`.
- **`WRONGPASS invalid username-password pair or user is disabled.`:** The
  username or secret did not match `IRespCredentialStore`, or
  `IBifrostAuthContextFactory` rejected the returned `ClaimsPrincipal`. Confirm
  the `ClaimsIdentity` sets an `authenticationType` (so `IsAuthenticated` is
  `true`) and includes a subject claim (`ClaimTypes.NameIdentifier` or `sub`).
- **`ERR too many authentication attempts; try again later.`:** A limit on
  failed sign-ins was reached. In versions after NuGet `0.4.1326`, the defaults per `AuthRateLimitWindow` (`1` minute)
  are `MaxAuthAttemptsPerAccount = 10` from one address to one account,
  `MaxAuthAttemptsPerSource = 100` from one address, and
  `MaxAuthAttemptsPerAccountAcrossSources = 100` to one account. Correct the
  password and wait for the window to end.
- **`ERR max number of clients reached` (or immediate close on TLS):**
  Concurrent sessions reached `RespWireOptions.MaxConnections` (default `100`,
  reserved at accept before the TLS handshake). Lower client pool size or raise
  `MaxConnections`.
- **A `StackExchange.Redis` client never connects (times out on the tracer):**
  The client's connection tracer is a binary `ECHO`. The front door echoes raw
  argument bytes verbatim; if a custom build or proxy re-encodes `ECHO` through
  UTF-8 string conversion, the bulk length changes and the client desyncs.
- **`CONFIG GET` / `CLUSTER` / `SENTINEL` errors during connect:** Expected. The
  front door does not implement Redis admin or cluster commands;
  `StackExchange.Redis` tolerates the `-ERR` replies and connects anyway.
- **`NOPERM this user has no permissions to access the requested resource`:**
  Authorization policy denied the command. This refusal is terminal (not
  retryable); verify the principal's roles, permissions, and table policy
  metadata.
- **`ERR unknown table '<name>'` on a read (`GET`, `HGETALL`, `SCAN`):** Either
  the table does not exist or the authenticated identity has no read access to
  it. Read commands hide unreadable tables identically to missing tables.
- **`ERR internal error`:** An unexpected server-side fault occurred (for
  example, a missing tenant claim on a tenant-filtered table or a database
  error). Execution faults are sanitized on the wire; check the BifrostQL server
  logs for the underlying exception.
- **Writes return `ERR write commands are disabled`:** The write surface is off
  by default; set `RespWireOptions.EnableWrites = true` to opt in to
  `SET`/`HSET`/`MSET`/`DEL`.

## Related

- [Redis Wire Protocol (RESP)](/BifrostQL/guides/resp/) — `RespWireOptions` reference, command map, key format, and security guarantees.
- [Protocol Adapters](/BifrostQL/concepts/protocol-adapters/) — how front doors share the query, mutation, and security pipeline.
- [Authentication](/BifrostQL/guides/authentication/) — identity projection and `IBifrostAuthContextFactory`.
- [Row and Column Authorization Policies](/BifrostQL/guides/authorization/) — read and write policies enforced on RESP commands.
- [Multi-Tenant Organization Data Model](/BifrostQL/guides/org-model/) — configuring `tenant-filter` and tenant claims.
- [Connect Grafana, Metabase, and psql to BifrostQL](/BifrostQL/guides/pgwire-bi-smoke/) — manual end-to-end checks for the PostgreSQL wire front door.
- [Test the LDAP Endpoint with ldapsearch and Grafana](/BifrostQL/guides/ldap-smoke/) — manual end-to-end checks for the LDAP front door.
