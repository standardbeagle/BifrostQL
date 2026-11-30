---
title: "State Machines in BifrostQL: Row Lifecycle Metadata"
description: "Enforce row status transitions in BifrostQL table metadata with role gates, separation of duties, _availableTransitions queries, and audit logging."
---

BifrostQL can enforce row lifecycle rules from table metadata. A state machine names the state column, the initial insert state, the allowed states, and the transitions that may move a row from one state to another.

State machines run inside the mutation transformer pipeline, so direct GraphQL requests, workflow mutations, and generated UI calls all use the same checks.

## Configure a state machine

Add the state-machine keys to a table metadata rule:

```text
main.members {
  state-column: status;
  initial-state: pending;
  states: pending,active,inactive,deceased;
  transitions: pending->active[officer,admin]@member.activated|active->inactive[officer,admin]@member.inactivated|inactive->active[admin]@member.reactivated|active->deceased[officer,admin]@member.deceased|inactive->deceased[officer,admin]@member.deceased
}
```

If a table sets any state-machine key, all four required keys (`state-column`, `initial-state`, `states`, and `transitions`) must be present. See the [Metadata Key Reference](/BifrostQL/reference/metadata-keys/#state-machine) for the generated allow-list.

| Key | Syntax | Required | Default | Load-time validation |
|---|---|---|---|---|
| `state-column` | Database column name | Yes (with any state-machine key) | None | Column must exist on the table (`state column does not exist`). |
| `initial-state` | Single state name | Yes | None | Must be non-empty and listed in `states` (`Invalid state-machine metadata.`). |
| `states` | Comma-separated state names | Yes | None | Must contain at least one state (`Invalid state-machine metadata.`). |
| `transitions` | `\|`- or `;`-separated `from->to[roles]@event` entries; `[roles]` and `@event` are optional | Yes | `[roles]` omitted = open to any caller; `@event` omitted = `StateTransitioned` | At least one transition; `from` and `to` must be in `states`; malformed `[...]` or blank/duplicate `@` fails load (`Invalid state-machine metadata.`). |
| `transition-not-by` | Comma-separated `from->to:column` rules | No | None | Each `from->to` must be declared in `transitions` and appear at most once; `column` must exist (`author column does not exist`) and declare `populate: created-by` (`author column must declare populate: created-by`). |

Use `|` between transitions in metadata rule strings. Semicolons separate properties outside backticks, so `|` keeps the transition list inside one property.

Each transition entry has three parts:

- `from->to` (required): source and target states, both listed in `states`.
- `[role1,role2]` (optional): comma-separated roles; the caller must hold at least one listed role (or the model's `:root { policy-admin-role }`). When omitted, any caller allowed by table policies may take the transition.
- `@event` (optional): event name passed to transition observers as `StateTransitionInfo.EventName` and written to `audit_log.summary` by the default audit observer. When omitted, it defaults to `StateTransitioned`.

## How transitions are enforced

State comparisons against `states`, `initial-state`, and `transitions` are case-insensitive. A blank or `null` state value, or any value not listed in `states`, is rejected.

- **Inserts:** when an insert supplies the state column, BifrostQL accepts only `initial-state`. When an insert omits the state column, the state-machine check is skipped and BifrostQL does not assign `initial-state`; give the column a database `DEFAULT` matching `initial-state`.
- **Updates:** BifrostQL reads the current row, compares the existing state to the requested state, and accepts only a configured transition. Updating other fields without sending the state column is allowed, and writing the current state back is allowed (still guarded against concurrent changes below).
- **Deletes:** state-machine rules do not apply to `delete` mutations (including soft-delete rewrites); gate deletes with `policy-actions`.
- **Batch and filtered updates:** `<table>_batch` and `delta` mutations on a state-machine table bypass the bulk fast path and run row by row inside one transaction, enforcing each row's transition and rolling back the entire batch on any illegal transition or `CONFLICT`. Filtered set-updates (`updateWhere`) are rejected on state-machine tables; use the batch mutation instead.

The current-state read runs inside the update's transaction and takes the dialect's update lock (`WITH (UPDLOCK)` on SQL Server, `FOR UPDATE` on PostgreSQL and MySQL; SQLite serializes writers), so a concurrent transition of the same row waits instead of validating against the same stale state. The `UPDATE` also re-checks the state it was validated from: `state = <loaded state>` is ANDed into its `WHERE`. If the row left that state (or disappeared) between the read and the write, the update affects no rows and fails with a `CONFLICT` error and rolls back, rather than applying a transition nobody validated. This holds for state-preserving updates too — writing `open` over a row that just moved to `review` would be an unvalidated `review -> open`. Reload the row and retry on `CONFLICT`.

Role qualifiers in `[]` are checked against the authenticated user context. The role the model names in `:root { policy-admin-role }` bypasses policy and state-machine role checks, matching the rest of the [authorization pipeline](/BifrostQL/guides/authorization/#the-admin-role); with no such key, no role does.

Rejected mutations return a generic error:

```text
State transition is not permitted.
```

The message intentionally omits table, state, and role details so raw GraphQL callers cannot use transition failures to discover the lifecycle configuration.

### Mutation examples and error responses

A permitted transition by an `officer` (moving member `2` from `pending` to `active`) returns the updated row's primary key:

```graphql
mutation {
  members(update: { member_id: 2, status: "active" })
}
```

```json
{
  "data": { "members": 2 }
}
```

An illegal transition (such as `pending` to `deceased`) or a transition requested without a qualifying role fails with the generic message and the default `extensions.code`, `BIFROST_EXECUTION_ERROR`:

```graphql
mutation {
  members(update: { member_id: 2, status: "deceased" })
}
```

```json
{
  "data": { "members": null },
  "errors": [
    {
      "message": "State transition is not permitted.",
      "extensions": {
        "code": "BIFROST_EXECUTION_ERROR"
      }
    }
  ]
}
```

If another writer changes the row's state or deletes it between the current-state read and the `UPDATE`, the transaction rolls back and returns `extensions.code: "CONFLICT"`:

```json
{
  "data": { "members": null },
  "errors": [
    {
      "message": "The concurrency token no longer matches — the row was modified or removed since it was read. Reload and retry.",
      "extensions": {
        "code": "CONFLICT"
      }
    }
  ]
}
```

On `CONFLICT`, re-query the row (including `_availableTransitions`) to read its current state before retrying the mutation.

### The approver is not the author

```text
main.claims {
  state-column: status;
  initial-state: draft;
  states: draft,submitted,approved;
  transitions: draft->submitted|submitted->approved[manager];
  transition-not-by: submitted->approved:created_by
}
main.claims.created_by { populate: created-by }
:root { user-audit-key: user_id }
```

On `submitted -> approved`, BifrostQL reads the row's `created_by` inside the update's transaction and compares it with the caller's audit actor, the claim named by `:root { user-audit-key }` (the same value `populate: created-by` stamps). The comparison ignores case and compares UUIDs and numbers as values. The column must declare `populate: created-by`, or model load fails: a column the client writes would let the author name someone else, and `updated-by` names the last editor, not the author.

If the caller's actor equals the stored author, the transition is refused with the generic message above. The rule holds for the role named by `:root { policy-admin-role }` too, since separation of duties is the point of it. It fails closed: a caller with no audit actor, or a row whose author column is empty, is refused, because separation cannot be shown. The named transition must be declared in `transitions` and the column must exist, or the model fails to load.

`_availableTransitions` applies role checks only. It still lists a transition that `transition-not-by` will refuse to the row's author.

## Query the allowed next states

Every table with a state machine exposes an `_availableTransitions` field that returns the target states the current caller may move that row to, filtered by the caller's roles:

```graphql
{
  members {
    data {
      memberId
      status
      _availableTransitions   # e.g. ["active", "inactive"] for an officer
    }
  }
}
```

`_availableTransitions` returns `[String!]` — the reachable next states from the row's current state, with role checks applied. A caller holding `:root { policy-admin-role }` sees the full set; a caller with no qualifying role sees `[]`. When the row's state column is `null` or empty, `_availableTransitions` returns `null` rather than `[]`. Build action buttons from this list. It applies role checks only, so a `transition-not-by` rule can still refuse the row's author.

## Audit trail

Accepted state transitions emit a `StateTransitionInfo` event after the database update commits. The default server observer (`StateTransitionAuditObserver`) writes an `audit_log` row through `IBifrostWorkflowExecutor` using an internal engine marker, so the audit insert runs through BifrostQL's mutation pipeline and passes policy grants on `audit_log` even when clients only hold `read` access.

The `audit_log` table must exist in the database with the columns `StateTransitionAuditObserver` writes:

| Column | Value written |
|---|---|
| `action` | `<schema>.<table>.<from>-><to>`, built from `StateTransitionInfo.Entity` (for example `main.members.pending->active`) |
| `entity_type` | `StateTransitionInfo.Entity` — the schema-qualified table name (for example `main.members`) |
| `entity_id` | The row's full primary key serialized as a JSON object (for example `{"member_id":2}`), matching the change-history trail so composite keys include every key column |
| `actor_user_id` | The caller's `user_id` claim (`"anonymous"` when absent), parsed as an integer when numeric |
| `summary` | The transition's `@event` suffix, or `"StateTransitioned"` when no `@event` is declared |
| `created_at` | UTC timestamp formatted `yyyy-MM-dd HH:mm:ss` |
| `tenant_id` | Written only when the model's `tenant-context-key` resolves a non-null tenant value for the request (parsed as an integer when numeric) |

The default audit action format is:

```text
<schema>.<table>.<from>-><to>
```

For example, changing `main.members.status` from `pending` to `active` writes `main.members.pending->active`.

Observers run after the state-changing transaction has committed. If `audit_log` does not exist or an observer throws, `StateTransitionObservers` catches the failure and continues; the committed state transition is not rolled back. The default registration gives `StateTransitionObservers` no logger, so the failure is not logged; register it with a logger, as in the snippet below, to see it.

### Customizing transition observers

By default, `AddBifrostQL` registers `StateTransitionObservers` with `StateTransitionAuditObserver` and `WorkflowTriggerHost`. To add a custom `IStateTransitionObserver` or disable default `audit_log` writes, replace the `StateTransitionObservers` singleton after `AddBifrostQL`:

```csharp
builder.Services.AddSingleton<StateTransitionObservers>(sp => new StateTransitionObservers(
    new IStateTransitionObserver[]
    {
        new MyTransitionObserver(),
        // Omit StateTransitionAuditObserver to disable default audit_log inserts,
        // or keep it alongside custom observers:
        // new StateTransitionAuditObserver(sp.GetRequiredService<IBifrostWorkflowExecutor>()),
        sp.GetRequiredService<WorkflowTriggerHost>(),
    },
    sp.GetService<ILogger<StateTransitionObservers>>()));
```

## Membership Manager example

Alongside the `main.members` lifecycle shown in [Configure a state machine](#configure-a-state-machine), the Hosted SPA Membership Manager sample defines a second lifecycle model for `main.events`:

```text
main.events {
  state-column: status;
  initial-state: draft;
  states: draft,published,cancelled;
  transitions: draft->published[event_manager,admin]@event.published|published->cancelled[event_manager,admin]@event.cancelled|draft->cancelled[event_manager,admin]@event.cancelled
}
```

With these rules, a member cannot move from `pending` to `deceased`, and only a caller with the `admin` role can move `inactive` back to `active`.

## See also

- [Authorization Policies](/BifrostQL/guides/authorization/) — `policy-admin-role`, table actions, and row/column rules.
- [Metadata-Driven Database Workflows](/BifrostQL/guides/workflows/) — workflows triggered by `on-state-transition` events.
- [Workflow Mutations and Audit Trail](/BifrostQL/guides/workflow-mutations/) — sidecar workflow endpoints and the `audit_log` table schema.
- [Record and Query Row Change History](/BifrostQL/guides/change-history/) — in-transaction before/after column history.
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/#state-machine) — complete allow-list of state-machine metadata keys.
