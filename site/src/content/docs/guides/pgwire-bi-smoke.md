---
title: "Connect Grafana, Metabase, and psql to BifrostQL"
description: "Step-by-step guide to connect psql, Grafana, and Metabase to BifrostQL over PostgreSQL wire TLS, verify schema discovery, and confirm tenant isolation."
---

This guide verifies the endpoint documented in
[Postgres Wire Protocol Emulation](/BifrostQL/guides/pgwire/). Start there for
configuration options, authentication mapping, and the supported SQL subset.

Automated tests cover the query shapes these clients send. Use the steps below
to verify a live connection from `psql`, Grafana, and Metabase against your
running BifrostQL host, confirming TLS negotiation, schema discovery, row reads,
and tenant isolation across two logins.

## Prerequisites

- A BifrostQL host with `AddBifrostPgwire` registered, an `IPgCredentialStore`
  supplying logins for two different tenants, and
  `PgWireOptions.ServerCertificate` configured (the listener refuses to start
  without TLS).
- A tenant-scoped table such as `orders` configured with
  `tenant-filter: tenant_id`, containing seed rows for both `tenant-a` and
  `tenant-b`.
- `PgWireOptions.BindAddress` set to an interface reachable by Docker
  containers. `BindAddress` defaults to `IPAddress.Loopback` (`127.0.0.1`). On
  Linux, a container connecting to `host.docker.internal:5432` arrives on the
  Docker bridge interface and cannot reach a loopback listener until you widen
  it. Docker Desktop on macOS and Windows forwards `host.docker.internal` to the
  host's loopback, so the default works there.
- `psql` and Docker (or local Grafana and Metabase installs).

Generate a temporary self-signed PKCS#12 (`.pfx`) certificate for local
verification:

```bash
openssl req -x509 -newkey rsa:2048 -nodes -days 7 -subj "/CN=localhost" -keyout pgwire.key -out pgwire.crt \
  && openssl pkcs12 -export -out pgwire.pfx -inkey pgwire.key -in pgwire.crt -passout pass:dev-smoke
```

Example server wiring with a two-tenant `IPgCredentialStore`:

:::danger[This sample listens on every interface with known passwords]
`o.BindAddress = IPAddress.Any` accepts connections from any network the
machine is on, and `SmokeCredentialStore` hard-codes the passwords `secret-a`
and `secret-b`, which anyone reading this page knows. Run it only on a machine
no untrusted network can reach, prefer the Docker bridge IP over
`IPAddress.Any`, and set `BindAddress` back to `IPAddress.Loopback` (the
default) as soon as the smoke test is done. Widening a listener is your
decision as the operator; BifrostQL never does it for you.
:::

```csharp
using System.Net;
using System.Security.Claims;
using BifrostQL.Server.Auth;
using BifrostQL.Server.Pgwire;

builder.Services.AddBifrostPgwire(o =>
{
    // Defaults to IPAddress.Loopback (127.0.0.1). Widen only for container testing
    // (for example to the Docker bridge IP or IPAddress.Any), then narrow it back.
    o.BindAddress = IPAddress.Any;
    o.Port = 5432;
    o.AuthMethod = PgAuthMethod.ScramSha256;
    o.Endpoint = "/graphql";                       // the BifrostQL endpoint to read
    o.ServerCertificate = LoadServerCertificate(); // required; load pgwire.pfx for local tests
});

builder.Services.AddSingleton<IPgCredentialStore, SmokeCredentialStore>();

public sealed class SmokeCredentialStore : IPgCredentialStore
{
    private static readonly Dictionary<string, PgLogin> Logins = new(StringComparer.Ordinal)
    {
        ["analyst_a"] = CreateLogin("user-a", "tenant-a", "secret-a"),
        ["analyst_b"] = CreateLogin("user-b", "tenant-b", "secret-b"),
    };

    public Task<PgLogin?> FindAsync(string username, CancellationToken cancellationToken)
        => Task.FromResult(Logins.TryGetValue(username, out var login) ? login : null);

    private static PgLogin CreateLogin(string userId, string tenantId, string password)
    {
        var identity = new ClaimsIdentity(
            new[]
            {
                new Claim(ClaimTypes.NameIdentifier, userId),
                new Claim(LocalAuthClaims.Tenant, tenantId),
            },
            authenticationType: "pgwire");

        return new PgLogin(PgScramVerifier.Derive(password), new ClaimsPrincipal(identity));
    }
}
```

Do not leave `BindAddress` set to `IPAddress.Any` after testing. Return it to
`IPAddress.Loopback` or a specific private interface before deploying, and
replace `SmokeCredentialStore` with your production credential store.

## Step 1 — psql

Connect as the first tenant login (`analyst_a`, password `secret-a`):

```bash
psql "host=localhost port=5432 user=analyst_a dbname=bifrost sslmode=require"
```

Run these commands at the prompt (replace `orders` with a tenant-scoped table in
your database):

```sql
\dt
SELECT column_name, data_type FROM information_schema.columns WHERE table_name = 'orders';
SELECT version();
SELECT * FROM orders LIMIT 10;
```

Use `information_schema.columns` rather than `\d orders` to inspect columns.
`PgCatalogResponder` emulates bare `\dt` / `\d` relation listing and
single-relation `SELECT` queries against `pg_namespace`, `pg_class`,
`pg_attribute`, `pg_type`, `information_schema.tables`, and
`information_schema.columns`; it does not emulate the multi-table catalog joins
and constraint lookups that `psql \d <table>` issues.

**Expected:** `\dt` lists only tables your identity can read,
`information_schema.columns` lists readable columns and their PostgreSQL types,
`SELECT version()` returns `PostgreSQL 16.0 (BifrostQL)`, and
`SELECT * FROM orders LIMIT 10;` returns only rows for `tenant-a`:

```text
         List of relations
 Schema |  Name  | Type  |  Owner
--------+--------+-------+---------
 public | orders | table | bifrost
(1 row)

 column_name |     data_type
-------------+-------------------
 id          | integer
 tenant_id   | character varying
 total       | numeric
(3 rows)

           version
-----------------------------
 PostgreSQL 16.0 (BifrostQL)
(1 row)

 id | tenant_id | total
----+-----------+--------
  1 | tenant-a  | 120.00
(1 row)
```

Reconnect as `analyst_b` (password `secret-b`) and run
`SELECT * FROM orders LIMIT 10;` again. Confirm the returned row sets are
disjoint.

## Step 2 — Grafana

Start a local Grafana container. On Linux, pass
`--add-host=host.docker.internal:host-gateway` so the container resolves
`host.docker.internal` to the host gateway (or use `--network host` and connect
to `localhost:5432` without widening `BindAddress`):

```bash
docker run -d --name grafana --add-host=host.docker.internal:host-gateway -p 3000:3000 grafana/grafana:latest
```

1. Open `http://localhost:3000` (default credentials `admin`/`admin`).
2. **Connections → Add new connection → PostgreSQL.**
3. Set Host to `host.docker.internal:5432`, Database to `bifrost`, User to
   `analyst_a`, Password to `secret-a`, and TLS/SSL Mode to `require`.
4. Click **Save & test** and confirm *"Database Connection OK"*.
5. Open **Explore**, pick the datasource, select `orders` from the table
   dropdown (populated from `information_schema`), choose raw columns without
   aggregations or `GROUP BY`, select **Table** or **Time series**, and run.

Because pgwire accepts a read-only `SELECT` subset without `GROUP BY`, `HAVING`,
`SELECT DISTINCT`, or SQL function calls, keep Grafana queries to raw row
columns rather than aggregate or time-bucketed chart expressions.

**Expected:** the table and column pickers populate from the schema, and the
query returns only `tenant-a` rows. Repeat with `analyst_b` and confirm the row
sets are disjoint.

## Step 3 — Metabase

Start a local Metabase container:

```bash
docker run -d --name metabase --add-host=host.docker.internal:host-gateway -p 3001:3000 metabase/metabase:latest
```

1. Open `http://localhost:3001` and complete first-run setup.
2. **Add a database → PostgreSQL.** Set Host to `host.docker.internal`, Port to
   `5432`, Database to `bifrost`, User to `analyst_a`, Password to `secret-a`,
   and enable **Use a secure connection (SSL)**.
3. Save so Metabase runs its JDBC **sync** against `information_schema` and
   `pg_catalog`.
4. Open **Browse data → the synced database → `orders`** to view the table, then
   use **Visualization** to chart a raw numeric column.

Metabase summarizations (`Count`, `Sum`, `Group by`) generate aggregate or
`GROUP BY` queries that pgwire rejects with `0A000`; use raw row visualizations
for this check.

**Expected:** sync completes and lists your readable tables and columns, opening
`orders` shows only `tenant-a` rows, and a chart of a numeric column renders.
Repeat with `analyst_b` and confirm disjoint rows.

## Clean up

Remove the test containers when finished:

```bash
docker rm -f grafana metabase
```

Restore `PgWireOptions.BindAddress` to `IPAddress.Loopback` (or your intended
private interface), remove `SmokeCredentialStore`, and delete the temporary
`pgwire.key`, `pgwire.crt`, and `pgwire.pfx` files.

## Verification checklist

Confirm for each tool (`psql`, Grafana, and Metabase):

- TLS connection succeeded (`sslmode=require` or SSL enabled).
- Schema introspection listed only the tables and columns the login is allowed
  to read.
- Row queries and visualizations rendered expected data.
- Switching to the second-tenant login returned a disjoint row set.

## Troubleshooting

- **Connection refused or container timeout to `host.docker.internal:5432`:**
  `PgWireOptions.BindAddress` defaults to `IPAddress.Loopback` (`127.0.0.1`),
  which Docker containers on Linux cannot reach. Bind the Docker bridge IP or
  `IPAddress.Any` during testing, include
  `--add-host=host.docker.internal:host-gateway` on Linux, and verify
  `ServerCertificate` is set (the listener throws at startup without it). A
  self-signed certificate works with `sslmode=require` (not `verify-full`).
- **`28P01` (`password authentication failed.`):** Either the username or secret
  does not match `IPgCredentialStore`, or a limit on failed sign-ins was reached,
  which answers with the same error. In versions after NuGet `0.4.1326`, the defaults per `AuthRateLimitWindow` (`1`
  minute) are `MaxAuthAttemptsPerAccount = 10` from one address to one login,
  `MaxAuthAttemptsPerSource = 100` from one address, and
  `MaxAuthAttemptsPerAccountAcrossSources = 100` to one login. Wait for the
  window to end. Raise `MaxAuthAttemptsPerAccount` for a pool that opens more
  than 10 connections at once before its first sign-in.
- **`28000` (`authenticated login does not map to an authorized identity.`):**
  `IBifrostAuthContextFactory` rejected the principal from
  `IPgCredentialStore`. Confirm the `ClaimsIdentity` sets an
  `authenticationType` (so `IsAuthenticated` is `true`) and carries a subject
  claim (`ClaimTypes.NameIdentifier` or `sub`).
- **`53300` (`too many connections for the pgwire endpoint`):** Concurrent
  sessions exceeded `PgWireOptions.MaxConnections` (default `100`). Lower the
  Grafana or Metabase connection pool limit or raise `MaxConnections`.
- **`0A000` (`feature_not_supported`) on a chart or summary query:** The tool
  generated SQL outside the supported subset (`GROUP BY`, `HAVING`,
  `SELECT DISTINCT`, non-`INNER` joins, subqueries, or SQL function calls such
  as `count(*)`). Query raw rows instead.
- **`0A000` (`binary parameter format is not supported` or `binary result format is not supported`):**
  Extended-protocol `Bind` parameters and results support text format only.
  Configure the driver to request text format.
- **`54000` (`result exceeds the server row limit; add a LIMIT clause`):** A
  query without `LIMIT` (or with a `LIMIT` at or above the ceiling) exceeded the
  model's `max-query-rows` ceiling (default `10000`). Narrow the query with
  `WHERE` or add a smaller `LIMIT`.
- **A dropdown or introspection query fails with `0A000`:** The client queried
  an unemulated catalog view or issued a catalog join outside the six emulated
  relations (`pg_namespace`, `pg_class`, `pg_attribute`, `pg_type`,
  `information_schema.tables`, `information_schema.columns`). Capture the SQL
  from Grafana's query inspector or Metabase's logs to see which catalog query
  the driver sent.
- **`HV000` (`the database could not run the statement.`):** The backing
  database refused the statement, often because the schema changed in the
  database and BifrostQL has not reloaded it yet. Reload the schema, then
  check the BifrostQL server logs for the database's own error.
- **`XX000` (`internal error during query execution.`):** Execution faults
  deeper in the pipeline are sanitized on the wire; check the BifrostQL server
  logs for the underlying exception.

## Related

- [Postgres Wire Protocol Emulation](/BifrostQL/guides/pgwire/) — `PgWireOptions` reference, authentication mapping, and supported SQL subset.
- [Protocol Adapters](/BifrostQL/concepts/protocol-adapters/) — how front doors share the query and security pipeline.
- [Authentication](/BifrostQL/guides/authentication/) — identity projection and `IBifrostAuthContextFactory`.
- [Row and Column Authorization Policies](/BifrostQL/guides/authorization/) — read policies enforced on both catalog introspection and row queries.
- [Multi-Tenant Organization Data Model](/BifrostQL/guides/org-model/) — configuring `tenant-filter` and tenant claims.
- [LDAP Smoke Runbook](/BifrostQL/guides/ldap-smoke/) — manual end-to-end checks for the LDAP front door.
- [RESP Smoke Runbook](/BifrostQL/guides/resp-smoke/) — manual end-to-end checks for the Redis RESP front door.
