---
title: "Multi-Tenant Organization Data Model"
description: "Isolate multi-tenant tables in BifrostQL with metadata rules, tenant claims, server-set writes, and the shipped organization schema."
---

Suppose two shops share one SQL database and must never read or change each other's rows. BifrostQL enforces those boundaries from your sign-in claims and metadata rules in `appsettings.json`, with no custom resolver code. If you only need role- or grant-based row rules without tenant isolation, see [Row and Column Authorization Policies](/BifrostQL/guides/authorization/).

In the PostgreSQL walkthrough below, Alice works in shop 1 (and belongs to both shops 1 and 2), while Dave works only in shop 2. You can try the rules in [Isolate two shops in one database](#isolate-two-shops-in-one-database), or jump straight to [Adopting the shipped organization schema](#adopting-the-shipped-organization-schema) for the ready-made seven-table layout. Both paths require a configured BifrostQL host and sign-in claims, and either schema works on its own.

## Isolate two shops in one database

Start with a PostgreSQL host wired as in the [Quickstart](/BifrostQL/getting-started/), using your connection string under `ConnectionStrings:bifrost` and JWT bearer authentication enabled ([Authentication](/BifrostQL/guides/authentication/)). Create four tables: `shops` holds every shop, `customers` and `orders` belong to one shop, and `products` is shared across shops.

```sql
CREATE TABLE shops (id bigint PRIMARY KEY, name text NOT NULL);
CREATE TABLE customers (id serial PRIMARY KEY, shop_id bigint NOT NULL REFERENCES shops, name text NOT NULL, email text NOT NULL);
CREATE TABLE products (id serial PRIMARY KEY, name text NOT NULL, price numeric(10,2) NOT NULL);
CREATE TABLE orders (id serial PRIMARY KEY, shop_id bigint NOT NULL REFERENCES shops, customer_id int NOT NULL REFERENCES customers,
  status text NOT NULL, created_by text, created_at timestamp, updated_by text, updated_at timestamp);

INSERT INTO shops VALUES (1, 'North Trail Outfitters'), (2, 'South Bay Camping');
INSERT INTO customers (shop_id, name, email) VALUES (1, 'Ada Park', 'ada@example.com'), (2, 'Ben Ortiz', 'ben@example.com'), (1, 'Chloe Webb', 'chloe@example.com');
INSERT INTO orders (shop_id, customer_id, status) VALUES (1, 1, 'open'), (2, 2, 'shipped'), (1, 3, 'shipped'), (1, 1, 'open'), (2, 2, 'open');
```

Next, add metadata rules (configuration lines that attach behavior to tables and columns) under `BifrostQL:Metadata` in `appsettings.json`. Separate properties inside `{ ... }` with `;`:

```json
{
  "BifrostQL": {
    "Metadata": [
      ":root { user-audit-key: user_id; auto-filter-bypass-role: support; }",
      "public.shops { auto-filter: id:tenant_ids; policy-actions: read; }",
      "public.customers { tenant-filter: shop_id; }",
      "public.orders { tenant-filter: shop_id; auto-filter: shop_id:tenant_ids; }",
      "public.products { policy-actions: read; }",
      "public.orders.created_by { populate: created-by; }",
      "public.orders.created_at { populate: created-on; }",
      "public.orders.updated_by { populate: updated-by; }",
      "public.orders.updated_at { populate: updated-on; }"
    ]
  }
}
```

- **`customers` and `orders` (tenant-owned):** `tenant-filter: shop_id` pins reads and writes to the caller's active `tenant_id`. Adding `auto-filter: shop_id:tenant_ids` on `orders` also checks that `shop_id` appears in the caller's `tenant_ids` membership list. Because `customers` uses only `tenant-filter` in this example, a caller whose active `tenant_id` isn't one of their memberships still reads that shop's customers.
- **`shops` (membership list):** `shops` holds every shop in the database, and `auto-filter: id:tenant_ids` narrows reads to the shops the caller belongs to. `policy-actions: read` restricts the table to read queries and blocks generated insert, update, and delete mutations so members can't rename or delete a shop.
- **`products` (shared catalog):** Leaving out tenant filters keeps catalog rows readable by every shop, and `policy-actions: read` stops clients from modifying them.
- **Audit columns:** `:root { user-audit-key: user_id; }` names the claim that fills `created_by` and `updated_by`, while `created-on` and `updated-on` stamp timestamps.
- **Bypass role:** `auto-filter-bypass-role: support` lets callers in the `support` role skip `auto-filter` while still enforcing `tenant-filter`. On tables with only `auto-filter` (like `shops`), that opens every row to the `support` role.

BifrostQL always registers its built-in filter and mutation modules, so you don't need to register them in `Program.cs`. Each module runs automatically on any table whose metadata names it.

### Sign in as Alice and Dave

BifrostQL reads tenant and membership values from the caller's user context, a per-request dictionary populated from your sign-in claims. Using the bearer token setup in [Authentication](/BifrostQL/guides/authentication/) with no custom claim mapper, issue tokens for Alice and Dave carrying these claims (plus the `iss`, `aud`, and `exp` claims your host expects):

Alice (active in shop 1, member of shops 1 and 2):

```json
{ "sub": "alice", "bifrost:tenant": "1", "bifrost:org": ["1", "2"] }
```

Dave (active in shop 2, member of shop 2 only):

```json
{ "sub": "dave", "bifrost:tenant": "2", "bifrost:org": ["2"] }
```

BifrostQL maps `sub` to `user_id` (and `id`), `bifrost:tenant` to `tenant_id`, and `bifrost:org` to `tenant_ids`. If you use local login, OIDC, or custom JWT claim names instead, see [Supplying claims from SQL or custom token keys](#supplying-claims-from-sql-or-custom-token-keys).

### Run scoped reads

BifrostQL returns PostgreSQL `BIGINT` columns like `shop_id` as JSON strings (`"1"`), while `serial` columns like `orders.id` return as numbers (`1`, `6`). On SQLite, integer IDs return as numbers.

Run this `orders` query as Alice and then as Dave:

```graphql
{
  orders(sort: [id_asc]) {
    data {
      id
      shop_id
      status
      customers {
        name
      }
    }
    total
  }
}
```

Alice gets only shop 1's three orders:

```json
{
  "data": {
    "orders": {
      "data": [
        { "id": 1, "shop_id": "1", "status": "open", "customers": { "name": "Ada Park" } },
        { "id": 3, "shop_id": "1", "status": "shipped", "customers": { "name": "Chloe Webb" } },
        { "id": 4, "shop_id": "1", "status": "open", "customers": { "name": "Ada Park" } }
      ],
      "total": 3
    }
  }
}
```

Dave gets only shop 2's two orders:

```json
{
  "data": {
    "orders": {
      "data": [
        { "id": 2, "shop_id": "2", "status": "shipped", "customers": { "name": "Ben Ortiz" } },
        { "id": 5, "shop_id": "2", "status": "open", "customers": { "name": "Ben Ortiz" } }
      ],
      "total": 2
    }
  }
}
```

If Alice asks for order 2 by ID, BifrostQL returns `{"data":{"orders":{"data":[],"total":0}}}` without revealing whether the row exists. Now query `shops` as Alice:

```graphql
{
  shops(sort: [id_asc]) {
    data {
      id
      name
    }
  }
}
```

Because `shops` uses only `auto-filter: id:tenant_ids` and Alice belongs to both shops, both `North Trail Outfitters` and `South Bay Camping` come back.

### Run server-set writes

Run an insert as Alice that omits `shop_id` and tries to spoof `created_by`:

```graphql
mutation {
  orders(insert: { customer_id: 1, status: "open", created_by: "someone else" })
}
```

Notice that `orders.shop_id` is omitted even though SQL declares it `NOT NULL`, while `customer_id` and `status` remain required. The mutation returns `6`, the new row's key. Passing another shop's ID is overwritten the same way:

```graphql
mutation {
  orders(insert: { shop_id: 2, customer_id: 1, status: "open" })
}
```

That returns `7`. Query `orders` back (selecting `id`, `shop_id`, `created_by`, and `created_at`) or check the rows in PostgreSQL: both rows have `shop_id = 1`, `created_by = "alice"`, and a stamped `created_at`.

Inserting an order for `customer_id: 2` (shop 2) or `customer_id: 999` (nonexistent) fails with `extensions.code: "ACCESS_DENIED"` and `"A referenced row is not available."`. Updating or deleting order 2 (shop 2) returns `0` and leaves the row untouched.

### If a read or write fails or comes back empty

- **Missing, null, or unconvertible claim:** BifrostQL stops the request before SQL runs with `extensions.code: "ACCESS_DENIED"` on both reads and writes. See [Errors](#errors) for the error codes and the `tenant-filter` messages.
- **Empty `tenant_ids` list:** A bearer token without `bifrost:org` (and local login) gives an empty `tenant_ids` list. An empty list isn't an error: `auto-filter` matches nothing, so queries on tables with `auto-filter` (`orders`, `shops`) return `total: 0`. (A missing or null `auto-filter` claim key gives `ACCESS_DENIED` instead.) If your sign-in path doesn't supply organizations, see [Supplying claims from SQL or custom token keys](#supplying-claims-from-sql-or-custom-token-keys).
- **`tenant_id` outside `tenant_ids`:** This isn't an error either. With `tenant_id: 1` and `tenant_ids: [2]`, `orders` (both filters) returns zero rows, `shops` (`auto-filter` only) returns shop 2, and `customers` (`tenant-filter` only) returns shop 1's customers.

## How tenant filters combine, convert, and bypass

| Aspect | `tenant-filter` | `auto-filter` |
|---|---|---|
| Syntax | `tenant-filter: <column>` | `auto-filter: <column>:<claim>[,<column>:<claim>...]` |
| Claim read | `tenant_id` (override via `tenant-context-key`) | Claim named in each `column:claim` pair |
| Predicate | `=` on the column | `=` for a scalar, `IN` for an array |
| Purpose | Pins one active tenant on reads and writes | Scopes by membership lists (`tenant_ids`) or other claim mappings |
| Bypass | None | Callers holding `auto-filter-bypass-role` |

When a table declares both `tenant-filter` and `auto-filter`, BifrostQL combines them with `AND` in one parameterized `WHERE` clause. On `orders`, that checks the active `tenant_id` and verifies that it appears in `tenant_ids`.

BifrostQL converts scalar and array claim values to the target column's database type for filters, policy row scopes, and insert pins, so `"42"` binds as `bigint` on a `bigint` column.

Tables with neither filter (like `products`) stay unscoped even when tenant claims exist. Add `policy-actions: read` or grant-gated policies unless clients should edit them.

With `auto-filter-bypass-role: support` from the walkthrough above, suppose a caller signs in with `tenant_id: 1`, an empty `tenant_ids` list, and the `support` role:

- Querying `shops` returns both shops because `auto-filter` is skipped. A caller with an empty `tenant_ids` list and no `support` role gets an empty `shops` list.
- Querying `orders` still returns only shop 1's orders because `tenant-filter` still applies.
- Signing in as `support` without `tenant_id` still fails on `orders` with `ACCESS_DENIED`.

## Mutation behavior for tenant-owned rows

### Inserts

On any `tenant-filter` table, `Insert_<table>` makes the tenant column optional. Every `INSERT` fills that column with the caller's converted tenant claim and overwrites any client-supplied value, stopping callers from planting rows in another tenant.

### Updates and deletes

On `UPDATE`, `tenant-filter` adds the caller's tenant to `WHERE` with `AND` and forces the tenant column in `SET` to the caller's tenant, blocking cross-tenant edits and reassignment. On `DELETE`, it adds the caller's tenant to `WHERE` with `AND` so callers can delete only rows in their own tenant.

When an update or delete targets a key in another tenant, it matches zero rows, fires no write hooks or observers, and returns `0`. On PostgreSQL `BIGINT` key tables, BifrostQL returns `"0"` because the mutation field uses the key's type. A zero-row update raises `CONFLICT` only when optimistic concurrency is enabled on the table.

### Writes on `auto-filter`-only tables

When a table carries only `auto-filter` (like `shops` without `policy-actions: read`), `auto-filter` restricts writes too. Callers can update or delete only IDs in their `tenant_ids` list, and they can't insert a row whose ID lies outside that list. An empty `tenant_ids` list blocks every write on the table unless the caller holds `auto-filter-bypass-role`.

### Cross-tenant foreign keys

On every `INSERT` and `UPDATE`, BifrostQL checks each foreign key whose parent table declares `tenant-filter`. Inside the write's transaction, it verifies that the referenced parent row exists and belongs to the caller's tenant. A reference to another tenant's row and a reference to a missing row fail with the same `ACCESS_DENIED` error (see [Errors](#errors)), so callers can't probe other tenants' IDs. Unscoped parents (`products`), `auto-filter`-only parents (`shops`), and `NULL` foreign keys aren't checked.

<details>
<summary>Parent row lock modes by database</summary>

Inside the write's transaction, BifrostQL locks referenced parent rows in table-then-key order so a parent can't be deleted or moved to another tenant before commit:

- **PostgreSQL:** PostgreSQL uses `FOR KEY SHARE` when the parent's tenant column is its key, and `FOR SHARE` otherwise.
- **MySQL:** MySQL uses `FOR SHARE`.
- **SQL Server:** SQL Server uses `UPDLOCK`.
- **SQLite:** SQLite checks the parent row without a row lock.

</details>

### Audit columns

Add audit columns to your SQL table before applying audit metadata rules. `user-audit-key` has no default, so a model with any `created-by`, `updated-by`, `deleted-by`, or `soft-delete-by` column won't load unless `:root { user-audit-key: ...; }` is set. The usual value is `user_id`, and `id` holds the same value.

Audit columns stay optional in GraphQL inputs. BifrostQL fills `created-*` on insert, `updated-*` on insert, update, and delete, and `deleted-*` on delete, overwriting client values and dropping client `created-*` values on update. See [Audit columns](/BifrostQL/guides/modules/#audit-columns) for every `populate` mode.

## Adopting the shipped organization schema

BifrostQL includes ready-made SQLite and PostgreSQL scripts for a seven-table organization schema in the GitHub repository under [`src/BifrostQL.UI/Schemas`](https://github.com/standardbeagle/BifrostQL/tree/main/src/BifrostQL.UI/Schemas) (they aren't bundled in the NuGet package):

- **`org-model.sql`:** This SQLite script creates all seven tables.
- **`org-model-seed-sample.sql`:** This SQLite seed loads sample rows for `Acme Corporation` and `Globex Industries` after `org-model.sql`.
- **`org-model-postgres-seed-sample.sql`:** This PostgreSQL script creates all seven tables and loads the same sample rows.

| Table | Key | Columns | Scope |
|---|---|---|---|
| `tenants` | `tenant_id` | `name`, `slug`, `plan`, `is_active`, `created_at` | `auto-filter`, `policy-actions: read` |
| `roles` | `role_id` | `name`, `description`, `is_system` | Unscoped, `policy-actions: read` |
| `role_permissions` | `role_permission_id` | `role_id` (FK `roles`), `permission` | Unscoped, `policy-actions: read` |
| `app_users` | `user_id` | `tenant_id` (FK `tenants`), `email`, `display_name`, `is_active`, `created_at` | `tenant-filter`, `auto-filter` |
| `organization_memberships` | `membership_id` | `tenant_id` (FK `tenants`), `user_id` (FK `app_users`), `role_id` (FK `roles`), `status`, `joined_at` | `tenant-filter`, `auto-filter` |
| `invitations` | `invitation_id` | `tenant_id` (FK `tenants`), `email`, `role_id` (FK `roles`), `invited_by_user_id` (FK `app_users`), `status`, `created_at`, `expires_at` | `tenant-filter`, `auto-filter` |
| `audit_log` | `audit_id` | `tenant_id` (FK `tenants`), `actor_user_id` (FK `app_users`), `action`, `entity_type`, `entity_id`, `summary`, `created_at` | `tenant-filter`, `auto-filter`, `policy-actions: read` |

### 1. Load the schema and seed data

For PostgreSQL:

```bash
psql "$DATABASE_URL" -f src/BifrostQL.UI/Schemas/org-model-postgres-seed-sample.sql
```

The PostgreSQL seed inserts `app_users` IDs 1 through 5 explicitly, so advance the `app_users` sequence right after loading. Without this step, the first `app_users` insert fails with `CONFLICT` (`"A record with this User ID already exists."`):

```sql
SELECT setval(pg_get_serial_sequence('app_users','user_id'), (SELECT max(user_id) FROM app_users));
```

For SQLite:

```bash
sqlite3 app.db < src/BifrostQL.UI/Schemas/org-model.sql
sqlite3 app.db < src/BifrostQL.UI/Schemas/org-model-seed-sample.sql
```

### 2. Add the metadata rules

The rules below isolate tenants, so any caller can still write `app_users`, `organization_memberships`, and `invitations` inside their own tenant. Add `policy-actions` rules from [Row and Column Authorization Policies](/BifrostQL/guides/authorization/) to restrict who inside a tenant may change users, memberships, or invitations.

The rules in this section use PostgreSQL's `public.` schema prefix; replace `public.` with `main.` on SQLite. Add them under `BifrostQL:Metadata` in `appsettings.json`:

```json
{
  "BifrostQL": {
    "Metadata": [
      "public.tenants { auto-filter: tenant_id:tenant_ids; policy-actions: read; }",
      "public.roles { policy-actions: read; }",
      "public.role_permissions { policy-actions: read; }",
      "public.app_users { tenant-filter: tenant_id; auto-filter: tenant_id:tenant_ids; }",
      "public.organization_memberships { tenant-filter: tenant_id; auto-filter: tenant_id:tenant_ids; }",
      "public.invitations { tenant-filter: tenant_id; auto-filter: tenant_id:tenant_ids; }",
      "public.audit_log { tenant-filter: tenant_id; auto-filter: tenant_id:tenant_ids; policy-actions: read; }"
    ]
  }
}
```

- **Cascade protection on `tenants`:** The shipped schema declares cascading foreign keys from child tables to `tenants`, so `policy-actions: read` stops members from updating or deleting their own tenant row and wiping its data.
- **Protecting `audit_log`:** `policy-actions: read` blocks client writes with `"Access denied by authorization policy."`, while BifrostQL's internal audit writes from [Workflow Mutations and Audit Trail](/BifrostQL/guides/workflow-mutations/) still succeed. A custom endpoint that inserts with the caller's context needs the `create[workflow.audit]` recipe on that page. Keep the rule without a wildcard: in versions after NuGet `0.4.1326`, an `audit_log` beside a state machine opens only to a rule that names it.
- **Foreign-key guards:** Foreign keys to `app_users(user_id)` (`organization_memberships.user_id`, `invitations.invited_by_user_id`, and `audit_log.actor_user_id`) are tenant-checked through `app_users`. `invitations.role_id` targets unscoped `roles` and isn't checked.
- **Adapting `app_users` for local auth:** The shipped `app_users` table keys on `user_id` and lacks `password_hash` and `roles` columns. To sign users in from `app_users` with `AddBifrostLocalAuth`, add both columns and set `IdColumn = "user_id"` on `LocalAuthOptions`. In versions after NuGet `0.4.1326`, BifrostQL serves that table only when a rule sets it visible by name (without a wildcard): add `visibility: visible;` and the `policy-actions` you need to its line. Without a rule naming `app_users`, BifrostQL logs a startup warning; add `public.app_users { visibility: hidden; }` to keep it closed and silence the warning (signing in and password changes keep working). When `app_users` is opened with `visibility: visible;`, its `PasswordHashColumn` is never served, and its `RolesColumn` is writable only by callers named in a `write-requires` rule on that column or by `policy-admin-role`. A computed column over the hash, `search` on it, or `deferrable` on the table fails model load. If `app_users` stays closed, verify step 3 against `organization_memberships` instead.

### 3. Verify reads and writes

Signed in as Alice (`tenant_id: 1`, `tenant_ids: [1, 2]`), querying `app_users` returns only Acme's three users (`alice@acme.example`, `bob@acme.example`, `carol@acme.example`, `total: 3`), excluding Globex's (`dave@globex.example`, `erin@globex.example`). Querying `tenants` returns both organizations, and any signed-in caller can read `roles`.

Insert a user as Alice:

```graphql
mutation {
  app_users(insert: {
    email: "dana@acme.example"
    display_name: "Dana Diaz"
  })
}
```

This stores `tenant_id = 1` and returns `"6"` on PostgreSQL (`6` on SQLite). Passing `tenant_id: 2` still stores the row in tenant 1, and updating an existing tenant 1 user to `tenant_id: 2` keeps tenant 1.

### 4. Optionally add audit columns

Both shipped schemas define only `created_at` on `app_users`, so add the other three columns for your database first.

For PostgreSQL (`TIMESTAMP` also works if you don't use time-zoned timestamps):

```sql
ALTER TABLE app_users ADD COLUMN created_by TEXT;
ALTER TABLE app_users ADD COLUMN updated_at TIMESTAMPTZ;
ALTER TABLE app_users ADD COLUMN updated_by TEXT;
```

For SQLite:

```sql
ALTER TABLE app_users ADD COLUMN created_by TEXT;
ALTER TABLE app_users ADD COLUMN updated_at TEXT;
ALTER TABLE app_users ADD COLUMN updated_by TEXT;
```

Then add these rules to your `BifrostQL:Metadata` array. Two `:root` rules merge automatically, or you can combine all `:root` settings on one line (such as `:root { user-audit-key: user_id; auto-filter-bypass-role: support; }`):

```json
[
  ":root { user-audit-key: user_id; }",
  "public.app_users.created_at { populate: created-on; }",
  "public.app_users.created_by { populate: created-by; }",
  "public.app_users.updated_at { populate: updated-on; }",
  "public.app_users.updated_by { populate: updated-by; }"
]
```

## Supplying claims from SQL or custom token keys

Each sign-in path populates different keys in the caller's user context by default:

| Sign-in path | Default claims populated |
|---|---|
| Local login | Fills `tenant_id` and `roles`, leaving `tenant_ids` empty |
| Microsoft 365 OIDC | Maps `tid` as tenant and `groups` as organizations via `IOidcClaimMapper` |
| Google OIDC | Supplies neither tenant nor groups by default |
| Bearer JWT (no mapper) | Reads only `sub` (as `user_id` and `id`), `bifrost:tenant`, `bifrost:org`, and role claims |

- **Local login and `auto-filter`:** Because an empty `tenant_ids` list matches no rows, tables carrying `auto-filter: tenant_id:tenant_ids` return zero rows under local login. Removing `auto-filter` on tables that also have `tenant-filter` (like `organization_memberships` or `orders`, or `app_users` when opened with `visibility: visible;`) keeps them pinned to one tenant, though it drops the membership check. On `tenants` (and `shops`), `auto-filter` is the only row limit, so don't remove it there: supply `tenant_ids` from a `user-context-function`, or close the table.
- **Custom JWT claim keys:** Raw token claims named `tenant_id` or `tenant_ids` are ignored by bearer authentication without a mapper, so requests fail with the missing-claim `ACCESS_DENIED` error. To read a raw claim like `org_id` instead, set `:root { tenant-context-key: org_id; }`. Two different `org_id` values are refused, while the same value twice counts as one, and BifrostQL doesn't fall back to `tenant_id` when `org_id` is absent. See [Changing claim keys](/BifrostQL/guides/authentication/#changing-claim-keys).
- **Roles and permissions:** BifrostQL doesn't query `roles` or `role_permissions` on its own, and no shipped sign-in path fills `permissions`. To load claims from SQL, set `:root { user-context-function: public.sign_in_context; }`, whose single returned row supplies `tenant_id`, `tenant_ids`, and any other key while unioning `roles` and `permissions` into the caller's context ([Loading the user context from a SQL function](/BifrostQL/guides/authentication/#loading-the-user-context-from-a-sql-function-user-context-function)). In host code, register `AddBifrostGrantResolver` to union per-request permissions ([Authentication](/BifrostQL/guides/authentication/)).
- **OIDC providers:** Map Microsoft 365's `tid` and `groups` claims, or directory claims from Google OIDC, through an `IOidcClaimMapper` or a `user-context-function`.

## Deployment models

| Model | Metadata | Claims | Scoped tables |
|---|---|---|---|
| **Single-tenant** | No tenant metadata is required, though `tenant-filter` is optional | Callers pass `roles` and `permissions`, while `tenant_id` is constant or absent | No tables are tenant-scoped, and `tenants` holds one row |
| **Multi-tenant** | Add `tenant-filter` and `auto-filter` on tenant tables, `auto-filter` and `policy-actions: read` on `tenants`, and `policy-actions: read` on `audit_log`, `roles`, and `role_permissions` | Callers supply `tenant_id` and `tenant_ids` | Tenant tables and `tenants` are scoped, while `roles` and `role_permissions` stay unscoped |

A **club-per-tenant** deployment (where each tenant represents a club, workspace, or project) uses the multi-tenant rules and claims directly, and callers query `tenants` to browse their own memberships.

## Reference

### Canonical user context claims

See [Metadata Key Reference](/BifrostQL/reference/metadata-keys/) for every valid metadata key.

| Key | Carries | Used by |
|---|---|---|
| `tenant_id` | Caller's active tenant (omitted when null) | `tenant-filter` |
| `tenant_ids` | Caller's organization memberships | `auto-filter` |
| `user_id`, `id` | Both keys carry the signed-in user's subject ID | Custom modules, host code, `user-audit-key` |
| `roles` | Caller's roles | `auto-filter-bypass-role`, policy engine |
| `permissions` | Grants from `user-context-function` or `AddBifrostGrantResolver` | Policy engine, custom modules |

<details>
<summary>Module execution priorities</summary>

Modules run from lowest priority number to highest so security filters wrap the query before data and application filters run:

| Band | Range | Modules |
|---|---|---|
| Security | 0 to 99 | `tenant-filter` (0 reads, 1 writes), `auto-filter` (1 reads and writes), audit population (50 writes) |
| Data | 100 to 199 | Soft-delete and data filters, foreign-key check (155 writes) |
| Application | 200+ | Custom application filters |

</details>

### Errors

| Condition | Code | Message or result |
|---|---|---|
| Missing `tenant-filter` claim | `ACCESS_DENIED` | `"Tenant context required but not found. Expected '<key>' in user context for table '<schema>.<table>'."` |
| Null `tenant-filter` claim | `ACCESS_DENIED` | `"Tenant ID cannot be null for table '<schema>.<table>'."` |
| Claim value can't convert to column type | `ACCESS_DENIED` | `"Tenant context value is invalid for the target column."` |
| Missing or null `auto-filter` claim | `ACCESS_DENIED` | Request fails closed before SQL runs |
| Foreign key targets another tenant or missing row | `ACCESS_DENIED` | `"A referenced row is not available."` |
| Zero-row update with optimistic concurrency enabled | `CONFLICT` | Update fails instead of returning `0` |

Client writes to a table with `policy-actions: read` are refused with `"Access denied by authorization policy."`.

## Related

- [Authentication](/BifrostQL/guides/authentication/): Configure local auth, OIDC mappers, `user-context-function`, and `AddBifrostGrantResolver`.
- [Module System](/BifrostQL/guides/modules/): Full reference for `tenant-filter`, `auto-filter`, foreign-key guards, and [audit columns](/BifrostQL/guides/modules/#audit-columns).
- [Row and Column Authorization Policies](/BifrostQL/guides/authorization/): Add `policy-actions` and grant-based rules to tables and columns.
- [Workflow Mutations and Audit Trail](/BifrostQL/guides/workflow-mutations/): Write and query `audit_log` rows in multi-step workflows.
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/): All valid metadata keys and the [rule syntax](/BifrostQL/reference/configuration/#metadata-rule-syntax).
