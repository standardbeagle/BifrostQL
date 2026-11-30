---
title: "Prometheus Metrics from SQL Tables in BifrostQL"
description: "Export SQL table aggregates and BifrostQL engine health at /metrics in Prometheus 0.0.4 format with Bearer auth, cardinality caps, and tenant scoping."
---

BifrostQL can expose your tables as Prometheus metrics over an opt-in
`/metrics` scrape endpoint. You mark a table with metric metadata — a name, a
count and/or sum source, an optional label set — and each scrape runs a grouped
aggregate over that table and renders the result as Prometheus `0.0.4` text.

It is a [protocol adapter](/BifrostQL/concepts/protocol-adapters/): the wire is
the Prometheus exposition format, but every aggregate still executes through the
same transformer pipeline as GraphQL, so tenant isolation, soft-delete
invisibility, and policy read guards scope the numbers a scrape can see — the
adapter builds no predicate of its own.

A Prometheus scrape carries no per-user identity, so business metrics are off by
default, a shared credential gates the endpoint, and a row-scoped table must
declare how its partition dimension is exposed before any series is emitted.

## Enabling the endpoint

Register the surface with `AddBifrostPrometheus`, then mount it with
`UseBifrostPrometheus`. Both are opt-in and inert when not configured (mirroring
the OData, gRPC, pgwire, RESP, and S3 adapters), so a host may call
`UseBifrostPrometheus` unconditionally.

```csharp
using System.Security.Claims;
using BifrostQL.Server;
using BifrostQL.Server.Auth;
using BifrostQL.Server.Prometheus;

builder.Services.AddBifrostQL(o => o
    // ... your database + module setup ...
);

var serviceIdentity = new ClaimsPrincipal(new ClaimsIdentity(
    new[]
    {
        new Claim(ClaimTypes.NameIdentifier, "prometheus-service"),
        new Claim(LocalAuthClaims.Tenant, "tenant-a"),
    },
    authenticationType: "prometheus-service"));

builder.Services.AddBifrostPrometheus(p =>
{
    p.Security = new PrometheusScrapeSecurityOptions
    {
        BusinessMetricsEnabled = true,
        ScrapeCredential = "<shared-secret>",
        ServiceIdentity = serviceIdentity,
    };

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

var app = builder.Build();

app.UseBifrostPrometheus();
app.UseBifrostQL();
app.Run();
```

`AddBifrostQL` pairs with `app.UseBifrostQL()`. On a multi-database host using
`AddBifrostEndpoints` and `UseBifrostEndpoints`, set `Exposition.Endpoint` to
the path of the single registered GraphQL endpoint that backs the metrics
surface; `UseBifrostPrometheus` throws `InvalidOperationException` at startup if
`Endpoint` names no registered endpoint.

For row-scoped tables, `ServiceIdentity` must carry an authenticated
`ClaimsIdentity` (a non-empty `authenticationType`) and a subject claim
(`ClaimTypes.NameIdentifier`, `sub`, or `Identity.Name`). Add
`LocalAuthClaims.Tenant` (`bifrost:tenant`) when scoping `tenant-filter` tables,
and `ClaimTypes.Role` claims when scoping `policy-row-scope` tables that narrow
by role. A registered `IGrantResolver` runs for the service identity on every scrape,
and its grants join the identity's permissions as on any other front door.

Arming the surface (both `BusinessMetricsEnabled` and a `ScrapeCredential`
set — the `IsArmed` condition) logs a startup posture warning, since it is a
deployment-visible change. A surface that is enabled but has no credential (or
vice versa) is disarmed: the gate denies every scrape uniformly.

### Options reference

Properties on `PrometheusScrapeSecurityOptions`, `PrometheusExpositionOptions`,
and `PrometheusCollectionOptions` are `init`-only, so assign new instances on
`PrometheusServerOptions` inside `AddBifrostPrometheus`.

| Options class | Option | Type | Default | Meaning |
|---------------|--------|------|---------|---------|
| `PrometheusScrapeSecurityOptions` | `BusinessMetricsEnabled` | `bool` | `false` | Master opt-in for the scrape surface. Stays disarmed until `ScrapeCredential` is also set. |
| `PrometheusScrapeSecurityOptions` | `ScrapeCredential` | `string?` | `null` | Shared bearer secret a scraper presents. Null or empty leaves the surface disarmed. |
| `PrometheusScrapeSecurityOptions` | `ServiceIdentity` | `ClaimsPrincipal?` | `null` | Fixed authenticated principal row-scoped metrics run under, projected through `IBifrostAuthContextFactory`. |
| `PrometheusExpositionOptions` | `RoutePath` | `string` | `"/metrics"` | Route path the scrape middleware mounts on. |
| `PrometheusExpositionOptions` | `Endpoint` | `string` | `"/graphql"` | Registered GraphQL endpoint path whose cached model backs the metrics. |
| `PrometheusExpositionOptions` | `CacheTtl` | `TimeSpan` | `10s` | Single-flight cache freshness window per series and identity partition. |
| `PrometheusExpositionOptions` | `GlobalMaxCardinality` | `int?` | `1000` | Default cap on distinct label-value series per metric when `metric-max-cardinality` is unset; `null` disables the backstop. |
| `PrometheusExpositionOptions` | `MaxRequestBodyBytes` | `long` | `0` | Maximum accepted `Content-Length` on a scrape request; larger bodies receive `413 Payload Too Large`. |
| `PrometheusCollectionOptions` | `QueryTimeout` | `TimeSpan` | `10s` | Per-metric wall-clock cap on the grouped-aggregate query. |

## Declaring a metric

A table opts into the metric surface by carrying `metric-name`. Add a rule to
`BifrostQL:Metadata` ([Configuration Reference](/BifrostQL/reference/configuration/#metadata-rule-syntax)):

```json
{
  "BifrostQL": {
    "Metadata": [
      "dbo.orders { tenant-filter: tenant_id; metric-name: orders_total; metric-help: Orders placed; metric-count: enabled; metric-sum: Total; metric-labels: tenant_id, Status; metric-security-mode: per-tenant }"
    ]
  }
}
```

The recognized keys (all in `MetadataKeys.Metrics`):

| Key | Meaning |
|-----|---------|
| `metric-name` | The exported series name. Its presence is what opts a table in. Must match the Prometheus metric-name grammar `[a-zA-Z_:][a-zA-Z0-9_:]*`. |
| `metric-help` | Human-readable `HELP` text. Optional, but a present-but-empty value is rejected. |
| `metric-count` | Count source. Use the token `enabled`, which counts every row (`COUNT(*)`). Any other value, including a column name, fails model load: a per-column count is not supported. |
| `metric-sum` | Names a numeric column summed into the metric (`SUM(column)`). |
| `metric-labels` | Comma-separated label columns. Each must exist and must not be field-encrypted (a label is cleartext on the wire). Names that normalize to the same exported label are a rejected collision. |
| `metric-max-cardinality` | Optional positive-integer cap on the distinct label-value series this metric may emit before collection caps it. |
| `metric-security-mode` | Explicit scrape-security mode, required when the table also carries `tenant-filter` or `policy-row-scope`. One of `aggregate` or `per-tenant`. |

A metric must declare a count and/or a sum source. The count is exported
under the metric name; the sum is exported under a `<name>_sum`-suffixed series,
so the two projections never collide. Both are rendered as Prometheus gauges
— a scrape-time aggregate snapshot, not a monotonic process counter.

Validation is fail-fast at model load: a non-numeric sum column, an encrypted
label, a colliding label, a non-positive cardinality, or a tenant-scoped or
policy row-scoped table with no `metric-security-mode` is rejected before the
endpoint ever serves.

## Credential and security modes

The credential gate is the first check in the middleware — before any method
or body parsing, model lookup, collection, or cache read. A denied scrape builds
zero intent and receives one uniform 401 (`WWW-Authenticate: Bearer`, a
sanitized `# unauthorized` body). A missing credential, a wrong one, and a
disarmed surface all get the same 401. The scraper presents the secret as
`Authorization: Bearer <ScrapeCredential>`.

After authorization, the middleware enforces request bounds and error
sanitization:

- Non-`GET` and non-`HEAD` requests receive `405 Method Not Allowed`.
- Requests with `Content-Length` above `Exposition.MaxRequestBodyBytes` (default
  `0`) receive `413 Payload Too Large`.
- Unhandled server errors are logged server-side and answered with
  `500 Internal Server Error` and a `# internal error` body.

Once past the gate, each metric's aggregate is scoped by its
`metric-security-mode`, resolved fail-closed:

- **Unscoped table** (no `tenant-filter` and no `policy-row-scope`) — no
  identity-derived row scope to apply. The aggregate runs under an empty
  context, exactly as an unscoped row read does. A table whose authorization
  policy cannot be parsed is treated as row-scoped fail-closed.
- **`aggregate`** — the aggregate runs under the fixed
  `PrometheusScrapeSecurityOptions.ServiceIdentity`, projected through the shared
  [`IBifrostAuthContextFactory`](/BifrostQL/concepts/protocol-adapters/). That
  identity is the scoping authority: whatever *it* can see (its tenant, its
  policy grants) is what the metric exposes. Use this mode for tables scoped by
  `tenant-filter` (exporting a single-tenant slice under a service principal) or
  by `policy-row-scope`.
- **`per-tenant`** — same fixed service identity, but the table must declare
  `tenant-filter` and list that tenant column in `metric-labels`. The tenant
  column being a label is what makes every emitted series carry its tenant
  dimension, so a scraper can never read one tenant's aggregate as an
  un-partitioned global total. A table row-scoped only by `policy-row-scope`
  (without `tenant-filter`) has no tenant column to partition by, so `per-tenant`
  excludes it at scrape time; use `aggregate` instead.

Every one of these is fail-closed: a row-scoped metric with no configured
service identity, no declared mode, or (`per-tenant`) a table without a
labeled `tenant-filter` column is excluded — the aggregate never runs under an
anonymous/global context. Exclusions are logged server-side and never surface
their reason on the wire.

Because each aggregate crosses `IQueryIntentExecutor`, the tenant-filter,
soft-delete, and policy transformers scope it exactly as they scope a row read,
and the aggregate SQL is parameterized — the identity value is bound, never
concatenated into SQL.

## Cache, cardinality, and timeout behavior

### Cache

A successfully collected series stays fresh for `Exposition.CacheTtl` (default
10s). Within the TTL, concurrent scrapes are served the cached series and
collapse to one aggregate query per series — a scrape storm cannot fan out to N
queries. The cache key partitions by endpoint, model version, series identity,
security mode, and an identity-partition fingerprint, so one identity's cached
series is never served to another.

### Cardinality

A metric emitting more label-value series than its effective cap — its own
`metric-max-cardinality`, else `Exposition.GlobalMaxCardinality` (default
1000) — is capped: the series is not emitted and the operator sees a
`bifrostql_prometheus_metric_capped` health metric. The grouped aggregate
fetches one group past the cap to detect overflow, and that probe has to fit
under the model's `max-query-rows` ceiling (default 10000), so the effective cap
is the smaller of the metric's cap and `max-query-rows` minus one. A metric past
the effective cap is capped the same way; it is never emitted as a partial
series set. A labeled metric with no per-metric cap and
`GlobalMaxCardinality = null` is an unbounded configuration, rejected as a
scrape-error rather than emitted.

### Timeout

A collection that exceeds `Collection.QueryTimeout` (default 10s) is cancelled
and reported as `bifrostql_prometheus_scrape_error`; no partial series is
emitted.

### Failures

A per-metric collection failure is sanitized (logged server-side only, never
forwarded verbatim onto the wire) and surfaced as
`bifrostql_prometheus_scrape_error`; it never fails the whole scrape. A failure
is not cached as fresh, so a subsequent scrape re-collects and recovers. If a
prior success is still cached it is served stale and flagged with
`bifrostql_prometheus_metric_stale`.

### Scrape health self-metrics

These operator-facing gauges, each labeled `metric="<name>"`, report collection
health independent of business-series success. `scrape_success` is emitted for
every metric included in the scrape; the others appear only when they apply, so a
healthy scrape carries no `scrape_error`, `metric_capped`, or `metric_stale` series.
A metric excluded by its scope emits none of them:

| Metric | Meaning |
|--------|---------|
| `bifrostql_prometheus_scrape_success` | 1 if the metric's series was collected on this scrape, else 0. |
| `bifrostql_prometheus_scrape_error` | 1 if the metric's collection failed on this scrape. |
| `bifrostql_prometheus_metric_capped` | 1 if the metric was rejected for exceeding its cardinality cap. |
| `bifrostql_prometheus_metric_stale` | 1 if a cached (stale) series was served because this scrape's collection failed. |
| `bifrostql_prometheus_last_success_timestamp_seconds` | Unix seconds of this scrape, emitted only when the metric's series was served from a successful collection (fresh, or cached within its TTL); absent when collection failed or was capped. |

## Engine self-metrics

When the scrape surface is configured, BifrostQL also exports its own engine
health, rendered separately from the database-derived business series and
carrying the `bifrostql_engine_` prefix. Engine self-metrics are served on the
same `/metrics` route behind the same credential gate, so
`BusinessMetricsEnabled = true` and `ScrapeCredential` must both be set to
scrape them. Only bounded enum labels ever reach the wire (`operation`,
`outcome`, `adapter`). The scrape's own collection queries are excluded from
these instruments, so serving a scrape never measures itself.

| Metric | Type | Labels |
|--------|------|--------|
| `bifrostql_engine_requests_total` | counter | `operation` (`read`, `write`), `outcome` (`success`, `error`, `denied`) |
| `bifrostql_engine_sql_duration_seconds` | histogram | `operation` (`read`, `write`) |
| `bifrostql_engine_transformer_duration_seconds` | histogram | `operation` (`read`, `write`) |
| `bifrostql_engine_active_connections` | gauge | `adapter` (`graphql`, `odata`, `grpc`, `prometheus`, `pgwire`, `resp`, `mcp`, `s3`, `other`) |

Both duration histograms use fixed cumulative `le` bucket boundaries in seconds:
`0.001`, `0.005`, `0.01`, `0.025`, `0.05`, `0.1`, `0.25`, `0.5`, `1`, `2.5`,
`5`, `10`, plus `+Inf`.

## Scraping it

Point Prometheus at the endpoint with a bearer credential. The endpoint answers
`text/plain; version=0.0.4; charset=utf-8`.

```yaml
scrape_configs:
  - job_name: bifrostql
    metrics_path: /metrics
    scheme: https
    authorization:
      type: Bearer
      credentials: "<scrape-credential>"
    static_configs:
      - targets: ["bifrostql.internal:443"]
```

Verify the endpoint directly with `curl`:

```bash
curl -fsS -H "Authorization: Bearer <scrape-credential>" https://bifrostql.internal/metrics
```

For the `dbo.orders` example above, a successful scrape returns `0.0.4` text
with health gauges, business count and `_sum` families (label names normalized
to lowercase and sorted), and engine self-metrics (shortened here to one family):

```text
# HELP bifrostql_prometheus_last_success_timestamp_seconds Unix timestamp (seconds) of the metric's most recent successful collection.
# TYPE bifrostql_prometheus_last_success_timestamp_seconds gauge
bifrostql_prometheus_last_success_timestamp_seconds{metric="orders_total"} 1735689600
# HELP bifrostql_prometheus_scrape_success 1 if the metric's series was collected on this scrape, else 0.
# TYPE bifrostql_prometheus_scrape_success gauge
bifrostql_prometheus_scrape_success{metric="orders_total"} 1
# HELP orders_total Orders placed
# TYPE orders_total gauge
orders_total{status="closed",tenant_id="tenant-a"} 12
orders_total{status="open",tenant_id="tenant-a"} 34
# HELP orders_total_sum Orders placed
# TYPE orders_total_sum gauge
orders_total_sum{status="closed",tenant_id="tenant-a"} 1840.5
orders_total_sum{status="open",tenant_id="tenant-a"} 4290
# HELP bifrostql_engine_requests_total Total engine requests by operation and outcome.
# TYPE bifrostql_engine_requests_total counter
bifrostql_engine_requests_total{operation="read",outcome="success"} 128
```

## Troubleshooting

- **Metric missing from the scrape:** Check the server log for
  `Prometheus metric '<name>' excluded from scrape: <reason>`. A metric is
  excluded when:
  1. A row-scoped table (`tenant-filter` or `policy-row-scope`) declares no `metric-security-mode`.
  2. `Security.ServiceIdentity` is not configured, is not authenticated, lacks a subject claim, or fails projection in `IBifrostAuthContextFactory`.
  3. `metric-security-mode: per-tenant` is set on a table with no `tenant-filter` column (such as a policy-only table).
  4. `metric-security-mode: per-tenant` is set without listing the table's `tenant-filter` column in `metric-labels`.
- **Every scrape returns 401:** Confirm both `Security.BusinessMetricsEnabled`
  is `true` and `Security.ScrapeCredential` is non-empty, and that the scraper
  sends `Authorization: Bearer <ScrapeCredential>`.
- **`bifrostql_prometheus_metric_capped{metric="<name>"} 1`:** The grouped
  aggregate returned more label-value combinations than the effective cap
  (`metric-max-cardinality`, `Exposition.GlobalMaxCardinality`, or
  `max-query-rows - 1`). Raise the cap (and `max-query-rows` if lower) or remove
  high-cardinality columns from `metric-labels`.
- **`bifrostql_prometheus_scrape_error{metric="<name>"} 1`:** Check the server
  log for a query timeout (`Collection.QueryTimeout`), a database error, or an
  unbounded labeled metric (no `metric-max-cardinality` with
  `Exposition.GlobalMaxCardinality = null`).
- **HTTP 405 or 413:** `405` means the request method was not `GET` or `HEAD`;
  `413` means `Content-Length` exceeded `Exposition.MaxRequestBodyBytes`.

## Non-goals

The `/metrics` endpoint serves pull scrapes in Prometheus `0.0.4` text format
only. It does not provide:

- Pushgateway or push-based delivery — scrape-only, pull-based.
- Remote-write — BifrostQL exposes `/metrics`; it does not write to a remote
  Prometheus.
- Alert rules or recording rules — define those in Prometheus itself.
- Per-user metrics endpoints — a scrape carries no per-user identity;
  row-scoped exposure is an explicit `aggregate` or `per-tenant` decision.
- OpenMetrics negotiation — the endpoint emits the `0.0.4` text format only.

## Related

- [Protocol Adapters: One Secure Query Pipeline](/BifrostQL/concepts/protocol-adapters/)
- [Cross-Cutting Modules and Transformers](/BifrostQL/guides/modules/)
- [Row and Column Authorization Policies](/BifrostQL/guides/authorization/)
- [BifrostQL Configuration Reference](/BifrostQL/reference/configuration/)
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/)
- [Host Options Reference](/BifrostQL/reference/host-options/)
