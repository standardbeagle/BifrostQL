---
title: "Sidecar Workflow Mutations and Audit Log in BifrostQL"
description: "Add multi-step business operations beside generated CRUD as ASP.NET endpoints that reuse BifrostQL's policy engine and write a tenant-scoped audit log."
---

BifrostQL generates one mutation field per table: `insert`, `update`, `upsert`, `delete`. Generated CRUD fits most single-row writes, while multi-step operations — *renew a membership*, *check in an attendee*, *invite a user*, *record a payment* — touch several rows, enforce business rules, and leave an audit trail. This guide covers sidecar workflow endpoints and the tenant-scoped `audit_log` table that records them.

## Worked-example files

Everything below is backed by real files in the repository:

| File | Purpose |
|------|---------|
| `src/BifrostQL.UI/Schemas/org-model.sql` | The DDL — includes the `audit_log` table (SQLite) |
| `src/BifrostQL.UI/Schemas/org-model-seed-sample.sql` | Sample seed data with `audit_log` rows (SQLite). Its header comment shows the `policy-actions: read` recipe, which admits only engine-owned audit writes; a sidecar endpoint needs the metadata on this page |
| `src/BifrostQL.UI/Schemas/org-model-postgres-seed-sample.sql` | Self-contained DDL + seed for PostgreSQL, including `audit_log` |
| `tests/BifrostQL.Core.Test/Integration/Modules/WorkflowAuditCompositionTests.cs` | Integration tests proving audit entries are queryable through Bifrost and filtered by tenant |

## Generated CRUD vs. workflow mutation

Use the generated CRUD mutation when:

- The operation is a single-row create, update, or delete.
- The only rules are tenant isolation, row-scope, and column-write policy — all of which the [policy engine](/BifrostQL/guides/modules/) and `tenant-filter` already enforce on the mutation path.
- Audit columns (`created-by` / `updated-by` / `updated-on`) are enough of a trail. See the [Multi-Tenant Org Model](/BifrostQL/guides/org-model/) guide for the audit-column recipe.

Use a workflow mutation when *any* of these is true:

- The operation spans more than one row or table — e.g. *renew membership* updates `organization_memberships.status`, inserts a `payments` row, and writes an `audit_log` entry.
- It enforces a business rule that is not expressible as policy metadata — e.g. *check in attendee* must reject if the event has not started, or if the attendee is already checked in.
- It must produce an audit-log entry describing the operation as a named action (`membership.renewed`), not just a column diff.
- It needs to be exposed as one named operation to clients.

For example, "renew Carol's membership" is a workflow mutation; setting `organization_memberships.status` to `active` is CRUD.

Choose the right server-side workflow surface for the job:

| Mechanism | When to pick it | Transaction boundary |
|---|---|---|
| **Sidecar workflow endpoint** (this guide) | You want a custom ASP.NET route (`POST /workflows/...`) with arbitrary C# logic, external HTTP calls, or custom HTTP status codes. | Calls made inside `RunInTransactionAsync` commit or roll back together; a call made on the executor itself commits on its own. |
| **[Server operation](/BifrostQL/guides/server-operations/)** (`IBifrostOperation`) | Clients should call the operation as a GraphQL field on `/graphql`, with typed input and output. | One database transaction across all reads and writes in the mutation operation. |
| **[Metadata-driven workflow](/BifrostQL/guides/workflows/)** | The sequence is declarative JSON in app metadata (manual, `on-mutation`, `on-state-transition`, or scheduled triggers) and needs no custom C# route. | One database transaction for all the steps of a run. |

Sidecar workflow endpoints sit alongside generated CRUD and issue Bifrost mutations internally, keeping single-row writes on the generated fields.

## The sidecar endpoint pattern

A workflow mutation is an ASP.NET endpoint hosted alongside the Bifrost GraphQL endpoint that orchestrates one or more Bifrost mutations server-side. It lives in the same host process and shares the same user context, on a separate route from `/graphql`. Steps that must commit or roll back together run inside `RunInTransactionAsync`: every call on the transaction object it hands you shares one connection and one transaction, and a failure in any of them leaves nothing written. A call made on the executor itself opens its own connection and commits on its own.

The example below uses `organization_memberships` and `audit_log` from `org-model.sql` together with an illustrative application `payments` table:

```csharp
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Workflows;
using BifrostQL.Server;

app.UseAuthorization(); // after app.UseBifrostQL(...), before your routes

// POST /workflows/membership/renew
app.MapPost("/workflows/membership/renew", async (
    RenewMembershipRequest request,
    HttpContext http,
    IBifrostWorkflowExecutor bifrost) =>
{
    // 1. Project identity from the authenticated request through the shared gate.
    IDictionary<string, object?> userContext;
    try
    {
        userContext = await http.GetBifrostUserContextAsync();
    }
    catch (BifrostIdentityRejectedException)
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    var ct = http.RequestAborted;

    // 2. Enforce business rules the policy engine cannot express.
    var membership = await bifrost.QuerySingleAsync(
        "organization_memberships", request.MembershipId, userContext, ct);
    if (membership is null)
        return Results.NotFound();           // tenant-filter already scoped the read

    var status = membership["status"]?.ToString();
    if (!string.Equals(status, "expired", StringComparison.OrdinalIgnoreCase))
        return Results.BadRequest("Only expired memberships can be renewed.");

    // 3. Copy userContext and add the server-only `workflow.audit` grant for the audit
    //    entry (see "Scope and lock down the audit log").
    var auditContext = UserContexts.Copy(userContext);
    auditContext[MetadataKeys.Auth.DefaultPermissionsContextKey] =
        PolicyIdentity.ExtractPermissions(userContext).Append("workflow.audit").ToArray();

    // 4. Transition the state with a guarded update so a concurrent write cannot be
    //    overwritten, record the payment, and write the audit entry. The three rows
    //    commit together or not at all.
    try
    {
        var paymentId = await bifrost.RunInTransactionAsync(async tx =>
        {
            await tx.TransitionAsync(
                new WorkflowTransition("organization_memberships", request.MembershipId, "status", "expired", "active"),
                userContext,
                ct);

            var payment = await tx.InsertAsync("payments", new
            {
                tenant_id = userContext["tenant_id"],
                membership_id = request.MembershipId,
                amount = request.Amount,
            }, userContext, ct);

            await tx.InsertAsync("audit_log", new
            {
                tenant_id = userContext["tenant_id"],
                actor_user_id = userContext["user_id"],
                action = "membership.renewed",
                entity_type = "organization_memberships",
                entity_id = request.MembershipId.ToString(),
                summary = $"Membership {request.MembershipId} renewed by payment {payment}",
            }, auditContext, ct);

            return payment;
        }, ct);

        return Results.Ok(new { paymentId });
    }
    catch (InvalidOperationException ex) when (HasErrorCode(ex, BifrostExecutionError.ConflictCode))
    {
        return Results.Conflict("Membership status changed concurrently. Reload and retry.");
    }
}).RequireAuthorization();

static bool HasErrorCode(Exception ex, string code)
{
    for (var current = ex; current is not null; current = current.InnerException)
    {
        if (current is BifrostExecutionError error && error.ErrorCode == code)
            return true;
    }
    return false;
}

record RenewMembershipRequest(int MembershipId, decimal Amount);
```

### `IBifrostWorkflowExecutor` reference

`AddBifrostQL` and `AddBifrostEndpoints` register `IBifrostWorkflowExecutor` (and its base interface `IWorkflowDataExecutor`) automatically as a singleton. Every method executes through `BifrostDocumentExecutor` and accepts an optional `CancellationToken`. Outside `RunInTransactionAsync` each call uses its own connection and transaction.

| Method | Return type | Behavior and exceptions |
|---|---|---|
| `QuerySingleAsync(string table, object id, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)` | `Task<IDictionary<string, object?>?>` | Queries one row by `_primaryKey: [id]` and returns a dictionary keyed by GraphQL column name, or `null` when missing or scoped out. Throws `ArgumentException` for blank `table`, `ArgumentNullException` for null `id` or `userContext`, and `InvalidOperationException` on pipeline errors — including tables with no primary key or a composite primary key, because `_primaryKey` always passes one value. |
| `InsertAsync(string table, object values, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)` | `Task` | Inserts one row from an anonymous object, POCO, or `IDictionary<string, object?>` (matched by DB or GraphQL column name). Throws `ArgumentException` for blank `table`, empty `values`, or unknown columns; throws `InvalidOperationException` on policy, validation, or database errors. |
| `UpdateAsync(string table, object values, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)` | `Task<int>` | Updates one row through the mutation pipeline and returns the number of rows changed: `0` when no row has the key, or none the caller may write. Same argument and pipeline error behavior as `InsertAsync`. |
| `TransitionAsync(WorkflowTransition transition, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)` | `Task` | Sends only the primary key and `StateColumn` (`From` → `To`), adding `stateColumn = From` to the `UPDATE` `WHERE`. Throws `ArgumentException` if the table does not have a single-column primary key or if `StateColumn` is not on the table. If another writer moved the row first, nothing is written and `InvalidOperationException` is thrown with a `CONFLICT` error in its `InnerException` chain. |
| `RunInTransactionAsync<T>(Func<IWorkflowTransaction, Task<T>> work, CancellationToken cancellationToken = default)` | `Task<T>` | Runs `work` with every call it makes on its `IWorkflowTransaction` in one transaction. Commits when `work` returns; rolls back when it throws, and rethrows that exception unchanged. |

`IWorkflowTransaction` has the methods above, with these differences:

- `InsertAsync` returns the row's key (`Task<object?>`), as the generated `insert` field does.
- `DeleteAsync(string table, object key, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)` deletes the row the key columns name and returns the number of rows affected. A table with a soft-delete column is soft-deleted.
- A read sees the writes the transaction has already made.
- Calls run one at a time, even when started together, and a call made after the transaction has ended is refused.
- Every call runs the full pipeline (tenant filter, policy, state machine, hooks) as the `userContext` it is given. Post-commit observers run once, after the commit, and never for a transaction that rolled back.
- A failed or refused write ends the transaction. Catching its exception does not save the earlier steps: `RunInTransactionAsync` then rolls back and throws `InvalidOperationException` with the write's error inside.
- A write to an [approval-gated](/BifrostQL/guides/approval-workflows/) table is refused, because it is queued for approval rather than applied.
- The request's [operation id](/BifrostQL/guides/mutations/#operation-ids) is not used: an id names one write that commits on its own. A table with `operation-id: required` therefore refuses every write in a transaction.

`RunInTransactionAsync` is available from v0.4.56; v0.4.55 and earlier commit each call on its own.

Rows a transaction writes stay locked until it ends, so make slow calls, such as an HTTP request to a payment provider, before it or after it.

When any GraphQL/pipeline error occurs, `BifrostWorkflowExecutor` throws `InvalidOperationException` whose `InnerException` is GraphQL.NET's `ExecutionError` (preferring any error with `Code == "CONFLICT"`, else the first error), which in turn wraps the underlying `BifrostExecutionError` carrying `ErrorCode` (`BifrostExecutionError.ConflictCode`, `BifrostExecutionError.AccessDeniedCode`, and so on). Walk `ex.InnerException` as shown in `HasErrorCode` above to branch on error codes without string-matching error messages.

On a host with more than one registered GraphQL endpoint, the executor resolves tables against the endpoint matching the request's `PathBase` or `Path` and refuses an unmatched path instead of falling back to the first endpoint.

Key properties of the pattern:

- **It runs server-side.** The endpoint is the only thing that knows how to compose the steps. A client cannot do half a renewal, and with `RunInTransactionAsync` neither can a failure partway through.
- **It reuses the Bifrost mutation pipeline.** Every `UpdateAsync`, `InsertAsync`, and `TransitionAsync` call runs the `IMutationTransformer` chain, so `tenant-filter`, `PolicyMutationTransformer`, and `AuditMutationTransformer` apply.
- **State changes that depend on the state you read use `TransitionAsync`.** `UpdateAsync` writes whatever you send, so a read-check-write can overwrite a state another request set in between. `TransitionAsync(new WorkflowTransition(table, id, stateColumn, from, to), userContext, ct)` sends only the key and the state column, and the `UPDATE` matches only while the row still holds `from`. If it moved, nothing is written and the call throws `InvalidOperationException` wrapping a `BifrostExecutionError` with `ErrorCode == BifrostExecutionError.ConflictCode` (`"CONFLICT"`). It requires a single-column primary key.
- **Every executor call takes an optional `CancellationToken`.** Pass `http.RequestAborted` so an abandoned request stops issuing writes.
- **It is named.** The route (`/workflows/membership/renew`) and the audit `action` (`membership.renewed`) name the operation, which is what makes the audit trail readable.

> **Why an endpoint and not a custom `IMutationTransformer`?** An `IMutationTransformer` transforms *one* mutation in flight — it is the right tool for cross-cutting rules applied to every mutation on a table (tenant scope, soft-delete, policy). A workflow mutation is the opposite shape: a *composite* of several mutations driven by procedural business logic. Forcing that into a transformer would mean a transformer triggering further mutations, which inverts the pipeline. A sidecar endpoint keeps the composition explicit and debuggable. Transformers stay for per-mutation cross-cutting concerns; endpoints own multi-step workflows.

## Shared permission checks

A workflow endpoint **must not reimplement authorization**. The repository already has a server-side policy engine — `PolicyEvaluator`, `PolicyFilterTransformer`, and `PolicyMutationTransformer` (`src/BifrostQL.Core/Auth/`, `src/BifrostQL.Core/Modules/`) — described in the [Authorization](/BifrostQL/guides/authorization/) and [Module System](/BifrostQL/guides/modules/) guides. Workflow endpoints share it two ways:

1. **Through the pipeline, automatically.** Because the endpoint issues its writes through the Bifrost mutation pipeline, `PolicyMutationTransformer` runs on every one of them. If the caller lacks `update` on `organization_memberships`, the `TransitionAsync` or `UpdateAsync` call inside the endpoint is rejected just like a direct GraphQL mutation.
2. **For a pre-flight gate, explicitly.** When the endpoint wants to reject the *whole* operation up front (rather than failing on step 3 of 4), inject `IPolicyGateAccessor` (registered scoped by `AddBifrostQL`). Passing the `userContext` you already projected avoids projecting the caller twice and loads the endpoint's `IDbModel` from `PathCache<Inputs>` on demand:

   ```csharp
   // Inject IPolicyGateAccessor into the endpoint handler.
   var gate = await policyGates.GetAsync(userContext, http.RequestAborted);
   if (!gate.CanAct("main.organization_memberships", PolicyAction.Update).Allowed)
       return Results.Forbid();
   ```

   If you already hold an `IDbModel` (for example, resolved from `PathCache<Inputs>` or inside a test), you can call `PolicyConfigCollector`, `PolicyIdentity`, and the stateless `PolicyEvaluator` directly. Use the schema-qualified `GetTableFromDbName(schema, name)` overload so a table name defined in two schemas is unambiguous:

   ```csharp
   var table = model.GetTableFromDbName("main", "organization_memberships");
   var policy = PolicyConfigCollector.FromTable(table);
   var identity = PolicyIdentity.FromUserContext(userContext);
   var evaluator = new PolicyEvaluator(); // stateless; safe to share as a singleton
   if (!evaluator.CanAct(policy, PolicyAction.Update, identity).Allowed)
       return Results.Forbid();
   ```

   Both paths evaluate the same `TablePolicy` parsed by `PolicyConfigCollector` and the same `PolicyEvaluator` (including its `policy-admin-role` grant bypass) that `PolicyMutationTransformer` delegates to.

Because both paths terminate in the same evaluator and the same policy metadata, a permission change is made in one place — the table's `policy-*` metadata — and it applies to raw CRUD and every workflow endpoint at once.

`GetBifrostUserContextAsync()` projects the request's principal into a user context; it does not enforce authentication. An unauthenticated request yields an empty context, which restricts only tables that declare tenant metadata, so the endpoint must gate authentication itself (`RequireAuthorization()` or an explicit `IsAuthenticated` check) before calling it. When an authenticated principal cannot be identified (such as a token from an OIDC issuer with no registered claim mapper, or a principal with no subject claim), `GetBifrostUserContextAsync()` throws `BifrostIdentityRejectedException` instead of returning an empty context. Catch it and return `403`, matching the GraphQL, frontend, binary, and chat mounts. Its message is a constant (`"The caller identity is not accepted by this deployment."`) and carries no issuer or claim detail. When a server dependency failed under the projection (the database the `user-context-function` or grant resolver reads is unreachable or its pool is exhausted), it throws `BifrostIdentityUnavailableException` instead: return `503` with `Retry-After`, as the mounts do, so the client retries rather than treating the caller as refused.

When you gate a route with `.RequireAuthorization()`, register `builder.Services.AddAuthorization();` before `builder.Build()` and call `app.UseAuthorization();` after `app.UseBifrostQL(...)` and before your routes, or the route returns 500 or 401 even for a signed-in caller.

```csharp
IDictionary<string, object?> userContext;
try
{
    userContext = await http.GetBifrostUserContextAsync();
}
catch (BifrostIdentityRejectedException)
{
    return Results.StatusCode(StatusCodes.Status403Forbidden);
}
```

If the workflow needs an operation-level permission that no table policy expresses (e.g. a `members:manage` permission claim gating *who may renew*), check the caller's `permissions` claim in the endpoint. Keep table-row authorization in the policy engine; use the claim check only for the operation-level gate.

## The audit log

The audit trail is a tenant-scoped table, `audit_log` in `org-model.sql`:

| Column | Purpose |
|--------|---------|
| `audit_id` | Primary key |
| `tenant_id` | Owning tenant — makes the row tenant-scoped |
| `actor_user_id` | Who performed the action (from the `user_id` claim) |
| `action` | The named operation: `membership.renewed`, `membership.role_changed`, `payment.recorded`, `invitation.sent` |
| `entity_type` | The table the action targeted |
| `entity_id` | The primary key of the affected row |
| `summary` | A human-readable description |
| `created_at` | When the action happened |

It is append-only by convention: workflow endpoints `INSERT` rows, and nothing updates or deletes them.

### What to audit

Write an `audit_log` entry for operations that change business state or privileges:

- **Status changes** — `membership.status_changed`, `membership.renewed`, `attendee.checked_in`.
- **Payment edits** — `payment.recorded`, `payment.refunded`.
- **Role changes** — `membership.role_changed`.
- **Admin actions** — anything an elevated role does that a regular member cannot: `member.removed`, `tenant.settings_changed`.

A plain single-row CRUD edit that is already covered by audit *columns* (`updated_by` / `updated_at`) does not also need an `audit_log` row — reserve the audit log for named workflow operations and admin actions.

### Scope and lock down the audit log

`audit_log` carries the tenant rules of every other org table, and lists the actions callers may take (replace `main` with `public` on PostgreSQL or `dbo` on SQL Server):

```text
main.audit_log { tenant-filter: tenant_id; auto-filter: tenant_id:tenant_ids; policy-actions: read }
```

In versions after NuGet `0.4.1326`, a table that `state-audit-table` names, and `audit_log` on a host where any table has a `state-column`, is closed to API callers until such a rule opens it:

- The rule is in the endpoint's base metadata and names the table without a wildcard. `read` opens reading and `create` opens inserts, each on its own; a grant in brackets, such as `create[workflow.audit]`, opens the action for its holders.
- `update` and `delete` stay refused with `ACCESS_DENIED`, whatever the rule lists.
- A profile can narrow the rule and never widens it. Each endpoint of the host needs its own rule.
- BifrostQL's own audit rows (a state transition, the `audit` step of a declarative workflow) are written either way.

Opened for reading, with `tenant-filter` and `auto-filter`:

- **It is queryable through Bifrost** — `query { audit_log { data { action summary created_at } } }` — with filtering, ordering, and joins (e.g. join `actor_user_id` to `app_users`).
- **It is filtered by tenant automatically.** `tenant-filter` pins every read to the caller's active `tenant_id`, and `auto-filter` AND-composes an `IN` predicate against the caller's `tenant_ids` membership set. A caller can never read another tenant's audit entries, and no custom resolver code is involved.

`WorkflowAuditCompositionTests` verifies this against the generated SQL: the audit columns are selected through the standard query path, every read is constrained to the caller's tenant, the two security transformers AND-compose into one `WHERE`, a multi-tenant actor gets an `IN` clause across their tenants, and a missing tenant context fails closed.

Every `IBifrostWorkflowExecutor` call runs through `PolicyMutationTransformer` with the `userContext` you pass it — there is no workflow bypass. Do **not** set `policy-actions: read` alone on `audit_log`: when `policy-actions` lists any actions at all, any unlisted action (`create`, `update`, `delete`) is denied for every caller — admins included — so the workflow endpoint's own `InsertAsync("audit_log", ...)` would fail with `ACCESS_DENIED`. Only the engine's own audit writes (a declarative workflow's `audit` step and the state-transition audit row) pass an action the list omits.

To keep `audit_log` append-only and block direct client inserts while allowing workflow endpoints to insert, gate `create` behind a server-only grant that client tokens never receive:

```text
main.audit_log { policy-actions: read, create[workflow.audit] }
```

- **Reads** (`read`) remain open to every authenticated tenant member, scoped by `tenant-filter` and `auto-filter`.
- **Updates and deletes** are unlisted, so they are refused for everyone, including holders of `:root { policy-admin-role }`.
- **Creates** (`create[workflow.audit]`) are refused for direct client mutations that lack `workflow.audit`. In the sidecar endpoint, copy the caller's context with `UserContexts.Copy(userContext)` and add `"workflow.audit"` to `permissions` (as in step 4 of the endpoint example above), preserving `tenant_id` and `user_id` so tenant pinning and actor tracking stay intact. Note that if `:root { policy-admin-role }` is configured, callers holding that admin role also satisfy a bracketed grant, so configure `policy-admin-role` only for trusted administrators.

Whoever may `create` can write any row into the audit table, with any `action` and `entity_id`. For state transitions, `state-audit: in-transaction` needs no `create` at all: see [Commit the audit row with the transition](/BifrostQL/guides/state-machines/#commit-the-audit-row-with-the-transition).

### Verify the endpoint and audit trail

Call the sidecar endpoint with an authenticated bearer token:

```bash
curl -sS -i -X POST http://localhost:5000/workflows/membership/renew \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer $USER_TOKEN" \
  -d '{"membershipId": 3, "amount": 99.00}'
```

Then query `audit_log` through `/graphql` as a member of the same tenant to confirm the entry was written and scoped to that tenant:

```bash
curl -sS -X POST http://localhost:5000/graphql \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer $USER_TOKEN" \
  -d '{"query":"{ audit_log(filter: { action: { _eq: \"membership.renewed\" } }) { data { action entity_type entity_id summary created_at } } }"}'
```

Expected response shape:

```json
{
  "data": {
    "audit_log": {
      "data": [
        {
          "action": "membership.renewed",
          "entity_type": "organization_memberships",
          "entity_id": "3",
          "summary": "Membership 3 renewed",
          "created_at": "2025-01-15 14:22:00"
        }
      ]
    }
  }
}
```

Confirm that calling a direct GraphQL `insert` mutation on `audit_log` with the same `$USER_TOKEN` is rejected with `ACCESS_DENIED`, and that querying `audit_log` with a token from a different tenant does not return the row.

## Related

- [Server Operations](/BifrostQL/guides/server-operations/) — transactional application-defined GraphQL fields on `/graphql`.
- [Metadata-Driven Database Workflows](/BifrostQL/guides/workflows/) — declarative multi-step workflows in app metadata.
- [BifrostQL Authorization](/BifrostQL/guides/authorization/) — `policy-actions`, grant brackets, and `IPolicyGateAccessor`.
- [BifrostQL Modules](/BifrostQL/guides/modules/) — `tenant-filter`, `auto-filter`, and transformer priority bands.
- [Multi-Tenant Organization Data Model](/BifrostQL/guides/org-model/) — the seven-table org model, canonical claims, and audit columns.
