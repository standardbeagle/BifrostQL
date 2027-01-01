---
title: "Undo Committed Writes with Deferred Change Sets"
description: "Mark a table deferrable to capture a reverse delta with every write, undo a change set through GraphQL, and hold its CDC events until release or approval."
---

Deferred effects make a committed write reversible. Every mutation transaction against a
table marked `deferrable` records one **change set**—a durable record of the transaction
and its per-row reverse deltas—inside the same transaction as the write, so a later `undo`
mutation can replay the inverse through the mutation pipeline. Tables that also declare
`hold-events` park their CDC events until the undo window closes or a reviewer approves
the change set.

## Prerequisites and store tables

Both store tables, `change_sets` and `change_set_deltas`, must exist in the database and
must not be marked `visibility: hidden` before any table
declares `deferrable`. Model loading rejects a missing store table or a missing column.

Direct writes to `change_sets` and `change_set_deltas` are refused with `ACCESS_DENIED` on
every mutation entry point; only the deferred-effects hook and undo/release engines write
them. In versions after NuGet `0.4.1326`, `change_sets` is served for reading only where the
endpoint's base metadata names the table, without a wildcard, and lists `read`:

```text
dbo.change_sets { tenant-filter: tenant; policy-actions: read }
```

Add that rule where clients look up change set IDs, and leave out `tenant-filter` on a
single-tenant database. It works on earlier versions too. A profile can close the table
and never opens it. `undo`, the review queue and the release pass need no rule.

`change_set_deltas` holds full before and after row images, has no
tenant column, and is not covered by the tracked tables' policies, so every API read of it
(GraphQL, aggregates, joins, and the protocol adapters) is refused with `ACCESS_DENIED`
("Access denied by authorization policy."), whatever transformers the host registers. The hook
and the undo, release and review engines reach both tables with direct SQL, so neither the
refusal nor table policy affects them.

- **`change_sets`** (`MetadataKeys.Deferred.ChangeSet.Column`): `id`, `state`,
  `undo_window_expires_at`, `requester`, `tenant`, `tables`, `created_at`, `applied_at`,
  and `reversed_at`. The `tables` column holds a JSON array of the `schema.name` values
  the change set touched. `requester` is the writer's policy subject (`user_id`), the
  identity `self-approve: false` compares the reviewer against.
- **`change_set_deltas`** (`MetadataKeys.Deferred.ChangeSetDelta.Column`): `id`,
  `change_set_id`, `table`, `pk`, `op`, `inverse_op`, `before_image`, `after_image`, and
  `created_at`. Primary keys and images are JSON so composite keys and full inverse data
  remain representable.

### Store table DDL

SQL Server:

```sql
CREATE TABLE dbo.change_sets (
    id                     BIGINT IDENTITY(1,1) PRIMARY KEY,
    state                  NVARCHAR(32)  NOT NULL,
    undo_window_expires_at DATETIME2     NOT NULL,
    requester              NVARCHAR(256) NULL,
    tenant                 NVARCHAR(128) NULL,
    tables                 NVARCHAR(MAX) NOT NULL,
    created_at             DATETIME2     NOT NULL,
    applied_at             DATETIME2     NULL,
    reversed_at            DATETIME2     NULL
);
CREATE INDEX IX_change_sets_held_expiry
    ON dbo.change_sets (state, undo_window_expires_at, id);
CREATE INDEX IX_change_sets_held_tenant
    ON dbo.change_sets (state, tenant);

CREATE TABLE dbo.change_set_deltas (
    id            BIGINT IDENTITY(1,1) PRIMARY KEY,
    change_set_id BIGINT        NOT NULL REFERENCES dbo.change_sets (id),
    [table]       NVARCHAR(256) NOT NULL,
    pk            NVARCHAR(MAX) NOT NULL,
    op            NVARCHAR(16)  NOT NULL,
    inverse_op    NVARCHAR(16)  NOT NULL,
    before_image  NVARCHAR(MAX) NULL,
    after_image   NVARCHAR(MAX) NULL,
    created_at    DATETIME2     NOT NULL
);
CREATE INDEX IX_change_set_deltas_change_set
    ON dbo.change_set_deltas (change_set_id, id DESC);
-- Only where retention purges deferrable tables, see "Rows a purge erased":
CREATE INDEX IX_change_set_deltas_table
    ON dbo.change_set_deltas ([table]) INCLUDE (inverse_op, op, pk, created_at);
```

PostgreSQL:

```sql
CREATE TABLE public.change_sets (
    id                     BIGSERIAL   PRIMARY KEY,
    state                  TEXT        NOT NULL,
    undo_window_expires_at TIMESTAMPTZ NOT NULL,
    requester              TEXT        NULL,
    tenant                 TEXT        NULL,
    tables                 TEXT        NOT NULL,
    created_at             TIMESTAMPTZ NOT NULL,
    applied_at             TIMESTAMPTZ NULL,
    reversed_at            TIMESTAMPTZ NULL
);
CREATE INDEX ix_change_sets_held_expiry
    ON public.change_sets (state, undo_window_expires_at, id);
CREATE INDEX ix_change_sets_held_tenant
    ON public.change_sets (state, tenant);

CREATE TABLE public.change_set_deltas (
    id            BIGSERIAL   PRIMARY KEY,
    change_set_id BIGINT      NOT NULL REFERENCES public.change_sets (id),
    "table"       TEXT        NOT NULL,
    pk            TEXT        NOT NULL,
    op            TEXT        NOT NULL,
    inverse_op    TEXT        NOT NULL,
    before_image  TEXT        NULL,
    after_image   TEXT        NULL,
    created_at    TIMESTAMPTZ NOT NULL
);
CREATE INDEX ix_change_set_deltas_change_set
    ON public.change_set_deltas (change_set_id, id DESC);
-- Only where retention purges deferrable tables, see "Rows a purge erased":
CREATE INDEX ix_change_set_deltas_table
    ON public.change_set_deltas ("table");
```

### Outbox columns for held events

If any table also uses `hold-events`, add two nullable columns—`state` and
`change_set_id`—to your CDC outbox table (in addition to the nine standard outbox columns).
Model load fails when a table with `hold-events` emits events to an outbox that lacks either column:

```sql
-- SQL Server
ALTER TABLE dbo.__outbox ADD
    state         NVARCHAR(32) NULL,
    change_set_id BIGINT       NULL;
CREATE INDEX IX___outbox_change_set
    ON dbo.__outbox (change_set_id, state);

-- PostgreSQL
ALTER TABLE public.__outbox
    ADD COLUMN state         TEXT   NULL,
    ADD COLUMN change_set_id BIGINT NULL;
CREATE INDEX ix___outbox_change_set
    ON public.__outbox (change_set_id, state);
```

A held event keeps its row's place in line. Until its change set is released or
undone, the dispatcher holds back every later event for the same row (the same
`aggregate` and primary key), just as it holds back a key whose delivery failed.
On release the key's events go out in `id` order, the held one first. An undone
change set's held events are discarded and stop blocking.

## Metadata

A reversible table declares `deferrable`, `undo-window`, `concurrency-token`, and
`history`, and can optionally park outbound CDC events with `hold-events`:

```text
dbo.orders {
  deferrable: enabled;
  undo-window: 90d;
  hold-events: enabled;
  concurrency-token: version;
  history: enabled;
}
```

To require human approval before parked CDC events release, set
`hold-events: until-approved` alongside `approver-role` and (for separation of duties)
`self-approve: false`. Ensure `:root` also declares `history-table` and `outbox-table`:

```text
:root {
  history-table: dbo.__history;
  outbox-table: dbo.__outbox;
}

dbo.orders {
  deferrable: enabled;
  undo-window: 90d;
  hold-events: until-approved;
  approver-role: manager;
  self-approve: false;
  concurrency-token: version;
  history: enabled;
  emit-events: insert,update,delete;
}
```

| Key | Required | Valid values | Default | Effect | Model-load error on invalid value |
|---|---|---|---|---|---|
| `deferrable` | To opt in | `enabled` | Off | Captures change sets and reverse deltas; emits `undo` | `'deferrable' on '<schema>.<table>' must be 'enabled'.` |
| `undo-window` | Yes (when `deferrable` is set) | Positive integer + `d` (days) or `h` (hours), e.g. `90d`, `12h` | None | Sets `undo_window_expires_at` on each change set | `'undo-window' on '<schema>.<table>' has an invalid duration '<token>': <detail>. Use a positive integer followed by 'd' (days) or 'h' (hours), e.g. '90d' or '12h'.` |
| `hold-events` | No | `enabled`, `until-window`, `until-approved` | None (events dispatch immediately) | `enabled` and `until-window` park CDC events until `undo_window_expires_at`; `until-approved` parks them until approved or rejected | `'hold-events' on '<schema>.<table>' must be 'until-window' or 'until-approved' when present.` |
| `concurrency-token` | Yes (when `deferrable` is set) | Existing version column name | None | Prevents an undo from overwriting a newer write | `requires 'concurrency-token' so a reversal cannot overwrite a newer change` |
| `history` | Yes (when `deferrable` is set) | `enabled`, or any operation list that includes both `update` and `delete` | None | Captures the full-row before-image used to build reverse deltas | `requires 'history' to record update and delete (configured: '<value>'); ...` (and combining with `history-columns` fails: `cannot combine with 'history-columns'; ...`) |
| `approver-role` | Yes (when `hold-events` is `until-approved`) | Role or permission grant name | None | Grant required to call `approveDeferredChangeSet` or `rejectDeferredChangeSet` | `'hold-events: until-approved' on '<schema>.<table>' requires an 'approver-role': without one no reviewer can approve or reject the held change.` |
| `self-approve` | No | `true`, `yes`, `on`, `1`, `enabled` or `false`, `no`, `off`, `0`, `disabled` | `true` | When `false`, refuses approval or rejection if the reviewer's `user_id` equals `change_sets.requester` | Not checked at model load without `approval: enabled`; only falsy tokens block self-approval |

`deferrable` requires `history` to record both `update` and `delete` (`history: enabled`
qualifies) over all columns. Model loading rejects a partial operation subset such as
`history: insert` and rejects combining `deferrable` with `history-columns`, because the
undo path reconstructs reverse deltas from the history hook's full-row before-image.

## Undo a change set

`undo` is emitted whenever any table is `deferrable`.

### Round trip: write, find the change set id, undo

Table mutations return only the affected key or row count, not the generated change set id.
A client discovers the `changeSetId` either by querying the `change_sets` table
(opened by the [rule above](#prerequisites-and-store-tables))
or, for `hold-events: until-approved` tables, by reading `deferredReviewQueue`.

1. Run a write against a `deferrable` table:

```graphql
mutation {
  orders(update: { id: 1007, status: "cancelled", version: 3 })
}
```

```json
{
  "data": {
    "orders": 1007
  }
}
```

2. Read the change set created for that transaction from `change_sets`. This query takes the newest `held` one; on a busy system also filter on `requester`:

```graphql
query {
  change_sets(filter: { state: { _eq: "held" } }, sort: [id_desc], limit: 1) {
    data {
      id
      state
      tables
      created_at
      undo_window_expires_at
    }
  }
}
```

```json
{
  "data": {
    "change_sets": {
      "data": [
        {
          "id": 42,
          "state": "held",
          "tables": "[\"dbo.orders\"]",
          "created_at": "2026-07-11T22:04:11Z",
          "undo_window_expires_at": "2026-10-09T22:04:11Z"
        }
      ]
    }
  }
}
```

3. Reverse the change set with `undo`:

```graphql
mutation {
  undo(changeSetId: 42) {
    changeSetId
    undoneRows
    conflictRows
    alreadyUndone
    conflicts { table key reason }
  }
}
```

```json
{
  "data": {
    "undo": {
      "changeSetId": "42",
      "undoneRows": 1,
      "conflictRows": 0,
      "alreadyUndone": false,
      "conflicts": []
    }
  }
}
```

### Reversal rules and concurrency

Undo reverses a whole change set. Each delta routes its inverse through
`IMutationIntentExecutor`, so tenant scoping, policy, soft delete, audit columns, and
field encryption apply to the reversal exactly as they applied to the original write.

The change set itself is tenant-scoped too. The engine loads and claims it only when its
`tenant` equals the caller's tenant claim (under the model's `tenant-context-key`), and a
caller with no tenant claim reaches only change sets recorded without one. A change set of
another tenant answers `"The deferred change set was not found."`, the same as an id that
does not exist, and its state never moves, so ids cannot be used to probe or disturb other
tenants.

Before it runs anything, the undo also checks that the caller may write every table in the
change set: each inverse is put to the same table-level refusals a normal write meets
(`policy-actions` grants, column write rules and `writable-values`, the tenant claim, and the
claims `policy-write-scope` reads). If any table refuses, the whole undo is refused with
`"The caller may not undo this deferred change set."` (`extensions.code`: `ACCESS_DENIED`).
The message names no table. Nothing runs: no inverse, no claim, no held event settled, and
the set keeps its state, so a colleague in the same tenant without the grant cannot use
`undo` to block the owner's undo. Row-level scopes (`policy-row-scope`, a row outside the
caller's `policy-write-scope`, `auto-filter`) are not checked up front. A row out of the
caller's reach looks to the write path like a row that is gone, so such rows are still
reported per row (see below).

The captured concurrency token travels with each inverse. A row that changed since capture
fails its optimistic-concurrency check and counts in `conflictRows` instead of being
overwritten.

Each inverse finds its row by the primary key and that token, never by the rest of the
captured image:

| Original write | Inverse | Row matched by | Columns written |
|---|---|---|---|
| Insert | Delete | Primary key + post-insert token | None |
| Update (and soft delete) | Restore in place | Primary key + post-update token | Every captured column, NULLs included |
| Hard delete | Re-insert | None (the row is gone) | Every captured column, NULLs included |

So NULL columns in the captured row never stop an undo. Drift is detected only through the
token: every write through BifrostQL advances it, but a direct SQL `UPDATE` that leaves it
unchanged is not seen. Have such writers advance the token, or use a database-managed token
such as a SQL Server `rowversion`.

### Conflicts and refusals

An undo never stops at a row it cannot reverse. It leaves that row as it is, records it, and
goes on to the next one. Each row's inverse runs in its own transaction, so a refused row is
rolled back alone and the rows already undone stay undone. A set with any such row ends
`partial`, and each row appears in `conflicts` with the code that refused it:

| `reason` | The row's inverse was refused because |
|---|---|
| `CONFLICT` | The row changed since the write (its concurrency token moved), is gone, is outside the caller's tenant or policy scope, or a re-inserted row collides with a unique key |
| `FOREIGN_KEY_VIOLATION` | Other rows still reference the row an undone insert would delete (checked before the delete, see below), or a re-inserted row references one that is gone |
| `CHECK_VIOLATION` | The restored values break a `CHECK` constraint |
| `EXCLUSION_VIOLATION` | The restored row overlaps another under an exclusion constraint (PostgreSQL) |
| `VALIDATION_FAILED` | A trigger refused it with a code listed in `db-error-passthrough` |
| `ACCESS_DENIED` | The caller may write the table but not this row: it is outside their `policy-write-scope`, or it is their own row and the inverse writes a `policy-self-deny` field. (A caller who may not write a table in the set at all is refused the whole undo before any row runs, see [Reversal rules and concurrency](#reversal-rules-and-concurrency).) |
| `INVALID_VALUE` | A captured value no longer reads as its column's type |
| `ERASED` | A retention purge erased the row, so there is nothing to restore it from (see [Rows a purge erased](#rows-a-purge-erased)) |
| A code your model declares | The row has closed since, under [`policy-write-when`](/BifrostQL/guides/authorization/#close-a-row-to-further-writes), or a trigger refused it with a [`db-refusal`](/BifrostQL/guides/mutations/#answering-a-triggers-refusal-with-a-code) prefix |

```json
{
  "data": {
    "undo": {
      "changeSetId": "43",
      "undoneRows": 11,
      "conflictRows": 1,
      "alreadyUndone": false,
      "conflicts": [
        { "table": "dbo.clients", "key": "{\"id\":7}", "reason": "FOREIGN_KEY_VIOLATION" }
      ]
    }
  }
}
```

Undoing an insert deletes the row, and a database would cascade that delete through
`ON DELETE CASCADE` (or `SET NULL`) children written since: undoing a project import would
delete the time entries tracked against the project, and the token cannot see it because the
project itself never changed. So before it deletes an inserted row, the undo checks every
table with a foreign key to it, and while any row there still references it, the row is left
in place as a `FOREIGN_KEY_VIOLATION` conflict. Rows the same change set inserted do not
block it: they replay first, newest first, so they are already gone. The check counts the
foreign keys in the model (database constraints and declared app-schema keys, not
name-based relationships) to tables in the model, sees every row regardless of tenant or
policy, and runs just before the delete, so a referencing row written in the instant between
the two is not seen.

`table` is the schema-qualified table and `key` the row's primary key as a JSON object, both
as the change set recorded them. To reverse a conflicted row, resolve the cause (for example,
move or remove the rows that reference it) and write the change yourself: a `partial` set is
not replayed.

A failure that is not about the row stops the undo instead: the database cannot be reached
(`CONNECTION_FAILED`), a statement timed out (`STATEMENT_TIMEOUT`), the database raised an
error no narrower code describes (`DATABASE_ERROR`, which includes a trigger whose code is
not listed in `db-error-passthrough`), or the stored delta is unusable. `undo` answers that
error and the set stays `undoing`. Call `undo` again once the five-minute claim lease has
passed: it skips the rows already reversed, meets refused rows again and reports them, and
finishes the rest. List a trigger's refusal code in `db-error-passthrough` so a refusal ends
the undo as a conflict rather than stopping it.

### Rows a purge erased

A retention purge that removes a row for good (`retain`, or `ttl` on a table without
`soft-delete`) erases it from the undo store too. In the transaction that deletes the row:

- No change set and no delta is recorded, so the purge itself cannot be undone.
- Every older delta of the row loses its `before_image` and `after_image`, and its
  `inverse_op` becomes `erased`. Its table, primary key and `op` stay.
- On a table with `hold-events`, the purge's own `delete` event is not held. It still waits
  behind earlier held events of the same row.

If the purge rolls back, all of that rolls back with it. A `ttl` that soft-deletes the row
erases nothing: it is recorded like any other write and can be undone.

`undo` and `rejectDeferredChangeSet` pass an erased row over, report it in `conflicts` with
the reason `ERASED`, and reverse the other rows of the set, which ends `partial`. That holds
when the key has been used again as well: the new row is left alone. The caller still needs
the grants to write the erased row's table and columns. `writable-values` is not checked for
it, because the values are gone.

In versions after NuGet `0.4.1326`, rows that the database removes with the purged row through
`ON DELETE CASCADE` [are erased in the same way](/BifrostQL/guides/retention/#rows-removed-by-a-cascade).

The primary key stays in the delta, as it does in the history's `erase` entry. Don't use a
personal value, such as an email address, as the key of a table whose rows must be erased.

Each purged row reads the keys of its table's deltas. The index on the `table` column above
keeps that to the deltas of one table.

#### Clear the store by the history

`bifrost undo-scrub` brings the undo store in line with the history: it reads the `erase`
entries of your history tables and clears the deltas written before each one. Run it once
after an upgrade, and after you restore the undo store from a backup:

```bash
bifrost undo-scrub --config bifrostql.json
```

The config file must hold the server's metadata rules, because they name the history tables.
After an upgrade, run it once every server is on the new version. You can run it again at
any time, for example on a schedule. A key that was used again after the erasure keeps the
deltas of its new row. From .NET, call `DeferredErasedRows.ClearRecordedErasuresAsync`.

In versions after NuGet `0.4.1326` it also clears rows that went with an erased row through
`ON DELETE CASCADE`, level by level. It finds them by the undo store itself: the row's last image before the erasure references the
erased row's primary key, and the row is gone. It cannot find a row when

- its deltas do not hold the foreign key, or the key references other columns than the primary key;
- a table between the two is not `deferrable`, so that nothing records the link;
- the parent's history has no `erase` entry, because the parent's table keeps no history;
- a trigger deleted it.

It changes the undo store only. The history entries of such a row stay as they are.

It does not find a row whose erasure left no `erase` entry, which happens with a custom
history writer that records none. It also does not remove a row that an undo already put
back in its table. Such a row comes back with its old `ttl` or `soft-delete` date, so the
next retention pass erases it again, with its deltas. Don't delete it with an ordinary
mutation: that records its values once more.

#### What the outbox keeps

An erasure does not change the CDC outbox. The payloads of the row's earlier events stay
there, and so do the `compensate` events of an undo, which copy those payloads. Delete old
outbox rows on your own schedule if they carry personal data, and remember that consumers
keep their own copies.

### Change set states and transitions

| State | Meaning | Valid transitions |
|---|---|---|
| `held` | Written inside the mutation transaction; undo window is open (or awaiting approval) | `held -> undoing` (by `undo` before `undo_window_expires_at`, or by `rejectDeferredChangeSet` at any time); `held -> released` (by timed release after `undo_window_expires_at` for non-approval holds, or by `approveDeferredChangeSet`) |
| `released` | Parked CDC events were moved to `pending` and `applied_at` was stamped | `released -> undoing` (by `undo`; already-dispatched events receive `compensate` events) |
| `undoing` | An undo runner holds the lease in `reversed_at` and is replaying inverses newest first | `undoing -> undone` (when `conflictRows == 0`); `undoing -> partial` (when `conflictRows > 0`) |
| `undone` | Terminal; every delta reversed | None. Calling `undo` again returns `undoneRows: 0`, `conflictRows: 0`, `alreadyUndone: true` without changing state |
| `partial` | Terminal; at least one row was left in place (see [Conflicts and refusals](#conflicts-and-refusals)) | None. Calling `undo` again fails with `"The deferred change set is not available for undo."` and changes nothing |

Timed release runs only when the model declares an `outbox-table` and that table has the `state` column. Without one, a change set stays `held` after its window passes, and `undo` then fails as expired.

An interrupted undo resumes: the engine probes each delta and skips inverses already
applied. A fault on one row interrupts it the same way (see
[Conflicts and refusals](#conflicts-and-refusals)). A `held` change set whose `undo_window_expires_at` has passed fails `undo` with
`"The deferred change set undo window has expired."`, while a resumed `undoing` set, a
`released` set, and a rejected approval hold all proceed.

Only one request runs an undo at a time. While a set is `undoing`, its `reversed_at` column
holds the running undo's claim stamp, renewed before each delta and before the final state
write. A resume takes the set over only when that stamp is older than five minutes, the
lease an interrupted undo leaves behind. A second request that arrives while an undo is
live fails with `CONFLICT` (`"The deferred change set undo is already in progress."`), and
a runner whose claim was taken over stops with the same error instead of writing the final
state. After the undo settles, `reversed_at` is the time it finished.

## Review queue

When any table uses `hold-events: until-approved`, BifrostQL emits `deferredReviewQueue`,
`approveDeferredChangeSet`, and `rejectDeferredChangeSet`:

```graphql
query {
  deferredReviewQueue { changeSetId requester tenant tables createdAt }
}

mutation {
  approveDeferredChangeSet(changeSetId: 42)
}
```

Example responses:

```json
{
  "data": {
    "deferredReviewQueue": [
      {
        "changeSetId": "42",
        "requester": "user-19",
        "tenant": "acme",
        "tables": ["dbo.orders"],
        "createdAt": "2026-07-11T22:04:11Z"
      }
    ]
  }
}
```

```json
{
  "data": {
    "approveDeferredChangeSet": true
  }
}
```

To reject a held change set, call `rejectDeferredChangeSet(changeSetId: ID!)`, which runs
the compensating undo and suppresses its parked events:

```graphql
mutation {
  rejectDeferredChangeSet(changeSetId: 42) {
    changeSetId
    undoneRows
    conflictRows
    alreadyUndone
    conflicts { table key reason }
  }
}
```

```json
{
  "data": {
    "rejectDeferredChangeSet": {
      "changeSetId": "42",
      "undoneRows": 1,
      "conflictRows": 0,
      "alreadyUndone": false,
      "conflicts": []
    }
  }
}
```

Queue entries are tenant-scoped (a reviewer with no tenant claim sees the change sets
recorded without a tenant, which is every change set on a host without tenants), require
`PolicyAction.Read` on every affected table, and are omitted when configuration or policy
evaluation fails; each omission is logged as a warning with the change set id.

`approveDeferredChangeSet` and `rejectDeferredChangeSet` require `PolicyAction.Read`,
`PolicyAction.Update`, and the table's `approver-role` grant on every affected table, and
honor `self-approve: false`. When any check fails—or when the change set does not exist,
belongs to another tenant, or is no longer `held`—`approveDeferredChangeSet` returns
`false` and `rejectDeferredChangeSet` returns `null` rather than throwing an error.

The edit-db editor does not expose undo or review controls; call the GraphQL fields
directly.

### GraphQL surface and error reference

| Field | Kind | Arguments | Return type | Emitted when |
|---|---|---|---|---|
| `undo` | Mutation | `changeSetId: ID!` | `DeferredUndoResult!` | Any table sets `deferrable: enabled` |
| `deferredReviewQueue` | Query | None | `[DeferredReviewItem!]!` | Any table sets `hold-events: until-approved` |
| `approveDeferredChangeSet` | Mutation | `changeSetId: ID!` | `Boolean!` | Any table sets `hold-events: until-approved` |
| `rejectDeferredChangeSet` | Mutation | `changeSetId: ID!` | `DeferredUndoResult` | Any table sets `hold-events: until-approved` |

```graphql
type DeferredUndoResult {
  changeSetId: ID!
  undoneRows: Int!
  conflictRows: Int!          # the length of conflicts
  alreadyUndone: Boolean!
  conflicts: [DeferredUndoConflict!]!
}

type DeferredUndoConflict {
  table: String!              # schema-qualified, as the change set recorded it
  key: String!                # the row's primary key, a JSON object
  reason: String!             # the error code that refused the row's inverse
}
```

| Condition | `undo` | `approveDeferredChangeSet` | `rejectDeferredChangeSet` |
|---|---|---|---|
| Not found or belongs to another tenant | Error `"The deferred change set was not found."` (default code `BIFROST_EXECUTION_ERROR`) | Returns `false` | Returns `null` |
| Undo already in progress (live 5-minute lease) | Error `"The deferred change set undo is already in progress."` (`extensions.code`: `CONFLICT`) | Returns `false` (state is `undoing`, not `held`) | Returns `null` (state is `undoing`, not `held`); error `"The deferred change set undo is already in progress."` (`extensions.code`: `CONFLICT`) if the undo started after authorization |
| Undo window expired on a `held` set | Error `"The deferred change set undo window has expired."` (default code `BIFROST_EXECUTION_ERROR`) | Proceeds (releases events) | Proceeds (runs compensating undo) |
| State is `partial` or claim raced | Error `"The deferred change set is not available for undo."` (default code `BIFROST_EXECUTION_ERROR`) | Returns `false` | Returns `null` (or error if raced after authorization) |
| Missing `PolicyAction.Read`, `PolicyAction.Update`, or `approver-role`; or `self-approve: false` refused | Not checked by `undo` | Returns `false` | Returns `null` |
| The caller may not write a table in the change set (its `policy-actions` grant for the inverse, a column write rule, the tenant claim, or a `policy-write-scope` claim) | Error `"The caller may not undo this deferred change set."` (`extensions.code`: `ACCESS_DENIED`); state and held events unchanged | Not checked (approval writes no row) | Error `"The caller may not undo this deferred change set."` (`extensions.code`: `ACCESS_DENIED`); state and held events unchanged |

## Held CDC events and their release

A table that declares `hold-events` writes its outbox rows with `state: pending_hold`.
The CDC dispatcher only picks up rows in `pending` or with no state, so held events stay
invisible to subscribers until the change set settles.

- **Timed release.** A detached-loop hosted service polls every five seconds, flips
  each `held` change set whose undo window has passed to `released`, and moves its outbox
  rows from `pending_hold` to `pending`. Change sets held `until-approved` are excluded.
  One pass claims at most 100 change sets, oldest id first, with set-based updates, so a
  backlog after downtime is released in short transactions over the following passes.
- **Approved release.** `approveDeferredChangeSet` releases one change set through the same
  path.
- **Suppression on undo.** Undoing a change set moves its undispatched rows to
  `suppressed`. Events that already went out cannot be recalled, so the engine inserts one
  `compensate` event per dispatched row, in the same transaction and at most once, letting
  subscribers unwind what they acted on.

The release service resolves its model per pass and logs and retries on failure, so a bad
pass never stops the host.

## How apply-then-reverse works

Deferred changes use apply-then-reverse. The original mutation applies through the normal
mutation pipeline immediately, while a durable `change_sets` row and its
`change_set_deltas` reverse data are stored atomically with it. An undo applies the named
inverse operation from the stored pre-image, subject to the undo window and concurrency
checks.

Apply-then-reverse avoids the parallel pending-state read model that stage-then-apply
requires, where normal reads would diverge from the database's committed state. It keeps
the existing write, audit, authorization, and history semantics authoritative.

### Delta capture

`DeferredDeltaMutationHook` implements `IInTransactionMutationHook` and runs inside the
mutation transaction, so a change set and its deltas commit atomically with the write they
describe. The hook is registered unconditionally and returns immediately for any table
that is not `deferrable`.

One change set covers one mutation transaction. A batch or a nested TreeSync write records
several deltas against a single `change_sets` row, and every table it touches is appended
to the `tables` column.

Each delta records the reverse of the write:

| `op` | `inverse_op` | Inverse data |
|---|---|---|
| `insert` | `delete` | `after_image` |
| `update` | `restore` | `before_image` |
| `delete` | `restore` | `before_image` |

The before-image comes from the history hook, which is why `deferrable` requires `history`
to record `update` and `delete` over all columns (no `history-columns` subset). For a
write that leaves a row in place, the hook re-reads the stored row to record a true
`after_image`, so defaults, triggers, and generated concurrency tokens are part of the
undo contract. A write whose before-image is missing throws rather than storing a delta it
cannot reverse. A purge that erases its row records no delta, see
[Rows a purge erased](#rows-a-purge-erased).

### Compensating review versus maker-checker approval

An `until-approved` event hold adds a review queue to this live-data model; it does not
turn the mutation into maker-checker approval. The requester's database write is already
committed and visible to ordinary reads. Approval releases its parked outbox events.
Rejection runs the stored inverse through the normal mutation pipeline as a compensating
write, so concurrency drift can produce conflicts or a partial reversal.

Held rows are still live: deferred effects add no read filter. If a row is edited again
inside an open undo window, the later change captures a newer concurrency token. Reversals
therefore have LIFO semantics for overlapping rows: undo the newest change first; attempting
an older overlapping undo after a newer reversal is an explicit conflict rather than a silent
overwrite. Within one change set the inverses also replay newest first, so a child row
written after its parent (a tree sync, a batch) is removed before the parent it references.
Timed expiry never releases an `until-approved` hold; only an authorized approval
does, while a rejection suppresses its parked events as part of the compensating undo.

By contrast, maker-checker keeps a proposed write outside the authoritative tables until
an approver accepts it. Approval applies the proposal for the first time; rejection
discards pending data. Applications that require unapproved values to remain invisible must
use maker-checker approval rather than the deferred review queue.

## Related

- [Emitting Change Events from Tables](/BifrostQL/guides/cdc-events/) — configuring the
  outbox these holds park events in.
- [GraphQL Insert, Update, Upsert, Delete](/BifrostQL/guides/mutations/#optimistic-concurrency) —
  configuring the `concurrency-token` column deferred undo requires.
- [Recording Row Change History](/BifrostQL/guides/change-history/) — the before-image
  trail capture depends on.
- [Maker-Checker Approval for Row Edits](/BifrostQL/guides/approval-workflows/) — the
  model to use when unapproved values must stay invisible.
- [Row and Column Authorization Policies](/BifrostQL/guides/authorization/) — configuring
  the `policy-actions` grants checked on review and undo.
