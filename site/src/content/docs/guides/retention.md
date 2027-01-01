---
title: "Data Retention, TTL & GDPR Erasure in BifrostQL"
description: "Schedule soft-delete hard purges (retain) and live-row expiry (ttl) in BifrostQL, tombstone change-history trails on GDPR erasure, and dry-run safely."
---

BifrostQL purges expired data on a schedule driven by table metadata. Retention policies use two separate keys with distinct scopes:

- **`retain`** — how long an already-soft-deleted row is kept before it is hard-purged (physically removed). Anchored on the table's soft-delete column.
- **`ttl`** — how long a live row is kept before it expires. Anchored on an explicit timestamp column you name.

Retention purges support right-to-erasure workflows (GDPR Art. 17 and equivalents) by physically removing expired rows and tombstoning their change-history trail. Dry-run every policy before deploying it to a production host: the purge loop starts with the app and runs its first live sweep immediately on startup.

## Configure a policy

| Key | Purges | Anchor | Delete semantics |
|-----|--------|--------|------------------|
| `retain: 90d` | rows already soft-deleted > 90d | soft-delete column (fixed) | hard delete via declared hard-delete route |
| `ttl: 30d after created_at` | live rows older than 30d | the named timestamp column | pipeline decides: soft delete if the table has one, else hard delete |

Retention is opt-in per table. A table with neither key is never purged; there is no implicit default window.

```text
-- Hard-purge rows that have been soft-deleted for more than 90 days.
"dbo.audit_log { soft-delete: deleted_at; soft-delete-hard-role: purge_admin; retain: 90d }"

-- Expire live sessions 30 days after they were last seen.
"dbo.sessions { ttl: 30d after last_seen }"
```

A table marked `visibility: hidden` is purged like any other. Hiding withholds it from GraphQL, REST, and every protocol adapter, while the purge still sweeps its `ttl` and `retain` windows so server-only tables (sessions, tokens, operation-id stores) still expire:

```text
"public.sessions { visibility: hidden; ttl: 1d after expires_at }"
```

### Metadata keys and validation

See the [Metadata Key Reference](/BifrostQL/reference/metadata-keys/#retention) for the full allow-list (and [Soft delete keys](/BifrostQL/reference/metadata-keys/#soft-delete)).

| Key | Syntax | Default | Validation / failure behavior |
|-----|--------|---------|-------------------------------|
| `retain` | `<n>d` or `<n>h` (bare positive integer duration) | none (off) | Model load fails if an `after` clause is present, the duration is zero/negative/malformed/overflows, `soft-delete` is absent or not a timestamp type, `soft-delete-hard-role` is absent, the table has no primary key, or the table sets `operation-id: required`. |
| `ttl` | `<n>d after <column>` or `<n>h after <column>` (`after` is case-insensitive) | none (off) | Model load fails if `after <column>` is missing, the duration is zero/negative/malformed/overflows, `<column>` does not exist or is not a timestamp type, the table has no primary key, or the table sets `operation-id: required`. |
| `soft-delete` | Nullable timestamp database column name | none (hard delete) | Model load fails if the column does not exist or is `NOT NULL`. Required by `retain`. |
| `soft-delete-hard-role` | Role name | none (hard delete disabled) | Required by `retain`: the purge is a hard delete, which a table with no hard-delete role refuses, so model load fails without it. |

Accepted anchor column types across supported dialects (matched case-insensitively) are `datetime`, `datetime2`, `smalldatetime`, `datetimeoffset`, `date`, `timestamp`, `timestamptz`, `timestamp with time zone`, and `timestamp without time zone`. Time-of-day types (`time`) are rejected. On SQL Server, `timestamp` is a synonym for `rowversion` (a binary row counter, not a date), so an anchor of that type fails model load there.

Durations must be a positive integer followed by `d` (days) or `h` (hours), such as `90d` or `12h`. A zero, negative, overflowing, or malformed duration (such as `retain: 0d`) fails model validation: model load fails, the purge pass fails as a whole and retries on the next interval, and nothing is purged (see [Fail-closed behavior](#fail-closed-behavior)).

### Several endpoints over one database

Visibility belongs to an endpoint, not to the table: one endpoint can hide a table another exposes. The purge works on physical tables. Each pass walks every registered endpoint, groups their views of a table by the database the connection reports plus schema and table name, and sweeps each physical table at most once. Hiding and permissions on each endpoint's API are unchanged.

When endpoints disagree, this rule applies:

- An endpoint that declares neither `retain` nor `ttl` for the table has no opinion.
- Every endpoint that does declare one must declare the same purge: the same windows and anchors, tenant column, soft-delete column, and hard-delete role. The table is then swept once, through the first declaring endpoint in path order.
- If they differ, or any endpoint's config for the table is invalid, the table is skipped and an error is logged each pass until they agree. Neither the shorter nor the longer window wins.

Two endpoints that reach the same database under different host spellings (`localhost` vs `127.0.0.1`) count as two databases, so a shared table is swept once per spelling.

### `retain` — hard-purge already-soft-deleted rows

`retain` takes a bare duration and anchors on the table's [soft-delete](/BifrostQL/guides/modules/#soft-delete) column. Because the anchor is the soft-delete timestamp, `retain` can never select a live row: a live row has a null soft-delete timestamp and cannot match the cutoff.

`retain` requires a `soft-delete` column (a table without one fails model load). To physically remove an already-soft-deleted row, the purge routes through the pipeline's declared hard-delete path, gated by `soft-delete-hard-role`. Hard delete defaults off, so `retain` requires `soft-delete-hard-role`: omitting it passes model load, but the pipeline denies every `retain` delete at sweep time and counts each denial in `RowsFailed`.

`retain` takes no `after <column>` clause; passing one is rejected at model load.

### `ttl` — expire live rows

`ttl` expires live rows and requires an explicit anchor: `<duration> after <column>`. The column must exist and be a timestamp type. `ttl` routes a plain delete and lets the pipeline decide the semantics:

- On a table with a soft-delete column, the mutation pipeline turns a `ttl` expiry into a soft delete (the row is flagged, not removed).
- On a table without a soft-delete column, a `ttl` expiry is a hard delete.

A common lifecycle combines both: `ttl` soft-deletes an expired live row, and `retain` later hard-purges it once it has been soft-deleted long enough.

## Run a dry-run before deploying a policy

Always dry-run a new or changed retention policy before deploying its metadata to a production host. A dry-run enumerates and reports the exact rows the purge would remove — using the same scoped selection read a live pass uses — and routes zero delete intents, so nothing changes. Because the candidate set comes from the identical read a live pass deletes, the report matches what the next live pass will remove.

There is no built-in switch to pause or disable the background purge loop on a host that already carries `retain` or `ttl` metadata. To dry-run safely, load the candidate metadata in a staging environment or a one-off program that builds the host without calling `app.Run()`, resolve `RetentionPurgeEngine` from DI, and call `PurgeEndpointsOnceAsync(ct, dryRun: true)`:

```csharp
using BifrostQL.Core.Modules.Retention;

// Build the host with your candidate metadata without calling app.Run(),
// so DetachedLoopHostedService never starts a live pass.
var app = builder.Build();
var engine = app.Services.GetRequiredService<RetentionPurgeEngine>();

// dryRun: true enumerates candidates across every registered endpoint and deletes nothing.
var report = await engine.PurgeEndpointsOnceAsync(ct, dryRun: true);

foreach (var candidate in report.Candidates)
{
    Console.WriteLine(
        $"WOULD purge {candidate.Table} pk=[{string.Join(",", candidate.PrimaryKey)}] " +
        $"({candidate.Mode}, tenant={candidate.Tenant})");
}

Console.WriteLine(
    $"Summary: tables={report.TablesSwept}, candidates={report.Candidates.Count}, " +
    $"skipped={report.TablesSkipped}, sweepsFailed={report.SweepsFailed}");
```

Example output:

```text
WOULD purge audit_log pk=[1042] (Retain, tenant=acme)
WOULD purge sessions pk=[9811] (Ttl, tenant=)
Summary: tables=2, candidates=2, skipped=0, sweepsFailed=0
```

For tests or standalone tools that do not register a `PathCache<Inputs>`, call `engine.PurgeOnceAsync(model, connFactory, endpoint, ct, dryRun: true)` instead.

`PurgeEndpointsOnceAsync` and `PurgeOnceAsync` return a `RetentionPurgeOutcome`:

| Property | Meaning |
|----------|---------|
| `TablesSwept` | Number of physical tables swept during the pass. |
| `RowsPurged` | On a live pass, rows actually deleted (scoped-away zero-row deletes do not count). On a dry-run, the count of reported candidates (zero rows deleted). |
| `TablesSkipped` | Physical tables skipped fail-closed due to invalid config or endpoint disagreement. |
| `RowsFailed` | Rows whose delete threw (for example, an FK constraint, trigger, or missing `soft-delete-hard-role`). Logged and retried on the next pass. |
| `SweepsFailed` | `(table, tenant)` sweeps whose tenant enumeration or expired-key read threw. |
| `Candidates` | `IReadOnlyList<RetentionCandidate>` (`Table`, `Mode`, `Tenant`, `PrimaryKey`). Populated only when `dryRun: true`; empty on a live pass. |

Recommended workflow:

1. Add the candidate `retain` / `ttl` metadata in a staging environment or a one-off dry-run program (do not deploy it to a running production host yet).
2. Run `PurgeEndpointsOnceAsync(ct, dryRun: true)` without starting the hosted service and review every candidate — verify the tenant scope and confirm no live rows appear under `Retain`.
3. Deploy the verified metadata to production. The host runs its first live sweep immediately on startup and repeats every hour (or your configured `pollInterval`).
4. Repeat the dry-run before deploying any policy change.

## How purges enforce tenant isolation

A background purge carries no caller identity. For a [tenant-filtered](/BifrostQL/guides/org-model/) table, the engine synthesizes a per-tenant system context and runs every delete under it, so the mutation pipeline's tenant transformer narrows each write to that tenant. An out-of-scope primary key therefore matches zero rows, so a sweep for tenant A can never reach tenant B's rows. The only cross-tenant read is a `SELECT DISTINCT` of the non-null tenant column (tenant identifiers only, never row data) so the sweep can fan out one scoped purge per tenant.

Reads are scoped the same way: the bounded expired-key `SELECT` runs through `IQueryIntentExecutor` under the same per-tenant context, so it only ever sees that tenant's expired rows.

## When purges actually run

A detached-loop hosted service (`DetachedLoopHostedService`) is registered unconditionally by `AddBifrostQL` and `AddBifrostEndpoints`, starts with the app, and drives `RetentionPurgeEngine.RunAsync` in the background. There is no enable or pause switch — declaring `retain` or `ttl` on a table turns purging on.

On startup, `RunAsync` executes its first live sweep immediately before sleeping for the poll interval. The service starts detached so a slow first pass never delays app startup, and a failed pass is logged and retried after the interval rather than thrown at the host. Stopping the app cancels the loop.

| Setting | Default value |
|---------|---------------|
| Poll interval (`pollInterval`) | 1 hour |
| Rows per expired-key read (`batchSize`) | 100 |
| Rows per `(table, tenant, mode)` per pass (`maxRowsPerPass`) | 10,000 |

On a pass where no endpoint declares `retain` or `ttl` on any table, the engine logs a debug message and waits for the next interval without touching the database. The loop keeps running, so retention added by a later schema or metadata reload starts purging on the next pass. A retention config that fails to parse is caught by model validation, so a broken policy makes the pass fail as a whole and retry without deleting anything.

### Customizing cadence and batch limits

BifrostQL registers `RetentionPurgeEngine` with `TryAddSingleton`. To override `pollInterval`, `batchSize`, or `maxRowsPerPass`, register your own `RetentionPurgeEngine` singleton before calling `AddBifrostQL` (or `AddBifrostEndpoints`):

```csharp
using BifrostQL.Core.Modules.Retention;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using GraphQL;

builder.Services.AddSingleton(sp => new RetentionPurgeEngine(
    sp.GetRequiredService<IQueryIntentExecutor>(),
    sp.GetRequiredService<IMutationIntentExecutor>(),
    sp.GetRequiredService<PathCache<Inputs>>(),
    logger: sp.GetService<ILogger<RetentionPurgeEngine>>(),
    pollInterval: TimeSpan.FromMinutes(15),
    batchSize: 200,
    maxRowsPerPass: 25_000));

builder.Services.AddBifrostQL(o => { /* ... */ });
```

Non-positive values fall back to the defaults (1 hour, 100, and 10,000).

### Multiple application instances

`RetentionPurgeEngine` uses no distributed lock or leader election: every host instance runs its own purge loop independently against the database.

Two instances can read overlapping batches of expired keys, but each single-row delete matches on primary key plus the anchor value observed at read time and commits in its own transaction. If another instance already purged or modified a row, the second delete matches zero rows and skips history tombstoning and CDC emission (both fire only when `AffectedRows > 0`). If concurrent deletes hit a database lock error and throw, the failure is logged, counted in `RowsFailed`, and retried on the next pass.

## Bounded, resumable passes

For each `(table, tenant, mode)` a pass reads expired keys in primary-key order, 100 at a time, and each delete commits in its own transaction. Each read starts after the last key the previous read returned, and the pass keeps reading until a read comes back short or it has visited 10,000 rows, so a table that expires more than one batch per hour still catches up. There is no long-running transaction and no partial batch. A crash mid-sweep leaves every already-committed delete in place; the next pass re-reads the shrunken expired set and continues.

The engine deletes only rows of the table declaring `retain` or `ttl`; it does not cascade deletes to child tables in application code. A row the database refuses to delete (a foreign key still points at it without `ON DELETE CASCADE`, or a trigger blocks it) does not stop the pass. The failure is logged with the table and window — never the primary key — and counted in `RetentionPurgeOutcome.RowsFailed`. The key cursor moves past the row so the rest of the table, the other tenants, and the other tables still purge, and the next pass retries that row. To purge parent/child hierarchies, either configure retention on child tables with a shorter window so they expire first, or use database-level `ON DELETE CASCADE`. The database removes those child rows, so their own policies and soft delete do not apply and no CDC event is written for them; in versions after NuGet `0.4.1326`, their change history and undo records [are erased with the parent's](#rows-removed-by-a-cascade).

A `(table, tenant)` whose expired-key read or tenant enumeration fails is logged, counted in `SweepsFailed`, and skipped for that pass.

Because the read and each delete run in separate transactions, a row can change in between. Each delete matches its row only while the anchor column still holds the value the read judged expired: a session whose `last_seen` was refreshed after the read, or a soft-deleted row restored after it, is left alone and not counted. If it expires again, a later pass purges it.

### Monitoring

The background `RunAsync` loop does not export Prometheus metrics. It logs each pass's `RetentionPurgeOutcome` as a summary line. Monitor the `BifrostQL.Core.Modules.Retention.RetentionPurgeEngine` log category (and `DetachedLoopHostedService` for fatal loop faults):

| Condition | Level | Log message |
|-----------|-------|-------------|
| Row delete failed (`RowsFailed`) | `Warning` | `Retention {Mode} purge could not delete a row of '{Schema}.{Table}'; skipping it this pass.` |
| Tenant enumeration failed (`SweepsFailed`) | `Error` | `Retention purge could not enumerate the tenants of '{Schema}.{Table}'; skipping it this pass.` |
| Tenant sweep read failed (`SweepsFailed`) | `Error` | `Retention purge of '{Schema}.{Table}' failed for one tenant; continuing with the rest.` |
| Invalid per-table config (`TablesSkipped`) | `Warning` | `Retention config for '{Schema}.{Table}' on endpoint '{Endpoint}' is invalid; skipping it this pass.` |
| Endpoint policy disagreement (`TablesSkipped`) | `Error` | `Endpoints '{Endpoint}' and '{OtherEndpoint}' declare different retention for '{Schema}.{Table}'; skipping it until every endpoint that declares retention for the table declares the same purge.` |
| Pass finished | `Information` (`Warning` when `RowsFailed` or `SweepsFailed` is nonzero) | `Retention purge pass finished: {TablesSwept} tables swept, {RowsPurged} rows purged, {TablesSkipped} tables skipped, {RowsFailed} rows failed, {SweepsFailed} sweeps failed.` |
| Whole pass failed (retrying) | `Error` | `Retention purge pass failed; retrying after the interval.` |
| No retention metadata configured | `Debug` | `Retention purge idle: no table declares 'retain' or 'ttl'.` |

Example warning log when a `retain` delete is refused (such as a missing `soft-delete-hard-role` or blocking foreign key):

```text
warn: BifrostQL.Core.Modules.Retention.RetentionPurgeEngine[0]
      Retention Retain purge could not delete a row of 'dbo.audit_log'; skipping it this pass.
      BifrostQL.Core.Resolvers.BifrostExecutionError: Hard delete on 'dbo.audit_log' is not enabled for this table.
```

## Right-to-erasure and the change-history trail

A retention purge deletes a row through the same mutation pipeline as any other delete, so if the table also [records change history](/BifrostQL/guides/change-history/), the history writer fires for the purge inside the purge's own transaction. Its default behavior for a delete is to record the row's *before-image* into the trail. For an erasure that would re-persist the PII the purge exists to remove, and the entity's existing trail rows (the before/after images from prior inserts and updates) still hold that PII.

BifrostQL's policy is to tombstone the trail rather than append to it. When a retention purge physically removes a tracked row, the history writer:

1. **Purges the entity's existing trail rows** using a direct, dialect-rendered `DELETE` on the purge's own transaction, so no before/after PII survives the erasure; and
2. **Records one payload-free tombstone** — `op = 'erase'`, `before` and `after` both `NULL`, `changed_columns` empty (`[]`) — so the fact of erasure (who, when, which entity) remains auditable without retaining the data.

Both writes run on the purge's own connection and transaction, so the trail change commits or rolls back atomically with the delete: a rolled-back purge leaves no orphan history or CDC-event row. Likewise, the [CDC outbox](/BifrostQL/guides/cdc-events/) event for the delete is written by the in-transaction hook in the same transaction, atomic with the deletion.

The trail-purge and tombstone statements are direct SQL that never re-enter the mutation pipeline, so neither triggers history-of-history, and the tombstone carries no before-image to re-capture.

Two properties follow when you audit a deployment:

- **A soft delete is not an erasure.** A `ttl` expiry that the pipeline turns into a soft delete leaves the row present and records history normally. Only a physical removal (a `retain` hard-purge, or `ttl` on a table with no soft-delete) tombstones the trail.
- **Tenant isolation extends to the trail.** The trail purge is scoped by `entity` and the entity's serialized primary key (`entity_id`), so a tenant-A erasure clears only entity A's trail; another tenant's trail rows are untouched.

### Rows removed by a cascade

This section describes versions after NuGet `0.4.1326`. It is not in a release yet.

Rows that the database removes with a purged row through `ON DELETE CASCADE` are erased like the row itself, in the same transaction: a table with change history gets its trail entries replaced by one `erase` entry per row, and a [`deferrable`](/BifrostQL/guides/deferred-effects/#rows-a-purge-erased) table's undo records lose their values. This holds over any number of levels, for a table that refers to itself, for hidden tables, and when the purged table keeps no history of its own. A custom `IHistoryWriter` gets one `EraseAsync` call per row.

Before the delete, the purge reads and locks the keys of those rows, in batches; after it, it erases them a table at a time. It reads only on the way to a table with change history or undo records. The locks last until the purge of that one parent commits, so for a parent with very many children set a shorter window on the child table, and its rows then go in transactions of their own.

#### Rights the server's login needs

A purge that follows a cascade locks rows in the purged table and in every table on the way to one with change history or undo records. Locking needs more than reading, and the database itself needs no right of the login to cascade, so a login that could purge before can lack it:

```sql
-- PostgreSQL: UPDATE on one column is enough, for example the key
GRANT SELECT, UPDATE (id) ON parent, child TO bifrost_app;

-- MySQL: SELECT with UPDATE or DELETE, one statement a table
GRANT SELECT, UPDATE (id) ON shop.child TO 'bifrost_app'@'%';
```

On MySQL the purged table needs nothing new, because the purge already has `DELETE` on it. On every database the login also writes where the erased rows left values: `SELECT`, `INSERT` and `DELETE` on the history table, `SELECT` and `UPDATE` on `change_set_deltas`.

Without these rights the purge of that row rolls back, and the row and everything that hangs on it stay. The server logs a warning with the database's own error, `Retention Ttl purge could not delete a row of 'public.parent'; skipping it this pass.` (or `Retention Retain purge …`), the line at the end of the pass counts the row under `rows failed`, and the next pass tries again.

A purge that follows no cascade runs as before and needs no new right: a table without `ON DELETE CASCADE` children, or whose children, at any depth, have neither change history nor undo records.

#### What is not reached

If such a foreign key names a table or column that the model does not have, for example a table in another MySQL database, model load logs one warning with the purged table, the child table and the key. The purge still runs, and the rows behind that key are not erased from the trail or the undo store.

Also out of reach, with no warning:

- **Rows deleted by a trigger.** The database does not say which rows a trigger deletes. Give such a table a `ttl` or `retain` of its own, or a foreign key with `ON DELETE CASCADE`.
- **Rows hidden by the database's row-level security** from the server's login. The cascade removes them all the same.
- **Rules of another endpoint or profile.** The purge follows the rules of the endpoint it runs for, so mark a child table `history` or `deferrable` there too.
- **Foreign keys the database hides from the server's login.** Some engines list only the tables a login has rights on. Let the login see every table that references a purged one.
- **Copies elsewhere**, such as CDC events already written, logs and backups.

## Fail-closed behavior

Every failure mode fails toward not purging rather than toward an unscoped delete:

- **Invalid config at model load:** a bad duration, `retain` without `soft-delete`, `ttl` without `after <column>`, a missing or non-timestamp anchor, or `retain`/`ttl` combined with `operation-id: required` fails model validation. Model load fails, the purge pass fails as a whole, logs an error, and retries on the next interval; nothing is purged until the config is fixed. The engine keeps a per-table fail-closed skip as a backstop for config errors that surface at sweep time.
- **Missing primary key:** `retain` or `ttl` on a table with no primary key fails model load, because the purge deletes rows by key.
- **Missing `soft-delete-hard-role`:** omitting `soft-delete-hard-role` on a `retain` table passes model load, then fails every `retain` delete at sweep time (`RowsFailed`) without removing any row.
- **Scoped-away delete:** an out-of-tenant primary key affects zero rows and is counted as zero purged — it neither deletes nor tombstones a trail it never touched.
- **Opt-in only:** if a table declares neither `retain` nor `ttl`, it is never touched.

## See also

- [Soft delete (Modules Guide)](/BifrostQL/guides/modules/#soft-delete)
- [Recording Change History](/BifrostQL/guides/change-history/)
- [Emitting Change Events (CDC)](/BifrostQL/guides/cdc-events/)
- [Multi-Tenant Org Model](/BifrostQL/guides/org-model/)
- [Metadata Key Reference — Retention](/BifrostQL/reference/metadata-keys/#retention)
