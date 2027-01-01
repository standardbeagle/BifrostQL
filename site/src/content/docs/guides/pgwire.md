---
title: "Read-Only PostgreSQL Wire Protocol (pgwire)"
description: "Serve BifrostQL tables over a read-only PostgreSQL port for psql, libpq, Npgsql, and hand-written Grafana SQL panels with per-login tenant rules."
---

BifrostQL's pgwire [protocol adapter](/BifrostQL/concepts/protocol-adapters/) puts a read-only PostgreSQL port in front of the SQL database you already have. Mia runs a shop's `west` region and Leo runs `east`, and both want live order numbers in Grafana. Grafana speaks PostgreSQL, the shop runs on SQL Server, and repeating a region filter in every panel is easy to miss. The port enforces tenant rules, soft-delete rules (so deleted rows don't show up), and read policies that control which tables and columns a login may read.

The port accepts one `SELECT` at a time, with no writes, `GROUP BY`, or SQL functions over table rows; standalone `version()` and `current_schema()` are answered. Put grouping and totals in a SQL view in your database, then query that view from `psql` or Grafana. Use [GraphQL](/BifrostQL/guides/queries/) for writes, nested reads, or dynamic aggregates, or [RESP](/BifrostQL/guides/resp/) for key-addressed row reads.

## Set up the shop endpoint

Start from a BifrostQL host wired to the SQL Server [shop database](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/quickstart/db/shop.sql) (`customers`, `products`, `orders`, and `order_items`, with orders in `west` and `east`), or follow the [Quickstart](/BifrostQL/getting-started/) first.

### 1. Add reporting columns and views

This step adds `placed_at`, `total`, `sales_by_status`, and `sales_by_day` for the Grafana panels and view queries below. If you only want to see the two logins split `orders`, skip this step, leave out the two view rules in step 2, and drop `total` and `placed_at` from the `orders` query.

```sql
ALTER TABLE dbo.orders ADD placed_at DATETIME2 NULL, total DECIMAL(10, 2) NULL;
GO
UPDATE dbo.orders SET placed_at = '2026-12-01 09:15:00', total = 313.00 WHERE id = 1;
UPDATE dbo.orders SET placed_at = '2026-12-03 14:40:00', total = 64.50  WHERE id = 2;
UPDATE dbo.orders SET placed_at = '2026-12-08 11:05:00', total = 32.00  WHERE id = 3;
UPDATE dbo.orders SET placed_at = '2026-12-15 16:20:00', total = 64.50  WHERE id = 4;
UPDATE dbo.orders SET placed_at = '2026-12-22 10:30:00', total = 378.00 WHERE id = 5;
GO
CREATE VIEW dbo.sales_by_status AS
SELECT region, status, COUNT(*) AS order_count, SUM(total) AS total
FROM dbo.orders
GROUP BY region, status;
GO
CREATE VIEW dbo.sales_by_day AS
SELECT region, CAST(placed_at AS DATE) AS sale_date, COUNT(*) AS order_count, SUM(total) AS total
FROM dbo.orders
GROUP BY region, CAST(placed_at AS DATE);
```

### 2. Scope orders and views in appsettings.json

Add `"Metadata"` under `"BifrostQL"` in `appsettings.json`:

```json
{
  "BifrostQL": {
    "Metadata": [
      "dbo.orders { tenant-filter: region }",
      "dbo.sales_by_day { tenant-filter: region }",
      "dbo.sales_by_status { tenant-filter: region }"
    ]
  }
}
```

Each entry names a table or view with its rule in braces, so `dbo.orders { tenant-filter: region }` matches `region` to the login's `LocalAuthClaims.Tenant` claim; see [Metadata Keys](/BifrostQL/reference/metadata-keys/). Every table and view needs its own rule, because a view without one stays unscoped even when its base table is filtered. Here, `customers`, `products`, and `order_items` have no region rule, so both logins read all of their rows.

### 3. Supply a TLS certificate

The port won't open without a TLS certificate. For local tries, generate a self-signed certificate and key (`server.crt` and `server.key`) in your project directory:

```bash
openssl req -x509 -newkey rsa:2048 -nodes -keyout server.key -out server.crt -days 30 -subj "/CN=localhost"
```

On a real host, use a certificate your clients trust and pass its paths to `CreateFromPemFile` below.

The server doesn't force clients to use TLS under the default login method, so configure clients with `sslmode=require` or stricter on untrusted networks.

### 4. Store passwords and register pgwire

Save passwords in user secrets (which load only in the `Development` environment), or pass `Pgwire__WestPassword` and `Pgwire__EastPassword` as environment variables:

```bash
dotnet user-secrets init
dotnet user-secrets set "Pgwire:WestPassword" "<west-password>"
dotnet user-secrets set "Pgwire:EastPassword" "<east-password>"
```

Register `AddBifrostPgwire` and an `IPgCredentialStore` in `Program.cs`, keeping `DbConnFactoryResolver.Register` from the Quickstart. The store maps each username to a SCRAM-SHA-256 verifier (a salted password hash that lets the server check logins without holding plaintext passwords) and the user's claims. This full `IPgCredentialStore` derives verifiers at startup for brevity; in production, derive and store `PgScramVerifier` values at provisioning and never store plaintext passwords:

```csharp
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using BifrostQL.Server;
using BifrostQL.Server.Auth;
using BifrostQL.Server.Pgwire;

// Keep your DbConnFactoryResolver.Register(...) call from the Quickstart.
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration));
builder.Services.AddBifrostPgwire(o =>
{
    o.Port = 5432;
    o.Endpoint = "/graphql";
    o.ServerCertificate = X509Certificate2.CreateFromPemFile("server.crt", "server.key");
});
builder.Services.AddSingleton<IPgCredentialStore, ShopCredentialStore>();

var app = builder.Build();
app.UseBifrostQL();
await app.RunAsync();

public sealed class ShopCredentialStore(IConfiguration config) : IPgCredentialStore
{
    // Demo-only: derives verifiers at startup from config. Persist PgScramVerifier in production.
    private readonly Dictionary<string, PgLogin> _logins = new(StringComparer.Ordinal)
    {
        ["west"] = CreateLogin("west", Require(config, "Pgwire:WestPassword")),
        ["east"] = CreateLogin("east", Require(config, "Pgwire:EastPassword")),
    };

    public Task<PgLogin?> FindAsync(string username, CancellationToken cancellationToken) =>
        Task.FromResult(_logins.TryGetValue(username, out var login) ? login : null);

    private static string Require(IConfiguration config, string key) =>
        config[key] ?? throw new InvalidOperationException($"Missing configuration value '{key}'.");

    private static PgLogin CreateLogin(string region, string password) => new(
        PgScramVerifier.Derive(password),
        new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, region),
            new Claim(LocalAuthClaims.Tenant, region),
        }, authenticationType: "pgwire")));
}
```

Start the host from your project directory (with `server.crt` and `server.key` beside `Program.cs`):

```bash
dotnet run
```

Three checks stop startup before port `5432` opens:

- **No certificate**: Startup stops with `PgWireOptions.ServerCertificate is required: the pgwire front door refuses to start without TLS, so credentials are never invited across the wire in the clear.`
- **No credential store**: Startup stops because the container can't resolve `IPgCredentialStore`.
- **Unknown endpoint**: Startup stops with `AddBifrostPgwire: PgWireOptions.Endpoint '<path>' names no registered GraphQL endpoint.`; leave `Endpoint` unset only with one GraphQL endpoint.

An invalid metadata rule doesn't stop the host from starting, but the port serves no data until the rule is right. GraphQL requests to that endpoint get HTTP 200 with `"The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem."`, and the server log names the table, the key, and the reason.

## Query as west and east in psql

Sign in as Mia (`user=west`). The port requires `user` and ignores `dbname` for routing because `PgWireOptions.Endpoint` picks the endpoint; `dbname=bifrost` matches `current_database()`. `psql` asks for `west`'s password:

```bash
psql "host=localhost port=5432 user=west dbname=bifrost sslmode=require"
```

Run `\dt` to list readable tables and views (bare `\d` works too):

```text
 Schema |      Name       | Type  |  Owner
--------+-----------------+-------+---------
 dbo    | customers       | table | bifrost
 dbo    | order_items     | table | bifrost
 dbo    | orders          | table | bifrost
 dbo    | products        | table | bifrost
 dbo    | sales_by_day    | table | bifrost
 dbo    | sales_by_status | table | bifrost
(6 rows)
```

Views list as `table` with owner `bifrost`, and without step 1 only the four base tables appear; `east` sees the same list because catalog views filter by read policy only. `psql \d orders` fails because `psql`'s own catalog query uses an operator the port doesn't read, so it returns an odd error: SQLSTATE `42601` (the five-character PostgreSQL error code drivers inspect) with `pgwire: unsupported SQL — unexpected character '~'.` Use `information_schema.columns` instead:

```sql
SELECT column_name, data_type
FROM information_schema.columns
WHERE table_name = 'orders';
```

As `west`, that returns six columns: `id` and `customer_id` as `integer`, `region` and `status` as `character varying`, `placed_at` as `timestamp without time zone`, and `total` as `numeric` (the last two come from step 1).

Query `orders` as `west` with no `WHERE` clause to see Mia's three rows (drop `total` and `placed_at` if you skipped step 1):

```sql
SELECT id, region, status, total, placed_at FROM orders;
```

```text
 id | region | status  | total  |      placed_at
----+--------+---------+--------+---------------------
  1 | west   | open    | 313.00 | 2026-12-01 09:15:00
  3 | west   | shipped |  32.00 | 2026-12-08 11:05:00
  4 | west   | open    |  64.50 | 2026-12-15 16:20:00
(3 rows)
```

Reconnect with `user=east`, enter `east`'s password, and run the same query for Leo's two rows:

```text
 id | region | status  | total  |      placed_at
----+--------+---------+--------+---------------------
  2 | east   | shipped |  64.50 | 2026-12-03 14:40:00
  5 | east   | open    | 378.00 | 2026-12-22 10:30:00
(2 rows)
```

Sign in as `west` again; a caller's `WHERE` clause can't widen the tenant rule:

```sql
SELECT id, region FROM orders WHERE region = 'east' OR id > 0;
```

That returns orders `1`, `3`, and `4`, all `west`. Still as `west`, if you added the views in step 1, query the scoped view:

```sql
SELECT * FROM sales_by_status ORDER BY status;
```

That returns `open` with 2 orders totaling `377.50` and `shipped` with 1 order totaling `32.00`.

If `psql` can't connect:

- **Wrong password, unknown user, or rate limit**: `psql` prints `FATAL:  password authentication failed.` Too many sign-in attempts look just the same as a wrong password. Every sign-in counts toward the rate limits, including successful ones; see [Authentication and identity mapping](#authentication-and-identity-mapping).
- **Missing subject claim**: `psql` prints `FATAL:  authenticated login does not map to an authorized identity.`; set `ClaimTypes.NameIdentifier` on the principal.
- **Self-signed local certificate**: `sslmode=verify-full` rejects untrusted certificates, so use `sslmode=require` locally.

## Connect Grafana

By default, `BindAddress` is `127.0.0.1`, so pgwire answers only on this machine. If Grafana runs in Docker or on another host, widen `BindAddress` in `AddBifrostPgwire`; that makes the port reachable from the network, so keep `sslmode=require` and check your firewall.

Add a PostgreSQL data source in Grafana (host, port `5432`, database `bifrost`, TLS `require`, login `west`) and click **Save & test**; Grafana reports `Database Connection OK`. Add a second data source with login `east`. BifrostQL filters by each data source's login regardless of the Grafana viewer, so give Mia and Leo access only to their own data source in Grafana.

Grafana's visual query builder and macros like `$__time` and `$__timeGroup` fail because they send unsupported queries, so panels need hand-written `SELECT` queries in **Code** mode. In a panel on Mia's `west` data source, switch to **Code** mode and run:

```sql
SELECT sale_date, total
FROM sales_by_day
ORDER BY sale_date;
```

That returns Mia's three days: `2026-12-01` at `313.00`, `2026-12-08` at `32.00`, and `2026-12-15` at `64.50`. `DATE` columns arrive as plain dates from SQL Server and MySQL too.

For a full two-login walkthrough, see the [pgwire BI-Tool Smoke Runbook](/BifrostQL/guides/pgwire-bi-smoke/).

## Other clients and what can't connect

### libpq

Standard `libpq` URIs work with SSL enabled:

```text
postgresql://<login>:<secret>@localhost:5432/bifrost?sslmode=require
```

### Npgsql (.NET)

The port uses text format only and emulates part of the catalog, so Npgsql needs two settings:

- **`EnableTypeLoading(false)`** skips loading the type catalog on connect, which otherwise fails with `42601`.
- **`AllResultTypesAreUnknown = true`** on every command requests text results instead of binary (`0A000 binary result format is not supported; request text format.`); read columns with `reader.GetString(i)`.

`string` parameters work with `AddWithValue`, while Npgsql sends `int` and `decimal` parameters in binary and the port refuses them with `0A000` (`binary parameter format is not supported; use text format.`). A number parameter works when you send it as text with a string value and `NpgsqlDbType.Unknown`, for example on `WHERE id = $1`:

```csharp
cmd.Parameters.Add(new NpgsqlParameter { Value = "1", NpgsqlDbType = NpgsqlDbType.Unknown });
```

As `west`, this sample prints `1 open` and `4 open`:

```csharp
using Npgsql;

var builder = new NpgsqlDataSourceBuilder(
    "Host=localhost;Port=5432;Database=bifrost;Username=west;Password=<west-password>;SSL Mode=Require");
builder.ConfigureTypeLoading(t => t.EnableTypeLoading(false));
await using var dataSource = builder.Build();

await using var conn = await dataSource.OpenConnectionAsync();
await using var cmd = new NpgsqlCommand("SELECT id, status FROM orders WHERE status = $1 LIMIT 10", conn)
{
    AllResultTypesAreUnknown = true,
};
cmd.Parameters.AddWithValue("open");

await using var reader = await cmd.ExecuteReaderAsync();
while (await reader.ReadAsync())
    Console.WriteLine($"{int.Parse(reader.GetString(0))} {reader.GetString(1)}");
```

### Clients that can't connect

Metabase, which uses the PostgreSQL JDBC driver, can't add this port as a database because it opens sessions with `SET application_name = ...` and `SELECT 1`, both refused with `42601`. We haven't got another JDBC tool running against this port, so don't count on one working.

## Authentication and identity mapping

`IPgCredentialStore.FindAsync(username, cancellationToken)` maps a startup username to a `PgLogin(Verifier, Principal)`:

- **`Verifier`** holds the `PgScramVerifier.Derive(password)` value for that login. Under `ScramSha256`, the secret never crosses the wire; under `Cleartext`, the server checks the password against the stored verifier. If your store uses its own iteration count or salt length, set `ScramIterations` and `ScramSaltLength` to match, or those logins are refused.
- **`Principal`** is projected through [`IBifrostAuthContextFactory`](/BifrostQL/guides/protocol-adapters/#identity-the-auth-context-factory), the same check used by HTTP GraphQL and WebSockets; a subject-less or unmapped-issuer principal fails with `28000`.

Authentication fails closed: an unknown username returns `null`, and a store must never return an ambient or anonymous identity. Unknown usernames run the same SCRAM exchange, and an unknown username, wrong password, or exceeded auth rate limit (`MaxAuthAttemptsPerSource` or `MaxAuthAttemptsPerAccount`) all end with `28P01`.

On `SSLRequest`, pgwire upgrades the connection to TLS 1.2 or 1.3. Under default `ScramSha256`, the server doesn't force TLS, so `sslmode=disable` still signs in and sends rows in plaintext; ask for TLS with `sslmode=require` or stricter on untrusted networks. Under `Cleartext`, skipping `SSLRequest` fails with `08P01` (`FATAL:  cleartext password authentication requires a TLS connection; send SSLRequest first.`) unless `AllowCleartextPasswordWithoutTls` is `true` in local development.

## Supported SQL subset

The port parses SQL with an allowlist grammar into a parameterized BifrostQL query, so raw SQL never reaches your database. Identifiers match case-insensitively, including double-quoted names; `SELECT "ID", "Region" FROM "Orders" LIMIT 1;` as `west` returns `1` and `west` in lowercase headers. A bare table name in two readable schemas fails with `42601` and `pgwire: relation "<name>" is ambiguous: qualify it with its schema (e.g. schema.<name>).`

### Accepted SQL

| Feature | Detail |
|---------|--------|
| Statement | One `SELECT` runs per message; empty statements and standalone `-- ping` probes return empty results. |
| Projection | `SELECT *` or explicit columns work, with no aliases. |
| `FROM` | One table (`schema.table` or `table`) works with an optional alias. |
| `JOIN` | One `INNER JOIN` on `a.x = b.y` works for a forward many-to-one, single-column FK. Missing or hidden joined rows drop out, `LIMIT`/`OFFSET`/`max-query-rows` count joined rows (`west` joining `order_items` to `orders` gets 4 rows instead of 7), and joined columns return as `<joinTable>.<column>`. |
| `WHERE` | Predicates combine with `AND`, `OR`, and up to 64 levels of parentheses. |
| Operators | `=`, `<>`, `!=`, `<`, `<=`, `>`, `>=`, `LIKE`, `IN (...)`, `BETWEEN ... AND ...`, `IS NULL`, and `IS NOT NULL` are supported. |
| Literals | Quoted strings, signed or unsigned numbers, `TRUE`, `FALSE`, and `NULL` bind as parameters. |
| `ORDER BY` | Base-table columns sort with optional `ASC` or `DESC`. |
| `LIMIT` / `OFFSET` | Non-negative integers page results; omitting `LIMIT` requests all rows under [Row limit](#row-limit). |
| Parameters | Extended-protocol `$1` through `$32767` bind in value positions. |

### Rejected SQL

Every rejected construct returns a non-fatal SQLSTATE and keeps the session open:

| Rejected construct | SQLSTATE |
|--------------------|----------|
| `INSERT`, `UPDATE`, `DELETE`, `WITH` CTEs, `BEGIN`, `SET`, `SHOW` | `42601` (`"pgwire: unsupported SQL — only SELECT statements are supported."`) |
| Multiple statements, trailing tokens, a second `JOIN`, comments beside a statement | `42601` |
| Column aliases (`id AS x`), scalar expressions (`SELECT 1`), type casts (`id::text`) | `42601` |
| Bad `LIMIT`/`OFFSET`, malformed literals, `$N` outside `$1`..`$32767`, `WHERE` nesting over 64 | `42601` |
| Subqueries in `FROM` or `= (SELECT ...)` | `42601` |
| `SELECT DISTINCT`/`ALL`, function calls (`count(*)`), `NOT` outside `IS NOT NULL` | `0A000` |
| `IN (SELECT ...)`, `GROUP BY`, `HAVING`, `UNION`, `INTERSECT`, `EXCEPT` | `0A000` |
| Non-`INNER` joins, multi-condition `ON`, composite-FK or one-to-many joins, joined columns in `WHERE`/`ORDER BY` | `0A000` |

### Examples

As `west`, this filter returns orders `1` and `3`, and the join returns Mia's two matching orders:

```sql
SELECT id FROM orders WHERE id IN (1, 3) AND total IS NOT NULL;

SELECT o.id, o.total, c.name
FROM orders o
INNER JOIN customers c ON o.customer_id = c.id
WHERE o.total >= 50
ORDER BY o.id ASC
LIMIT 10;
```

```text
 id | total  | customers.name
----+--------+----------------
  1 | 313.00 | Ada Park
  4 |  64.50 | Ada Park
(2 rows)
```

In `psql` as `west`, omit the semicolon before `\bind` (returns orders `1` and `4`, both `open`):

```sql
SELECT id, status FROM orders WHERE status = $1 LIMIT 10
\bind 'open' \g
```

Rejected queries return `ERROR` and keep the session open:

```text
bifrost=> SELECT count(*) FROM orders;
ERROR:  pgwire: unsupported SQL — function calls are not supported ('count').

bifrost=> SELECT status FROM orders GROUP BY status;
ERROR:  pgwire: unsupported SQL — GROUP BY is not supported.

bifrost=> WITH recent AS (SELECT id FROM orders) SELECT id FROM recent;
ERROR:  pgwire: unsupported SQL — only SELECT statements are supported.
```

### Extended protocol and catalog

In the extended protocol, `Parse` stores a named prepared statement, `Bind` attaches parameters to a portal (a bound execution holding pending rows), `Describe` inspects columns, `Execute` fetches rows, and `Sync` ends the batch. `CancelRequest` aborts an in-flight query.

Schema discovery reads a policy-filtered schema and fails closed: unreadable tables and read-denied columns are omitted from catalog views and `SELECT *`. Querying an unreadable table returns `42601` (`pgwire: relation "<name>" does not exist.`, or `<schema>.<name>` when qualified), and naming a read-denied column returns `42703`.

Six single-relation catalog views are emulated: `pg_namespace`, `pg_class`, `pg_attribute`, and `pg_type` with or without `pg_catalog.`, plus `information_schema.tables` and `information_schema.columns`. Other schema-qualified `pg_catalog.*` and `information_schema.*` relations like `pg_catalog.pg_index`, `pg_catalog.pg_constraint`, and `pg_catalog.pg_attrdef`, plus unsupported catalog joins, return `0A000`. Bare unemulated names like `pg_index` return `42601` (`pgwire: relation "pg_index" does not exist.`).

Outside table queries, only these exact scalar statements work:

| Query | Value returned |
|-------|----------------|
| `SELECT version()` | `PostgreSQL 16.0 (BifrostQL)` |
| `SELECT current_schema()` | Caller's table schema (`dbo` on SQL Server). |
| `SELECT current_database()` / `SELECT current_catalog` | `bifrost` |
| `SELECT current_user` / `SELECT user` | Authenticated login name (such as `west`). |

<details>
<summary>Advertised PostgreSQL type OIDs</summary>

Column types (after stripping length and precision suffixes like `varchar(50)`) map to fixed PostgreSQL type OIDs, numeric type identifiers, in `RowDescription`, `pg_type`, and `information_schema.columns`, including short and long PostgreSQL spellings:

| SQL column types | PostgreSQL type | OID |
|------------------|-----------------|-----|
| `bool`, `boolean`, `bit` | `bool` | `16` |
| `smallint`, `int2`, `tinyint` | `int2` | `21` |
| `int`, `integer`, `int4`, `int32` | `int4` | `23` |
| `bigint`, `int8`, `long` | `int8` | `20` |
| `real`, `float4`, `single` | `float4` | `700` |
| `float`, `float8`, `double`, `double precision` | `float8` | `701` |
| `decimal`, `numeric`, `money` | `numeric` | `1700` |
| `varchar`, `nvarchar`, `char`, `nchar`, `character varying`, `character`, `bpchar` | `varchar` | `1043` |
| `date` | `date` | `1082` |
| `time`, `time without time zone` | `time` | `1083` |
| `datetime`, `datetime2`, `smalldatetime`, `timestamp`, `timestamp without time zone` | `timestamp` | `1114` |
| `timestamptz`, `timestamp with time zone`, `datetimeoffset` | `timestamptz` | `1184` |
| `uuid`, `uniqueidentifier`, `guid` | `uuid` | `2950` |
| `json` | `json` | `114` |
| `jsonb` | `jsonb` | `3802` |
| `bytea` | `bytea` | `17` |
| `text`, `ntext`, `clob`, `xml`, and any unrecognized type | `text` | `25` |

</details>

<details>
<summary>Session memory and framing limits</summary>

- **Portals and memory**: Open portals close at `Sync`, so a row-limited `Execute` resumes only within that batch. Named statements and open portals are capped per session by count and bytes, and stalled post-auth writes close after `WriteTimeout`.
- **Framing**: Messages over 1 MiB and repeat `SSLRequest` frames after TLS is active fail with `08P01`. A bad packet length before `StartupMessage` closes the socket with no error response.

</details>

## Row limit

- **Default ceiling**: Every `SELECT` is bounded by [`max-query-rows`](/BifrostQL/reference/configuration/) (default `10000`), and pgwire never truncates quietly.
- **At the limit**: Without `LIMIT`, a query succeeds up to `9,999` matching rows at the default ceiling and fails with `54000` (`result exceeds the server row limit; add a LIMIT clause`) at `10,000` or more, sending no rows. The check finishes before the first row is sent in both simple and extended protocols.
- **How to page**: `LIMIT n` below the ceiling returns at most `n` rows; `LIMIT` at or above the ceiling behaves like no `LIMIT`. Narrow reads with `WHERE` or page with `LIMIT` and `OFFSET`.

## Query errors and SQLSTATE codes

`ERROR` keeps the session open; `FATAL` closes the connection. On `XX000`, check the server log for the exception.

| SQLSTATE | Condition | Severity | When pgwire emits it |
|----------|-----------|----------|----------------------|
| `08P01` | `protocol_violation` | `FATAL` / `ERROR` | Handshake or framing violations (missing `user`, cleartext without TLS, repeat `SSLRequest`, bad frame length) close the connection; malformed extended-protocol messages return `ERROR`. |
| `0A000` | `feature_not_supported` | `ERROR` | The query used a disallowed feature in [Rejected SQL](#rejected-sql), an unemulated schema-qualified catalog relation or join, an unsupported message, or binary format in `Bind`. |
| `22000` | `data_exception` | `ERROR` | The database couldn't read a value as its column's type (`a value could not be read as its column's type.`), on any database including SQL Server; the database's own message stays in the server log. |
| `22003` | `numeric_value_out_of_range` | `ERROR` | A `Bind` parameter with a declared numeric type overflowed that type. |
| `22P02` | `invalid_text_representation` | `ERROR` | A `Bind` parameter with a declared type couldn't parse, like `not-a-number` for `int8`. |
| `26000` | `invalid_sql_statement_name` | `ERROR` | `Bind`, `Describe`, or `Execute` named an unknown prepared statement or portal. |
| `28000` | `invalid_authorization_specification` | `FATAL` | `IBifrostAuthContextFactory` couldn't project an authorized identity (`authenticated login does not map to an authorized identity.`). |
| `28P01` | `invalid_password` | `FATAL` | The username was unknown, the password was wrong, the stored verifier didn't match `ScramIterations` or `ScramSaltLength`, or an auth rate limit triggered (`password authentication failed.`). |
| `40001` | `serialization_failure` | `ERROR` | A [schema reload](/BifrostQL/concepts/schema-generation/) overtook the query (`The schema was reloaded while this request ran; send the request again.`); retry on the session. |
| `40P01` | `deadlock_detected` | `ERROR` | The database reported a deadlock; retry on the open session. |
| `42501` | `insufficient_privilege` | `ERROR` | Read policy denied the query (`permission denied.`), omitting table and column names. |
| `42601` | `syntax_error` | `ERROR` | The query hit a syntax rule in [Rejected SQL](#rejected-sql), named an unknown, unreadable, or ambiguous relation, or named an unknown catalog column. |
| `42703` | `undefined_column` | `ERROR` | A user-table column didn't exist or was denied by read policy. |
| `53300` | `too_many_connections` | `FATAL` | Accepting hit `MaxConnections`; `psql` prints `server sent an error response during SSL exchange` under `sslmode=require`, or `FATAL:  too many connections for the pgwire endpoint` under `sslmode=disable`. |
| `54000` | `program_limit_exceeded` | `ERROR` | The query hit `max-query-rows` or a session statement or portal cap; the message names which. |
| `57014` | `query_canceled` | `ERROR` | `CancelRequest` sent `canceling statement due to user request`, or a database timeout sent `canceling statement due to statement timeout`. |
| `57P01` | `admin_shutdown` | `FATAL` | The host is shutting down (`terminating connection due to server shutdown`). |
| `HV000` | `fdw_error` | `ERROR` | The database refused the statement (`the database could not run the statement.`). |
| `XX000` | `internal_error` | `ERROR` | An execution fault was sanitized to `internal error during query execution.` |

## Options

Configure these properties inside `AddBifrostPgwire(o => { ... })`:

| Option | Type | Default | What it controls |
|--------|------|---------|------------------|
| `Port` | `int` | `5432` | The listener binds to this TCP port. |
| `BindAddress` | `IPAddress` | `IPAddress.Loopback` (`127.0.0.1`) | The listener binds to this IP; widen to `IPAddress.Any` or an interface for remote clients. |
| `AuthMethod` | `PgAuthMethod` | `ScramSha256` | Logins use `ScramSha256` or `Cleartext` inside TLS. |
| `AllowCleartextPasswordWithoutTls` | `bool` | `false` | This dev-only flag permits `Cleartext` without TLS with a startup warning; `ScramSha256` ignores it. |
| `ScramIterations` | `int` | `4096` | Every verifier in your credential store must use this iteration count. The default is what `PgScramVerifier.Derive` uses, so set it only when your store derives with a value of its own. A login whose verifier has another count is refused with `invalid_password`, and the server log names that login. |
| `ScramSaltLength` | `int` | `16` | Every verifier in your credential store must use this salt length in bytes (1 to 1024). The default is what `PgScramVerifier.Derive` uses, so set it only when your store derives with a value of its own. A login whose verifier has another length is refused with `invalid_password`, and the server log names that login. |
| `MaxConnections` | `int` | `100` | The port caps concurrent connections before TLS and auth (minimum `1`). |
| `ServerCertificate` | `X509Certificate2?` | *(required)* | The server presents this TLS certificate on `SSLRequest`; startup stops without it. |
| `HandshakeTimeout` | `TimeSpan` | `30s` | Pre-auth connections must reach `ReadyForQuery` within this window. |
| `WriteTimeout` | `TimeSpan` | `60s` | Each post-auth write must finish within this positive window; idle reads wait forever. |
| `MaxPreparedStatements` | `int` | `200` | Each session holds up to this many named prepared statements. |
| `MaxPortals` | `int` | `200` | Each session holds up to this many named portals. |
| `MaxSessionStatementBytes` | `long` | `8 MiB` (`8388608`) | Named statements, cached parses, and parameter OIDs stay within this positive byte cap. |
| `MaxSessionPortalBytes` | `long` | `32 MiB` (`33554432`) | Open portals' parameters, plans, catalog rows, and suspended rows stay within this positive byte cap. |
| `MaxAuthAttemptsPerSource` | `int` | `100` | One client IP gets this many login attempts per window (minimum `1`). |
| `MaxAuthAttemptsPerAccount` | `int` | `100` | One login gets this many attempts across all IPs per window (minimum `1`); set above your pool's reconnect rate. |
| `AuthRateLimitWindow` | `TimeSpan` | `1m` | Both auth rate limits share this positive window. |
| `Endpoint` | `string?` | `null` | Queries target this GraphQL endpoint; `null` selects the single endpoint and fails startup otherwise. |

## Related

- [Protocol Adapters](/BifrostQL/concepts/protocol-adapters/): how adapters own only wire and codec.
- [Authoring a Protocol Adapter](/BifrostQL/guides/protocol-adapters/): intent APIs and conformance tests behind pgwire.
- [Host Options Reference](/BifrostQL/reference/host-options/): every host configuration option.
- [Redis Wire Protocol (RESP)](/BifrostQL/guides/resp/): key-addressed row reads over Redis commands.
- [Authentication](/BifrostQL/guides/authentication/): how principals, claims, and issuers map to identities.
