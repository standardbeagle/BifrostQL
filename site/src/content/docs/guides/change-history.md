---
title: "Record and Query Row Change History in BifrostQL"
description: "Create a BifrostQL history table, capture before-and-after values, query tenant-scoped audit rows, and distinguish ordinary deletion from retention erasure."
---

BifrostQL can record a before/after trail of every change to a table: which fields moved,
from what value to what, by whom, and when. The history row is written in the same
transaction as the change, so the trail can never disagree with the data. See
[Temporal Change History](/BifrostQL/concepts/temporal-history/) for the concept, DDL for
other databases, and row shape; this guide is the configuration walkthrough.

## 1. Create the history table

BifrostQL publishes an existing database, so you create the history table. It must carry
the documented column contract (validated at model load). Once named as a history target,
it becomes a system table (see
[Limitations and system-table access](#limitations-and-system-table-access)). SQLite
example:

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

See [Temporal Change History](/BifrostQL/concepts/temporal-history/#ddl) for SQL Server,
PostgreSQL, and MySQL DDL.

## 2. Point the model at it

Add a model-level (`:root`) rule naming the shared history table. SQLite tables live in
the `main` schema (use `dbo.` on SQL Server and `public.` on PostgreSQL):

```text
:root { history-table: main.__history }
```

A table can override that default with its own table
(`main.orders { history-table: main.orders_history }`) when its retention, volume, or
access control differs — same column contract, different table.

## 3. Opt a table in

```text
main.orders {
  history: enabled;
  history-columns: status,total
}
```

- `history` accepts `enabled` (all three operations) or a comma-separated subset of
  `insert`, `update`, and `delete` (case-insensitive). Narrow it to the operations you
  need — `history: update` is the common "track field edits" case.
- `history-columns` narrows *what* is tracked. Omit it to track every column. Narrowing
  keeps noise out of the trail: an update that moves no tracked column records nothing.
- Every history-enabled table must have a primary-key column so each trail row can name
  the row it describes.

Model load fails if the tracked table has no primary key, if the history table is missing
a contract column, if `history-columns` names a missing or duplicate column, if
`history-table`/`history-columns`/`history-writer` is set without `history`, or if the
history table is itself tracked. A misconfiguration surfaces when the model loads (by default, on the
first request that needs it), not on the first write.

## 4. Tenant-scoped tables: add the scope column

If a tracked table is tenant-isolated (`tenant-filter`), its history table must also carry
a column with the same name as the tracked table's tenant column — model load fails if it
is missing or if the tenant column name collides with any of the nine fixed history
contract columns (`id`, `entity`, `entity_id`, `op`, `actor`, `changed_at`, `before`,
`after`, `changed_columns`):

```sql
ALTER TABLE __history ADD tenant_id INT NULL;
```

Every trail row then materializes the tracked row's tenant value into that column — the
after-image value on an insert or update, and the before-image value on a delete — in the
same transaction as the change. History reads can then be authorized with plain column
predicates (the same `tenant-filter` mechanics as any other table) instead of parsing the
JSON images. The copy happens even when `history-columns` excludes the tenant column from
the recorded images.

A shared history table serving tracked tables with *different* tenant column names must
carry every one of those columns as nullable columns, so each row fills only its own
table's column. If that gets unwieldy, give each table its own `history-table` override
instead.

:::caution[Backfill before you rely on scoped reads]
Trail rows written before you add the column predate it and hold `NULL` scope. On the
trail read field (see [Reading the trail](#6-reading-the-trail)), `NULL`-scope rows are
invisible to scoped readers — the trail fails closed rather than leaking rows whose tenant
is unknown. Backfill the column from the tracked table (or from the recorded images) if
the older trail must remain visible to tenant-scoped readers:

```sql
UPDATE __history
SET tenant_id = json_extract(COALESCE(after, before), '$.tenant_id')
WHERE entity = 'main.orders' AND tenant_id IS NULL;

SELECT COUNT(*) FROM __history
WHERE entity = 'main.orders' AND tenant_id IS NULL;
```

Confirm the verification count returns `0` (a mismatched schema prefix in `entity` would
silently update zero rows). Only backfill from the images if the tenant column was tracked
at the time; otherwise join back to the tracked table by `entity_id`.
:::

## 5. Attribute the actor

The trail's `actor` is the user-context claim named by the model-level `user-audit-key` —
the same claim that stamps `updated_by`, so a row and its trail never disagree about their
author:

```text
:root { history-table: main.__history; user-audit-key: user_id }
```

Without it, `actor` is null. It is never taken from client input. `user_id` (or `id`) is
the caller's subject as the identity mapper writes it. A raw token claim such as `sub`
reaches the user context as an array, or not at all when the host's inbound claim map
renames it, so a write whose `user-audit-key` claim holds more than one value is refused.

## 6. Reading the trail

Every history-enabled table using the built-in `table` writer gets a generated trail read
field on the root query type: `<table>History` — `ordersHistory` for `main.orders`. Tables
using a custom `IHistoryWriter` plugin get no generated trail read field; reading their
audit store is the application's job.

`ordersHistory` returns the table's own trail rows from its resolved history table, paged
like any other generated field:

```graphql
query {
  ordersHistory(
    filter: { op: { _eq: "update" }, changed_at: { _gte: "2026-01-01" } }
    sort: [id_desc]
    limit: 50
  ) {
    total
    data { id entity_id op actor changed_at before after changed_columns }
  }
}
```

Example response for one recorded update on SQLite (where `TEXT` columns return serialized
JSON strings; a trail column declared `JSONB` on PostgreSQL or `JSON` on MySQL maps to the
`JSON` scalar and returns a parsed JSON object or array instead):

```json
{
  "data": {
    "ordersHistory": {
      "total": 1,
      "data": [
        {
          "id": 42,
          "entity_id": "{\"id\":1007}",
          "op": "update",
          "actor": "u_44",
          "changed_at": "2026-07-11 22:04:11.4821937",
          "before": "{\"status\":\"packing\",\"total\":240}",
          "after": "{\"status\":\"shipped\",\"total\":240}",
          "changed_columns": "[\"status\"]"
        }
      ]
    }
  }
}
```

To read a single row's trail, filter on its canonicalized `entity_id`:

```graphql
query {
  ordersHistory(
    filter: { entity_id: { _eq: "{\"id\":1007}" } }
    sort: [id_desc]
    limit: 50
  ) {
    total
    data { id op actor changed_at before after changed_columns }
  }
}
```

### Row shape and filtering

Each row carries the history contract columns — `id`, `entity`, `entity_id` (the JSON key
object), `op`, `actor`, `changed_at`, `before`, `after` (the JSON images), and
`changed_columns` — plus the tenant scope column when the tracked table is
tenant-filtered. Valid `op` values are `insert`, `update`, `delete`, and `erase`.

The field reuses the history table's generated filter type, sort enum, and paged type. You
can filter on `entity_id` equality for one row's trail, `changed_at` ranges
(`_gt`/`_lt`/`_gte`/`_lte`/`_between`), and `op` or `actor` equality, and page with
`sort`, `limit`, `offset`, and `total`. The field exposes plain trail columns only — no
relationship or join fields.

On a shared history table, the server always ANDs `entity = 'main.orders'` with your
filter. A client filter can narrow within the table's own trail, but it can never widen
the field to another table's rows.

### Authorization, tenant scope, and policy defaults

For a tenant-filtered tracked table, `<table>History` adds the caller's tenant claim (from
the same `tenant-context-key` claim the base table's tenant filter reads) as a plain
equality predicate on the materialized scope column. A caller with no tenant claim gets
zero rows, and `NULL`-scope legacy rows are invisible to scoped callers (see the backfill
note in Step 4).

A trail read must pass two policy checks:

- **The tracked table's read action.** A caller whose `policy-actions` on the tracked table
  does not include `read` (for example `main.orders { policy-actions: read[orders.audit] }`
  and a caller without `orders.audit`) is refused `<table>History` with
  `extensions.code: "ACCESS_DENIED"` and `"Access denied by authorization policy."`, so the
  trail never shows rows the table itself hides.
- **The history target table's policy.** The filter transformer pass, including
  `policy-default` and `policy-actions`, runs against the history target table. Under
  `:root { policy-default: deny }` the target inherits `deny`, so non-admin callers are
  denied `<table>History` unless you grant `policy-actions: read` (optionally with grants,
  such as `main.__history { policy-actions: read[audit.view] }`) on the history target
  table. Declare `policy-actions` there (or split sensitive tables onto a per-table
  `history-table` override) to gate who can read any trail.

### Encrypted and read-gated columns

A recorded value of an [encrypted column](/BifrostQL/concepts/field-encryption/) is stored
in `before` and `after` as ciphertext. The trail read field passes both images through the
tracked table's decrypt/mask projection:

- A caller holding the column's `unmask-role` (or the model's `policy-admin-role`) sees
  plaintext inside `before` and `after`.
- Every other caller sees the column's configured mask. Raw ciphertext is never returned,
  so the trail cannot serve as a decryption oracle.
- Read-gated columns (`read-requires` or `policy-read-deny` on the tracked table) are
  masked to `null`, or omitted from the image when their effective `deny-mode` is
  `refuse`. Complete images remain stored on disk for audit and admins.

Another endpoint of the same host, in versions after NuGet `0.4.1326`, does not serve the history table
unless its own base metadata names it without a wildcard and sets `visibility: visible`; it is then read only.

In versions after NuGet `0.4.1326`, the trail also withholds what the row itself does:

- `visibility: hidden` columns are omitted for every caller, in `entity_id` too when the
  column is part of the key.
- A column guard your host registers (`IColumnReadGuard`) is asked about the tracked table: a
  column it refuses is omitted, and one it masks is `null`. A scope column of the history
  table reads `null` in both cases, so make it nullable when a guard covers it.

`changed_columns` leaves out every column withheld from the caller. An update whose changed
columns are all withheld is not returned to that caller and not counted in `total`; the
model's `auto-filter-bypass-role` still reads it, with an empty `changed_columns`. A caller
cannot filter or sort by a trail column that holds a value withheld from them: that answers
`ACCESS_DENIED`.

### Limitations and system-table access

- **Policy row scoping.** On tables using the built-in `table` writer, a
  `policy-row-scope` expression has no materialized column on the history table to
  re-apply it to, so the trail read field cannot enforce it. Rather than expose trail rows
  of records the caller is scoped out of, model load fails when a table using the built-in
  writer combines `policy-row-scope` with `history`. Remove the row scope, disable
  history, or use a custom `IHistoryWriter` plugin (which generates no trail read field
  and owns its own read authorization).
- **Row filters in code.** An `IFilterTransformer` your host registers scopes the tables its
  `AppliesTo` accepts. When it accepts a tracked table and not the history table, the trail
  is not scoped by it: in versions after NuGet `0.4.1326`, model load logs one warning for the table, and refuses the model with
  `:root { history-require-scope: enabled }`. Make the filter apply to the history table too,
  on a column that table carries, turn `history` off on the tracked table, or use a custom
  `IHistoryWriter` plugin. Load asks `AppliesTo` with an empty user context and counts an
  exception as a match, so let it decide by table, not by caller. A transformer that only
  guards columns should answer `false`.
- **Name collisions.** If another table's generated GraphQL field name equals
  `<table>History`, model load fails with an error naming both tables. Rename one table or
  disable history.
- **History targets are system tables.** Every resolved history target (the model-level
  `history-table` default and any per-table override) has no root query, aggregate, pivot,
  or mutation field and no join/link navigation in the generated schema. The
  protocol-adapter intent executors (`IQueryIntentExecutor` and `IMutationIntentExecutor`)
  reject direct reads and writes against it with `ACCESS_DENIED`. Because the read field
  is named after the tracked table, any history table name works — including `__history`,
  whose `__` prefix could never be a GraphQL field of its own.
- **Privileged raw-SQL exception.** Trail rows are written only by the change-history
  writer inside the tracked write's transaction, and `<table>History` is the only
  generated, policy-aware trail read. If you explicitly enable `_rawQuery`
  (`raw-sql: enabled`), callers holding `raw-sql-role` (default `bifrost-raw-sql`) execute
  read-only SQL under the database connection's permissions without the trail projector.
  Treat database grants and `raw-sql-role` as separate controls.

:::caution
The history table can still be read at the database level (reporting, direct SQL, backups,
or `_rawQuery` when enabled), and it holds every recorded value of every tracked column —
as sensitive as the most sensitive column it tracks. Grant direct SQL access and
`raw-sql-role` as deliberately as you would for a credentials table, and narrow
`history-columns` if some columns must never enter the trail.
:::

:::caution[Migrating from direct history-table queries]
If you previously queried a published history table directly, switch to the tracked
table's generated `<table>History` field. Direct queries carried none of the trail's
authorization (entity discriminator, tenant scope, or encrypted-image masking). Before
removing old queries, run a test query against `<table>History` as a scoped caller to
confirm that tenant claims, `policy-actions: read` (if using `policy-default: deny`), and
backfilled scope columns return the expected rows.
:::

## What gets recorded

| Write | Recorded |
|-------|----------|
| Insert | `after` only; the key comes from the database-generated identity when the client did not supply it. |
| Update | `before` + `after`; `changed_columns` lists the tracked columns that actually moved. Nothing is recorded if none did. |
| Ordinary delete | `before` only (`op = "delete"`). Earlier trail rows remain in place. |
| Soft delete | An `update` — at the row level, `deleted_at` moved, and earlier trail rows remain in place. |
| Erasure purge (retention) | Deletes the entity's prior trail rows and inserts one payload-free tombstone (`op = "erase"`, `before` and `after` `null`, `changed_columns` `[]`) in the purge's transaction. Runs for any history-recording table even if `history` omits `delete`. Custom writers decide via `EraseAsync` (throwing refuses the purge). |
| Upsert that inserts | An `insert` — nothing existed before it. |
| Batch / nested TreeSync | Each action and each tree operation records its own row, on that batch's or sync's single transaction. |
| A write that affects no row | Nothing — an out-of-scope tenant/policy no-op never fabricates a change. |

The writer reads the row back after the write instead of echoing mutation inputs. As a
result, DB defaults, triggers, and computed columns appear in the trail as stored. An
[encrypted column](/BifrostQL/concepts/field-encryption/) is therefore recorded as its
ciphertext — the trail never becomes a plaintext side-channel around field encryption.
Exclude such a column with `history-columns` if you do not want even its ciphertext
duplicated.

## Concurrency

The before-image is read immediately before the write, in the write's own transaction, and
that read locks the row for the transaction. Without the lock, a concurrent transaction
could commit its own change between the pre-image read and the update, and the trail would
attribute that writer's changes to this actor with a `before` that never matched the
actual pre-write state. With the lock, a concurrent writer blocks until this transaction
ends.

The lock takes each database's native form:

| Database | Form |
|----------|------|
| SQL Server | `WITH (UPDLOCK)` table hint on the pre-image `SELECT` |
| PostgreSQL | trailing `FOR UPDATE` |
| MySQL | trailing `FOR UPDATE` |
| SQLite | nothing — write locking is whole-database, so the transaction already serializes concurrent writers |

Only the before-image capture read locks. Ordinary reads (including the after-image
read-back, where the write itself already holds the row's lock) are unchanged.

## Writing to your own audit table

The history table above is the built-in writer. If your application already has an audit
table with its own shape, register a history writer plugin and point tables at it. The hook
still does the recording work (the locked before-image, the stored after-image, the changed
columns, the refusals); the plugin decides where the change goes.

```csharp
using System.Data.Common;
using System.Text.Json;
using BifrostQL.Core.Modules.History;
using BifrostQL.Core.Modules;

public sealed class AppAuditWriter : IHistoryWriter
{
    public string Name => "app-audit";

    public async ValueTask WriteAsync(HistoryRecord record, MutationObserverContext context)
    {
        await using var cmd = context.Connection!.CreateCommand();
        cmd.Transaction = context.Transaction; // same transaction as the change
        cmd.CommandText = """
            INSERT INTO app_audit
                (entity, entity_id, op, actor, changed_at, before_json, after_json, changed_columns)
            VALUES
                (@entity, @entity_id, @op, @actor, @changed_at, @before, @after, @changed_columns)
            """;

        AddParam(cmd, "@entity", record.Entity);
        AddParam(cmd, "@entity_id", JsonSerializer.Serialize(record.Key));
        AddParam(cmd, "@op", record.Operation.ToString().ToLowerInvariant());
        AddParam(cmd, "@actor", record.Actor?.ToString());
        AddParam(cmd, "@changed_at", record.ChangedAt);
        AddParam(cmd, "@before", record.Before is null ? null : JsonSerializer.Serialize(record.Before));
        AddParam(cmd, "@after", record.After is null ? null : JsonSerializer.Serialize(record.After));
        AddParam(cmd, "@changed_columns", JsonSerializer.Serialize(record.ChangedColumns));

        await cmd.ExecuteNonQueryAsync(context.CancellationToken);
    }

    // Called when a retention purge physically erases a row. An append-only store
    // should throw, which refuses the purge.
    public ValueTask EraseAsync(HistoryRecord record, MutationObserverContext context) =>
        throw new InvalidOperationException("The audit log is append-only.");

    private static void AddParam(DbCommand cmd, string name, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
    }
}

builder.Services.AddSingleton<IHistoryWriter, AppAuditWriter>();
```

```text
:root { history-writer: app-audit }
main.orders { history: enabled }
main.notes { history: enabled; history-writer: table }
```

In the rules above, `:root` sets `app-audit` as the default writer, `main.orders` inherits
it, and `main.notes` switches back to the built-in `table` writer.

### `IHistoryWriter` and `HistoryRecord` reference

| Member | Type | Meaning |
|--------|------|---------|
| `IHistoryWriter.Name` | `string` | Name matched by `history-writer` (case-insensitive, unique; `table` is reserved). |
| `IHistoryWriter.WriteAsync` | `ValueTask` | Stores one recorded insert, update, or delete on `context.Connection` / `context.Transaction`. |
| `IHistoryWriter.EraseAsync` | `ValueTask` | Handles a physical retention erasure; throw to refuse the purge. |
| `HistoryRecord.Table` | `IDbTable` | The tracked table. |
| `HistoryRecord.Entity` | `string` | Qualified table name (`schema.table`). |
| `HistoryRecord.Key` | `IReadOnlyDictionary<string, object?>` | Canonicalized primary-key values by DB column name (composite-safe). |
| `HistoryRecord.Operation` | `MutationType` | Actual operation (`Insert` when an upsert inserted; `Delete` on `EraseAsync`). |
| `HistoryRecord.Actor` | `object?` | Audit user from `user-audit-key`, or `null` for system/unauthenticated writes. |
| `HistoryRecord.ChangedAt` | `DateTime` | UTC timestamp when the change was recorded. |
| `HistoryRecord.Before` | `IReadOnlyDictionary<string, object?>?` | Tracked columns before the write; `null` on insert and erasure. |
| `HistoryRecord.After` | `IReadOnlyDictionary<string, object?>?` | Tracked columns as stored after the write; `null` on delete and erasure. |
| `HistoryRecord.ChangedColumns` | `IReadOnlyList<string>` | Tracked columns that differed (all stored tracked columns on insert/delete; empty on erasure). |
| `HistoryRecord.TenantScopeColumn` | `string?` | The tracked table's `tenant-filter` column name, or `null` when not tenant-filtered. |
| `HistoryRecord.TenantScopeValue` | `object?` | The row's tenant value when `TenantScopeColumn` is set. |

- `history-writer` works at model level (the default) and table level (an override).
  Omitted, it is `table`, the built-in writer, which needs `history-table`.
- A table on a plugin writer has no `history-table` (setting one fails at model load) and
  no generated `<table>History` read field. Reading the audit table is the application's
  job.
- Writer names are case-insensitive and unique; `table` is reserved. A name no registered
  writer answers to fails the write, which rolls back. Model load cannot see DI, so this
  check happens on the first recorded write rather than at model load.
- A writer that throws rolls the change back, like the built-in one.
- **Protect the audit table yourself.** BifrostQL does not know where a plugin writes, so
  an audit table in the same database is published like any other table, with full CRUD
  for any caller allowed to write it. Declare it `visibility: hidden` (the writer's own
  SQL still reaches it), or `policy-actions: read` if clients should read it. The built-in
  history table needs no such rule; it is a system table.

## Requirements and limits

- **Updates and deletes must be primary-key scoped.** A predicate-only write (delete every
  `status: "archived"` row) can match an unbounded set the writer cannot enumerate, so it
  is rejected on a history-enabled table rather than committed with no trail.
- **Recording is part of the write.** If the history row cannot be written, the change
  rolls back, so a broken history table stops writes. Model load validates the contract
  for that reason.
- **Per-mutation statement overhead.** Inside the write's transaction, a recorded insert
  adds one after-image `SELECT` and one history `INSERT`; a recorded update adds one
  locked before-image `SELECT`, one after-image `SELECT`, and (when a tracked column
  changed) one history `INSERT`; a recorded delete adds one locked before-image `SELECT`
  and one history `INSERT`.
- **Table growth.** Every tracked change adds one history row; budget storage and set a
  retention schedule (see [Retention](#retention)).

## Retention

BifrostQL does not age out trail rows on a time schedule: how long to keep history (a
dispute window, a regulatory minimum) is domain-specific. Prune aged rows with a scheduled
database job against the history table. SQL Server example:

```sql
-- Keep two years of trail.
DELETE FROM __history WHERE changed_at < DATEADD(year, -2, SYSUTCDATETIME());
```

- **Ordinary deletes vs. right-to-erasure purges.** Deleting a row through a normal
  mutation records a `delete` row and leaves earlier trail rows in place. Soft-deleting a
  row records an `update` and leaves the trail intact. When BifrostQL's retention purge
  service physically deletes a tracked row (`retain` hard-purge, or `ttl` on a table
  without soft delete), it calls `IHistoryWriter.EraseAsync` in the same transaction: the
  built-in `table` writer deletes the entity's prior trail rows and writes one
  payload-free tombstone (`op = 'erase'`, `before` and `after` `NULL`, `changed_columns`
  `[]`). A custom writer's `EraseAsync` controls whether erasure succeeds or throws to
  refuse the purge. See
  [Right-to-erasure and the change-history trail](/BifrostQL/guides/retention/#right-to-erasure-and-the-change-history-trail).
- **Per-table retention clocks.** Use a table-level `history-table` override when one
  table needs a different retention clock or database grant than the rest of the model.

## Related

- [Temporal Change History](/BifrostQL/concepts/temporal-history/) — concept overview, DDL
  for SQL Server, PostgreSQL, MySQL, and SQLite, and key canonicalization rules.
- [Data Retention and Right to Erasure](/BifrostQL/guides/retention/) — scheduled `retain`
  and `ttl` purges and how erasure tombstones the change-history trail.
- [Rotating Field-Encryption Keys](/BifrostQL/guides/field-encryption/) — online key
  rotation for encrypted columns recorded in history images.
- [Row and Column Authorization Policies](/BifrostQL/guides/authorization/) —
  `policy-default: deny`, `policy-actions`, column read masking, and `policy-row-scope`.
