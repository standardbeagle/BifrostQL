---
title: "BifrostQL Modules: Tenancy, Soft Delete & Audit Columns"
description: "Configure BifrostQL metadata modules for tenant isolation, cross-tenant FK guards, auto-filter claims, soft delete, audit columns, and query observers."
---

Metadata rules turn on tenant isolation, claim-based filters, soft delete, and audit columns without custom code.

Need to plug in your *own* logic — a custom filter, a mutation veto, an async validator, a computed column? See [Extending BifrostQL (Hooks & Providers)](/BifrostQL/guides/extensibility/) for the programming surface.

## Extension points

| Extension | Interface | Purpose | Behavior |
|-----------|-----------|---------|----------|
| **Filter Transformer** | `IFilterTransformer` | Inject WHERE clauses (plus `IColumnReadGuard` / `IColumnFilterGuard` column checks) | Applied to every SELECT. Throws to abort queries. |
| **Mutation Transformer** | `IMutationTransformer` | Transform mutation operations | Can change operation type (e.g., DELETE → UPDATE), rewrite data, add filters, or return errors. Runs `TransformAsync`. |
| **Before-Commit Hook** | `IBeforeCommitMutationHook` | Veto a mutation inside the transaction before the write ([Mutation Hooks](/BifrostQL/guides/mutation-hooks/)) | Returns errors (or throws) to roll back before commit. |
| **In-Transaction Hook** | `IInTransactionMutationHook` | Act inside the transaction immediately after the write, seeing generated insert IDs ([Mutation Hooks](/BifrostQL/guides/mutation-hooks/)) | Throwing rolls the write back. |
| **In-Transaction Set Hook** | `IInTransactionSetMutationHook` | Set-aware after-write in-transaction hook receiving every row changed by a write at once ([Mutation Hooks](/BifrostQL/guides/mutation-hooks/)) | Throwing rolls the write back. |
| **Mutation Observer** | `IMutationObserver` | Post-commit side effects on writes ([Mutation Hooks](/BifrostQL/guides/mutation-hooks/)) | Exceptions are swallowed; does not abort writes. |
| **Query Observer** | `IQueryObserver` | Side effects at query lifecycle phases | Exceptions are logged and do not abort queries. |
| **Server Validator** | `IServerValidationProvider` | Async per-mutation validation ([Extending BifrostQL](/BifrostQL/guides/extensibility/#async-server-validation)) | Returns error messages; any error aborts the mutation. |
| **Computed Column** | `IComputedColumnProvider` | Provider-backed virtual fields ([Computed Columns & Validation](/BifrostQL/concepts/computed-columns-and-validation/)) | Computed after the row is read. |

The built-in transformers **auto-register from metadata** — declaring the metadata key is enough; you do not wire them up in code. Auto-registered transformers cover tenant isolation (`TenantFilterTransformer`, `TenantMutationTransformer`, `TenantForeignKeyMutationTransformer`), claim auto-filters (`AutoFilterTransformer`), soft delete (`SoftDeleteFilterTransformer`, `SoftDeleteMutationTransformer`), audit columns (`AuditMutationTransformer`), [authorization policies](/BifrostQL/guides/authorization/) (`PolicyFilterTransformer`, `PolicyMutationTransformer`), [field encryption](/BifrostQL/concepts/field-encryption/) (`EncryptOnWriteMutationTransformer`, `EncryptedColumnReadGuard`, `BlindIndexColumnGuard`), [state machines](/BifrostQL/guides/state-machines/) (`StateMachineMutationTransformer`), [optimistic concurrency](/BifrostQL/reference/metadata-keys/#concurrency) (`ConcurrencyMutationTransformer`), lookup enums (`EnumValueMutationTransformer`), and server validation (`ExtendedServerValidationTransformer`). See [Extending BifrostQL](/BifrostQL/guides/extensibility/) to register your own.

## Priority bands

Filter and mutation transformers run in ascending `Priority` order (lower number runs first). On reads, lower-priority filters are applied innermost; on mutations, earlier transformers see the original operation type before a later transformer rewrites it (for example, `AuditMutationTransformer` at `50` sees `Delete` before `SoftDeleteMutationTransformer` at `100` rewrites it to `Update`).

| Band | Range | Built-in filter transformers | Built-in mutation transformers | Request-profile toggleable |
|------|-------|------------------------------|--------------------------------|----------------------------|
| **Security** | `0–99` | `TenantFilterTransformer` (`0`), `PolicyFilterTransformer` (`1`), `AutoFilterTransformer` (`1`), `EncryptedColumnReadGuard` (`40`), `BlindIndexColumnGuard` (`40`) | `PolicyMutationTransformer` (`0`), `TenantMutationTransformer` (`1`), `StateMachineMutationTransformer` (`2`), `EncryptOnWriteMutationTransformer` (`40`), `AuditMutationTransformer` (`50`), `ConcurrencyMutationTransformer` (`60`) | No (always active) |
| **Data filtering / integrity** | `100–199` | `SoftDeleteFilterTransformer` (`100`) | `SoftDeleteMutationTransformer` (`100`), `EnumValueMutationTransformer` (`150`), `TenantForeignKeyMutationTransformer` (`155`), `ExtendedServerValidationTransformer` (`199`) | No (always active) |
| **Application** | `200+` | Custom filters | Custom mutation transformers | Yes ([Request Profiles](/BifrostQL/guides/profiles/)) |

`ModulePriorityFloorGuard` reserves priorities `0–99` (`BifrostProfile.SecurityBandFloor = 100`) for built-in security transformers. A consumer-supplied filter or mutation transformer with a priority below `100` throws `InvalidOperationException` the first time the host composes its transformers, unless it explicitly implements `IAllowSecurityBandPriority`.

## Tenant isolation

The tenant filter transformer injects a WHERE clause on every query to a configured table, using the authenticated user's tenant ID.

| Key | Scope | Value syntax | Default | Failure on invalid value |
|-----|-------|--------------|---------|--------------------------|
| [`tenant-filter`](/BifrostQL/reference/metadata-keys/#security) | table (`schema.table`) | Database column name | none (off) | Model load fails if the column does not exist on the table |
| [`tenant-context-key`](/BifrostQL/reference/metadata-keys/#security) | model (`:root`) | Non-empty user-context key name | `tenant_id` | Request fails with `BifrostExecutionError` if set to an empty or non-string value |

```json
{
  "BifrostQL": {
    "Metadata": [
      "dbo.orders { tenant-filter: tenant_id; }",
      "dbo.products { tenant-filter: tenant_id; }",
      "dbo.invoices { tenant-filter: tenant_id; }"
    ]
  }
}
```

Or apply to all tables that have a `tenant_id` column:

```text
"dbo.*|has(tenant_id) { tenant-filter: tenant_id; }"
```

1. BifrostQL reads `tenant_id` from the user context, where `IdentityContextMapper` writes the identity's `TenantId` (the local-auth `bifrost:tenant` claim, or the tenant an OIDC claim mapper projects). A raw `tenant_id` claim on the token is not read
2. Every query to a tenant-filtered table gets a parameterized equality predicate appended, for example:

```sql
SELECT [order_id],[total]
FROM [dbo].[orders]
WHERE [orders].[tenant_id] = @p0
ORDER BY [order_id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY
```

3. If the tenant ID is missing, null, or multi-valued in the user context, the query or mutation fails closed with `extensions.code: "ACCESS_DENIED"`:

```json
{
  "errors": [
    {
      "message": "Tenant context required but not found. Expected 'tenant_id' in user context for table 'dbo.orders'.",
      "extensions": { "code": "ACCESS_DENIED" }
    }
  ]
}
```

A null value returns `"Tenant ID cannot be null for table 'dbo.orders'."`, and a claim with more than one value, or one that cannot be converted to the tenant column's type, returns `"Tenant context value is invalid for the target column."` — both with `ACCESS_DENIED`.

There is no opt-out per query. The filter is applied at the SQL level before execution.

### Writes and foreign keys

Writes are scoped too. An insert pins the tenant column to the caller's tenant, and an update or delete only reaches the caller's rows.

A write also cannot point a foreign key at another tenant's row. When an insert or update — single-row, upsert, batch, `updateWhere`, or a nested `sync`/save tree — sets a database foreign key whose **parent** table declares `tenant-filter`, BifrostQL checks inside the write's transaction that the parent row exists and belongs to the caller's tenant. It locks that parent row until commit, so its tenant cannot change underneath the write. A parent inserted earlier in the same tree passes.

- A `NULL` foreign key references nothing and is not checked.
- A parent table without `tenant-filter` (shared lookup data such as countries) is not checked for a tenant. To also require that a parent is live, declare [`fk-requires`](/BifrostQL/guides/authorization/#require-a-live-parent-row) on the foreign key's column.
- A composite foreign key is checked on all of its columns together. An update that sets only some of its columns (only `task_id` of `(project_id, task_id)`) is checked on the reference it produces: BifrostQL reads the row's stored values for the other columns, locked inside the write's transaction, and checks the merged key. If a stored column is `NULL`, the row references nothing and the update passes. If the row is not the caller's (missing, or another tenant's), the check is skipped and the update answers as it does for any missing row. An update with no full primary key, such as `updateWhere`, cannot name one stored row, so it must send every column of the composite key.
- An insert that leaves a foreign-key column out is refused when that column has a database default (or is computed), because the database would then write a reference the check cannot see. Send the value explicitly. An insert that leaves out a column with no default stores `NULL`, so it references nothing and passes.
- Name-based and polymorphic relationships are conventions, not constraints, and are not checked.
- There is no admin bypass, matching the rest of tenant isolation. A missing tenant claim fails closed.

A refused write fails with `ACCESS_DENIED` and one constant message, whether the parent does not exist or belongs to another tenant, so the answer cannot be used to discover other tenants' keys:

```text
A referenced row is not available.
```

Tables with such a foreign key always use the per-row batch path; the bulk set-based fast path cannot run the check.

:::caution[Behaviour change]
Before this check, the database's own foreign-key constraint (which knows nothing of tenants) was the only guard, so cross-tenant references were accepted. Existing rows are not re-validated, but a write that sets such a reference is now refused.
:::

### Configuring the user-context key

By default, BifrostQL looks for `tenant_id` in the user context. Change the user-context key with model-level metadata:

```text
":root { tenant-context-key: org_id; }"
```

The identity mapper still writes the identity's tenant under `tenant_id`, so `org_id` must come from a single-valued claim of that type on the principal, or from a column of that name returned by the model's `user-context-function`. A caller without one is refused. See [Changing claim keys](/BifrostQL/guides/authentication/#changing-claim-keys).

The tenant can come from the database: name a SQL function with `:root { user-context-function: public.sign_in_context }` and its `tenant_id` column replaces the provider's. See [Loading the user context from a SQL function](/BifrostQL/guides/authentication/#loading-the-user-context-from-a-sql-function-user-context-function).

## Automatic claim filters

Use `auto-filter` when a read filter is not strictly a tenant ID, or when one table needs several claim-to-column mappings.

| Key | Scope | Value syntax | Default | Failure on invalid value |
|-----|-------|--------------|---------|--------------------------|
| [`auto-filter`](/BifrostQL/reference/metadata-keys/#security) | table (`schema.table`) | Comma-separated `column:claim` pairs (`column` is a database column name; `claim` is a `UserContext` key), optionally in `\|`-separated alternatives, any of them opened by `insert-only` | none (off) | Model load fails on malformed syntax, an empty alternative, or a column that does not exist |
| [`auto-filter-bypass-role`](/BifrostQL/reference/metadata-keys/#security) | model (`:root`) | Role name matched case-insensitively against `UserContext["roles"]` | none (no bypass) | Blank value disables bypass |

```json
{
  "BifrostQL": {
    "Metadata": [
      "dbo.orders { auto-filter: organization_id:org_id,region_id:region; }",
      ":root { auto-filter-bypass-role: admin; }"
    ]
  }
}
```

Each mapping is `column:claim`, and multiple mappings on the same table are ANDed together. The transformer reads the key from `UserContext` and injects an equality filter for that column. If the value is an array, the generated SQL uses an `IN` filter. The bypass role is read from `UserContext["roles"]`.

### Alternatives (`|`)

Separate alternatives with `|` when a row is in scope through any one of several routes. Within an alternative, mappings are still ANDed; the alternatives are ORed:

```json
"main.time_entries { auto-filter: person_id:visible_person_ids | project_id:managed_project_ids }"
```

This reads "the caller's own rows and the rows of the people they may see, or rows on the projects they manage". `a:x,b:y | c:z` means `(a AND b) OR c`. The generated SQL wraps the OR in parentheses, so it never binds looser than the tenant, soft-delete or policy filters ANDed beside it. Every read path applies the same predicate: queries, nested collections, `_agg`, `<table>Aggregate`, pivots, history, and the non-GraphQL front doors.

The fail-closed rules hold per alternative:

- Every claim the value names must be present. A missing or null claim in any alternative refuses the whole read or write with `ACCESS_DENIED`; it does not drop that alternative. A mis-provisioned identity is refused rather than silently narrowed.
- To grant nothing through one alternative, put an empty array in its claim. That alternative renders as `1 = 0` and contributes no rows; the others still apply.

`AutoFilterTransformer` fails closed when a required key is missing or null in `UserContext`, aborting the query with `extensions.code: "ACCESS_DENIED"`:

- Missing key: `"Auto-filter claim 'org_id' required but not found in user context for column 'organization_id' on table 'dbo.orders'."`
- Null value: `"Auto-filter claim 'org_id' cannot be null for column 'organization_id' on table 'dbo.orders'."`

An array claim that is present but empty scopes the caller to no values, so it matches no rows instead of aborting. A read returns an empty list and the generated SQL carries `1 = 0` in place of the `IN` list, which every dialect accepts. An `UPDATE` or `DELETE` reaches no row, and an `INSERT` is refused as outside the scope (below). A caller who manages nobody can therefore still read their own rows through another table or mapping, with no placeholder value padded into the claim. An array that contains a null element is still refused.

Writes are scoped the same way by `AutoFilterMutationTransformer`, which shares the read predicate and the bypass role:

- `UPDATE` and `DELETE` add the read predicate to their `WHERE` clause, so they reach only rows the caller can read.
- An `INSERT` must put a value inside the claim in each mapped column. A scalar claim fills an omitted column; with an array claim the column must be supplied. Nothing is inside an empty array claim, so every insert under one is refused.
- An `UPDATE` that sets a mapped column must keep it inside the claim.

With alternatives, a write needs one alternative that holds:

- An `INSERT` must satisfy every mapping of at least one alternative. A scalar claim fills an omitted column only when there is a single alternative; with several, write the column the row is scoped by.
- An `UPDATE` that sets a mapped column is refused when no alternative admits the new values. Otherwise the row must still be in scope after the write: its `WHERE` also requires, for some alternative whose written columns are inside their claims, that the row's other mapped columns are inside theirs. An update that would move this row out of every alternative reaches no row.
- `DELETE` uses the read predicate.

A write outside the claim is refused with `extensions.code: "ACCESS_DENIED"` and `"The write is outside the caller's auto-filter scope."` A table's [`write-scope-message`](/BifrostQL/guides/authorization/#say-whose-rows-the-caller-may-write) replaces that sentence with one that says whose rows the caller may write.

### Insert-only alternatives (`insert-only`)

A claim built at sign-in cannot hold a row created later in the same request. When a `save` creates
a project and its fees in one transaction, `project_id:report_project_ids` refuses each fee: the
new project is not in `report_project_ids` yet. Open an alternative with `insert-only` to let such
an insert past the claim, and let the table's
[`policy-write-scope`](/BifrostQL/guides/authorization/#scope-writes-through-a-membership-table)
judge the project it names:

```text
public.project_fees {
  auto-filter: project_id:report_project_ids | insert-only created_by:person_id;
  policy-write-scope: project_id in public.project_people(project_id: person_id = {person_id}, manages)
}
```

**`insert-only` needs `policy-write-scope`.** The alternative says who created the row and nothing
about its parent: alone, it would let a caller add rows under any project. The write scope reads its
membership table in the save's own transaction, so a manager row written earlier in the same save
counts: one a trigger on the project wrote, or one the save holds beside the fees, which is inserted
before them. A project the caller may not write under refuses the whole save. Model load refuses `insert-only` on a table without a write scope.

- An `INSERT` may satisfy any alternative, the insert-only ones included. The fee above passes
  when its `created_by` is the caller's `person_id` and the caller manages its project; otherwise
  it is refused and the whole `save` rolls back.
- A row that only an insert-only alternative admits is judged by the write scope before the `INSERT`,
  so an existing project and a missing one answer alike. A column the scope reads and the input
  leaves out counts as empty. So the caller's membership must exist before that row is inserted: a
  trigger on the row itself cannot grant it. The one exception is a left-out column the database or
  BifrostQL fills (a default, an identity, a computed or `populate` column, the tenant column): that
  row is judged after the `INSERT` only, and the answer can then tell an existing project from a
  missing one.
- Reads, `UPDATE` and `DELETE` use only the other alternatives. Until the project is in the claim,
  the creator cannot read, change or delete the fee through the insert-only alternative, and an
  update cannot use it to move a row into scope.
- Its claims are still required: a missing or null one refuses the request, read or write, like
  any other claim the value names.
- A caller the write scope does not bind (`policy-write-scope-exempt`, the model admin role) may
  insert under any parent, as that exemption already says.

Model load also refuses a value whose every alternative is `insert-only` (nothing would scope
reads) and an `insert-only` that names no mapping.

## Soft delete

Soft delete converts DELETE mutations into UPDATE mutations that set a timestamp, and adds a filter to all SELECT queries to exclude soft-deleted rows.

| Key | Scope | Value syntax | Default | Failure on invalid value |
|-----|-------|--------------|---------|--------------------------|
| [`soft-delete`](/BifrostQL/reference/metadata-keys/#soft-delete) | table (`schema.table`) | Nullable database timestamp column name | none (hard delete) | Model load fails if the column does not exist or is `NOT NULL` |
| [`soft-delete-by`](/BifrostQL/reference/metadata-keys/#soft-delete) | table (`schema.table`) | Nullable database column name | none | Model load fails if the column does not exist, is `NOT NULL`, or `:root { user-audit-key }` is unset |
| [`soft-delete-hard-role`](/BifrostQL/reference/metadata-keys/#soft-delete) | table (`schema.table`) | Role name matched case-insensitively against `UserContext["roles"]` | none (`_hardDelete` omitted from SDL and refused) | Request fails with `ACCESS_DENIED` if caller lacks the role |

```json
{
  "BifrostQL": {
    "Metadata": [
      ":root { user-audit-key: user_id; }",
      "dbo.orders { soft-delete: deleted_at; soft-delete-by: deleted_by_user_id; }"
    ]
  }
}
```

`soft-delete-by` requires model-level `user-audit-key`. `IdentityContextMapper` populates `user_id` (and `id`) from `AppIdentity.Id` across local auth, OIDC, and JWT; without `user-audit-key`, model load fails because the column could never be stamped.

### What changes

- **Queries**: A `WHERE deleted_at IS NULL` filter is added to every query against the table.
- **DELETE mutations**: Transformed into an `UPDATE` scoped to live rows, setting the soft-delete timestamp (`DateTimeOffset.UtcNow`) and actor column:

```sql
UPDATE [dbo].[orders]
SET [deleted_at] = @deleted_at, [deleted_by_user_id] = @deleted_by_user_id
WHERE [order_id] = @order_id AND ([deleted_at] IS NULL);
```

A soft delete of row `42` returns `{ "data": { "orders": 1 } }`. Subsequent `orders` queries omit row `42`, while `orders(_onlyDeleted: true)` returns it with `deletedAt` populated.
- **UPDATE mutations**: Also receive `WHERE deleted_at IS NULL`, so a standard `update` cannot modify an already soft-deleted row.
- **Schema**: Soft-deleted tables expose extra query and mutation arguments for administrative access:

| Argument | Side | Effect |
|----------|------|--------|
| `_includeDeleted: Boolean` | query | Include soft-deleted rows alongside live rows |
| `_onlyDeleted: Boolean` | query | Return **only** soft-deleted rows (takes precedence) — power a "recycle bin" view |
| `_hardDelete: Boolean` | mutation | Bypass the soft-delete rewrite and issue a real `DELETE` — **opt-in only**, see below |

```graphql
# Administrative read — show the recycle bin
{
  orders(_onlyDeleted: true) {
    data { orderId deletedAt }
  }
}
```

### Hard delete is off by default

`_hardDelete` physically removes rows, so it is **not** part of the schema of a plain
soft-delete table. A table exposes the argument only when it opts in by naming the role
allowed to use it:

```text
"dbo.orders { soft-delete: deleted_at; soft-delete-hard-role: purge_admin; }"
```

On an opted-in table the caller must also hold the named role (`UserContext["roles"]`).
Without the opt-in the argument is absent from the SDL, so the hard-delete branch is
unreachable from GraphQL; a programmatic mutation intent that still carries the key is
denied with `extensions.code: "ACCESS_DENIED"` (`"Hard delete on 'dbo.orders' is not enabled for this table."`). A caller without the required role on an opted-in table is denied with `ACCESS_DENIED` (`"Hard delete on 'dbo.orders' requires role 'purge_admin'."`).

The hard-delete branch deliberately adds **no** `deleted_at IS NULL` guard: purging
already-soft-deleted rows is its purpose (a soft delete can never reach them). The role
opt-in — not the row's delete state — is the guard.

```graphql
# Permanently remove a row (requires soft-delete-hard-role opt-in + the role)
mutation {
  orders(delete: { orderId: 42 }, _hardDelete: true)
}
```

Delete mutations return the affected-row count as a scalar:

```json
{
  "data": {
    "orders": 1
  }
}
```

The standard delete mutation shape is unchanged: `orders(delete: { orderId: 42 })` soft-deletes.

### Restoring soft-deleted rows

Because `SoftDeleteMutationTransformer` adds `WHERE deleted_at IS NULL` to every normal `update`, a plain GraphQL `update` mutation matches zero rows and cannot clear `deleted_at`. To restore a soft-deleted row through GraphQL, enable [Deferred Effects](/BifrostQL/guides/deferred-effects/) on the table and call `undo(changeSetId: ...)`: the undo pipeline sets `RestoreSoftDeleted` internally so only the soft-delete visibility filter is bypassed while tenant, policy, audit, and concurrency transformers still run.

## Audit columns

The audit module auto-populates columns from the authenticated user context during mutations.

| Key | Scope | Value syntax | Default | Failure on invalid value |
|-----|-------|--------------|---------|--------------------------|
| [`user-audit-key`](/BifrostQL/reference/metadata-keys/#audit) | model (`:root`) | User-context key holding a single scalar actor value (use `user_id` or `id`) | none | Model load fails if any column uses `created-by`, `updated-by`, `deleted-by`, or `soft-delete-by` without it; runtime error if the claim is a sequence or non-integer JSON number |
| [`populate`](/BifrostQL/reference/metadata-keys/#auto-populate) | column (`schema.table.column`) | One of `created-on`, `created-by`, `updated-on`, `updated-by`, `deleted-on`, `deleted-by`, `host` (case-insensitive) | none | Model load fails on any unrecognized value |

```json
{
  "BifrostQL": {
    "Metadata": [
      ":root { user-audit-key: user_id; }",
      "dbo.*.createdOn { populate: created-on; }",
      "dbo.*.updatedOn { populate: updated-on; }",
      "dbo.*.createdBy { populate: created-by; }",
      "dbo.*.updatedBy { populate: updated-by; }"
    ]
  }
}
```

`IdentityContextMapper` writes `AppIdentity.Id` to `user_id` (and `id`) in `UserContext`, so setting `user-audit-key: user_id` works uniformly across local auth, OIDC, and JWT.

### Populate values

| Value | Populated with |
|-------|---------------|
| `created-on` | Current UTC timestamp (on insert only) |
| `updated-on` | Current UTC timestamp (on insert, update, and soft-delete) |
| `created-by` | User audit key from context (on insert only) |
| `updated-by` | User audit key from context (on insert, update, and soft-delete) |
| `deleted-on` | Current UTC timestamp (on soft-delete) |
| `deleted-by` | User audit key from context (on soft-delete) |
| `host` | Nothing from the audit module: your own mutation transformer stamps it |

`populate: host` marks a column your transformer fills (an owner id from the caller's claims, a stored value derived from other columns). The column is optional in the insert input even when it is `NOT NULL`, so the schema keeps its constraint; the audit module leaves it alone, and an insert that reaches the database without a value fails on the constraint.

Audit-populated columns are optional in GraphQL input types and owned by the server. BifrostQL overwrites any client-supplied value for the columns it stamps (`created-*` on insert, `updated-*` on insert, update, and soft-delete, `deleted-*` on soft-delete) and drops client-supplied `created-*` values from updates. There is no `update: none` key; the model loader rejects it.

## Query observers

Observers receive notifications at four query lifecycle phases:

1. **Parsed** — after the GraphQL query is parsed into the internal query tree (GraphQL reads only; protocol-adapter reads start at Transformed)
2. **Transformed** — after filter transformers have run
3. **BeforeExecute** — after the SQL is built, immediately before it runs (with `Sql` populated)
4. **AfterExecute** — after SQL execution completes (with `Sql`, `RowCount`, and `Duration` populated on `QueryObserverContext`)

Observers are for side effects: logging, metrics, auditing. If an observer throws, the exception is logged and the query continues. Observers do not modify queries.

Implement `IQueryObserver` and register it with `AddQueryObserver<T>()` inside `AddBifrostQL`:

```csharp
using BifrostQL.Core.Modules;
using Microsoft.Extensions.Logging;

public sealed class SlowQueryObserver : IQueryObserver
{
    private readonly ILogger<SlowQueryObserver> _logger;

    public SlowQueryObserver(ILogger<SlowQueryObserver> logger) => _logger = logger;

    public QueryPhase[] Phases { get; } = [QueryPhase.AfterExecute];

    public ValueTask OnQueryPhaseAsync(QueryPhase phase, QueryObserverContext context)
    {
        if (context.Duration is { } duration && duration > TimeSpan.FromSeconds(1))
        {
            _logger.LogWarning(
                "Slow query on {Table} ({Rows} rows) in {Ms}ms",
                context.Table.DbName,
                context.RowCount,
                duration.TotalMilliseconds);
        }

        return ValueTask.CompletedTask;
    }
}
```

```csharp
builder.Services.AddBifrostQL(o => o
    .BindStandardConfig(builder.Configuration)
    .AddQueryObserver<SlowQueryObserver>());
```

## Visibility control

Hide tables and columns from the GraphQL schema entirely:

| Key | Scope | Value syntax | Default | Failure on invalid value |
|-----|-------|--------------|---------|--------------------------|
| [`visibility`](/BifrostQL/reference/metadata-keys/#ui) | table (`schema.table`), column (`schema.table.column`) | `hidden` (case-insensitive) | visible | Unrecognized key names fail model load; any value other than `hidden` leaves the table or column visible |

```text
"dbo.sys* { visibility: hidden; }"
"dbo.*.__* { visibility: hidden; }"
"dbo.*.password_hash { visibility: hidden; }"
"dbo.*.internal_notes { visibility: hidden; }"
```

Hidden tables and columns are absent from queries, mutations, and introspection. Hidden tables are withheld from `IDbModel.Tables` and every client surface; hidden columns remain in the model for joins and internal SQL.

## Related

- [Authentication](/BifrostQL/guides/authentication/) — identity contract, claim mapping, and changing user-context keys
- [Authorization Policies](/BifrostQL/guides/authorization/) — table actions, row scopes, and column read/write rules
- [Field Encryption & Masking](/BifrostQL/concepts/field-encryption/) — `encrypt`, `key-ref`, `mask`, and blind indexes
- [State Machines](/BifrostQL/guides/state-machines/) — lifecycle transition guards on the mutation pipeline
- [Deferred Effects](/BifrostQL/guides/deferred-effects/) — `concurrency-token` and reversible `undo` for soft-deleted rows
- [Mutation Hooks](/BifrostQL/guides/mutation-hooks/) — `IBeforeCommitMutationHook`, `IInTransactionMutationHook`, `IInTransactionSetMutationHook`, and `IMutationObserver`
- [Extending BifrostQL (Hooks & Providers)](/BifrostQL/guides/extensibility/) — writing and registering custom transformers, validators, and providers
- [Request Profiles](/BifrostQL/guides/profiles/) — toggling application-band modules (priority 200+) per profile
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/) — full allow-list of model, table, and column metadata keys
