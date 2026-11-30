---
title: "Multi-Tenant SaaS Back Office with BifrostQL"
description: "Build a multi-tenant PostgreSQL SaaS back office with BifrostQL using server-side tenant-filter isolation, soft delete, audit columns, and local user auth."
---

:::note[Simulated case study]
Fieldstone is fictional; the tenant-isolation configuration is real. This walkthrough shows the pattern behind a multi-tenant SaaS back office on BifrostQL: one database, a `tenant_id` column, and a server that adds the tenant predicate to every query and mutation.
:::

## The situation

Fieldstone sells field-service management to landscaping companies: crews, jobs, schedules, invoices. Classic B2B SaaS shape:

- **One PostgreSQL database** for all customers. Every tenant-owned table has a `tenant_id` column.
- Each customer gets a **back office** — their staff manage their own crews and jobs.
- Fieldstone's own support team occasionally needs **cross-tenant** visibility to debug.

```
public.crews      (crew_id PK, tenant_id, name, ...)
public.jobs       (job_id PK, tenant_id, crew_id FK, customer_name, status,
                   scheduled_on, deleted_at, deleted_by,
                   created_on, created_by, updated_on, updated_by)
public.invoices   (invoice_id PK, tenant_id, job_id FK, total, status, ...)
public.app_users  (id PK, email, password_hash, display_name, tenant_id, roles)
public.plans      (plan_id PK, name, ...)        -- global, not tenant-owned
```

**Constraints:**

1. A tenant's user must never read or write another tenant's rows, including through filters, joins, or mutations.
2. Application developers must not be able to *forget* the tenant clause. History says someone always forgets one `WHERE`.
3. Fieldstone support can see across tenants, but that must be an explicit role, not the default.
4. Deleting a job archives it (soft delete) with attribution.

## The plan

The client never sends a tenant ID, and the server never trusts one. The tenant comes from the authenticated identity, and a server-side transformer injects it into every query and mutation on every tenant-owned table.

| Constraint | BifrostQL feature |
|------------|-------------------|
| Isolation on every query/join/mutation | `tenant-filter` [metadata](/BifrostQL/reference/configuration/) → `TenantFilterTransformer` and `TenantMutationTransformer` (priority range 0–99: security transformers run before everything else) |
| Impossible to forget | Selector `public.*\|has(tenant_id)` applies the rule to every table that has the column — including tables added next year |
| Support cross-tenant visibility | Role-gated `_rawQuery` (`raw-sql: enabled`, `raw-sql-role`) for read-only investigation, or a separate support endpoint without `tenant-filter` |
| Soft delete with attribution | `soft-delete`, `soft-delete-by` (with `:root { user-audit-key: user_id; }`) |

## Walkthrough

### 1. Identity carries the tenant

Add the `BifrostQL.Ngsql` package for PostgreSQL support and register `PostgresDbConnFactory` before configuring services. Users log in with [local auth](/BifrostQL/guides/authentication/); the `app_users` table already has `tenant_id` and `roles` columns, which match `AddBifrostLocalAuth`'s defaults:

```sql
CREATE TABLE public.app_users (
    id            BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    email         TEXT NOT NULL UNIQUE,
    password_hash TEXT NOT NULL,
    display_name  TEXT NOT NULL,
    tenant_id     TEXT,
    roles         TEXT
);
```

```csharp
using BifrostQL.Core.Crypto;
using BifrostQL.Core.Model;
using BifrostQL.Ngsql;
using BifrostQL.Server;
using BifrostQL.Server.Auth;

DbConnFactoryResolver.Register(
    BifrostDbProvider.PostgreSql,
    cs => new PostgresDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);

// Local auth requires a TOTP second factor by default; its secrets are sealed with
// field encryption, so the host supplies a root key and a durable data-key store.
builder.Services.AddSingleton<IRootKeyProvider>(
    ConfigRootKeyProvider.FromBase64(builder.Configuration["Bifrost:RootKey"]!));
builder.Services.AddSingleton<IDataEncryptionKeyStore>(
    new FileDataEncryptionKeyStore("/var/lib/bifrost/keys"));

builder.Services.AddBifrostLocalAuth(
    builder.Configuration.GetConnectionString("bifrost")!,
    options => options.MfaKeyRef = "config:mfa");

builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration));

var app = builder.Build();
app.UseAuthentication();
app.UseBifrostLocalAuth();
app.UseBifrostQL();
await app.RunAsync();
```

To provision the first user, hash the password with ASP.NET Core's `PasswordHasher<string>` (`new PasswordHasher<string>().HashPassword(email, password)`) and insert the row into `public.app_users`. Because `RequireMfa` is enabled by default, a new user's first `POST /auth/login` returns `200` with `{"status":"mfa-enrollment-required","challenge":null,"expiresAt":null}` and an enrollment-only session cookie that is accepted only on `/auth/mfa/enroll`, `/auth/mfa/enroll/confirm`, and `/auth/logout` until TOTP enrollment completes. A deployment that does not require a second factor opts out explicitly with `options.RequireMfa = false`.

A successful login produces an `AppIdentity` whose `TenantId` comes from the user's row. `IdentityContextMapper` writes it into the user context under the `tenant_id` key — which is exactly what the tenant filter reads. `TenantId` is stored as a string, and BifrostQL coerces it to the target column's CLR type before binding the SQL parameter (`uuid` to `Guid`, `integer`/`int4`/`serial` to `int`, `bigint`/`int8`/`bigserial` to `long`, and `text`/`varchar` to `string`). If a tenant claim cannot be converted to the column's type, the request is refused with `ACCESS_DENIED` (`Tenant context value is invalid for the target column.`). If Fieldstone later moves to OIDC (say, Microsoft 365 with `tid` → `TenantId`), nothing below changes: the transformer reads the mapped identity, not the provider.

### 2. Isolation as configuration

```json
{
  "ConnectionStrings": {
    "bifrost": "Host=db;Port=5432;Database=fieldstone;Username=fieldstone_api;Password=xxx"
  },
  "Bifrost": {
    "RootKey": "<base64-root-key>"
  },
  "BifrostQL": {
    "Path": "/graphql",
    "DisableAuth": true,
    "Provider": "postgres",
    "Metadata": [
      ":root { user-audit-key: user_id; }",
      "public.*|has(tenant_id) { tenant-filter: tenant_id; }",

      "public.jobs { soft-delete: deleted_at; soft-delete-by: deleted_by; }",

      "public.*.created_on { populate: created-on; }",
      "public.*.created_by { populate: created-by; }",
      "public.*.updated_on { populate: updated-on; }",
      "public.*.updated_by { populate: updated-by; }",

      "public.crews { label: name; }",

      ":root { raw-sql: disabled; generic-table: disabled; max-query-rows: 500; }"
    ]
  }
}
```

When using local auth without `JwtSettings`, `BindStandardConfig` requires `"DisableAuth": true` so startup does not demand an OIDC/JWT section; `app.UseAuthentication()` still populates `HttpContext.User` from the local-auth cookie, and `BifrostHttpMiddleware` projects that identity into the user context. Tenant-filtered tables refuse unauthenticated callers with `ACCESS_DENIED`; if global tables such as `plans` should also require login, add policy metadata or ASP.NET Core authorization. An omitted `limit` argument defaults to 100 rows, bounded by `max-query-rows` (which defaults to 10,000 when unset).

The tenant rule is the one that matters:

```
public.*|has(tenant_id) { tenant-filter: tenant_id; }
```

- The `|has(tenant_id)` selector targets **every table that has the column** — `crews`, `jobs`, `invoices` today, and any tenant-owned table added later. A new table with a `tenant_id` column is isolated on the day it's created, with no config change. Because the server injects the predicate from metadata, query authors do not write tenant clauses by hand.
- `plans` and other global tables don't have the column, so they're untouched — every tenant can read the plan catalog.
- The filter applies to **reads, joins, and writes**. A query for `jobs` gets the tenant predicate; a join from `jobs` to `crews` gets it on both sides; an update or delete can only hit rows in the caller's tenant. Inserts are stamped with the caller's tenant, and a write whose foreign key points at another tenant's parent row is refused with `ACCESS_DENIED` (`A referenced row is not available.`).

Because the tenant filter is a security-priority module (0–99), it runs before any data-filtering or app-level transformers — nothing downstream sees un-scoped rows.

### 3. The back office never mentions tenants

The client is the [embeddable editor](/BifrostQL/guides/embedded-editor/) plus bespoke screens, and none of it contains tenant logic.

```graphql
{
  jobs(filter: { status: { _eq: "scheduled" } }, sort: [scheduled_on_asc], limit: 50) {
    data {
      job_id
      customer_name
      scheduled_on
      crews { name }
    }
  }
}
```

```json
{
  "data": {
    "jobs": {
      "data": [
        {
          "job_id": 104,
          "customer_name": "Oakridge HOA",
          "scheduled_on": "2026-07-08",
          "crews": { "name": "North Lawn" }
        }
      ]
    }
  }
}
```

Two users at two different landscaping companies run this identical query and get disjoint results. There is no `tenantId` variable to leak, log, or tamper with. A hostile user modifying requests in dev tools has nothing to modify — the tenant predicate is added server-side from the session.

Soft delete behaves the same way it did in the [two-tier admin case study](/BifrostQL/case-studies/two-tier-admin/): "delete" a job and the server stamps `deleted_at`/`deleted_by`; the row vanishes from every subsequent query.

### 4. Support access is an explicit exception

`TenantFilterTransformer` and `TenantMutationTransformer` have **no bypass role**. Fieldstone's support staff exist in `app_users` with no tenant (`tenant_id` `NULL`), so `IdentityContextMapper` omits `tenant_id` from their user context. Any read or write they send to a `tenant-filter` table fails closed with an `ACCESS_DENIED` error (`Tenant context required but not found...`).

Do not replace `tenant-filter` with `auto-filter` and `auto-filter-bypass-role` on the customer endpoint. `auto-filter` scopes reads and writes, but `auto-filter-bypass-role` lifts both for support, and `auto-filter` has no cross-tenant foreign-key check: only `tenant-filter` refuses a write whose foreign key points at another tenant's row. Under either transformer, a tenant user whose session lacks `tenant_id` (or carries a null `tenant_id`) receives an `ACCESS_DENIED` error in `extensions.code` instead of cross-tenant rows.

Two patterns give support cross-tenant visibility while keeping `tenant-filter` intact for tenant callers:

1. **Read-only cross-tenant investigation on the same endpoint via `_rawQuery`.** Replace `raw-sql: disabled;` in `:root` with:

```json
":root { raw-sql: enabled; raw-sql-role: fieldstone-support; raw-sql-timeout: 30; raw-sql-max-rows: 1000; generic-table: disabled; max-query-rows: 500; }"
```

`RawSqlQueryResolver` checks `raw-sql-role` against the authenticated principal without requiring `tenant_id`, and executes parameterized `SELECT`-only statements inside a rolled-back read-only transaction (the same [raw SQL pattern](/BifrostQL/case-studies/two-tier-admin/) as the two-tier admin case study). Tenant users without `fieldstone-support` are refused, and every table field on `/graphql` keeps full read and write `tenant-filter` enforcement. Note the trade-off: `_rawQuery` bypasses table-level controls (including soft-delete filtering and authorization policies) and can read any table the database connection can read.

2. **Shaped cross-tenant GraphQL access via a separate support endpoint.** If support needs cross-tenant access through the shaped GraphQL API — keeping soft-delete filtering hidden and audit columns stamped — mount a second endpoint with `AddBifrostEndpoints` (or a separate support host) whose `Metadata` keeps `soft-delete` and `populate` rules without `tenant-filter`, and restrict that endpoint to callers holding `fieldstone-support`.

For richer sharing shapes — users belonging to multiple organizations, org hierarchies — see the [Multi-Tenant Org Model guide](/BifrostQL/guides/org-model/), which extends this pattern with `OrgIds`.

### 5. Testing the fence

Isolation rules deserve tests that try to break them. Fieldstone's integration suite logs in as tenant A and asserts three things against tenant B's seeded data:

1. **Read:** `jobs` returns no tenant-B rows even with `filter: { tenant_id: { _eq: "tenant-b" } }` — an explicit filter for another tenant intersects with the injected predicate and yields nothing, rather than overriding it.
2. **Join:** a join traversal from a tenant-A row can't surface tenant-B rows on the far side.
3. **Write:** an update targeting a tenant-B primary key affects zero rows and returns `0` (or `"0"` for a string or UUID primary key) without raising an error or revealing whether the key exists. An insert or update whose foreign key (`crew_id`) references a tenant-B crew fails with `ACCESS_DENIED` (`A referenced row is not available.`).

```csharp
[Fact]
public async Task TenantA_CannotReadJoinOrUpdate_TenantBJobs()
{
    // Test host runs with options.RequireMfa = false so /auth/login issues a full session cookie.
    var login = await _client.PostAsJsonAsync("/auth/login", new
    {
        login = "dispatch@tenant-a.example",
        password = "TestPassword123!"
    });
    login.StatusCode.Should().Be(HttpStatusCode.NoContent);

    // 1. Read: explicit filter for tenant B intersects with tenant A's injected filter.
    var readDoc = await PostGraphQlAsync(
        """{ jobs(filter: { tenant_id: { _eq: "tenant-b" } }) { data { job_id } } }""");
    readDoc.RootElement
        .GetProperty("data").GetProperty("jobs").GetProperty("data")
        .GetArrayLength().Should().Be(0);

    // 2. Join: joined crews belong only to tenant A.
    var joinDoc = await PostGraphQlAsync(
        """{ jobs { data { job_id crews { crew_id tenant_id } } } }""");
    foreach (var job in joinDoc.RootElement
        .GetProperty("data").GetProperty("jobs").GetProperty("data").EnumerateArray())
    {
        job.GetProperty("crews").GetProperty("tenant_id").GetString().Should().Be("tenant-a");
    }

    // 3. Write: updating tenant B's job_id (2001) affects zero rows and returns 0.
    var writeDoc = await PostGraphQlAsync(
        """mutation { jobs(update: { job_id: 2001, status: "cancelled" }) }""");
    writeDoc.RootElement.TryGetProperty("errors", out _).Should().BeFalse();
    writeDoc.RootElement.GetProperty("data").GetProperty("jobs").GetInt32().Should().Be(0);
}
```

These tests run against the real GraphQL endpoint rather than the transformers in isolation, so they cover the full pipeline.

## What we didn't have to build

- A tenant-scoping convention every query author must remember
- Repository-layer guards re-implemented per table
- Per-tenant databases or schemas (with their migration fan-out)
- A separate investigation service for read-only support queries (`_rawQuery` is role-gated on the same endpoint)
- Client-side tenant plumbing (context, headers, route params)

## Where to go deeper

- [Multi-Tenant Org Model](/BifrostQL/guides/org-model/) — multi-org membership and richer sharing
- [Module System](/BifrostQL/guides/modules/) — transformer priorities and how security modules compose
- [Authentication](/BifrostQL/guides/authentication/) — the identity contract that feeds the tenant filter
- [Configuration reference](/BifrostQL/reference/configuration/) — `tenant-filter`, `auto-filter`, and friends
