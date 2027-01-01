---
title: "Test the Redis (RESP) Endpoint with redis-cli"
description: "Verify a BifrostQL RESP endpoint with redis-cli and StackExchange.Redis: check TLS, tenant isolation, refused logins, and optional writes."
---

BifrostQL can answer Redis clients straight from your SQL tables over RESP, the protocol Redis clients speak. It's read-only unless you turn writes on, and keys like `orders:1` map to row 1 of `orders`. By the end of these checks, you'll know clients connect over TLS, each login sees only its region, and a caller without a login gets nothing. See the [RESP guide](/BifrostQL/guides/resp/) for options and commands.

## Setup

You need:

- The .NET 9 SDK or newer.
- A throwaway SQL Server copy of [shop.sql](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/quickstart/db/shop.sql), because Step 4 changes rows: `products` is shared, `west` owns orders 1, 3, and 4, and `east` owns 2 and 5.
- A BifrostQL web project in a folder called `MyApi` with `BifrostQL.Server` and `BifrostQL.SqlServer` (the [Quickstart](/BifrostQL/getting-started/) builds one).
- OpenSSL, `redis-cli`, and a SQL client such as `sqlcmd` for Steps 4 and 5; Step 3 adds `StackExchange.Redis` as a package.

Run this block once inside `MyApi` to create `secrets.env`, then run `source secrets.env` in both host and client terminals. Running that block again makes new secrets that no longer match `resp.pfx` or the running host. Keep `secrets.env`, `resp.key`, and `resp.pfx` out of source control, and delete them after the test:

```bash
cat <<EOF > secrets.env
export Resp__CertificatePassword="$(openssl rand -hex 16)"
export Resp__WestSecret="$(openssl rand -hex 16)"
export Resp__EastSecret="$(openssl rand -hex 16)"
EOF
source secrets.env
```

Create a self-signed certificate; it's for this test and lasts seven days. RESP has no STARTTLS, so startup throws `InvalidOperationException` without `ServerCertificate` or loopback `AllowCleartextAuth = true`:

```bash
openssl req -x509 -newkey rsa:2048 -nodes -days 7 -subj "/CN=localhost" -keyout resp.key -out resp.crt
openssl pkcs12 -export -out resp.pfx -inkey resp.key -in resp.crt -passout env:Resp__CertificatePassword
```

In `appsettings.json`, point `ConnectionStrings:bifrost` at `shop` and add `dbo.orders` with its filter in braces; see [Metadata Keys](/BifrostQL/reference/metadata-keys/).

```json
{
  "ConnectionStrings": {
    "bifrost": "Server=localhost;Database=shop;User Id=sa;Password=xxx;TrustServerCertificate=True"
  },
  "BifrostQL": {
    "DisableAuth": true,
    "Metadata": ["dbo.orders { tenant-filter: region }"]
  }
}
```

With that rule, BifrostQL compares each login's tenant claim (`tenantId: "west"` in `Program.cs`) with the `region` column, so each login gets only its own rows. `DisableAuth` opens GraphQL without a token to anyone who can reach the host's web address, so keep it on this machine; port `6379` still requires a login.

Wire up the RESP listener and the two test logins in `Program.cs`:

```csharp
using System.Security.Cryptography.X509Certificates;
using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.Server.Resp;
using BifrostQL.SqlServer;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration));

builder.Services.AddBifrostResp(o =>
{
    o.Port = 6379;
    o.ServerCertificate = X509CertificateLoader.LoadPkcs12FromFile("resp.pfx", builder.Configuration["Resp:CertificatePassword"]);
    o.EnableWrites = builder.Configuration.GetValue<bool>("Resp:EnableWrites");
});

builder.Services.AddSingleton<IRespCredentialStore>(new InMemoryRespCredentialStore()
    .Add("west", builder.Configuration["Resp:WestSecret"]!, userId: "user-west", tenantId: "west")
    .Add("east", builder.Configuration["Resp:EastSecret"]!, userId: "user-east", tenantId: "east"));

var app = builder.Build();
app.UseBifrostQL();
await app.RunAsync();
```

Run `dotnet run` beside `resp.pfx` inside `MyApi`; port `6379` listens on `127.0.0.1`. If a metadata rule is invalid, the host still starts, GraphQL answers HTTP 200 with `The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem.`, and the server log names the table, key, and reason.

## Step 1: Read as `west` and `east`

BifrostQL caps sign-ins at 10 per account and 100 per client address a minute, and good logins count too. One `StackExchange.Redis` connection signs in more than once, so repeating these steps back to back can hit the limit. If you get `ERR too many authentication attempts; try again later.`, wait a minute or see the [RESP guide](/BifrostQL/guides/resp/).

Source `secrets.env` and connect as `west`. `REDISCLI_AUTH` keeps the secret off the command line, and `--cacert resp.crt` trusts this certificate; a certificate your client already trusts needs neither `--cacert` nor `TrustIssuer`. Omit `--tls` and `--cacert` only with loopback `AllowCleartextAuth = true`:

```bash
source secrets.env
REDISCLI_AUTH="$Resp__WestSecret" redis-cli --tls --cacert resp.crt --user west -h 127.0.0.1 -p 6379
```

Start with `PING`, a shared product row, and one of `west`'s orders to confirm the connection and table mapping work:

```text
127.0.0.1:6379> PING
PONG
127.0.0.1:6379> HGET products:1 price
"249.00"
127.0.0.1:6379> GET orders:1
"{\"id\":1,\"customer_id\":1,\"region\":\"west\",\"status\":\"open\"}"
127.0.0.1:6379> HGETALL orders:1
1) "id"
2) "1"
3) "customer_id"
4) "1"
5) "region"
6) "west"
7) "status"
8) "open"
```

Next, check that `west` can't see `east`'s order 2 in multi-key reads or `SCAN`, and that a missing column returns `(nil)`:

```text
127.0.0.1:6379> MGET orders:1 orders:2 orders:3
1) "{\"id\":1,\"customer_id\":1,\"region\":\"west\",\"status\":\"open\"}"
2) (nil)
3) "{\"id\":3,\"customer_id\":3,\"region\":\"west\",\"status\":\"shipped\"}"
127.0.0.1:6379> HGETALL orders:2
(empty array)
127.0.0.1:6379> HMGET orders:1 status region nosuch
1) "open"
2) "west"
3) (nil)
127.0.0.1:6379> SCAN 0 MATCH orders:* COUNT 100
1) "0"
2) 1) "orders:1"
   2) "orders:3"
   3) "orders:4"
```

`west` sees orders 1, 3, and 4, and nothing for 2. You can also scan matching keys directly from the shell:

```bash
REDISCLI_AUTH="$Resp__WestSecret" redis-cli --tls --cacert resp.crt --user west -h 127.0.0.1 -p 6379 --scan --pattern 'orders:*'
```

Unsupported Redis commands should return an error without breaking the session, so try a few and follow them with `PING`:

```text
127.0.0.1:6379> LPUSH x y
(error) ERR unknown command 'LPUSH', with args beginning with: 'x', 'y'
127.0.0.1:6379> SUBSCRIBE news
(error) ERR unknown command 'SUBSCRIBE', with args beginning with: 'news'
127.0.0.1:6379> MULTI
(error) ERR unknown command 'MULTI', with args beginning with:
127.0.0.1:6379> PING
PONG
```

Now reconnect as `east` to confirm it sees only orders 2 and 5:

```bash
REDISCLI_AUTH="$Resp__EastSecret" redis-cli --tls --cacert resp.crt --user east -h 127.0.0.1 -p 6379
```

```text
127.0.0.1:6379> MGET orders:1 orders:2 orders:3
1) (nil)
2) "{\"id\":2,\"customer_id\":2,\"region\":\"east\",\"status\":\"shipped\"}"
3) (nil)
127.0.0.1:6379> SCAN 0 MATCH orders:* COUNT 100
1) "0"
2) 1) "orders:2"
   2) "orders:5"
```

**If it differs:**

- **Connection or TLS handshake fails:** Either `resp.crt` is wrong or expired, the host isn't running, or `MaxConnections` (default `100`, taken before TLS) is reached, which cuts off a TLS client right away. Start the host, regenerate the certificate, or shrink the pool and raise `MaxConnections`.
- **`NOPERM this user has no permissions to access the requested resource`:** The login has no tenant claim; check your credential store.
- **`ERR unknown table '<name>'`:** The name is wrong or this login can't read that table.

## Step 2: Check refused callers

Because port `6379` requires authentication, connecting without credentials should refuse `GET` and even `PING`:

```bash
redis-cli --tls --cacert resp.crt -h 127.0.0.1 -p 6379
```

```text
127.0.0.1:6379> GET orders:1
(error) NOAUTH Authentication required.
127.0.0.1:6379> PING
(error) NOAUTH Authentication required.
```

On that same connection, try an unknown login to confirm it gets `WRONGPASS`, then sign in as `west`:

```text
127.0.0.1:6379> AUTH nobody guess
(error) WRONGPASS invalid username-password pair or user is disabled.
127.0.0.1:6379> AUTH west <your-west-secret>
OK
127.0.0.1:6379> GET orders:1
"{\"id\":1,\"customer_id\":1,\"region\":\"west\",\"status\":\"open\"}"
```

Now try a wrong password for `west` in a single command. A wrong login gets `WRONGPASS`, and in this one-line form `redis-cli` prints both lines because its `AUTH` failed, so the `GET` was refused with `NOAUTH`:

```bash
REDISCLI_AUTH="wrong" redis-cli --tls --cacert resp.crt --user west -h 127.0.0.1 -p 6379 GET orders:1
```

```text
(error) NOAUTH Authentication required.
AUTH failed: WRONGPASS invalid username-password pair or user is disabled.
```

**If it differs:**

- **`WRONGPASS` with the right secret:** If `secrets.env` was made again after the host started, the client and host have different secrets and the new certificate password won't open `resp.pfx`. Source `secrets.env`, run the two `openssl` commands from Setup again, and restart the host. Custom `ClaimsIdentity` instances also need an `authenticationType` and user ID (`ClaimTypes.NameIdentifier`), or BifrostQL rejects them.

<details>
<summary>Plain-TCP AUTH error</summary>

Plain-TCP `AUTH` with `RequireAuthentication` and `AllowCleartextAuth` both `false` returns `ERR a credentialed AUTH requires a confidential transport (configure ServerCertificate on the listener, or set AllowCleartextAuth for development)`.

</details>

## Step 3: Check `StackExchange.Redis`

From inside your `MyApi` folder, create a console app next to it, add `StackExchange.Redis`, and copy `resp.crt` into the new folder:

```bash
cd ..
dotnet new console -n RespClient
cd RespClient
dotnet add package StackExchange.Redis
cp ../MyApi/resp.crt .
```

Put the client checks in `Program.cs`:

```csharp
using StackExchange.Redis;

var config = new ConfigurationOptions
{
    EndPoints = { { "localhost", 6379 } },
    User = "west",
    Password = Environment.GetEnvironmentVariable("WEST_SECRET"),
    Ssl = true,
};
// The test certificate signed itself, so the client is told to trust exactly that one.
config.TrustIssuer("resp.crt");

await using var redis = await ConnectionMultiplexer.ConnectAsync(config);
var db = redis.GetDatabase();

Console.WriteLine($"price: {await db.HashGetAsync("products:1", "price")}");

foreach (var value in await db.StringGetAsync(new RedisKey[] { "orders:1", "orders:2", "orders:3" }))
    Console.WriteLine(value.IsNull ? "(nothing)" : value.ToString());

foreach (var key in redis.GetServer("localhost", 6379).Keys(pattern: "orders:*"))
    Console.WriteLine(key);
```

Load the secrets from `MyApi` into this terminal and run the client:

```bash
source ../MyApi/secrets.env
WEST_SECRET="$Resp__WestSecret" dotnet run
```

```text
price: 249.00
{"id":1,"customer_id":1,"region":"west","status":"open"}
(nothing)
{"id":3,"customer_id":3,"region":"west","status":"shipped"}
orders:1
orders:3
orders:4
```

`StackExchange.Redis` reads `products:1` and `west`'s orders, and runs `IServer.Keys`. As in Step 1, the server answers nothing for `orders:2`.

**If it differs:**

- **`WRONGPASS` or an empty password:** `secrets.env` wasn't sourced in this terminal. Run `source ../MyApi/secrets.env` and try again.
- **Certificate error:** `resp.crt` is missing from this folder or is from an older run. Copy the current `../MyApi/resp.crt` into `RespClient`.

## Step 4: Check writes

Before you turn writes on, connect as `west` and confirm the endpoint refuses writes by default:

```text
127.0.0.1:6379> SET products:1 '{"price":1}'
(error) ERR write commands are disabled
```

Now restart the host in `MyApi` with `Resp__EnableWrites=true dotnet run`, which logs a warning when writes are enabled. Orders 1 to 5 already have items, so insert an empty order in your SQL client to give `DEL` a row it can delete:

```sql
INSERT INTO orders (customer_id, region, status) VALUES (3, 'west', 'open');
SELECT MAX(id) FROM orders;
```

A fresh copy returns `6`; on a repeat run, use the higher ID `SELECT MAX(id)` prints.

Reconnect as `west` and update order 1 to confirm `SET`, `HSET`, and `HMSET` work:

```text
127.0.0.1:6379> SET orders:1 '{"status":"shipped"}'
OK
127.0.0.1:6379> HGET orders:1 status
"shipped"
127.0.0.1:6379> HSET orders:1 status open
(integer) 1
127.0.0.1:6379> HMSET orders:1 status open
OK
```

Next, check that `west` can't touch `east`'s order 2 and that `MSET` updates `west`'s orders in one call. Here `MSET` answers with the number of changed rows where Redis says `OK`, and `HSET` answers with the number of written fields:

```text
127.0.0.1:6379> SET orders:2 '{"status":"open"}'
(nil)
127.0.0.1:6379> HSET orders:2 status open
(integer) 0
127.0.0.1:6379> DEL orders:2
(integer) 0
127.0.0.1:6379> MSET orders:1 '{"status":"shipped"}' orders:3 '{"status":"open"}'
(integer) 2
127.0.0.1:6379> MSET orders:1 '{"status":"open"}' orders:3 '{"status":"shipped"}'
(integer) 2
```

Now delete the empty order you added, then check how BifrostQL handles foreign-key constraints, invalid column types, and missing keys:

```text
127.0.0.1:6379> DEL orders:6
(integer) 1
127.0.0.1:6379> DEL orders:1
(error) ERR the write conflicts with a constraint or with the stored data
127.0.0.1:6379> HSET products:1 price cheap
(error) ERR a value in the command is not valid for its column
127.0.0.1:6379> SET products:99 '{"name":"Kite","price":10}'
(nil)
```

`DEL orders:1` is refused because it still has order items, and `SET` returns `(nil)` for `products:99` because it never inserts.

**If it differs:**

- **`NOPERM` on a write:** The login has no tenant claim, or a policy on the table doesn't allow that operation.
- **`ERR unknown table '<name>'` on a write:** The login can't read the table and has no write policy like `policy-actions: update`.
- **`ERR internal error`:** BifrostQL sanitized a server fault; check the log.

## Step 5: Check SQL Server

Run this query in your SQL client to check what's left in `orders`:

```sql
SELECT id, region, status FROM orders ORDER BY id;
```

```text
1	west	open
2	east	shipped
3	west	shipped
4	west	open
5	east	open
```

With a fresh copy, order 6 is gone (on a repeat run, the number you deleted is gone), `east`'s orders 2 and 5 never changed, and orders 1 and 3 have the status they started with. Restart the host without `Resp__EnableWrites` to turn writes off again.

## Before you use this for real

- **`DisableAuth`:** Take `"DisableAuth": true` out of `appsettings.json`, because it opens GraphQL without a token to anyone who can reach the host's web address.
- **Credential store:** Replace `InMemoryRespCredentialStore` with constant-time lookups; BifrostQL already checks a dummy hash for unknown accounts.
- **Network access:** `RespWireOptions.BindAddress` defaults to `127.0.0.1`. Opening it needs another `BindAddress` and a certificate for the host's real name; connecting from another computer wasn't tested here.

## Related

- [Redis Wire Protocol (RESP)](/BifrostQL/guides/resp/) covers options, commands, and limits.
- [Protocol Adapters](/BifrostQL/concepts/protocol-adapters/) explains the shared pipeline.
- [Authentication](/BifrostQL/guides/authentication/) covers identity projection and `IBifrostAuthContextFactory`.
- [Row and Column Authorization Policies](/BifrostQL/guides/authorization/) explains RESP policies.
- [Multi-Tenant Organization Data Model](/BifrostQL/guides/org-model/) covers `tenant-filter` rules.
- [Connect Grafana, Metabase, and psql to BifrostQL](/BifrostQL/guides/pgwire-bi-smoke/) tests PostgreSQL access.
- [Test the LDAP Endpoint with ldapsearch and Grafana](/BifrostQL/guides/ldap-smoke/) tests LDAP access.
