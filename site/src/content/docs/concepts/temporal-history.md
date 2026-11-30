---
title: "Field-Level Change History for SQL Tables"
description: "Record who changed which column, from what value to what value, and when. BifrostQL writes each history row in the same transaction as the change."
---

The audit-column module stamps who touched a row last. Field-level change history for
SQL tables records which fields changed, from what value to what value, by whom, and
when — one history row per recorded mutation, written in the same database transaction
as the change itself, so the trail can never disagree with the data.

This is the trail LOB and admin apps need for dispute resolution, field-level rollback,
and the "who set this to `cancelled` on Tuesday?" question. For step-by-step setup, see
[Recording Row Change History](/BifrostQL/guides/change-history/).

:::note
Change history records single-row, batch, and nested TreeSync writes in the same
transaction as each change. Each history-enabled table using the built-in `table` writer
gets a generated `<table>History` trail read field — see
[Reading the trail](/BifrostQL/guides/change-history/#6-reading-the-trail). Point-in-time
(`asOf`) reads are not available.
:::

## Metadata

A table opts in by naming the operations it records. The history rows go to a table you
name — either a shared one for the whole model, or a per-table one — or to a custom
`IHistoryWriter` plugin.

```text
dbo.orders {
  history: insert,update,delete;
  history-table: dbo.orders_history;
  history-columns: status,total
}

:root {
  history-table: dbo.__history
}
```

### Table-level keys

- **`history`** — comma-separated list of operations recorded: `insert`, `update`,
  `delete` (case-insensitive), or the single token `enabled` meaning all three.
  Presence of this key is what opts the table in. A subset is allowed — `history: update`
  is the common "track field edits only" case.
- **`history-table`** — qualified name of *this* table's history table. Overrides the
  model-level default.
- **`history-columns`** — comma-separated allow-list of columns whose changes are
  recorded. Omit it to track every column. Narrowing keeps noisy columns (a
  `last_seen_at` heartbeat) and columns you would rather not duplicate out of the trail.
  Every named column must exist.
- **`history-writer`** — name of the `IHistoryWriter` plugin that stores this table's
  changes, overriding the model-level default. Omitted, it defaults to `table` (the
  built-in writer). Any other value selects a host-registered `IHistoryWriter` by `Name`
  (case-insensitive); such a table cannot set `history-table` and gets no generated
  `<table>History` field. See
  [Writing to your own audit table](/BifrostQL/guides/change-history/#writing-to-your-own-audit-table).

### Model-level keys

- **`history-table`** — the shared default history table (e.g. `dbo.__history`) used by
  every history-enabled table that does not override it.
- **`history-writer`** — the default `IHistoryWriter` name for every history-enabled
  table that does not override it. Defaults to `table`.

## Per-table or shared?

Both are supported, and both use the same column contract; choosing between them affects
only routing and partitioning:

| | Shared (`:root { history-table: dbo.__history }`) | Per-table (`dbo.orders { history-table: dbo.orders_history }`) |
|---|---|---|
| Setup | One table for the whole model. | One table per tracked table. |
| Retention / purge | One policy, one job. | Per-table policies (purge `orders` history on a different clock than `patients`). |
| Growth | One hot table; the `entity` column discriminates. | Growth is isolated per table; indexes stay narrow. |
| Access control | One grant surface. | Grant history access per table (a compliance role can read `patients_history` alone). |

Start shared. Split a table out when its retention, volume, or access control diverges —
the metadata change is one key and the writer needs no code change.

## History table schema

Because BifrostQL publishes an existing database, you create the history table yourself.
Shared or per-table, it must expose this column contract (validated at model load):

| Column | Purpose |
|--------|---------|
| `id` | Surrogate primary key, monotonic — defines trail order. |
| `entity` | Qualified source table, e.g. `dbo.orders`. Constant in a per-table history table; the discriminator in a shared one. |
| `entity_id` | JSON object of the changed row's canonicalized primary-key columns, supporting single and composite keys. |
| `op` | `insert`, `update`, `delete`, or `erase` (for a right-to-erasure tombstone). |
| `actor` | User id from the audit user-context (`user-audit-key`). Nullable: system and unauthenticated writes have no actor. |
| `changed_at` | Write timestamp. |
| `before` | JSON pre-image of the tracked columns. Null on `insert` and `erase`. |
| `after` | JSON post-image of the tracked columns. Null on `delete` and `erase`. |
| `changed_columns` | JSON array of the tracked columns that actually differed (empty `[]` on `erase`). |

### Key canonicalization

Each primary-key value in `entity_id` is written in its column's canonical form so a
write addressed by the string-typed `_primaryKey` argument records the same `entity_id`
as the insert, and trail lookups and erasures reach every trail row of the entity:

- **Integer**: JSON number (`"05"` and `"5.0"` record `5`).
- **Decimal and float**: JSON number; decimals strip trailing zeros (`5.00` records `5`).
- **Boolean**: `true` or `false`.
- **UUID**: lower-case GUID string.
- **Date-time (without offset)**: round-trip `o` text with full fractional seconds (for
  example `2026-03-01T12:00:00.1000000`).
- **Date-time with offset**: UTC instant in round-trip `o` text (for example
  `2026-03-01T10:00:00.0000000+00:00`).
- **Date**: `yyyy-MM-dd`.
- **Time (without offset)**: `HH:mm:ss.fffffff`.
- **Text, binary, time with zone, rowversion, and other types**: recorded as given.

### Tenant-scoped tables

If a tracked table declares `tenant-filter`, its history table must carry one additional
column with the same name as the tracked table's tenant column (for example
`tenant_id`). Every trail row materializes the row's tenant value into that column — the
after-image value on `insert` or `update`, and the before-image value on `delete` — even
when `history-columns` excludes the tenant column from `before` and `after`. That column
lets `<table>History` authorize reads with a plain column predicate.

The tenant column name cannot match any of the nine contract columns (`id`, `entity`,
`entity_id`, `op`, `actor`, `changed_at`, `before`, `after`, `changed_columns`). A
shared history table serving tracked tables with different tenant column names must
carry all of them as nullable columns, or split those tables out with per-table
`history-table` overrides. See
[Tenant-scoped tables](/BifrostQL/guides/change-history/#4-tenant-scoped-tables-add-the-scope-column).

### System-table access rules

Every resolved history target (the model-level `history-table` default and any per-table
override) is a hidden system table: it has no root query field, no aggregate or pivot
field, no mutation field, and no join or link navigation in the generated GraphQL
schema. Protocol-adapter intent executors (`IQueryIntentExecutor` and
`IMutationIntentExecutor`) reject direct reads and writes against it with
`ACCESS_DENIED`.

Through the API, trail rows are reachable only through each tracked table's generated
`<table>History` field, which applies the `entity` discriminator, the tenant scope
predicate, and the tracked table's encrypted- and read-gated column projections.

### DDL

SQL Server:

```sql
CREATE TABLE dbo.__history (
    id               BIGINT IDENTITY(1,1) PRIMARY KEY,
    entity           NVARCHAR(256)  NOT NULL,
    entity_id        NVARCHAR(512)  NOT NULL,
    op               NVARCHAR(16)   NOT NULL,
    actor            NVARCHAR(128)  NULL,
    changed_at       DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
    before           NVARCHAR(MAX)  NULL,
    after            NVARCHAR(MAX)  NULL,
    changed_columns  NVARCHAR(MAX)  NULL
);
-- Trail lookup: one row's history, newest first.
CREATE INDEX IX___history_entity ON dbo.__history (entity, entity_id, id DESC);
```

Postgres:

```sql
CREATE TABLE public.__history (
    id               BIGSERIAL PRIMARY KEY,
    entity           TEXT        NOT NULL,
    entity_id        JSONB       NOT NULL,
    op               TEXT        NOT NULL,
    actor            TEXT        NULL,
    changed_at       TIMESTAMPTZ NOT NULL DEFAULT now(),
    before           JSONB       NULL,
    after            JSONB       NULL,
    changed_columns  JSONB       NULL
);
CREATE INDEX ix___history_entity ON public.__history (entity, (entity_id::text), id DESC);
```

MySQL:

```sql
CREATE TABLE __history (
    id               BIGINT AUTO_INCREMENT PRIMARY KEY,
    entity           VARCHAR(256) NOT NULL,
    entity_id        VARCHAR(512) NOT NULL,
    op               VARCHAR(16)  NOT NULL,
    actor            VARCHAR(128) NULL,
    changed_at       DATETIME(6)  NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
    `before`         JSON         NULL,
    after            JSON         NULL,
    changed_columns  JSON         NULL
);
CREATE INDEX ix___history_entity ON __history (entity, entity_id(255), id DESC);
```

SQLite:

```sql
CREATE TABLE __history (
    id              INTEGER PRIMARY KEY,
    entity          TEXT NOT NULL,
    entity_id       TEXT NOT NULL,
    op              TEXT NOT NULL,
    actor           TEXT NULL,
    changed_at      TEXT NOT NULL,
    before          TEXT NULL,
    after           TEXT NULL,
    changed_columns TEXT NULL
);
CREATE INDEX ix___history_entity ON __history (entity, entity_id, id DESC);
```

On SQL Server (`NVARCHAR(512)`) and MySQL (`VARCHAR(512)`), the `entity_id` column width
bounds the serialized primary-key JSON length; widen it if a tracked table has a larger
composite key. A per-table history table uses the identical contract — only the name
differs.

## History row

One recorded `update` on `dbo.orders` with `history-columns: status,total`:

```json
{
  "id": 918,
  "entity": "dbo.orders",
  "entity_id": { "id": 1007 },
  "op": "update",
  "actor": "u_44",
  "changed_at": "2026-07-11T22:04:11Z",
  "before": { "status": "packing", "total": 240.00 },
  "after":  { "status": "shipped", "total": 240.00 },
  "changed_columns": ["status"]
}
```

`total` appears in both images (it is tracked) but not in `changed_columns` (it did not
change) — so a reader gets the full tracked state *and* knows what moved.

To read one row's trail through the generated `<table>History` field:

```graphql
query {
  ordersHistory(
    filter: { entity_id: { _eq: "{\"id\":1007}" } }
    sort: [id_desc]
    limit: 50
  ) {
    total
    data { id entity_id op actor changed_at before after changed_columns }
  }
}
```

:::caution
An [encrypted column](/BifrostQL/concepts/field-encryption/) is recorded in `before`/`after` as the
ciphertext at rest, not the plaintext — the trail never becomes a plaintext side-channel
around field encryption. Exclude the column with `history-columns` if you do not want its
ciphertext duplicated into the trail at all.
:::

## How a change is recorded

The writer spans both halves of the mutation's transaction, because a before/after trail
needs one fact from each:

1. **Before the write** it reads the current row — the only moment the pre-image still
   exists — and holds it for this mutation.
2. **After the write, still inside the transaction**, it knows the result: whether a row
   actually changed, and the database-generated key of an `insert`. It reads the stored
   row back as the after-image, diffs the tracked columns, and inserts the history row.

Because the history row is written in the same transaction, a rejected write takes its
trail entry down with it, and a committed change always has one.

What the writer records:

- **The after-image is read back, not assembled** from the mutation's inputs, so DB
  defaults, triggers, and computed columns are recorded as they were *stored*.
- **An update that moved no tracked column records nothing.** That is the point of
  narrowing with `history-columns`: a heartbeat write does not become a trail entry.
- **A write that affected no row records nothing** — an out-of-scope tenant/policy no-op
  never fabricates a change.
- **The mutation must name its row.** A history-enabled table rejects an update or delete
  scoped only by a predicate (e.g. delete every `status: "archived"` row); such a write
  can match an unbounded set the writer cannot enumerate. Scope by primary key.
- **Batch and nested TreeSync writes each record their own row**, on the batch's or the
  sync's single transaction: if any action in a batch is rejected, the whole batch — and
  its whole trail — rolls back together.
- An **upsert** that inserts a new row is recorded as an `insert`, not an update: nothing
  existed before it, and an update with an empty before-image would misstate what happened.
- A **workflow-triggered** write is recorded like any other: it is a real change, and the
  trail names its actor.
- A **soft delete** is recorded as an `update` (that is what it is at the row level: the
  `deleted_at` column moved), so `history: delete` alone does not record it.
- A **right-to-erasure purge** tombstones the trail. When a retention purge physically
  deletes a tracked row (`retain` hard-purge, or `ttl` on a table without `soft-delete`),
  the writer deletes the entity's existing trail rows and inserts one payload-free
  tombstone (`op = 'erase'`, `before` and `after` set to `NULL`, `changed_columns` empty
  `[]`) in the same transaction, even if `history` does not list `delete`. A `ttl` expiry
  that becomes a soft delete records a normal `update`. See
  [Right-to-erasure and the change-history trail](/BifrostQL/guides/retention/#right-to-erasure-and-the-change-history-trail).

## Validation

Misconfiguration fails fast at model load (`ModelConfigValidationException`) rather than
leaving a hole in a trail nobody inspects until it matters:

- An unrecognized `history` operation token is rejected (`Unknown history operation '<token>' in 'history'. Valid values: enabled, insert, update, delete.`), as is a blank token list (`'history' is set but names no valid operation.`).
- `history-table`, `history-columns`, or `history-writer` set without `history` is
  rejected (`set without 'history'; the table records no history, so this key has no effect.`).
- A history-enabled table with no primary-key column is rejected (`records history but the table has no primary-key column; a history row could not name the row it describes.`).
- A `history-columns` entry naming a column that does not exist (`history-columns names a column that does not exist; its changes would never be recorded`) or listing the same column twice (`lists column '<column>' more than once`) is rejected.
- Setting `history-table` on a table that selects a custom `history-writer` is rejected (`has no effect: 'history-writer: <name>' stores this table's changes. Remove 'history-table', or use 'history-writer: table'.`). Because DI registrations are unavailable at model load, an unregistered custom writer name fails on the first recorded write (`The table's history writer is not registered, so the change was refused.`) and rolls the write back.
- Combining `policy-row-scope` with `history` on the built-in `table` writer is rejected (`cannot be combined with 'history': the policy row scope is an arbitrary expression with no materialized column on the history table`).
- Every history-enabled table using the built-in `table` writer must resolve to a history
  table (its override, else the model default; otherwise `records history but no 'history-table' is configured on the table or on the model`); the target must exist (`does not name an existing table`) and carry every contract column (`history table is missing required column(s): ...`).
- A tenant-filtered tracked table requires a matching scope column on its history table (`tracked table is tenant-filtered, but its history table '<target>' has no '<column>' column`) and rejects a tenant column whose name collides with the nine contract columns (`the tenant column's name collides with the history column contract`).
- A history table may not be the tracked table itself (`names the tracked table itself`),
  and may not itself set `history` (`names a table that itself sets 'history'`).
- A generated `<table>History` query field that collides with another table's generated
  GraphQL query field is rejected (`generated GraphQL query field '<name>' is produced by both <table1> and <table2>; the schema cannot define it twice.`).

## Related

- [Recording Row Change History](/BifrostQL/guides/change-history/) — step-by-step setup,
  reading trails, concurrency locks, and custom `IHistoryWriter` plugins.
- [Audit Columns](/BifrostQL/guides/modules/#audit-columns) — automatic `created-on`,
  `updated-on`, `created-by`, and `updated-by` column stamping.
- [Database Column Encryption at Rest](/BifrostQL/concepts/field-encryption/) — how
  encrypted columns are stored as ciphertext in history images and projected on read.
- [Data Retention and Right to Erasure](/BifrostQL/guides/retention/#right-to-erasure-and-the-change-history-trail) —
  scheduled purges and `op = 'erase'` history tombstones.
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/#history) — full list of
  `history*` metadata keys and scopes.
