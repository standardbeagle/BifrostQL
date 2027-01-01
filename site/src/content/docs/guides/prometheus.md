---
title: "Prometheus Metrics from SQL Tables"
description: "Export SQL table counts, sums, and BifrostQL engine metrics at /metrics in Prometheus 0.0.4 format with bearer auth, cardinality caps, and tenant scoping."
---

Suppose your shop wants order counts and sales totals by region on the same Prometheus dashboard as its server metrics, without maintaining another exporter. BifrostQL's opt-in `/metrics` [protocol adapter](/BifrostQL/concepts/protocol-adapters/) runs grouped SQL aggregates through the GraphQL security pipeline and serves Prometheus `0.0.4` text. For ad-hoc filters, individual rows, or per-user dashboards, use [Queries](/BifrostQL/guides/queries/).

## Export your first metric

This walkthrough uses `dbo.orders` (orders belong to the `west` or `east` region and carry a `status`) from the [Quickstart](/BifrostQL/getting-started/) `shop` database in [shop.sql](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/quickstart/db/shop.sql). Prometheus scrapes `/metrics` with a bearer token because scrapes have no signed-in user. You'll export order counts first, then add sales totals from `order_items` and `products`.

### Declare the count metric

Rules under `BifrostQL:Metadata` in `appsettings.json` name a table followed by semicolon-separated key-value pairs in braces ([Configuration Reference](/BifrostQL/reference/configuration/#metadata-rule-syntax), [Metadata Key Reference](/BifrostQL/reference/metadata-keys/)). Keep the settings already in `appsettings.json` and set `metric-name` to opt `dbo.orders` in:

```json
{
  "BifrostQL": {
    "Metadata": [
      "dbo.orders { metric-name: shop_orders; metric-help: Orders in the shop; metric-count: enabled; metric-labels: region, status }"
    ]
  }
}
```

`shop_orders` exports as a Prometheus gauge (a snapshot that moves up or down with the table), counting rows by `region` and `status`.

### Enable `/metrics` in `Program.cs`

Scrapes carry no user identity, so business metrics stay off until enabled with a bearer token. Keep that token in user secrets or an environment variable, and use HTTPS outside local development.

Register `AddBifrostPrometheus`, call `UseBifrostPrometheus` before `UseBifrostQL`, and bind port `5433`:

```csharp
using BifrostQL.Server;
using BifrostQL.Server.Prometheus;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration));

builder.Services.AddBifrostPrometheus(p =>
{
    p.Security = new PrometheusScrapeSecurityOptions
    {
        BusinessMetricsEnabled = true,
        ScrapeCredential = builder.Configuration["Prometheus:ScrapeCredential"],
    };
});

var app = builder.Build();

app.UseBifrostPrometheus();
app.UseBifrostQL();
app.Run("http://127.0.0.1:5433");
```

Both calls are opt-in; `UseBifrostPrometheus` does nothing alone. When GraphQL isn't registered at `/graphql`, such as on a multi-database host using `AddBifrostEndpoints` and `UseBifrostEndpoints` ([Host Options Reference](/BifrostQL/reference/host-options/)), set `Exposition.Endpoint` to a registered GraphQL path, or `UseBifrostPrometheus` throws `InvalidOperationException` at startup. Enabling business metrics logs this warning:

```text
Prometheus business metrics ENABLED: a scrape credential is configured and business-metric series will be exported to any scraper presenting it. This is an explicit cross-tenant / service-identity exposure posture change.
```

### Scrape the counts

User secrets load only in Development; elsewhere, use an environment variable. Save a long random token in user secrets (run `dotnet user-secrets init` first if needed) and start the host:

```bash
dotnet user-secrets set "Prometheus:ScrapeCredential" "<a long random value>"
dotnet run
```

Run a GraphQL read such as `{ orders(limit: 1) { data { id } } }` in GraphiQL to populate engine counters. Set `SCRAPE_TOKEN` to that same token value, then scrape `/metrics` without `curl`'s `-f` flag so error bodies stay visible:

```bash
export SCRAPE_TOKEN="<a long random value>"
curl -sS -H "Authorization: Bearer $SCRAPE_TOKEN" http://127.0.0.1:5433/metrics
```

The endpoint returns `Content-Type: text/plain; version=0.0.4; charset=utf-8` with health gauges, four `shop_orders` counts, and engine metrics (trimmed to one counter):

```text
# HELP bifrostql_prometheus_last_success_timestamp_seconds Unix timestamp (seconds) of the metric's most recent successful collection.
# TYPE bifrostql_prometheus_last_success_timestamp_seconds gauge
bifrostql_prometheus_last_success_timestamp_seconds{metric="shop_orders"} 1798756183
# HELP bifrostql_prometheus_scrape_success 1 if this scrape serves a current series, collected now or within its cache time, else 0.
# TYPE bifrostql_prometheus_scrape_success gauge
bifrostql_prometheus_scrape_success{metric="shop_orders"} 1
# HELP shop_orders Orders in the shop
# TYPE shop_orders gauge
shop_orders{region="east",status="open"} 1
shop_orders{region="east",status="shipped"} 1
shop_orders{region="west",status="open"} 2
shop_orders{region="west",status="shipped"} 1
# HELP bifrostql_engine_requests_total Total engine requests by operation and outcome.
# TYPE bifrostql_engine_requests_total counter
bifrostql_engine_requests_total{operation="read",outcome="success"} 1
```

If a scrape fails, add `-i` to `curl` to inspect the status and headers:

- **Connection refused:** Check the terminal; the host may have stopped or bound another port.
- **`401 Unauthorized`:** Missing tokens, wrong tokens, and an inactive endpoint return `401` with `WWW-Authenticate: Bearer` and `# unauthorized`. Confirm `BusinessMetricsEnabled` and `ScrapeCredential` are set.
- **`405` or `413`:** Only `GET` and `HEAD` work (`405 Method Not Allowed` otherwise). Requests with `Content-Length` above `MaxRequestBodyBytes` get `413 Payload Too Large`.

A bad metric rule doesn't stop the host from starting, though the whole database model fails to load on first use. Every GraphQL request on that endpoint then gets HTTP 200 with `The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem.` Check the server log for the table, key, and reason.

<details>
<summary>Common metric validation errors in the server log</summary>

```text
# Tenant-filtered table without metric-security-mode:
table is tenant-filtered ('tenant-filter') but declares a metric without an explicit 'metric-security-mode' (aggregate, per-tenant); a row-scoped metric with no chosen mode would export an ambient cross-tenant aggregate.

# metric-count set to anything other than enabled:
metric-count supports only 'enabled' (COUNT(*)); counting the non-null values of one column is not supported. Use 'metric-count: enabled'.

# Non-numeric metric-sum column:
column 'status' has type 'nvarchar'; a 'metric-sum' source must be numeric.

# Neither metric-count nor metric-sum declared:
metric 'shop_orders' declares neither a 'metric-count' nor a 'metric-sum' source; a metric must count and/or sum something.

# Duplicate metric name and label set:
produces the same metric series (name + label set) as ...; duplicate series would collide on the exposition wire.
```

</details>

### Add sales totals

To chart sales alongside counts, add a numeric `total` column to `dbo.orders` and fill it from `order_items` and `products` in two SQL Server batches (`GO` separates them so `UPDATE` sees the new column):

```sql
ALTER TABLE orders ADD total DECIMAL(10,2) NOT NULL DEFAULT 0;
GO
UPDATE o
SET total = (
    SELECT SUM(i.quantity * p.price)
    FROM order_items i
    JOIN products p ON p.id = i.product_id
    WHERE i.order_id = o.id
)
FROM orders o;
```

This SQL fills `total` once; later changes to `order_items` or `products` don't update it.

Add `metric-sum: total` to the rule:

```json
"dbo.orders { metric-name: shop_orders; metric-help: Orders in the shop; metric-count: enabled; metric-sum: total; metric-labels: region, status }"
```

Restart the host to reload the schema, then scrape again. Sums export under `<metric-name>_sum`:

```text
# HELP shop_orders_sum Orders in the shop
# TYPE shop_orders_sum gauge
shop_orders_sum{region="east",status="open"} 378
shop_orders_sum{region="east",status="shipped"} 64.5
shop_orders_sum{region="west",status="open"} 377.5
shop_orders_sum{region="west",status="shipped"} 32
```

### Connect Prometheus and watch a new order

Save the token to `/etc/prometheus/scrape.token` so it stays out of `prometheus.yml`. Keep `scrape_timeout` at or below `scrape_interval`, as Prometheus requires, and above the 10-second `QueryTimeout` default so Prometheus doesn't cancel before BifrostQL reports a timeout:

```yaml
global:
  scrape_interval: 15s
  scrape_timeout: 12s
scrape_configs:
  - job_name: bifrostql
    metrics_path: /metrics
    authorization:
      type: Bearer
      credentials_file: /etc/prometheus/scrape.token
    static_configs:
      - targets: ["127.0.0.1:5433"]
```

Start Prometheus with `prometheus --config.file=prometheus.yml`, or reload it, then query `GET /api/v1/query` using PromQL (Prometheus's query language). `sum(shop_orders_sum)` returns `"852"`, and `sum by (region) (shop_orders)` returns `"2"` for `east` and `"3"` for `west`.

Insert an order through GraphQL to check freshness:

```graphql
mutation {
  orders(insert: { customer_id: 3, region: "east", status: "open", total: 100 })
}
```

That returns `{"data":{"orders":6}}`. Direct scrapes keep old counts until the 10-second `CacheTtl` expires. Our run with a 5-second `scrape_interval` and the default 10-second `CacheTtl` showed the new order in PromQL after 6.6 to 15 seconds; with the 15-second `scrape_interval` used here, it takes longer.

## Authentication and row scoping

The bearer check runs before method, body, model, collection, or cache checks and never logs the secret. Past it, aggregates use the GraphQL pipeline, applying tenant filters, soft-delete rules, and read policies with bound SQL parameters so identity values never enter SQL text. Soft-deleted rows never count.

Tables without `tenant-filter` or `policy-row-scope` run with no user identity, so no tenant or policy row scope applies. Row-scoped tables require `metric-security-mode`. They fail closed, meaning you see a `200` scrape without that metric's series if scoping can't run. Choose one of two modes:

- **`aggregate`:** The query runs under `Security.ServiceIdentity`, exporting what that identity can see.
- **`per-tenant`:** The query uses the same `ServiceIdentity` and exports only its own tenant, never every tenant. The table must declare `tenant-filter` and list that column in `metric-labels` so series carry their tenant. Policy-only tables have no tenant column and are excluded; use `aggregate` instead.

To scope `dbo.orders` by `region` under a west-region identity, update the rule while keeping `metric-sum: total`:

```json
"dbo.orders { tenant-filter: region; metric-name: shop_orders; metric-help: Orders in the shop; metric-count: enabled; metric-sum: total; metric-labels: region, status; metric-security-mode: aggregate }"
```

Assign a `ClaimsPrincipal` wrapping an authenticated `ClaimsIdentity` with a non-empty `authenticationType` to `Security.ServiceIdentity`, with the claims your rules need:

- **Subject (who the caller is):** Set `ClaimTypes.NameIdentifier`, `sub`, or `Identity.Name`.
- **Tenant claim:** Set `LocalAuthClaims.Tenant` (`bifrost:tenant`) for `tenant-filter`.
- **Role claim:** Set `ClaimTypes.Role` for role-based `policy-row-scope`.

```csharp
using System.Security.Claims;
using BifrostQL.Server.Auth;
using BifrostQL.Server.Prometheus;

var serviceIdentity = new ClaimsPrincipal(new ClaimsIdentity(
    new[]
    {
        new Claim(ClaimTypes.NameIdentifier, "prometheus-service"),
        new Claim(LocalAuthClaims.Tenant, "west"),
    },
    authenticationType: "prometheus-service"));

builder.Services.AddBifrostPrometheus(p =>
{
    p.Security = new PrometheusScrapeSecurityOptions
    {
        BusinessMetricsEnabled = true,
        ScrapeCredential = builder.Configuration["Prometheus:ScrapeCredential"],
        ServiceIdentity = serviceIdentity,
    };
});
```

Scrapes now return only `region="west"` series.

<details>
<summary>When a scoped metric disappears or errors</summary>

A row-scoped metric vanishes from a `200` scrape with no health gauges when `ServiceIdentity` is missing, unauthenticated, or lacks a subject claim, or when `per-tenant` lacks a labeled tenant column. Check `Information` logs for `Prometheus metric '<name>' excluded from scrape: <reason>` (hosts at `Warning` hide it).

Read denials on the table, or on a label or sum column via `policy-actions: read; policy-read-deny: ...`, return `200` with no series, `bifrostql_prometheus_scrape_error` `1`, and `bifrostql_prometheus_scrape_success` `0`. Omitting `policy-actions: read` closes the whole table with the same result.

</details>

## Caching, cardinality caps, and timeouts

### Caching

Collected series stay fresh for `CacheTtl` (10 seconds by default), and concurrent scrapes share one query per metric. Cached series stay separate by security mode and service identity, so one identity's numbers never leak to another.

### Cardinality caps

Cardinality is the count of distinct label-value combinations. Suppose a model sets `max-query-rows` to `3` and a metric groups into three combinations. Because BifrostQL reads one extra group to detect overflow, the effective cap is `max-query-rows` minus one (`2`), so those three groups are dropped.

In general, a metric caps at the smaller of `metric-max-cardinality` (or `GlobalMaxCardinality`, default `1000`) and `max-query-rows` minus one, where `max-query-rows` defaults to `10000` in [Metadata Key Reference](/BifrostQL/reference/metadata-keys/). Overflow drops the whole series without partial counts, sets `bifrostql_prometheus_metric_capped` to `1` and `bifrostql_prometheus_scrape_success` to `0`, and logs `Prometheus metric '<name>' exceeded its cardinality cap (<actual> > <cap>); capped.` Raise the cap and `max-query-rows` if lower, or drop high-cardinality labels. Unbounded labeled metrics with `GlobalMaxCardinality = null` and no per-metric cap fail as a scrape error.

### Timeouts and failures

Queries past `QueryTimeout` cancel with `bifrostql_prometheus_scrape_error` `1` and no partial series. Per-metric failures log server-side only, never fail the rest of the scrape, and retry next scrape; a prior cached series serves stale with `bifrostql_prometheus_metric_stale` `1`. Check the log for timeouts, database errors, read denials, or unbounded labels.

## Engine self-metrics

An enabled `/metrics` endpoint also exports `bifrostql_engine_` metrics behind the same bearer gate. Only bounded enum labels reach the wire, and scrape queries are excluded so `/metrics` never measures itself.

| Metric | Type | Labels |
|--------|------|--------|
| `bifrostql_engine_requests_total` | counter | `operation` (`read`, `write`), `outcome` (`success`, `error`, `denied`) |
| `bifrostql_engine_sql_duration_seconds` | histogram | `operation` (`read`, `write`) |
| `bifrostql_engine_transformer_duration_seconds` | histogram | `operation` (`read`, `write`) |
| `bifrostql_engine_active_connections` | gauge | `adapter` (`pgwire`, `resp`, `ldap`, `grpc`, `binary`) |

Every read and write counts once in `bifrostql_engine_requests_total` as `success`, `error`, or `denied` (a write matching no row counts as `success`) and records SQL and transformer durations. Histograms use cumulative `le` buckets in seconds: `0.001`, `0.005`, `0.01`, `0.025`, `0.05`, `0.1`, `0.25`, `0.5`, `1`, `2.5`, `5`, `10`, and `+Inf`.

`bifrostql_engine_active_connections` counts admitted connections on those five adapters (`binary` is the binary WebSocket), reporting `0` when a configured adapter has no open connections; plain HTTP requests aren't counted.

## What this endpoint doesn't do

`/metrics` serves pull scrapes in Prometheus `0.0.4` text format only. It doesn't push to Pushgateway, remote-write, evaluate alert or recording rules (define those in Prometheus), serve per-user endpoints, or negotiate OpenMetrics.

## Reference

### Metadata keys

Every metric needs `metric-count`, `metric-sum`, or both.

| Key | Description |
|-----|-------------|
| `metric-name` | Series name that opts a table in; must match `[a-zA-Z_:][a-zA-Z0-9_:]*`. |
| `metric-help` | Optional `HELP` text; empty values fail model load. |
| `metric-count` | Row count (`COUNT(*)`); only `enabled` is valid. |
| `metric-sum` | Numeric column summed with `SUM(column)` into `<metric-name>_sum`. |
| `metric-labels` | Comma-separated label columns; each must exist and stay unencrypted. |
| `metric-max-cardinality` | Positive integer cap on distinct label-value series for this metric. |
| `metric-security-mode` | Scoping mode (`aggregate` or `per-tenant`), required with `tenant-filter` or `policy-row-scope`. |

### Server options

Option properties are `init`-only, so assign new option instances inside `AddBifrostPrometheus`. Set `p.Exposition` and `p.Collection` alongside `p.Security` when overriding defaults:

```csharp
builder.Services.AddBifrostPrometheus(p =>
{
    p.Exposition = new PrometheusExpositionOptions
    {
        RoutePath = "/metrics",
        Endpoint = "/graphql",
        CacheTtl = TimeSpan.FromSeconds(10),
        GlobalMaxCardinality = 1000,
        MaxRequestBodyBytes = 0,
    };

    p.Collection = new PrometheusCollectionOptions
    {
        QueryTimeout = TimeSpan.FromSeconds(10),
    };
});
```

| Options class | Option | Type | Default | Description |
|---------------|--------|------|---------|-------------|
| `PrometheusScrapeSecurityOptions` | `BusinessMetricsEnabled` | `bool` | `false` | Master opt-in; stays off until `ScrapeCredential` is also set. |
| `PrometheusScrapeSecurityOptions` | `ScrapeCredential` | `string?` | `null` | Shared bearer token required from scrapers; null or empty keeps `/metrics` off. |
| `PrometheusScrapeSecurityOptions` | `ServiceIdentity` | `ClaimsPrincipal?` | `null` | Authenticated principal that row-scoped metrics run under. |
| `PrometheusExpositionOptions` | `RoutePath` | `string` | `"/metrics"` | HTTP path where the scrape middleware listens. |
| `PrometheusExpositionOptions` | `Endpoint` | `string` | `"/graphql"` | Registered GraphQL path whose database model backs `/metrics`. |
| `PrometheusExpositionOptions` | `CacheTtl` | `TimeSpan` | `10s` | Freshness window for collected series. |
| `PrometheusExpositionOptions` | `GlobalMaxCardinality` | `int?` | `1000` | Default label-series cap per metric; `null` removes the default cap. |
| `PrometheusExpositionOptions` | `MaxRequestBodyBytes` | `long` | `0` | Largest accepted `Content-Length` on scrape requests before returning `413`; the default `0` refuses a scrape with any body. |
| `PrometheusCollectionOptions` | `QueryTimeout` | `TimeSpan` | `10s` | Wall-clock timeout for each grouped aggregate query. |

### Scrape health metrics

Each gauge carries `metric="<name>"` for included metrics (excluded metrics emit none). `scrape_success` always appears, `last_success_timestamp_seconds` appears on healthy and stale scrapes, and the other three appear only when triggered.

| Metric | Description |
|--------|-------------|
| `bifrostql_prometheus_scrape_success` | `1` when serving a current series (fresh or within `CacheTtl`), else `0`. |
| `bifrostql_prometheus_scrape_error` | `1` when collection failed on this scrape. |
| `bifrostql_prometheus_metric_capped` | `1` when dropped for exceeding the cardinality cap. |
| `bifrostql_prometheus_metric_stale` | `1` when serving a cached series stale after a failure. |
| `bifrostql_prometheus_last_success_timestamp_seconds` | Collection time in Unix seconds for fresh, cached, or stale series; absent on cap or uncached failure. |

## Related

- [Protocol Adapters: One Secure Query Pipeline](/BifrostQL/concepts/protocol-adapters/): How non-GraphQL surfaces share the query and security pipeline.
- [Cross-Cutting Modules and Transformers](/BifrostQL/guides/modules/): How tenant filters and soft-delete rules scope reads.
- [Row and Column Authorization Policies](/BifrostQL/guides/authorization/): How `policy-row-scope` and read policies restrict service identities.
- [BifrostQL Configuration Reference](/BifrostQL/reference/configuration/): Metadata rule syntax and host settings.
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/): Every metadata key, including `max-query-rows`.
- [Host Options Reference](/BifrostQL/reference/host-options/): Full server and endpoint options.
