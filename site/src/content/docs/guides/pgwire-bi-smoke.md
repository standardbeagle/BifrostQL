---
title: "Verify psql and Grafana on BifrostQL"
description: "Verify psql and Grafana on BifrostQL over PostgreSQL wire TLS, confirm tenant isolation across logins, and check how unsupported SQL fails."
---

Your PostgreSQL wire port from [Postgres Wire Protocol Emulation](/BifrostQL/guides/pgwire/) is up, and analysts are about to connect. Before you hand out logins, you want proof that TLS, tenant isolation, and SQL limits hold up. Let's walk through `psql` (the PostgreSQL CLI) and Grafana, test both regional logins, and make sure an aggregate is refused.

## Before you start

We'll use the shop database from the guide ([shop.sql](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/quickstart/db/shop.sql)), where `orders` spans `west` and `east` and `sales_by_status` summarizes each region. Make sure your host is listening on `127.0.0.1:5432` with TLS, the tenant filter, and both logins configured.

You need `psql` locally, plus Docker on Linux for step 4.

:::danger[Widening the listener]
Grafana on another machine can't reach `127.0.0.1:5432`, and Docker Desktop forwarding wasn't tested. If you need to widen `BindAddress` (such as `IPAddress.Any`), [Postgres Wire Protocol Emulation](/BifrostQL/guides/pgwire/) shows how. Replace the sample passwords with strong ones before widening the address, and restore `127.0.0.1` afterward.
:::

## Step 1: Verify `west` in `psql`

First, let's check that a regional login gets through TLS and sees only its own slice of the shop. Connect as `west` (Mia), and enter Mia's password from the guide when `psql` asks:

```bash
psql "host=127.0.0.1 port=5432 user=west dbname=bifrost sslmode=require"
```

Once you're in, inspect the schema and read both `orders` and `sales_by_status`:

```sql
\dt
SELECT column_name, data_type FROM information_schema.columns WHERE table_name = 'orders';
SELECT version();
SELECT id, region, status, total FROM orders;
SELECT * FROM sales_by_status ORDER BY status;
```

`\dt` lists readable tables in the database's schema (like `dbo` on SQL Server), so look for `orders` and `sales_by_status`. The `information_schema.columns` query lists `id`, `customer_id`, `region`, `status`, `placed_at`, and `total` with PostgreSQL types. Skip `\d orders` though: it fails with `unexpected character '~'.`

We've left out `\dt` and the column list here. Below are the `SELECT version()` banner, Mia's `west` rows from `orders`, and the `sales_by_status` view:

```text
           version
-----------------------------
 PostgreSQL 16.0 (BifrostQL)
(1 row)

 id | region | status  | total
----+--------+---------+--------
  1 | west   | open    | 313.00
  3 | west   | shipped |  32.00
  4 | west   | open    |  64.50
(3 rows)

 region | status  | orders | sales
--------+---------+--------+--------
 west   | open    |      2 | 377.50
 west   | shipped |      1 |  32.00
(2 rows)
```

That's Mia's view: `west` signed in over TLS, found the tables, and saw only `west` orders. If anything differs, check [Troubleshooting](#troubleshooting) before moving on.

## Step 2: Confirm `east` can't read `west` rows

Seeing `west` alone doesn't prove isolation. What happens if someone in another region asks for `west` rows directly?

Quit with `\q` and reconnect as `east` (Leo), entering Leo's password when prompted:

```bash
psql "host=127.0.0.1 port=5432 user=east dbname=bifrost sslmode=require"
```

Query `orders`, then ask for `west` by name:

```sql
SELECT id, region, status, total FROM orders;
SELECT id, region FROM orders WHERE region = 'west';
```

You get Leo's two `east` orders, then zero rows:

```text
 id | region | status  | total
----+--------+---------+--------
  2 | east   | shipped |  64.50
  5 | east   | open    | 378.00
(2 rows)

 id | region
----+--------
(0 rows)
```

That proves the tenant boundary on `orders`: `east` asked for `west` rows by name and got none. If any appear, stop and check your tenant filter.

## Step 3: Confirm unsupported SQL is refused

Next, let's see what happens when an analyst runs SQL the port doesn't support. Try a `GROUP BY` aggregate in `psql`:

```sql
SELECT status, count(*) FROM orders GROUP BY status;
```

BifrostQL returns SQLSTATE (PostgreSQL's error code) `0A000`, though `psql` hides the code by default:

```text
ERROR:  pgwire: unsupported SQL — function calls are not supported ('count').
```

The aggregate is refused clearly, naming `count` right in the error. When analysts need summaries, point them at a view like `sales_by_status`.

## Step 4: Verify Grafana in Code mode

Now that `psql` checks out, let's put Grafana in front of the same port. On Linux, `--network host` reaches `127.0.0.1:5432`, and binding Grafana to `127.0.0.1` keeps port `3000` and `admin`/`admin` local:

```bash
docker run -d --name grafana --network host -e GF_SERVER_HTTP_ADDR=127.0.0.1 grafana/grafana:13.4.1
```

Set up `shop-west` first and run a time-filtered query:

1. Sign in at `http://localhost:3000` with `admin`/`admin` (Grafana may ask for a new password at first sign-in).
2. Under **Connections > Data sources > Add data source > PostgreSQL**, add `shop-west`: Host `127.0.0.1:5432`, Database `bifrost`, User `west`, Mia's password, and TLS/SSL Mode `require`.
3. Click **Save & test** and confirm `Database Connection OK`.
4. Open **Explore** on `shop-west`, pick **Code** and **Format: Table**, and set the time picker to `2026-12-01` to `2027-01-01` UTC (that's when the sample orders were placed):

```sql
SELECT placed_at, total FROM orders WHERE $__timeFilter(placed_at) ORDER BY placed_at
```

Mia's totals come back: `313`, `32`, and `64.5`.

Now let's test the second region in Grafana. Add `shop-east` with the same Host, Database, and TLS/SSL Mode (`east`, Leo's password), and confirm `Database Connection OK`. Switch to `shop-east` in **Explore** with **Code** and **Format: Table**, then ask for `west`:

```sql
SELECT id, region FROM orders WHERE region = 'west'
```

That returns zero rows, same as `psql`. Next, query `sales_by_status`:

```sql
SELECT status, orders, sales FROM sales_by_status ORDER BY status
```

Leo's sales return `open` at `378` and `shipped` at `64.5`, one order each. Each source sees only what its login may see: BifrostQL filters the rows, and Grafana decides who uses each source.

### Grafana limits

A few Grafana defaults hit the edges of the SQL subset, so keep these in mind:

- **Query builder:** The visual builder fails with `42601` (`unexpected character '['.`), so use **Code** mode.
- **Format and aliases:** **Format: Time series** needs a `time` column, and `AS "time"` fails with `expected 'FROM'`. Keep **Format: Table**; time series panels still plot `placed_at`.
- **Macros and SQL:** `$__timeFilter`, `$__timeFrom()`, and `$__timeTo()` work. `$__time`, `$__timeGroup`, aggregates (`count`, `sum`), `SELECT DISTINCT`, and comments beside SQL fail.

## Metabase

If someone on your team asks about Metabase, save yourself the setup: it can't connect to BifrostQL's PostgreSQL port, so there's nothing to smoke-test.

Its handshake sends `SET application_name` and `SELECT 1`, and both fail with `42601`. `SELECT` without `FROM` only works for a few fixed queries like `version()`, and `SELECT 1` isn't one of them.

## Clean up

When you're done testing, remove the Grafana container:

```bash
docker rm -f grafana
```

If you widened `BindAddress`, set it back to `127.0.0.1`. Otherwise your BifrostQL host stays on `127.0.0.1:5432`.

## Troubleshooting

| Symptom | Cause | What to do |
| --- | --- | --- |
| Connection refused (off loopback) | The client isn't on the host's machine or network (the port is on `127.0.0.1`). | Connect locally, or use `--network host` on Linux. |
| Connection refused (host not running) | Without `ServerCertificate`, the host stops at startup. | Check the server log. |
| TLS error | `verify-full` rejected an untrusted self-signed certificate. | Use `sslmode=require` locally, or trust the certificate. |
| `server sent an error response during SSL exchange` | Too many connections are open (100 by default). | Close some connections, or raise `MaxConnections`. |
| `28P01` (`password authentication failed.`) | The user name or password is wrong, or you hit a sign-in limit (reaching one returns the same error). After NuGet `0.4.1326`, only failures count, with per-minute defaults of 10 from one address to one login, 100 from one address, and 100 to one login from all addresses. Up to `0.4.1326`, every attempt counts, at 100 per minute from one address and 100 to one login. | Correct the password and wait for the minute to end. If a pool opens more than 10 connections at once before its first sign-in, raise `MaxAuthAttemptsPerAccount`. |
| `28000` (`authenticated login does not map to an authorized identity.`) | The login carries no user id or isn't marked as signed in. | Compare your login store with the guide's. |
| `42601` (syntax error) | The query used `\d orders`, the visual builder, aliases, comments beside SQL, or non-`SELECT`. | Use `information_schema.columns` in `psql` or **Code**-mode `SELECT`. |
| `0A000` (`feature_not_supported`) | The query used `GROUP BY`, an aggregate like `count`, or binary format. | Query raw columns or `sales_by_status`, and turn off binary results in your client. |
| `54000` (row limit exceeded) | A query reached the row limit (default 10,000; 9,999 still works). | Add `WHERE` or `LIMIT`. |
| `HV000` | The database refused the statement, such as a column changed since the schema was read. | Check the server log and reload the schema. |
| `XX000` | An internal error occurred; the wire message is sanitized. | Check the server log for details. |
| No data from that endpoint (GraphQL says `"configuration is invalid"`) | A metadata rule is wrong; the host starts, but that model fails to load until the rule is right. | Check the server log; it names the table, key, and reason. |

## Related

- [Postgres Wire Protocol Emulation](/BifrostQL/guides/pgwire/) covers `PgWireOptions`, auth, supported SQL, and the error codes.
- [Authentication](/BifrostQL/guides/authentication/) covers identity projection and `IBifrostAuthContextFactory`.
- [Row and Column Authorization Policies](/BifrostQL/guides/authorization/) covers table, column, and catalog policies.
- [Multi-Tenant Organization Data Model](/BifrostQL/guides/org-model/) covers `tenant-filter` and claims.
