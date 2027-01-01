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

The three `state-audit` keys can also be set on `:root`, as the default for every state-machine table; a table's own value wins.

If a table sets any other state-machine key, all four required keys (`state-column`, `initial-state`, `states`, and `transitions`) must be present. See the [Metadata Key Reference](/BifrostQL/reference/metadata-keys/#state-machine) for the generated allow-list.

| Key | Syntax | Required | Default | Load-time validation |
|---|---|---|---|---|
| `state-column` | Database column name | Yes (with any state-machine key) | None | Column must exist on the table (`state column does not exist`). |
| `initial-state` | Single state name | Yes | None | Must be non-empty and listed in `states` (`Invalid state-machine metadata.`). |
| `states` | Comma-separated state names | Yes | None | Must contain at least one state (`Invalid state-machine metadata.`). |
| `transitions` | `\|`- or `;`-separated `from->to[grants]@event` entries; `[grants]` and `@event` are optional | Yes | `[grants]` omitted = open to any caller; `@event` omitted = `StateTransitioned` | At least one transition; `from` and `to` must be in `states`; malformed `[...]` or blank/duplicate `@` fails load (`Invalid state-machine metadata.`). |
| `transition-not-by` | Comma-separated `from->to:column` rules | No | None | Each `from->to` must be declared in `transitions`, and may be listed once per column; `column` must exist (`author column does not exist`) and either declare `populate: created-by` or be a `transition-actors` column recording the transition's from state (`author column must declare populate: created-by, or be a 'transition-actors' column ...`). |
| `transition-not-by-messages` | `\|`-separated `from->to = Sentence.` entries | No | None | Each entry needs `=` and a sentence, names a transition that has a `transition-not-by` rule, and appears once. |
| `transition-actors` | Comma-separated `state:column` entries | No | None | The state must be in `states`; the column must exist, be nullable, have no database default, and not be a key, the state column or a `populate` column; a column appears once; the model must set `:root { user-audit-key }`. |
| `state-audit` | `after-commit` or `in-transaction` | No | `after-commit` | Another value fails load. See [Commit the audit row with the transition](#commit-the-audit-row-with-the-transition). |
| `state-audit-table` | `schema.table` or a bare table name | No | `audit_log` | Needs `state-audit: in-transaction`; the table must exist and be another table. |
| `state-audit-columns` | Comma-separated `field=column` entries | No | The `audit_log` columns | Needs `state-audit: in-transaction`; each column must exist, and every required column of the audit table must be listed. |

Use `|` between transitions in metadata rule strings. Semicolons separate properties outside backticks, so `|` keeps the transition list inside one property.

Each transition entry has three parts:

- `from->to` (required): source and target states, both listed in `states`.
- `[grant1,grant2]` (optional): comma-separated grants, each a role or a permission; the caller must hold at least one (or the model's `:root { policy-admin-role }`). When omitted, any caller allowed by table policies may take the transition.
- `@event` (optional): event name passed to transition observers as `StateTransitionInfo.EventName` and written to `audit_log.summary` by the default audit observer. When omitted, it defaults to `StateTransitioned`.

## How transitions are enforced

State comparisons against `states`, `initial-state`, and `transitions` are case-insensitive. A blank or `null` state value, or any value not listed in `states`, is rejected.

- **Inserts:** when an insert supplies the state column, BifrostQL accepts only `initial-state`. When an insert omits the state column, the state-machine check is skipped and BifrostQL does not assign `initial-state`; give the column a database `DEFAULT` matching `initial-state`. (A [`transition-actors`](#who-moved-the-row-into-a-state) record treats such an insert as starting in `initial-state`.)
- **Updates:** BifrostQL reads the current row, compares the existing state to the requested state, and accepts only a configured transition. Updating other fields without sending the state column is allowed, and writing the current state back is allowed (still guarded against concurrent changes below).
- **Deletes:** state-machine rules do not apply to `delete` mutations (including soft-delete rewrites); gate deletes with `policy-actions`.
- **Batch and filtered updates:** `<table>_batch` and `delta` mutations on a state-machine table run inside one transaction, enforce each row's transition and roll back the entire batch on any illegal transition or `CONFLICT`. On PostgreSQL, large batches of updates and deletes [share their statements](/BifrostQL/reference/bulk-batch-performance/#updates-and-deletes-with-a-state-machine); elsewhere the rows are written one by one. Filtered set-updates (`updateWhere`) are rejected on state-machine tables; use the batch mutation instead.
- **Nested saves:** a `save` or `sync` judges each updated row as a single-row update does, against its stored state. One refused transition rolls the whole tree back. This works from v0.4.56; v0.4.55 and earlier refuse every transition in a `save` or `sync`.

The current-state read runs inside the update's transaction and takes the dialect's update lock (`WITH (UPDLOCK)` on SQL Server, `FOR UPDATE` on PostgreSQL and MySQL; SQLite serializes writers), so a concurrent transition of the same row waits instead of validating against the same stale state. The `UPDATE` also re-checks the state it was validated from: `state = <loaded state>` is ANDed into its `WHERE`. If the row left that state (or disappeared) between the read and the write, the update affects no rows and fails with a `CONFLICT` error and rolls back, rather than applying a transition nobody validated. This holds for state-preserving updates too — writing `open` over a row that just moved to `review` would be an unvalidated `review -> open`. Reload the row and retry on `CONFLICT`.

Qualifiers in `[]` are grants, matched by the same rule as a `policy-actions` bracket: the caller's roles and permissions, including permissions your [grant resolver](/BifrostQL/guides/authentication/#loading-grants-per-request-igrantresolver) adds (`submitted->approved[orders.approve]`). A role and a permission with the same name both satisfy the qualifier. Permissions count from v0.4.56; v0.4.55 and earlier read the roles alone. `_policyGrants` does not list transition qualifiers; add one to `policy-extra-grants` if a profile editor should offer it. The role the model names in `:root { policy-admin-role }` bypasses policy and state-machine role checks, matching the rest of the [authorization pipeline](/BifrostQL/guides/authorization/#the-admin-role); with no such key, no role does.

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

An illegal transition (such as `pending` to `deceased`) or a transition requested without a qualifying grant fails with the generic message and `extensions.code: "VALIDATION_FAILED"`:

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
        "code": "VALIDATION_FAILED"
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

On `submitted -> approved`, BifrostQL reads the row's `created_by` inside the update's transaction and compares it with the caller's audit actor, the claim named by `:root { user-audit-key }` (the same value `populate: created-by` stamps). The comparison ignores case and compares UUIDs and numbers as values. The column must declare `populate: created-by` (or be a [`transition-actors`](#who-moved-the-row-into-a-state) record), or model load fails: a column the client writes would let the author name someone else, and `updated-by` names the last editor, not the author.

If the caller's actor equals the stored author, the transition is refused with the generic message above, or with the rule's own sentence (see [Say what to do next](#say-what-to-do-next)). The rule holds for the role named by `:root { policy-admin-role }` too, since separation of duties is the point of it. It fails closed: a caller with no audit actor, or a row whose author column is empty, is refused, because separation cannot be shown. The named transition must be declared in `transitions` and the column must exist, or the model fails to load.

`_availableTransitions` leaves out a transition this rule would refuse the caller, by the same comparison (see [Query the allowed next states](#query-the-allowed-next-states)).

### Who moved the row into a state

`created_by` names only the row's creator. When a row can go back and be submitted again (`submitted -> open -> submitted`), whoever resubmitted it is not its creator, and a rule on `created_by` alone lets them approve it. `transition-actors` keeps a record of everyone who moved the row into a state, for `transition-not-by` to name:

```text
main.week_submissions {
  state-column: status;
  initial-state: submitted;
  states: open,submitted,approved;
  transitions: submitted->open[approver]|open->submitted|submitted->approved[approver]|approved->open[approver];
  transition-actors: submitted:submitted_by;
  transition-not-by: submitted->approved:created_by, submitted->approved:submitted_by
}
main.week_submissions.created_by { populate: created-by }
:root { user-audit-key: user_id }
```

`submitted_by` is BifrostQL's column: a nullable column with no default (`jsonb` on PostgreSQL, `json` on MySQL, text elsewhere) that holds a JSON array of audit actors, such as `["member-7","pm-2"]`. In the write's own transaction, with the row locked:

- an insert into `submitted` records `[caller]`; an insert into any other state records `[]`. An insert that leaves out the state column counts as `initial-state`;
- an update into `submitted` adds the caller to the list; every other write keeps it;
- a null record stays null, because the earlier entrants are unknown; and an update into `submitted` by a caller with no audit actor sets it null;
- a value the client sends for the column is dropped on every write, the admin role's included. An update that writes nothing else is refused: `The update writes only a field the server records. Leave it out and send the fields to change.`

A `transition-not-by` rule may name such a column for a transition out of the state it records, and a transition may list several columns: every one must clear the caller. A record clears a caller only when it lists at least one actor and none is theirs (compared as for `created_by`). A null record, an empty list and anything that is not a JSON array of strings or numbers refuse everyone with the generic message.

So in the example, a person who submitted the week, or resubmitted it at any point, cannot approve it; nor can its creator. A row with no record (made before the column existed, or written by a tool outside BifrostQL that set it null) is approved by nobody until it is deleted and submitted afresh as a new row. A writer outside BifrostQL that inserts a row, or moves it into the state, should write its actor into the record or set it null.

The record is evidence kept on the row for as long as the row exists. Change history cannot stand in for it: history starts only when it is turned on, and an operator prunes it.

### Say what to do next

The refusal is generic by default. `transition-not-by-messages` gives a rule a sentence that tells the caller why and what to do, separated by `|` because a sentence may hold commas:

```text
main.week_submissions {
  ...
  transition-not-by-messages: submitted->approved = You are recorded as this week's submitter, so another approver has to approve it.
}
```

The sentence answers only a caller whom a listed column names: the stored author, or an actor the record lists. Every other refusal keeps `State transition is not permitted.`: an undeclared transition, a missing grant, an unknown author, an empty or missing record, and a caller with no audit actor. The error code is `VALIDATION_FAILED` for every one of these refusals.

## Query the allowed next states

Every table with a state machine exposes an `_availableTransitions` field that returns the target states the current caller may move that row to, filtered by the caller's grants and by `transition-not-by`:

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

`_availableTransitions` returns `[String!]` — the reachable next states from the row's current state, with the qualifier checks applied. A caller holding `:root { policy-admin-role }` sees the full set of role-gated transitions; a caller with no qualifying grant sees `[]`. When the row's state column is `null` or empty, `_availableTransitions` returns `null` rather than `[]`. Build action buttons from this list.

It also leaves out a transition a `transition-not-by` rule would refuse the caller, by the write's own comparison: the author column or record names the caller, the author or record is unknown, or the caller has no audit actor. The field reads the rule's columns itself, so the query need not select them. They are read under the caller's column rules: a column the caller may not read is masked, which leaves the rule's transitions out, and one whose `deny-mode` is `refuse` refuses the field. The offer is read with the row and can be stale by the time the caller acts; the write judges again under the row lock.

## Audit trail

By default the audit row is written after the transition commits, so a failure can lose it. To make the two commit together, see [Commit the audit row with the transition](#commit-the-audit-row-with-the-transition).

Accepted state transitions emit a `StateTransitionInfo` event after the database update commits. The default server observer (`StateTransitionAuditObserver`) writes an `audit_log` row through `IBifrostWorkflowExecutor` using an internal engine marker, so the audit insert runs through BifrostQL's mutation pipeline and passes policy grants on `audit_log` even when clients only hold `read` access, or none.

The `audit_log` table must exist in the database with the columns `StateTransitionAuditObserver` writes:

| Column | Value written |
|---|---|
| `action` | `<schema>.<table>.<from>-><to>`, built from `StateTransitionInfo.Entity` (for example `main.members.pending->active`) |
| `entity_type` | `StateTransitionInfo.Entity` — the schema-qualified table name (for example `main.members`) |
| `entity_id` | The row's full primary key serialized as a JSON object (for example `{"member_id":2}`), matching the change-history trail so composite keys include every key column |
| `actor_user_id` | The caller's `user_id` claim (`"anonymous"` when absent), parsed as an integer when numeric. Use a text column where a user id can be text: a numeric one refuses the value and the row is lost |
| `summary` | The transition's `@event` suffix, or `"StateTransitioned"` when no `@event` is declared |
| `created_at` | UTC timestamp formatted `yyyy-MM-dd HH:mm:ss` |
| `tenant_id` | Written only when the model's `tenant-context-key` resolves a non-null tenant value for the request (parsed as an integer when numeric) |

The default audit action format is:

```text
<schema>.<table>.<from>-><to>
```

For example, changing `main.members.status` from `pending` to `active` writes `main.members.pending->active`.

Observers run after the state-changing transaction has committed. If `audit_log` does not exist or an observer throws, `StateTransitionObservers` catches the failure and continues; the committed state transition is not rolled back. The failure is logged as an error that names the observer and the transition. If you register the observers yourself, pass the logger, as in the snippet below.

### Commit the audit row with the transition

`state-audit: in-transaction` writes the audit row on the connection and transaction of the `UPDATE`, after it changed the row. If the audit row cannot be written, the transition rolls back and answers "This change could not be recorded in its audit log, so it was not made."; an update that changes no row, or no state, writes none. It holds on single-row updates, upserts, `_batch`, `save`, `sync` and server operations, one row per transition. The key is available from v0.4.56; v0.4.55 and earlier always write the row after the commit.

```text
:root { state-audit: in-transaction }
```

That writes to `audit_log` in the shape above. A table can name its own audit table and columns:

```text
main.members {
  state-audit: in-transaction;
  state-audit-table: main.member_moves;
  state-audit-columns: `entity-id=member_key, actor=moved_by, from=old_status, to=new_status, at=moved_at, reason=reason`
}
```

| Field | Value written |
|---|---|
| `action` | `<schema>.<table>.<from>-><to>` |
| `entity` | `<schema>.<table>` |
| `entity-id` | The full primary key as a JSON object |
| `actor` | The caller's user id, or `anonymous` |
| `tenant` | The caller's tenant, or null |
| `from`, `to` | The state before and after |
| `event` | The transition's `@event`, or `StateTransitioned` |
| `at` | UTC time of the write, in a column with or without a time zone |
| `reason` | The caller's `_transitionReason`, or null |

The list replaces the default one, so name every column you want filled. A field with nothing to record (no tenant, no reason) leaves its column to the column's default, or null. A value is cast to its column's type: an actor id that is not a number cannot go into an `INT` column, and then the transition fails.

**Reasons.** Mapping `reason` adds a `_transitionReason: String` argument to the table's mutation fields:

```graphql
mutation {
  members(update: { memberId: 2, status: "inactive" }, _transitionReason: "Moved away")
}
```

A reason holds up to 2000 characters, or the column's length when shorter; a longer one is refused, and no error repeats it. If the column is `NOT NULL` without a default, a transition without a reason is refused. One reason covers every transition of a batch or save, and the argument is on the field of the table that maps it: a `save` rooted at another table has none. An insert or a write that changes no state ignores it, and a write held for approval keeps it for the row written on approval. Server code sets the user-context key `TransitionReason.UserContextKey` instead.

A trigger on the audit table that drops the row counts as a failure too, so a table that routes its rows elsewhere with such a trigger cannot be the target. The exception is an `INSTEAD OF` trigger on SQL Server, which reports the row as inserted whatever the trigger does with it. Codes you list in `db-error-passthrough` pass on the audit table's own errors as well.

In versions after NuGet `0.4.1326`, the audit table is closed to API callers, for reading and writing, until a rule in the base metadata names it without a wildcard: `main.member_moves { policy-actions: read }` opens it for reading, and no rule opens updates or deletes. On earlier versions, give it `policy-actions: read` or `visibility: hidden`, so that no caller can add or change a row. BifrostQL writes this row itself, so the audit table's policies, tenant filter and `populate` columns do not apply to it, and the table may be `visibility: hidden`. `StateTransitionAuditObserver` writes nothing for a transition audited this way; other transition observers still run after the commit.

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
