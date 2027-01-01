---
title: "Test the Redis (RESP) Endpoint with redis-cli"
description: "Verify a BifrostQL RESP endpoint with redis-cli and StackExchange.Redis: check TLS, tenant isolation, refused logins, and optional writes."
---

Say an existing service expects Redis, and the data it needs already lives in SQL Server. BifrostQL can answer Redis clients straight from your SQL tables over RESP, the protocol Redis clients speak.

Keys like `orders:1` map to row 1 of `orders`. The endpoint stays read-only unless you turn writes on. Let's put it through a quick check with `redis-cli` and `StackExchange.Redis`.

By the end of these checks, you'll know clients connect over TLS, each login sees only its region, and a caller without a login gets nothing. See the [RESP guide](/BifrostQL/guides/resp/) for the full list of options and commands.

## Setup

Before we start, you need:

- The .NET 9 SDK or newer.
- A throwaway SQL Server copy of [shop.sql](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/quickstart/db/shop.sql), because Step 4 changes rows. In that database, `products` is shared, `west` owns orders 1, 3, and 4, and `east` owns 2 and 5.
- A BifrostQL web project in a folder called `MyApi` with `BifrostQL.Server` and `BifrostQL.SqlServer` (the [Quickstart](/BifrostQL/getting-started/) builds one).
- OpenSSL, `redis-cli`, and a SQL client such as `sqlcmd` for Steps 4 and 5. Step 3 adds `StackExchange.Redis` as a package.

First, let's generate passwords for the TLS certificate and our two test logins (`west` and `east`). Run this block once inside `MyApi` to write `secrets.env`, then run `source secrets.env` in both your host and client terminals:

```bash
cat <<EOF > secrets.env
export Resp__CertificatePassword="$(openssl rand -hex 16)"
export Resp__WestSecret="$(openssl rand -hex 16)"
export Resp__EastSecret="$(openssl rand -hex 16)"
EOF
source secrets.env
```

Avoid running that block a second time. Running it again makes new secrets that no longer match `resp.pfx` or the running host. Keep `secrets.env`, `resp.key`, and `resp.pfx` out of source control, and delete them after the test.

Next, we need a certificate for the RESP listener. RESP has no STARTTLS, so startup throws `InvalidOperationException` unless you set `ServerCertificate` or loopback `AllowCleartextAuth = true`. This creates a self-signed certificate that lasts seven days for our test:

```bash
openssl req -x509 -newkey rsa:2048 -nodes -days 7 -subj "/CN=localhost" -keyout resp.key -out resp.crt
openssl pkcs12 -export -out resp.pfx -inkey resp.key -in resp.crt -passout env:Resp__CertificatePassword
```

Now let's point `ConnectionStrings:bifrost` in `appsettings.json` at your `shop` database and add a tenant filter on `dbo.orders` in braces (see [Metadata Keys](/BifrostQL/reference/metadata-keys/) for the rule syntax):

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

With that rule, BifrostQL compares each login's tenant claim (`tenantId: "west"` in `Program.cs`) against the `region` column, so each login gets only its own rows.

`DisableAuth` turns off sign-in for GraphQL, so anyone who can reach the host's web address can use GraphQL without a token. Keep this host on your own machine; port `6379` still requires a login.

With config ready, wire up the RESP listener and the two test logins in `Program.cs`:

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

Start the host with `dotnet run` inside `MyApi`, right beside `resp.pfx`. Port `6379` listens on `127.0.0.1`.

If a metadata rule is invalid, the host still starts. GraphQL answers HTTP 200 with `The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem.`, and the server log names the table, key, and reason.

## Step 1: Read as `west` and `east`

Let's open a second terminal and see what `west` can read. We'll load `secrets.env` and pass the password through `REDISCLI_AUTH` so it stays off the command line.

Because our test certificate is self-signed, we pass `--cacert resp.crt` so `redis-cli` trusts it. A certificate your client already trusts needs neither `--cacert` nor `TrustIssuer`. Omit `--tls` and `--cacert` only with loopback `AllowCleartextAuth = true`:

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

That proves the table mapping works: `GET` returns the row as JSON, and `HGET` or `HGETALL` returns individual columns as hash fields.

So what happens if `west` asks for `east`'s order 2? Let's test multi-key reads, `HGETALL`, a missing column name (`nosuch`), and `SCAN`:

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

`west` sees orders 1, 3, and 4, and gets `(nil)` or an empty array for order 2. Asking for a column that doesn't exist also returns `(nil)`.

If you'd rather list matching keys without opening an interactive prompt, you can run `--scan` straight from the shell:

```bash
REDISCLI_AUTH="$Resp__WestSecret" redis-cli --tls --cacert resp.crt --user west -h 127.0.0.1 -p 6379 --scan --pattern 'orders:*'
```

What about Redis commands BifrostQL doesn't support, like lists, pub/sub, or transactions? They should return an error without breaking your session. Try a few, then send `PING` to confirm the connection is still alive:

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

That's `west`'s view. Now let's disconnect and sign in as `east` to see if the filter flips the other way:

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

`east` sees only orders 2 and 5, while `west`'s orders come back as `(nil)`. Both logins hit the same SQL table and stay in their own lane.

**If it differs:**

- **Connection or TLS handshake fails:** Either `resp.crt` is wrong or expired, the host isn't running, or `MaxConnections` (default `100`, taken before TLS) is reached, which cuts off a TLS client right away. Start the host, regenerate the certificate, or shrink the pool and raise `MaxConnections`.
- **`ERR too many authentication attempts; try again later.`:** A limit on failed sign-ins was reached; after NuGet `0.4.1326`, only failures count, with per-minute defaults of 10 from one address to one account, 100 from one address, and 100 to one account from all addresses. Up to `0.4.1326`, successful sign-ins count too, so running these steps several times in a row can reach it. Correct the password and wait for the minute to end; the [RESP guide](/BifrostQL/guides/resp/) has the options.
- **`NOPERM this user has no permissions to access the requested resource`:** The login has no tenant claim; check your credential store.
- **`ERR unknown table '<name>'`:** The table name is wrong, or this login can't read that table.

## Step 2: Check refused callers

Valid logins stay isolated. Now let's make sure a caller without credentials gets nothing.

Port `6379` requires authentication, so connect without a username or password and try `GET` and even `PING`:

```bash
redis-cli --tls --cacert resp.crt -h 127.0.0.1 -p 6379
```

```text
127.0.0.1:6379> GET orders:1
(error) NOAUTH Authentication required.
127.0.0.1:6379> PING
(error) NOAUTH Authentication required.
```

Stay on that same connection and try a bogus account to confirm you get `WRONGPASS`. Then authenticate as `west` and read `orders:1`:

```text
127.0.0.1:6379> AUTH nobody guess
(error) WRONGPASS invalid username-password pair or user is disabled.
127.0.0.1:6379> AUTH west <your-west-secret>
OK
127.0.0.1:6379> GET orders:1
"{\"id\":1,\"customer_id\":1,\"region\":\"west\",\"status\":\"open\"}"
```

Let's also check a wrong password for `west` in a single shell command. A wrong login returns `WRONGPASS`. In this one-line form, `redis-cli` prints both lines because its `AUTH` failed, so the `GET` was refused with `NOAUTH`:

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

`redis-cli` is handy for quick checks, and now we want to see a .NET client library talk to the same listener. Let's test `StackExchange.Redis`.

From inside `MyApi`, create a sibling console app, add `StackExchange.Redis`, and copy `resp.crt` over so the client can trust our self-signed certificate:

```bash
cd ..
dotnet new console -n RespClient
cd RespClient
dotnet add package StackExchange.Redis
cp ../MyApi/resp.crt .
```

Replace `Program.cs` with the same read checks we ran by hand:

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

Load the secrets from `MyApi` into this terminal and run it:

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

`StackExchange.Redis` connects over TLS, reads `products:1` and `west`'s orders, and enumerates keys through `IServer.Keys`. As in Step 1, the server returns nothing for `orders:2`.

**If it differs:**

- **`WRONGPASS` or an empty password:** `secrets.env` wasn't sourced in this terminal. Run `source ../MyApi/secrets.env` and try again.
- **Certificate error:** `resp.crt` is missing from this folder or is from an older run. Copy the current `../MyApi/resp.crt` into `RespClient`.

## Step 4: Check writes

Reads and auth look solid. Now let's test writes, starting with the default read-only guard.

Before you enable writes, connect as `west` and try to update a product:

```text
127.0.0.1:6379> SET products:1 '{"price":1}'
(error) ERR write commands are disabled
```

Writes are refused by default. Now restart the host in `MyApi` with `Resp__EnableWrites=true dotnet run` (the host logs a warning when writes are enabled).

We'll also test `DEL` in a moment. Orders 1 to 5 already have order items, so insert an empty order in your SQL client to give `DEL` a row it can safely delete:

```sql
INSERT INTO orders (customer_id, region, status) VALUES (3, 'west', 'open');
SELECT MAX(id) FROM orders;
```

A fresh copy of `shop` returns `6`. On a repeat run, use the higher ID `SELECT MAX(id)` prints.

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

That covers single-row updates for `west`. What if `west` tries to change or delete `east`'s order 2?

Let's try that next, then update two of `west`'s orders at once with `MSET`. Notice two return-value details here: `MSET` answers with the number of changed rows where Redis says `OK`, and `HSET` answers with the number of written fields:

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

Every write against `orders:2` came back `(nil)` or `0`, leaving `east`'s row untouched. Meanwhile, `MSET` updated both of `west`'s orders and flipped them back.

Finally, let's delete the empty order we added and check three error cases: a foreign-key constraint, an invalid column type, and a key that doesn't exist:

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

Order 6 is deleted. `DEL orders:1` is refused because it still has order items, `HSET` rejects `cheap` for `price`, and `SET` returns `(nil)` for `products:99` because it never inserts.

**If it differs:**

- **`NOPERM` on a write:** The login has no tenant claim, or a policy on the table doesn't allow that operation.
- **`ERR unknown table '<name>'` on a write:** The login can't read the table and has no write policy like `policy-actions: update`.
- **`ERR internal error`:** BifrostQL sanitized a server fault; check the log.

## Step 5: Check SQL Server

The Redis responses all looked right, so let's verify the table itself in SQL Server. Run this query in your SQL client to see what's left in `orders`:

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

With a fresh copy, order 6 is gone (on a repeat run, the number you deleted is gone). `east`'s orders 2 and 5 never changed, and orders 1 and 3 are back to the status they started with.

When you're finished, restart the host without `Resp__EnableWrites` to turn writes off again.

## Before you use this for real

This setup is fine for a local check, though three things need to change before real traffic hits it:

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
