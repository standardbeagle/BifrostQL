---
title: "Multi-Tenant Organization Data Model in BifrostQL"
description: "Isolate multi-tenant organization tables in BifrostQL using metadata alone: canonical claims, tenant-filter and auto-filter rules, and server-pinned writes."
---

BifrostQL ships a reusable multi-tenant organization model: seven tables (`tenants`, `roles`, `role_permissions`, `app_users`, `organization_memberships`, `invitations`, and `audit_log`) plus a metadata configuration that enforces tenant isolation on reads and mutations. Tenant isolation runs through metadata alone—without custom resolver code—using the built-in `tenant-filter`, `auto-filter`, and audit modules.

## Worked-example files

The SQLite and PostgreSQL schema and seed files live under `src/BifrostQL.UI/Schemas/`:

| File | Purpose |
|------|---------|
| `src/BifrostQL.UI/Schemas/org-model.sql` | SQLite DDL for all seven tables: `tenants`, `roles`, `role_permissions`, `app_users`, `organization_memberships`, `invitations`, and `audit_log` |
| `src/BifrostQL.UI/Schemas/org-model-seed-sample.sql` | SQLite sample seed data for two tenants (`Acme Corporation` and `Globex Industries`), loaded after `org-model.sql` |
| `src/BifrostQL.UI/Schemas/org-model-postgres-seed-sample.sql` | Self-contained PostgreSQL DDL and seed data for the same seven tables |

### Table schema

| Table | Primary key | Columns | Tenant scope |
|-------|-------------|---------|--------------|
| `tenants` | `tenant_id` | `name`, `slug`, `plan`, `is_active`, `created_at` | `auto-filter` on its own `tenant_id` |
| `roles` | `role_id` | `name`, `description`, `is_system` | Global lookup (unscoped) |
| `role_permissions` | `role_permission_id` | `role_id` (FK `roles`), `permission` | Global lookup (unscoped) |
| `app_users` | `user_id` | `tenant_id` (FK `tenants`), `email`, `display_name`, `is_active`, `created_at` | `tenant-filter` + `auto-filter` |
| `organization_memberships` | `membership_id` | `tenant_id` (FK `tenants`), `user_id` (FK `app_users`), `role_id` (FK `roles`), `status`, `joined_at` | `tenant-filter` + `auto-filter` |
| `invitations` | `invitation_id` | `tenant_id` (FK `tenants`), `email`, `role_id` (FK `roles`), `invited_by_user_id` (FK `app_users`), `status`, `created_at`, `expires_at` | `tenant-filter` + `auto-filter` |
| `audit_log` | `audit_id` | `tenant_id` (FK `tenants`), `actor_user_id` (FK `app_users`), `action`, `entity_type`, `entity_id`, `summary`, `created_at` | `tenant-filter` + `auto-filter`, `policy-actions: read` |

## Canonical claims

Every authentication path (local login, OIDC, JWT) converges on the same provider-neutral `AppIdentity`, and `IdentityContextMapper` projects it into the `UserContext` dictionary that the security modules read. The canonical claim names are defined in `MetadataKeys.Auth` (`src/BifrostQL.Abstractions/Model/MetadataKeys.cs`; see [Metadata Key Reference](/BifrostQL/reference/metadata-keys/)):

| Claim | Default key | Carries | Read by |
|-------|-------------|---------|---------|
| Tenant ID | `tenant_id` | The caller's primary tenant identifier (`AppIdentity.TenantId`, or the `user-context-function`'s `tenant_id` column; omitted when null) | `TenantFilterTransformer`, `TenantMutationTransformer` |
| Tenant IDs | `tenant_ids` | Every organization/tenant the caller belongs to (`AppIdentity.OrgIds`) | `AutoFilterTransformer` |
| User ID | `user_id` | The explicit user identifier (`AppIdentity.Id`) | Custom modules / app code |
| Audit user key | `id` (`DefaultUserAuditKey`); configured via model metadata `user-audit-key` | Which claim populates `created-by`, `updated-by`, `deleted-by`, and `soft-delete-by` | `AuditMutationTransformer` |
| Roles | `roles` | The caller's roles (`AppIdentity.Roles`) | `AutoFilterTransformer` (bypass-role check), policy engine |
| Permissions | `permissions` | The caller's permissions (`AppIdentity.Permissions` plus any per-request grants) | Policy engine, custom modules / app code |

`tenant_id` is the singular active tenant; `tenant_ids` is the full membership set. `IdentityContextMapper` writes `AppIdentity.Id` under both `id` (its default audit key) and `user_id`. Model metadata `user-audit-key` is required when any column uses an actor populator (`created-by`, `updated-by`, `deleted-by`, or `soft-delete-by`) and can point to either `user_id` or `id`.

BifrostQL does not query `roles` or `role_permissions` on its own. Two ways bring them from the database. By configuration, name a SQL function with `:root { user-context-function: public.sign_in_context }`: its single row supplies `tenant_id`, `tenant_ids` and any other key, and its `roles` and `permissions` columns are unioned into the caller's (see [Loading the user context from a SQL function](/BifrostQL/guides/authentication/#loading-the-user-context-from-a-sql-function-user-context-function)). In host code, register a per-request grant resolver with `AddBifrostGrantResolver` to union permissions into the `permissions` key. Otherwise `roles` comes from your authentication provider or claim mapper. See [Authentication](/BifrostQL/guides/authentication/).

Claim values are coerced to the target column's database type when a `tenant-filter` or `auto-filter` predicate, a policy row scope or a tenant insert pin is built. For example, a string `"42"` claim binds as `bigint` when the scoped column is `bigint`. An array claim on `auto-filter` (such as `tenant_ids`) has each element coerced the same way. A value that cannot be coerced is refused with `ACCESS_DENIED` and the error "Tenant context value is invalid for the target column."; the read does not run.

When a required tenant claim is missing or null on a read or write to a `tenant-filter` table, BifrostQL fails closed with `extensions.code: "ACCESS_DENIED"` and `"Tenant context required but not found. Expected 'tenant_id' in user context for table '<schema>.<table>'."` (or `"Tenant ID cannot be null for table '<schema>.<table>'."`). A missing or null `auto-filter` claim also fails closed with `ACCESS_DENIED`. An empty `tenant_ids` array (a user with no memberships) is not an error: it matches no rows, so that user reads an empty `tenants` list and cannot write to any organization.

## Deployment models

The same tables and modules cover three deployment shapes:

| Deployment model | Metadata applied | Claims required | Scoped tables |
|------------------|------------------|-----------------|---------------|
| **Single-tenant** | None required (`tenant-filter` optional) | `roles` and `permissions` for authorization; `tenant_id` constant or absent | None (`tenants` holds one row) |
| **Multi-tenant** | `tenant-filter: tenant_id; auto-filter: tenant_id:tenant_ids` on scoped tables; `auto-filter: tenant_id:tenant_ids` on `tenants`; `policy-actions: read` on `audit_log` | `tenant_id` (active tenant) and `tenant_ids` (membership set) | `app_users`, `organization_memberships`, `invitations`, `audit_log`, `tenants` (`roles` and `role_permissions` stay unscoped) |
| **Club-per-tenant** | Same as multi-tenant | Same as multi-tenant | Same as multi-tenant, with direct queries against `tenants` |

### Single-tenant

One organization per deployment. There is no cross-tenant data to isolate. None of the tenant metadata is required; you can keep `tenant-filter: tenant_id` if you want defense-in-depth against a misconfigured connection string, but it is not load-bearing. All tables behave as plain application tables and `tenants` holds a single row.

### Multi-tenant

Many organizations share one database; each user belongs to one or more organizations and must only see their own. Tenant-scoped tables (`app_users`, `organization_memberships`, `invitations`, and `audit_log`) carry both `tenant-filter: tenant_id` and `auto-filter: tenant_id:tenant_ids`, with `policy-actions: read` on `audit_log` so clients cannot write audit rows through generated CRUD. The engine's own audit writes (workflow `audit` steps and state-transition audit rows) still land; a custom endpoint that inserts with the caller's context needs the `create[workflow.audit]` recipe in [Workflow Mutations and Audit Trail](/BifrostQL/guides/workflow-mutations/). Global lookup tables (`roles`, `role_permissions`) carry neither filter. `tenants` is the organization row itself: it carries `auto-filter: tenant_id:tenant_ids` (filtering on its own primary key) and no `tenant-filter`.

### Club-per-tenant

A variant of multi-tenant where the organization is the primary entity users interact with, such as a club, workspace, or project. It uses the same metadata and claims as multi-tenant, except callers query `tenants` directly; its `auto-filter: tenant_id:tenant_ids` rule limits the list to the caller's clubs.

## Metadata rules

### `tenant-filter` vs `auto-filter`

| | `tenant-filter` | `auto-filter` |
|---|-----------------|---------------|
| Syntax | `tenant-filter: <column>` | `auto-filter: <column>:<claim>[,<column>:<claim>...]` |
| Claim read | `tenant_id` (override with model metadata `tenant-context-key`) | the claim named in each `column:claim` mapping |
| Filter shape | equality on the column | equality for a scalar claim, `IN` for an array claim |
| Use it for | the single active-tenant constraint that applies to every read and write | membership-based scoping (`tenant_ids`) and any other claim-to-column row filter |
| Priority | 0 (reads), 1 (writes) | 1 (reads and writes) |

Use `tenant-filter` for the hard active-tenant boundary on both reads and writes. Use `auto-filter` when a table spans all of a caller's organizations (such as `tenants` via `tenant_ids`) or when you need additional claim-driven row filters. Both scope writes as well as reads.

On a table that carries both `tenant-filter: tenant_id` and `auto-filter: tenant_id:tenant_ids`, both predicates `AND`-combine into one `WHERE` clause: `tenant-filter` pins the active tenant and `auto-filter` verifies that the active tenant is in the caller's `tenant_ids` set.

For example, given a caller with `UserContext` claims `tenant_id: 1` and `tenant_ids: [1, 2]` running this query against the SQLite seed data:

```graphql
{
  app_users {
    data {
      user_id
      email
      display_name
    }
    total
  }
}
```

BifrostQL composes both filters into one parameterized `WHERE` clause. The statement has this shape (wrapped here for reading):

```sql
SELECT "user_id","email","display_name" FROM "main"."app_users"
WHERE (("app_users"."tenant_id" = @p0) AND ("app_users"."tenant_id" IN (@p1,@p2)))
ORDER BY "user_id" asc LIMIT 100
-- @p0 = 1, @p1 = 1, @p2 = 2
```

Only tenant 1 rows come back; tenant 2 rows (`dave@globex.example`, `erin@globex.example`) are excluded:

```json
{
  "data": {
    "app_users": {
      "data": [
        { "user_id": 1, "email": "alice@acme.example", "display_name": "Alice Anderson" },
        { "user_id": 2, "email": "bob@acme.example", "display_name": "Bob Barker" },
        { "user_id": 3, "email": "carol@acme.example", "display_name": "Carol Chen" }
      ],
      "total": 3
    }
  }
}
```

Querying `tenants` with the same claims applies only `auto-filter: tenant_id:tenant_ids` (`WHERE "tenants"."tenant_id" IN (@p0,@p1)`), returning both Acme Corporation and Globex Industries.

### Marking global lookup tables

Tables shared across all tenants (`roles` and `role_permissions` in this model) are unscoped: they carry neither `tenant-filter` nor `auto-filter`. Even when a tenant context is present, no filter is injected on those tables.

### Priority ranges

Filter modules run in priority order, lowest first:

- **0–99** — security (tenant isolation): `tenant-filter` is 0, `auto-filter` is 1
- **100–199** — data filtering: e.g. soft-delete
- **200+** — application-level filters

Security filters run innermost (closest to the query), so nothing downstream can widen them.

### Admin bypass

Model-level metadata `auto-filter-bypass-role: <role>` skips the `auto-filter` module for callers holding that role. `tenant-filter` has no bypass, so tenant isolation still holds for a bypass-role caller.

## Mutation behavior for tenant-owned rows

`tenant-filter` enforces tenant isolation on the write path automatically through two built-in mutation transformers (`TenantMutationTransformer` at priority 1 and `TenantForeignKeyMutationTransformer` at priority 155), and `AuditMutationTransformer` (priority 50) stamps optional audit columns from the caller's identity. All three auto-register when their metadata keys are present.

### Inserts

On any table with `tenant-filter: tenant_id`, the generated `Insert_<table>` GraphQL input emits `tenant_id` as optional even when the database column is `NOT NULL`. On every `INSERT`, `TenantMutationTransformer` stamps `tenant_id` with the caller's coerced tenant claim and overrides any client-supplied value, so a caller cannot plant a row in another tenant.

For a caller with `tenant_id: 1`:

```graphql
mutation {
  app_users(insert: {
    email: "dana@acme.example"
    display_name: "Dana Diaz"
  })
}
```

`TenantMutationTransformer` writes `tenant_id = 1` server-side and the mutation returns the generated `user_id`:

```json
{
  "data": {
    "app_users": 6
  }
}
```

If the caller omits `tenant_id` from `UserContext` (or it is null), the insert aborts before SQL runs with `extensions.code: "ACCESS_DENIED"`.

### Updates and deletes

The same `tenant-filter: tenant_id` metadata that scopes reads also scopes updates and deletes:

- **`UPDATE`:** `TenantMutationTransformer` ANDs `tenant_id = <caller's tenant>` onto the `WHERE` clause and pins `tenant_id` in the `SET` clause to the caller's tenant, blocking cross-tenant edits and tenant reassignment.
- **`DELETE`:** `TenantMutationTransformer` ANDs `tenant_id = <caller's tenant>` onto the `WHERE` clause so a caller can only delete rows in their own tenant.

When an update or delete targets a primary key in another tenant, the statement matches zero rows, fires no write hooks or observers, and returns `0` (not the target key and not an error, unless optimistic concurrency is configured on the table, in which case a zero-row update raises `CONFLICT`). If the tenant claim is missing or null, the write fails closed with `extensions.code: "ACCESS_DENIED"`.

### Cross-tenant foreign keys

`TenantForeignKeyMutationTransformer` checks every database foreign key on an `INSERT` or `UPDATE` whose parent table declares `tenant-filter`. Inside the write's transaction, holding a lock that keeps the parent from being deleted or moved to another tenant until the write commits (PostgreSQL `FOR KEY SHARE` when the parent's tenant column is its key, else `FOR SHARE`; MySQL `FOR SHARE`; SQL Server `UPDLOCK`), and taking parents in one order (table, then key), it verifies that the referenced parent exists and belongs to the caller's tenant.

In this schema, `organization_memberships.user_id`, `invitations.invited_by_user_id`, and `audit_log.actor_user_id` reference `app_users(user_id)`. Because `app_users` carries `tenant-filter: tenant_id`, inserting or updating a row that points at another tenant's `user_id` is refused with `extensions.code: "ACCESS_DENIED"` and message `"A referenced row is not available."`—the same constant message used when the parent row does not exist. Foreign keys to unscoped parent tables (such as `roles`) and `NULL` foreign-key values are not checked.

### Audit columns

Audit columns track *who* created or updated a row and *when*, separately from tenant ownership. The `org-model.sql` DDL defines only `created_at` on `app_users`; add `created_by`, `updated_at`, and `updated_by` before applying the full audit metadata:

```sql
ALTER TABLE app_users ADD COLUMN created_by TEXT;
ALTER TABLE app_users ADD COLUMN updated_at TEXT;
ALTER TABLE app_users ADD COLUMN updated_by TEXT;
```

Then configure `user-audit-key` and column `populate` rules in `BifrostQL:Metadata`:

```json
[
  ":root { user-audit-key: user_id; }",
  "main.app_users.created_at { populate: created-on; }",
  "main.app_users.created_by { populate: created-by; }",
  "main.app_users.updated_at { populate: updated-on; }",
  "main.app_users.updated_by { populate: updated-by; }"
]
```

`AuditMutationTransformer` overwrites any client-provided value for the columns a write stamps (`created-*` on insert, `updated-*` on insert, update, and delete, `deleted-*` on delete), and an update drops any client-provided `created-*` value. Audit columns stay optional in GraphQL input types.

## Adopting the model

1. Load the schema and sample seed into your database.

   For SQLite:

   ```bash
   sqlite3 app.db < src/BifrostQL.UI/Schemas/org-model.sql
   sqlite3 app.db < src/BifrostQL.UI/Schemas/org-model-seed-sample.sql
   ```

   For PostgreSQL (self-contained DDL and seed):

   ```bash
   psql "$DATABASE_URL" -f src/BifrostQL.UI/Schemas/org-model-postgres-seed-sample.sql
   ```

2. Add the metadata rules to `appsettings.json` under `BifrostQL:Metadata` (replace `main.` with `public.` for PostgreSQL; properties inside `{ ... }` are separated by `;`):

   ```json
   {
     "BifrostQL": {
       "Metadata": [
         "main.tenants { auto-filter: tenant_id:tenant_ids; }",
         "main.app_users { tenant-filter: tenant_id; auto-filter: tenant_id:tenant_ids; }",
         "main.organization_memberships { tenant-filter: tenant_id; auto-filter: tenant_id:tenant_ids; }",
         "main.invitations { tenant-filter: tenant_id; auto-filter: tenant_id:tenant_ids; }",
         "main.audit_log { tenant-filter: tenant_id; auto-filter: tenant_id:tenant_ids; policy-actions: read; }"
       ]
     }
   }
   ```

   If `AddBifrostLocalAuth` signs users in from `app_users`, versions after NuGet `0.4.1326` serve that table only when a rule sets it visible by name: add `visibility: visible;` and the `policy-actions` you need to its line.

   Leave `roles` and `role_permissions` out of the tenant-filter rules so they remain global lookups.

   `auto-filter` scopes writes as well as reads: a caller can update or delete only the `tenants` rows in its `tenant_ids`, and cannot create one, because an insert must name a `tenant_id` inside that set. `roles` and `role_permissions` carry no filter, so any authenticated caller can still update or delete them through the generated mutations, and a member can delete its own `tenants` row, which cascades to that tenant's data. Unless clients should edit those tables, add `policy-actions: read` to each of them (or grant-gated actions; see [Row and Column Authorization Policies](/BifrostQL/guides/authorization/)).

3. Ensure your authentication path gives the identity its tenant, organizations, and roles. `IdentityContextMapper` writes them as the `tenant_id`, `tenant_ids`, and `roles` keys. Local auth reads them from the `bifrost:tenant`, `bifrost:org`, and role claims; an OIDC provider projects them through its `IOidcClaimMapper`. A raw token claim named `tenant_id` or `tenant_ids` is ignored, because those keys belong to the mapper, and a caller whose identity has no tenant is refused. To scope by a raw token claim instead, name it with `tenant-context-key` (for example `org_id`). See [Changing claim keys](/BifrostQL/guides/authentication/#changing-claim-keys).

4. Optionally add `created_by`, `updated_at`, and `updated_by` columns and the audit metadata rules shown above for mutation ownership tracking.

## Related

- [Authentication](/BifrostQL/guides/authentication/) — local auth, OIDC claim mappers, `IdentityContextMapper`, and `AddBifrostGrantResolver`
- [Module System](/BifrostQL/guides/modules/) — full `tenant-filter`, `auto-filter`, foreign-key guard, and [audit columns](/BifrostQL/guides/modules/#audit-columns) reference
- [Row and Column Authorization Policies](/BifrostQL/guides/authorization/) — `policy-actions` and grant-based access control
- [Workflow Mutations and Audit Trail](/BifrostQL/guides/workflow-mutations/) — writing and querying `audit_log` entries for multi-step workflows
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/) — complete list of valid model, table, and column metadata keys and [rule syntax](/BifrostQL/reference/configuration/#metadata-rule-syntax)
