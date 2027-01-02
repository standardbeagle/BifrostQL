---
title: "Field-Level Change History for SQL Tables"
description: "Record which columns changed, old and new values, who made the write, and when, inside the same SQL transaction as each BifrostQL mutation."
---

When someone asks who flipped order 1 to `cancelled`, or what its `status` and `total` were before, an `updated_at` timestamp can't answer that. BifrostQL's field-level change history writes one trail row for each recorded row change inside the same SQL transaction when using a history table, capturing before and after snapshots, changed columns, who made the write, and when. If you only need last-touched stamps, use [Audit Columns](/BifrostQL/guides/modules/#audit-columns); for a step-by-step walkthrough, see [Recording Row Change History](/BifrostQL/guides/change-history/).

:::note
This isn't a temporal table: there's no query for how a row looked at a given time. You read the recorded changes. There's no built-in rollback, though callers can read stored snapshots to write old values back. Each tracked table using the default `table` [history writer](#metadata-keys) gets a generated `<table>History` GraphQL field for reading its trail; see [Reading the trail](/BifrostQL/guides/change-history/#6-reading-the-trail).
:::

## How it looks in practice

:::note
Only writes routed through BifrostQL are recorded. Direct SQL, other programs, database cascades, and triggers on another table leave no trail row.
:::

Before enabling history, make sure the tracked table (`dbo.orders`) has a primary key, and create `dbo.__history` in your database using the script under [DDL](#ddl). Without that history table, model loading fails with a missing-table error.

Next, add the history rules to `BifrostQL:Metadata` in `appsettings.json`:

```json
{
  "BifrostQL": {
    "Metadata": [
      ":root { history-table: dbo.__history; user-audit-key: sub }",
      "dbo.orders { history: insert,update,delete; history-columns: status,total }"
    ]
  }
}
```

`:root` sets model-wide defaults: `history-table` names one shared trail table, and `user-audit-key` names the user-context claim stored in `actor` (without it, `actor` stays `null` even for signed-in writes). On `dbo.orders`, `history` lists the operations to record and `history-columns` narrows tracking to `status` and `total` (omit it to track every column).

Now suppose signed-in user `u_44` updates order 1 (which starts with `status` `"open"` and `total` `249.00`) through GraphQL:

```graphql
mutation {
  orders(update: { id: 1, status: "cancelled" })
}
```

Each trail row stores the changed row's primary key as a canonical JSON object in `entity_id`. Filter on `"{\"id\":1}"` through `ordersHistory` to read order 1's trail:

```graphql
query {
  ordersHistory(
    filter: { entity_id: { _eq: "{\"id\":1}" } }
    sort: [id_desc]
    limit: 50
  ) {
    total
    data { id entity_id op actor changed_at before after changed_columns }
  }
}
```

On SQL Server and SQLite, `entity_id`, `before`, `after`, and `changed_columns` come back as JSON strings:

```json
{
  "data": {
    "ordersHistory": {
      "total": 1,
      "data": [
        {
          "id": 1,
          "entity_id": "{\"id\":1}",
          "op": "update",
          "actor": "u_44",
          "changed_at": "2026-07-11T22:04:11Z",
          "before": "{\"status\":\"open\",\"total\":249.00}",
          "after": "{\"status\":\"cancelled\",\"total\":249.00}",
          "changed_columns": "[\"status\"]"
        }
      ]
    }
  }
}
```

Here `id: 1` is the first trail row's own ID. Because `total` is in `history-columns`, it stays in both snapshots while `changed_columns` lists only `status`.

On PostgreSQL, those four columns come back as JSON objects and arrays instead of strings, and numbers lose trailing zeros in the GraphQL response (`249` instead of `249.00`). You still pass `entity_id` filters as JSON strings, such as `entity_id: { _eq: "{\"id\":1}" }` (with or without a space after the colon); an object literal fails with `Expected type 'JSON', found {id: 1}`. On MySQL, `entity_id` comes back as the string `"{\"id\":1}"` with no space after the colon, and `_eq` matches only that exact string (`"{\"id\": 1}"` with a space finds nothing). `before`, `after`, and `changed_columns` come back as JSON objects and an array, and `changed_at` returns UTC without a time zone (`"2027-01-01T15:28:54.548573"`).

## How a change is recorded

BifrostQL records each change inside the mutation's transaction in up to two phases:

1. **Before the write (`update` and `delete`)**: BifrostQL reads and locks the current row to capture its `before` snapshot (see [Recording Row Change History](/BifrostQL/guides/change-history/) for concurrency details). An `insert` has no existing row and skips this step.
2. **After the write**: Still in the transaction, BifrostQL checks whether a row changed, takes any database-generated key from an `insert`, reads the stored row back as `after` on `insert` and `update`, diffs tracked columns, and inserts the history row.

| Operation | `before` | `after` |
| --- | --- | --- |
| `insert` | `null` | Stored row |
| `update` | Locked row | Stored row |
| `delete` | Locked row | `null` |

With the built-in `table` writer, both phases share one transaction, so a recorded change and its history row commit together or roll back together.

Keep these recording rules in mind:

- **Stored after-images**: Reading the row back captures database defaults, same-row triggers, and computed columns as stored.
- **No-op updates**: An update that changes no tracked column records nothing, which keeps noisy heartbeat writes out of the trail when you narrow `history-columns`.
- **Unmatched writes**: A write affecting zero rows (such as an out-of-scope tenant or policy no-op) records nothing.
- **Unlisted operations**: Operations left out of `history` record nothing, so `history: update` skips inserts and deletes.
- **Primary-key targeting**: Updates and deletes on a tracked table must name the row by its primary key; an `insert` may get its key from the database. BifrostQL refuses `updateWhere` (enabled with `filtered-update: enabled`) when the mutation runs rather than at model load because a predicate can match an unbounded set of rows, and the generated API has no predicate-based delete.
- **Batches and TreeSync**: Batch writes and nested multi-table saves ([`TreeSync`](/BifrostQL/guides/mutations/)) write one history row per changed row in a single transaction with the `table` writer, so a failure rolls the whole batch and its trail back together.
- **Upserts and workflows**: An upsert that inserts a new row records an `insert`, one that changes an existing row records an `update`, and workflow-triggered writes record their trail row and actor like any other mutation.

### Deletions and right-to-erasure

Different delete paths leave different trail records:

- **Soft delete**: Updating `deleted_at` records an `update`, so `history: delete` alone misses soft deletes. If `history-columns` leaves out `deleted_at`, a soft delete records nothing unless another tracked column changes too. A [`ttl`](/BifrostQL/guides/retention/) (time-to-live retention) expiry that performs a soft delete also records an `update`.
- **Caller hard delete (`_hardDelete`)**: A user's `_hardDelete` records an ordinary `delete` row (when `history` includes `delete`) whose `before` image stays in the trail.
- **Right-to-erasure purge**: When a retention purge physically deletes a tracked row (a [`retain`](/BifrostQL/guides/retention/) purge, or `ttl` on a table without `soft-delete`), BifrostQL deletes that row's existing trail rows and inserts one `op = 'erase'` tombstone in the same transaction, even when `history` leaves out `delete`. In versions after NuGet `0.4.1326`, the purge also erases history for child rows removed by `ON DELETE CASCADE` in that transaction (see [Recording Row Change History](/BifrostQL/guides/change-history/)). Because the purge runs with no caller, `before`, `after`, and `actor` are `null`, and `changed_columns` is `[]`. See [Right-to-erasure and the change-history trail](/BifrostQL/guides/retention/#right-to-erasure-and-the-change-history-trail).

## Per-table or shared?

Both layouts use the same nine-column contract, so the choice affects only routing and operations:

| Dimension | Shared (`:root`) | Per-table (table override) |
| --- | --- | --- |
| Setup | One table for the whole model | One table per tracked table |
| Retention | Can hold several purge rules | Purged one table at a time |
| Growth | All writes in one table, separated by `entity` | Writes and indexes isolated per table |
| Access | One set of database grants | Per-table database grants (such as `patients_history` alone) |

To route one table to its own history table, set `history-table` on that table to override `:root`:

```text
dbo.orders {
  history: insert,update,delete;
  history-table: dbo.orders_history;
  history-columns: status,total
}
```

Start with a shared table. To split a table out later, create the new table with the same column contract and add its `history-table` key (no code changes needed). Existing rows stay in the shared table, and `<table>History` reads from the new table from then on. A trail grows with every recorded write; purging it is your job (see [Data Retention and Right to Erasure](/BifrostQL/guides/retention/)).

## Access control and tenant isolation

Every configured history table (the `:root` default and any per-table override) is a hidden system table. It gets none of the GraphQL fields a normal table gets (no root query, aggregate, pivot, mutation, or join field). Non-GraphQL protocol adapters (other wire protocols BifrostQL exposes) reject direct reads and writes against history tables with `ACCESS_DENIED`.

Through the API, callers reach trail rows only through each tracked table's `<table>History` field, aside from `_rawQuery` (the opt-in raw SQL GraphQL field, which is off by default). When a caller queries `<table>History`, BifrostQL returns only rows matching that table's `entity` value and the caller's tenant scope, and applies column masking and read-access rules to `before` and `after`.

In versions after NuGet `0.4.1326`, `<table>History` follows the table's `auto-filter` when the history table carries nullable columns for the filter's columns, and entries leave out `visibility: hidden` and `blind-index` columns; see [Recording Row Change History](/BifrostQL/guides/change-history/) for details.

:::caution
Direct SQL against the history table shows [encrypted columns](/BifrostQL/concepts/field-encryption/) as ciphertext, never plaintext. In GraphQL, a caller gets what the same column would give on the table itself: masked, plaintext with the unmask role, or nothing. Exclude an encrypted column with `history-columns` if you don't want its ciphertext duplicated into the trail.
:::

You can't combine `policy-row-scope` (expression-based row access rules) with `history` on the `table` writer. Because a policy row scope is an arbitrary expression with no materialized column on the history table, BifrostQL refuses that combination at model load.

When a tracked table declares `tenant-filter`, its history table must include an extra column with the same name as the tracked table's tenant column (such as `tenant_id`). That column name can't match any of the nine contract columns below. BifrostQL copies the row's tenant value into it on every trail row (the after-image value on `insert` or `update`, and the before-image value on `delete`), even when `history-columns` leaves the tenant column out of `before` and `after`, so `<table>History` can authorize reads with a plain column predicate. A shared history table serving tracked tables with different tenant column names must carry all of them as nullable columns, or you can split those tables out with per-table `history-table` overrides; see [Tenant-scoped tables](/BifrostQL/guides/change-history/#4-tenant-scoped-tables-add-the-scope-column).

## History table schema

You create the history table yourself, and BifrostQL validates these nine columns at model load:

| Column | Purpose |
| --- | --- |
| `id` | Surrogate primary key; defines trail order |
| `entity` | Qualified source table name (such as `dbo.orders`); separates tables in a shared trail |
| `entity_id` | Canonical JSON object of the row's primary key (single or composite) |
| `op` | `insert`, `update`, `delete`, or `erase` (retention tombstone) |
| `actor` | User ID from `user-audit-key`, or `null` for system, unauthenticated, retention-erasure, or unconfigured signed-in writes |
| `changed_at` | UTC timestamp BifrostQL sends with every row (column defaults apply only to rows you write yourself) |
| `before` | JSON snapshot of tracked columns before the write; `null` on `insert` and `erase` |
| `after` | JSON snapshot of tracked columns after the write; `null` on `delete` and `erase` |
| `changed_columns` | JSON array of tracked columns that changed (`[]` on `erase`) |

Primary-key values in `entity_id` are canonicalized by column type so string-typed `_primaryKey` [mutation](/BifrostQL/guides/mutations/) arguments (targeting a row by key) match earlier inserts, trail lookups, and erasures.

In versions after NuGet `0.5.1815`, a text key is recorded as the row stores it. Where the key column ignores letter case, an update sent for `m1` to the row `M1` is recorded under `M1`; a `CHAR` key keeps the padding the database returns. Earlier versions recorded the caller's spelling, and those entries aren't rewritten. Where `entity_id` tells the spellings apart, name each one to read them all: `filter: { entity_id: { _in: ["{\"code\":\"M1\"}", "{\"code\":\"m1\"}"] } }`.

<details>
<summary>Per-type canonical formats for entity_id</summary>

- **Integer**: JSON number (`"05"` and `"5.0"` both record `5`).
- **Decimal and float**: JSON number; decimals strip trailing zeros (`5.00` becomes `5`).
- **Boolean**: JSON `true` or `false`.
- **UUID**: Lower-case GUID string.
- **Date-time (without offset)**: Round-trip `o` text with full fractional seconds (`2026-03-01T12:00:00.1000000`).
- **Date-time with offset**: UTC instant in round-trip `o` text (`2026-03-01T10:00:00.0000000+00:00`).
- **Date**: `yyyy-MM-dd`.
- **Time (without offset)**: `HH:mm:ss.fffffff`.
- **Text and binary**: Recorded as the row stores it.
- **Time with zone, rowversion, and other types**: Recorded as given.

</details>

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

On SQL Server (`NVARCHAR(512)`) and MySQL (`VARCHAR(512)`), the `entity_id` column width limits the serialized primary-key JSON length; widen it for a larger composite key. SQL Server limits an index key to 1,700 bytes, so a wider column needs a narrower index. A per-table history table uses the same contract with a different table name.

## Metadata keys

| Key | Scope | Default | Behavior |
| --- | --- | --- | --- |
| `history` | Table | None | Comma-separated `insert`, `update`, `delete` (case-insensitive), or `enabled` for all three; opts the table in |
| `history-table` | Table or `:root` | None | Qualified target history table name; a table setting overrides `:root` |
| `history-columns` | Table | All columns | Comma-separated allow-list of tracked columns (keeps noisy columns like `last_seen_at` out of the trail) |
| `history-writer` | Table or `:root` | `table` | `table` or a custom `IHistoryWriter` plugin name (case-insensitive); a table setting overrides `:root` |
| `user-audit-key` | `:root` | None | User-context claim stored in `actor`; without it, `actor` stays `null` even for signed-in writes |

Any `history-writer` value other than `table` selects a host-registered `IHistoryWriter` plugin (the .NET interface for custom history storage) by its `Name`. A table using a custom writer can't set `history-table`, gets no generated `<table>History` query field, and doesn't share the built-in `table` writer's transaction guarantee. See [Writing to your own audit table](/BifrostQL/guides/change-history/#writing-to-your-own-audit-table).

## Configuration validation

BifrostQL validates history metadata at model load and throws `ModelConfigValidationException` on misconfiguration. One check runs later: because custom `IHistoryWriter` plugins are registered in ASP.NET Core dependency injection after model load, an unregistered custom `history-writer` fails on the first recorded write and rolls that write back.

<details>
<summary>Validation errors</summary>

In the excerpts below, `...` and `<placeholder>` tokens stand for table, column, writer, or operation names.

| Cause | Error text |
| --- | --- |
| Unrecognized token in `history` | `Unknown history operation '<token>' in 'history'. Valid values: enabled, insert, update, delete.` |
| Blank `history` value | `'history' is set but names no valid operation.` |
| `history-table`, `history-columns`, or `history-writer` without `history` | `set without 'history'; the table records no history, so this key has no effect.` |
| Tracked table has no primary key | `records history but the table has no primary-key column; a history row could not name the row it describes.` |
| `history-columns` names a missing column | `history-columns names a column that does not exist; its changes would never be recorded` |
| `history-columns` lists a column twice | `lists column '<column>' more than once` |
| `history-table` with a custom `history-writer` | `has no effect: 'history-writer: <name>' stores this table's changes. Remove 'history-table', or use 'history-writer: table'.` |
| Unregistered custom `history-writer` (first write; rolls back) | `The table's history writer is not registered, so the change was refused.` |
| `policy-row-scope` with the `table` writer | `cannot be combined with 'history': the policy row scope is an arbitrary expression with no materialized column on the history table` |
| `table` writer has no `history-table` | `records history but no 'history-table' is configured on the table or on the model` |
| Configured `history-table` doesn't exist | `does not name an existing table` |
| History table lacks required columns | `history table is missing required column(s): ...` |
| History table lacks the tenant column | `tracked table is tenant-filtered, but its history table '<target>' has no '<column>' column` |
| Tenant column collides with a contract column | `the tenant column's name collides with the history column contract` |
| `history-table` names the tracked table | `names the tracked table itself` |
| `history-table` also sets `history` | `names a table that itself sets 'history'` |
| `<table>History` collides with another query field | `generated GraphQL query field '<name>' is produced by both <table1> and <table2>; the schema cannot define it twice.` |

</details>

## Related

- [Recording Row Change History](/BifrostQL/guides/change-history/): Step-by-step setup, reading trails, concurrency locks, and custom `IHistoryWriter` plugins.
- [Audit Columns](/BifrostQL/guides/modules/#audit-columns): Stamp `created-on`, `updated-on`, `created-by`, and `updated-by` when you don't need full diffs.
- [Database Column Encryption at Rest](/BifrostQL/concepts/field-encryption/): Configure column encryption keys, masking, and unmask roles.
- [Data Retention and Right to Erasure](/BifrostQL/guides/retention/#right-to-erasure-and-the-change-history-trail): Configure scheduled purges and `op = 'erase'` tombstones.
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/#history): Full list of `history*` metadata keys and scopes.
