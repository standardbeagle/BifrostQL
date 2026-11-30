---
title: "Require Maker-Checker Approval for GraphQL Row Changes"
description: "Queue a BifrostQL mutation for review, then approve or reject it through GraphQL. Configure reviewer roles, self-approval, tenant scope, and trusted expiry."
---

Maker-checker approval holds a risky write outside its target table until an authorized reviewer accepts it.

A gated write is diverted before its target SQL runs. BifrostQL stores the post-transformer intent in `pending_changes` with state `pending`, commits that row, and returns a `PENDING_APPROVAL` error to the requester. The target row is not inserted, updated, or deleted.

The queued row captures the requester's policy subject (`user_id`), their tenant, and a minimal projection of their identity (`user_id`, `roles`, `permissions`, the model's `tenant-context-key` claim, and the model's `user-audit-key` claim). Approval replays the write using that projection. Custom claims outside those keys and the raw authentication principal are never stored or replayed, so custom transformers, `auto-filter` rules, or `policy-row-scope` expressions that rely on other claims will not see them during replay.

## Set up approval gating

### 1. Create the `pending_changes` table

BifrostQL resolves the queue table by its database name, `pending_changes`, in any schema (taking the first match in the model). There is no metadata key pointing to another table name. If `pending_changes` is absent from the model, every write to a gated table fails closed and is refused rather than bypassing approval.

SQL Server:

```sql
CREATE TABLE dbo.pending_changes (
    id                BIGINT IDENTITY(1,1) PRIMARY KEY,
    [table]           NVARCHAR(256)        NOT NULL,
    op                NVARCHAR(16)         NOT NULL,
    intended_payload  NVARCHAR(MAX)        NOT NULL,
    requester         NVARCHAR(256)        NOT NULL,
    tenant            NVARCHAR(256)        NULL,
    requester_context NVARCHAR(MAX)        NOT NULL,
    state             NVARCHAR(32)         NOT NULL,
    approver          NVARCHAR(256)        NULL,
    decided_at        DATETIMEOFFSET       NULL,
    reason            NVARCHAR(MAX)        NULL
);

CREATE INDEX IX_pending_changes_tenant_state
    ON dbo.pending_changes (tenant, state, id);
```

PostgreSQL:

```sql
CREATE TABLE public.pending_changes (
    id                BIGSERIAL    PRIMARY KEY,
    "table"           TEXT         NOT NULL,
    op                TEXT         NOT NULL,
    intended_payload  TEXT         NOT NULL,
    requester         TEXT         NOT NULL,
    tenant            TEXT         NULL,
    requester_context TEXT         NOT NULL,
    state             TEXT         NOT NULL,
    approver          TEXT         NULL,
    decided_at        TIMESTAMPTZ  NULL,
    reason            TEXT         NULL
);

CREATE INDEX ix_pending_changes_tenant_state
    ON public.pending_changes (tenant, state, id);
```

Store `intended_payload` and `requester_context` as text columns (`NVARCHAR(MAX)` / `TEXT`), because the approval hook inserts serialized JSON strings and the decision service reads them back as strings.

### 2. Gate tables with metadata

Gate a table with three metadata keys:

```text
dbo.orders { approval: enabled; approver-role: manager; self-approve: false }
```

| Key | Type | Valid values | Default | Required |
|---|---|---|---|---|
| `approval` | string | `enabled` | none (ungated) | Yes, to opt in |
| `approver-role` | string | A single role name (matched case-insensitively; comma-separated lists are not split) | none | Yes, when `approval: enabled` is set |
| `self-approve` | boolean token | Truthy: `true`, `yes`, `on`, `1`, `enabled`; falsy: `false`, `no`, `off`, `0`, `disabled` (case-insensitive) | `true` | No |

See the [Approval metadata keys reference](/BifrostQL/reference/metadata-keys/#approval) for the full validator contract.

Model loading rejects invalid combinations fail-closed:

- Setting `approval` to any value other than `enabled` fails model load.
- Setting `approval: enabled` without `approver-role` fails model load.
- Setting `self-approve` to an unrecognized token fails model load. Because `self-approve` defaults to `true`, a deployment that requires separation of duties must set `self-approve: false` explicitly.
- Combining `approval: enabled` with `operation-id` (`optional` or `required`) on the same table fails model load, because a diverted write ends in an error that would roll back both the pending row and the operation record.

### 3. Host registration

No extra service or module registration is required. Both `AddBifrostQL` and `AddBifrostEndpoints` register `ApprovalInterceptMutationHook` automatically, and the GraphQL schema emits `approve` and `reject` as soon as at least one table declares `approval: enabled`.

## Queue and decide a pending change

Two root mutations appear on the schema once any table is approval-gated:

```graphql
approve(pendingChangeId: ID!): Boolean!
reject(pendingChangeId: ID!, reason: String!): Boolean!
```

### 1. Requester submits a gated write

The requester sends an ordinary mutation against the gated table:

```graphql
mutation {
  orders(update: { id: 42, status: "refunded" })
}
```

The gate commits one `pending` row to `pending_changes`, skips the target `UPDATE`, and returns a GraphQL error with `extensions.code` set to `PENDING_APPROVAL` (see [Error codes](/BifrostQL/reference/graphql-api/#error-codes)):

```json
{
  "data": {
    "orders": null
  },
  "errors": [
    {
      "message": "Change to 'dbo.orders' requires approval: it was submitted as a pending change (state 'pending') and is pending approval — it is not applied until approved.",
      "extensions": {
        "code": "PENDING_APPROVAL"
      }
    }
  ]
}
```

The error message does not include the new `pending_changes.id`. You can confirm the target row is still unchanged by querying it directly:

```graphql
query {
  orders(_primaryKey: ["42"]) {
    data {
      id
      status
    }
  }
}
```

BifrostQL does not emit webhooks, `IMutationObserver` notifications, workflow triggers, or CDC outbox events when a write is diverted into `pending_changes`. Approvers discover queued work by querying `pending_changes` (or through a host-owned polling or notification job).

### 2. Approver lists the queue

An approver queries `pending_changes` to inspect waiting rows and obtain the `id`:

```graphql
query {
  pending_changes(filter: { state: { _eq: "pending" } }) {
    data {
      id
      table
      op
      intended_payload
      requester
      state
    }
    total
  }
}
```

### 3. Approver approves or rejects the change

Send `approve` as its own GraphQL document using the `id` from the queue:

```graphql
mutation {
  approve(pendingChangeId: 17)
}
```

A successful approval returns:

```json
{
  "data": {
    "approve": true
  }
}
```

Query `orders(_primaryKey: ["42"])` again to confirm `status` is now `"refunded"`, and query `pending_changes(_primaryKey: ["17"])` to confirm `state` is `"approved"` with `approver` and `decided_at` populated.

To reject a change instead, send `reject` in a separate GraphQL document with a non-blank reason:

```graphql
mutation {
  reject(pendingChangeId: 17, reason: "Discount exceeds the desk limit")
}
```

A successful rejection returns:

```json
{
  "data": {
    "reject": true
  }
}
```

A rejection reason is required and a blank reason is refused, because the reason is the audit record of why the write never ran.

### How approval replays the write

Approval reloads the stored payload and routes one intent through `IMutationIntentExecutor` under the requester's projected identity. Every transformer therefore sees the write it would have seen originally: tenant scoping, row scope (when backed by projected keys), soft delete, field encryption, and state-machine checks all apply to the replay. The requester stays the audit actor: `created-by`/`updated-by`/`deleted-by` columns and the change-history actor name the person who asked for the change. The approver is recorded on the decision itself (`pending_changes.approver` and `decided_at`) and never widens the replay.

For a delete, the replay clears the stored value map and re-runs the logical delete with only its primary key, letting the pipeline decide hard versus soft delete from the table's own metadata.

The replayed data write and the `pending → approved` stamp share one transaction. The `UPDATE` is guarded on `state = 'pending'`, so a change decided concurrently rolls the replayed write back rather than applying twice.

### Who may decide

`approve` and `reject` run the same authorization checks, in this order:

1. **Tenant match.** The caller's tenant claim (under the model's `tenant-context-key`, default `tenant_id`) must equal the `tenant` recorded when the change was queued. A change from another tenant, or any tenant-scoped change when the caller has no tenant claim, answers `"The pending change was not found."` — the same answer as an id that does not exist, so ids cannot be used to probe other tenants. A change queued by a requester with no tenant claim has no tenant and skips this step. A row whose `tenant` disagrees with the tenant in its stored `requester_context` was not written by the gate and is refused the same way.
2. **Requester present and state still `pending`.** A row missing its `requester` value cannot be decided (this is checked as the row is loaded, ahead of the tenant match), and a row that is no longer `pending` is refused.
3. **Self-approval check.** When `self-approve: false`, the requester may not decide their own change. Both sides of this check use the policy subject (`user_id` in the user context): `pending_changes.requester` stores the requester's `user_id`, and the decider's `user_id` is read the same way. `user-audit-key` names only the audit actor, so pointing it at another claim (such as `email`) does not let a requester approve their own change.
4. **Approver role.** The caller must hold the table's configured `approver-role`.
5. **Target table policy.** The caller must pass the target table's authorization policy for the queued operation (`insert` checks `create`, `update` checks `update`, `delete` checks `delete`).

Rejection runs the identical check set, so a caller who cannot approve a change cannot reject it either.

Reading a row in `pending_changes` and deciding it use different policy actions: queue reads check that the caller holds the table's `approver-role` and has `read` permission on that table, whereas `approve` and `reject` check the table policy for the queued write verb (`create`, `update`, or `delete`). A reviewer who can read a table but is denied `delete` on it can see a pending delete in the queue, yet `approve` and `reject` will refuse it.

| Check | Failure condition | Error message |
|---|---|---|
| Lookup and tenant | Id does not exist, caller is in another tenant, or row `tenant` disagrees with stored `requester_context` | `The pending change was not found.` |
| Requester present | Stored `requester` column is null | `The pending change is missing its requester identity.` |
| State | Row is already `approved`, `rejected`, or `expired` | `The pending change has already been decided.` |
| Concurrent approval race | Row changed state before the replay's before-commit stamp ran | `The pending change could not be transitioned to approved (it was already decided or removed); the approval is refused and the replayed write is rolled back.` |
| Self-approval | `self-approve: false` and decider `user_id` equals `requester` | `The requester cannot approve their own change.` |
| Approver role | Caller does not hold the table's `approver-role` | `The caller is not an approval-role holder.` |
| Target policy | Table policy denies the queued action (`create`, `update`, or `delete`) | `The caller is not authorized to approve this change.` |
| Target policy error | Table policy throws `InvalidOperationException` during evaluation | `The approval policy could not be evaluated.` |
| Rejection reason | `reject` called with empty or whitespace `reason` | `A rejection reason is required.`, raised as an `ArgumentException` rather than a coded GraphQL error, so the client may see a generic resolver error |

## Expiry

`ApprovalDecisionService.ExpireAsync` moves a `pending` row to `expired` using the same `WHERE state = 'pending'` transition guard as `approve` and `reject`, setting `approver` to `NULL`, `decided_at` to UTC now, and `reason` to the supplied text:

```csharp
public Task ExpireAsync(
    long pendingChangeId,
    string reason,
    CancellationToken cancellationToken = default)
```

Expiry is a **trusted host operation**, distinct from user `approve` and `reject` decisions:

- It takes no decider identity and runs no tenant, self-approval, `approver-role`, or target-table policy checks.
- It requires a non-blank `reason`; a null, empty, or whitespace reason throws `ArgumentException` (`"An expiry reason is required."`).
- It requires the row to still be `pending`; an already-decided row throws `BifrostExecutionError` (`"The pending change has already been decided."`).

BifrostQL ships no expiry sweeper and no expiry-window metadata key, and approval never infers expiry from a timestamp. A host that wants pending changes to lapse must call `ExpireAsync` on its own schedule.

`ApprovalDecisionService` is not registered directly in DI. Resolve `PathCache<Inputs>` and `IMutationIntentExecutor` from DI, read `"model"` (`IDbModel`) and `"connFactory"` (`IDbConnFactory`) from the endpoint's cached inputs, and construct `ApprovalDecisionService` (passing `endpoint:` on multi-endpoint hosts):

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Approval;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using GraphQL;
using Microsoft.Extensions.Hosting;

public sealed class PendingChangeExpiryJob(
    PathCache<Inputs> paths,
    IMutationIntentExecutor mutations) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var inputs = await paths.GetFirstValueAsync();
        if (inputs is null
            || !inputs.TryGetValue("model", out var modelObj) || modelObj is not IDbModel model
            || !inputs.TryGetValue("connFactory", out var factoryObj) || factoryObj is not IDbConnFactory connFactory)
            return;

        var decisions = new ApprovalDecisionService(model, connFactory, mutations);
        // Pass each stale pending_changes.id selected by your scheduler query:
        await decisions.ExpireAsync(pendingChangeId: 17, reason: "Approval window elapsed", stoppingToken);
    }
}
```

On a multi-endpoint host, look up a specific endpoint with `await paths.GetValueAsync("/graphql/sales")` and pass `endpoint: "/graphql/sales"` to `ApprovalDecisionService`.

## Batch and TreeSync behavior

Each action in a gated batch (`<table>_batch`) creates its own `pending_changes` row inside the batch transaction. None of the batch's target writes apply, and after committing the pending rows the batch returns `PENDING_APPROVAL`.

TreeSync (`sync` and `save`) evaluates each node independently:

- **Standard TreeSync (no operation id).** A gated node is queued in `pending_changes` and is not written to its target table, while ungated nodes processed in the same transaction still commit. A mixed gated/ungated tree therefore has **partial application**: an ungated parent can be committed while its gated child remains pending. Use an entirely gated tree when a workflow requires every node to wait for approval.
- **Operation-id-recording TreeSync (`save` with an operation id).** If a tree that records an operation id reaches any approval-gated node, BifrostQL refuses the diversion with `OPERATION_ID_UNSUPPORTED` (`"This write requires approval, so it cannot record an operation id."`) and rolls back the entire tree. Neither the ungated nodes nor a `pending_changes` row are committed.

## Lifecycle

A row in `pending_changes` starts in `pending` and has three legal terminal transitions:

- `pending → approved`
- `pending → rejected`
- `pending → expired`

All three transitions run through the single `WHERE state = 'pending'` guarded `UPDATE` described in [How approval replays the write](#how-approval-replays-the-write), so a terminal row can never be decided again and two concurrent decisions cannot both succeed.

## The queue is read-only to every API

Once any table is approval-gated, `pending_changes` rejects writes from every mutation entry point, regardless of its metadata: GraphQL insert/update/delete, batch (including the bulk path), nested `sync` and `save`, filtered update, file mutations, and protocol adapters and MCP through `IMutationIntentExecutor`. Each direct write fails with `ACCESS_DENIED` (`"Access denied: the approval queue is written only by approve and reject."`), enforced by the same guard that protects change-history and deferred-effects tables.

Only the approval gate inserts rows into `pending_changes`, and only `approve`, `reject`, and `ExpireAsync` transition them. Every queued row therefore comes from the gate, every user decision (`approve` or `reject`) passes the authorization checks in [Who may decide](#who-may-decide), and host-driven expiry passes the reason and `pending`-state checks in [Expiry](#expiry).

Reads stay published so requesters and approvers can query the queue. Every read of `pending_changes` is scoped by two ANDed rules:

- **Tenant rule.** A caller sees only rows whose `tenant` equals their tenant claim (under `tenant-context-key`). A caller with no tenant claim sees only rows queued without a tenant (`tenant IS NULL`).
- **Audience rule.** Inside that tenant, a caller sees only their own queued changes (`requester` equals their `user_id`) and changes targeting gated tables they could review (they hold the table's `approver-role` and the table's policy allows `read`). Anonymous callers have no `user_id`, so they see only tables they could review.

Because the queue stores each change's intended payload and the requester's roles and permissions, a tenant member who is neither the requester nor a reviewer of that table sees no rows for it. BifrostQL applies this read scope automatically across every read surface, regardless of which filter transformers the host registered. A read policy on `pending_changes` (for example `policy-actions: read[manager]`) narrows reads further; `approve` and `reject` do not require any write grant on `pending_changes`.

The 11 columns of `pending_changes` are `id`, `table`, `op`, `intended_payload`, `requester`, `tenant`, `requester_context`, `state`, `approver`, `decided_at`, and `reason`.

:::note[Optional state-machine metadata]
`PendingChangeStore.StateMachineMetadata()` provides metadata describing the `pending → approved | rejected | expired` states for tools or readers inspecting the table. No write to `pending_changes` runs through `StateMachineMutationTransformer`, because direct writes to the queue are blocked.
:::

## Maker-checker approval versus Deferred-Effects HITL

| Aspect | Maker-checker approval | [Deferred-Effects HITL](/BifrostQL/guides/deferred-effects/) |
|---|---|---|
| Is the data live before review? | No. The write waits in `pending_changes` and never touches the target table until approved. | Yes. The write commits immediately and is visible to ordinary reads. |
| What is held? | The row mutation itself. Rejection discards the pending row; `self-approve: false` enforces separation of duties. | Downstream CDC outbox events (`hold-events: until-approved`). Rejection runs a compensating undo against live data. |
| When to use | Unapproved values must stay invisible in the target table. | Data must be live immediately while external side effects wait for human confirmation. |

## Related

- [Deferred and Reversible Change Sets](/BifrostQL/guides/deferred-effects/) — the live-data alternative for holding downstream effects.
- [Metadata-Defined State Machines](/BifrostQL/guides/state-machines/) — optional metadata describing the same lifecycle states.
- [Authorization Policies](/BifrostQL/guides/authorization/) — the policy evaluated on every `approve` and `reject` decision.
- [Approval Metadata Keys](/BifrostQL/reference/metadata-keys/#approval) — validator rules for `approval`, `approver-role`, and `self-approve`.
