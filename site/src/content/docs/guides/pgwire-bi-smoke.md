---
title: "Verify psql and Grafana on BifrostQL"
description: "Verify psql and Grafana on BifrostQL over PostgreSQL wire TLS, confirm tenant isolation across logins, and check how unsupported SQL fails."
---

You've set up the PostgreSQL wire port from [Postgres Wire Protocol Emulation](/BifrostQL/guides/pgwire/) and want proof before analysts connect. This runbook verifies `psql` (the PostgreSQL CLI) and Grafana over TLS, checks tenant isolation, and confirms an aggregate is refused.

## Before you start

This runbook uses the guide's shop database ([shop.sql](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/quickstart/db/shop.sql)), with `orders` across `west` and `east` and `sales_by_status` per region. Your host listens on `127.0.0.1:5432` with TLS, the tenant filter, and both logins; you need `psql`, and Docker on Linux for step 4.

:::danger[Widening the listener]
Grafana on another machine can't reach `127.0.0.1:5432`, and Docker Desktop forwarding wasn't tested. [Postgres Wire Protocol Emulation](/BifrostQL/guides/pgwire/) shows how to widen `BindAddress`; if you do (such as `IPAddress.Any`), set strong passwords and restore `127.0.0.1` afterward.
:::

## Step 1: Verify `west` in `psql`

Connect as `west` (Mia); `psql` asks for Mia's password, the one you set in the guide:

```bash
psql "host=127.0.0.1 port=5432 user=west dbname=bifrost sslmode=require"
```

Run:

```sql
\dt
SELECT column_name, data_type FROM information_schema.columns WHERE table_name = 'orders';
SELECT version();
SELECT id, region, status, total FROM orders;
SELECT * FROM sales_by_status ORDER BY status;
```

`\dt` lists readable tables in the database's schema (like `dbo` on SQL Server): look for `orders` and `sales_by_status`. `information_schema.columns` lists `id`, `customer_id`, `region`, `status`, `placed_at`, and `total` with PostgreSQL types. Skip `\d orders`: it fails with `unexpected character '~'.`

`\dt` and the column list aren't printed here. Below are the `SELECT version()` banner, Mia's `west` rows from `orders`, and the `sales_by_status` view:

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

`west` signed in over TLS, found the tables, and saw only `west` orders. Check [Troubleshooting](#troubleshooting) if anything differs.

## Step 2: Confirm `east` can't read `west` rows

Seeing `west` alone doesn't prove isolation. Quit with `\q` and reconnect as `east` (Leo); enter Leo's password when prompted:

```bash
psql "host=127.0.0.1 port=5432 user=east dbname=bifrost sslmode=require"
```

Query `orders`, then ask for `west`:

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

`east` asked for `west` rows by name and got none from `orders`. If any appear, check your tenant filter.

## Step 3: Confirm unsupported SQL is refused

Run a `GROUP BY` aggregate in `psql`:

```sql
SELECT status, count(*) FROM orders GROUP BY status;
```

BifrostQL returns SQLSTATE (PostgreSQL's error code) `0A000`, though `psql` hides the code by default:

```text
ERROR:  pgwire: unsupported SQL — function calls are not supported ('count').
```

This aggregate is refused clearly, naming `count`. For summaries, query a view like `sales_by_status`.

## Step 4: Verify Grafana in Code mode

On Linux, `--network host` reaches `127.0.0.1:5432`; binding Grafana to `127.0.0.1` keeps port `3000` and `admin`/`admin` local:

```bash
docker run -d --name grafana --network host -e GF_SERVER_HTTP_ADDR=127.0.0.1 grafana/grafana:13.4.1
```

1. Sign in at `http://localhost:3000` with `admin`/`admin` (Grafana may ask for a new password at first sign-in).
2. Under **Connections > Data sources > Add data source > PostgreSQL**, add `shop-west`: Host `127.0.0.1:5432`, Database `bifrost`, User `west`, Mia's password, TLS/SSL Mode `require`.
3. Confirm `Database Connection OK` on **Save & test**.
4. In **Explore** on `shop-west`, set **Code**, **Format: Table**, and `2026-12-01` to `2027-01-01` UTC in the time picker (orders are from then):

```sql
SELECT placed_at, total FROM orders WHERE $__timeFilter(placed_at) ORDER BY placed_at
```

Mia's totals return: `313`, `32`, and `64.5`.

Add `shop-east` with the same Host, Database, and TLS/SSL Mode (`east`, Leo's password), confirm `Database Connection OK`, then switch to `shop-east` in **Explore** with **Code** and **Format: Table**:

```sql
SELECT id, region FROM orders WHERE region = 'west'
```

That returns zero rows. Next, query `sales_by_status`:

```sql
SELECT status, orders, sales FROM sales_by_status ORDER BY status
```

Leo's sales return: `open` at `378` and `shipped` at `64.5`, one each. Each source sees what its login may see: BifrostQL filters rows, and Grafana decides who uses each source.

### Grafana limits

- **Query builder:** The visual builder fails with `42601` (`unexpected character '['.`); use **Code** mode.
- **Format and aliases:** **Format: Time series** needs a `time` column; `AS "time"` fails with `expected 'FROM'`. Keep **Format: Table**; time series panels still plot `placed_at`.
- **Macros and SQL:** `$__timeFilter`, `$__timeFrom()`, and `$__timeTo()` work; `$__time`, `$__timeGroup`, aggregates (`count`, `sum`), `SELECT DISTINCT`, and comments beside SQL fail.

## Metabase

Metabase can't connect to BifrostQL's PostgreSQL port, so there's nothing to smoke-test. Its handshake sends `SET application_name` and `SELECT 1`; both fail with `42601`. `SELECT` without `FROM` only works for a few fixed queries like `version()`; `SELECT 1` isn't one of them.

## Clean up

Remove the Grafana container:

```bash
docker rm -f grafana
```

If you widened `BindAddress`, set it back to `127.0.0.1`; otherwise your BifrostQL host stays on `127.0.0.1:5432`.

## Troubleshooting

| Symptom | Cause | What to do |
| --- | --- | --- |
| Connection refused (off loopback) | The client isn't on the host's machine or network (the port is on `127.0.0.1`). | Connect locally, or use `--network host` on Linux. |
| Connection refused (host not running) | Without `ServerCertificate`, the host stops at startup. | Check the server log. |
| TLS error | `verify-full` rejected an untrusted self-signed certificate. | Use `sslmode=require` locally, or trust it. |
| `server sent an error response during SSL exchange` | Too many connections are open (100 by default). | Close some, or raise `MaxConnections`. |
| `28P01` (`password authentication failed.`) | The user name or password is wrong, or there were too many tries (100/min per source and account). | Check credentials, or wait a minute. |
| `28000` (`authenticated login does not map to an authorized identity.`) | The login carries no user id or isn't marked as signed in. | Compare your store with the guide's. |
| `42601` (syntax error) | The query used `\d orders`, the visual builder, aliases, comments beside SQL, or non-`SELECT`. | Use `information_schema.columns` in `psql` or **Code**-mode `SELECT`. |
| `0A000` (`feature_not_supported`) | The query used `GROUP BY`, an aggregate like `count`, or binary format. | Query raw columns or `sales_by_status`, and turn off binary results in your client. |
| `54000` (row limit exceeded) | A query reached the row limit (default 10,000; 9,999 still works). | Add `WHERE` or `LIMIT`. |
| `HV000` | The database refused the statement, such as a column changed since the schema was read. | Check the server log and reload the schema. |
| `XX000` | An internal error occurred; the wire message is sanitized. | Check the server log for details. |
| No data from that endpoint (GraphQL says `"configuration is invalid"`) | A metadata rule is wrong; the host starts, but that model fails to load until the rule is right. | The server log names the table, key, and reason. |

## Related

- [Postgres Wire Protocol Emulation](/BifrostQL/guides/pgwire/) covers `PgWireOptions`, auth, supported SQL, and the error codes.
- [Authentication](/BifrostQL/guides/authentication/) covers identity projection and `IBifrostAuthContextFactory`.
- [Row and Column Authorization Policies](/BifrostQL/guides/authorization/) covers table, column, and catalog policies.
- [Multi-Tenant Organization Data Model](/BifrostQL/guides/org-model/) covers `tenant-filter` and claims.
