---
title: "Batch Mutation Performance and Bulk Fast Path"
description: "Benchmarks for BifrostQL batch mutations on SQL Server, PostgreSQL and MySQL: per-row vs set-based fast path vs native bulk load, plus when it applies."
---

BifrostQL batch mutations (`<table>_batch`, `delta`, and `IMutationIntentExecutor.ExecuteBatchAsync` used by the protocol adapters) take a set-based fast path on SQL Server, PostgreSQL, and MySQL: every row runs the full mutation transformer chain, the transformed rows are staged into a temp table (streamed where the engine allows — see [Streaming staging loads](#streaming-staging-loads)), and the whole batch applies as set-based INSERT/UPDATE/DELETE statements inside one SQL-level transaction.

Native bulk loaders (`SqlBulkCopy`, `COPY`, `LOAD DATA`) only insert, and they skip every policy. BifrostQL's batch path takes mixed insert, update, and delete actions in one transaction — the shape of a grid edit saving fifty touched rows, or an hourly sync reconciling two systems — at bulk-load-class throughput, with tenancy, policy, soft-delete, audit, and optimistic-concurrency semantics applied per row.

**At a glance:**

- **When it runs and expected gain:** Batches with at least `bulk-batch-threshold` actions (default 50) on SQL Server, PostgreSQL, and MySQL take the set-based path when the eligibility rules below hold, gaining 18–30x for 1,000-row inserts on SQL Server and MySQL and 10–30x for updates and deletes across all three engines.
- **How to tell which path ran:** Responses do not report which execution path ran; inspect the `BifrostQL.BulkBatch` log category (see [Streaming staging loads](#streaming-staging-loads)).
- **The one semantic caveat:** Constraints are checked per statement rather than per row inside an adjacent run of the same verb and column set (see [How the fast path keeps document order](#how-the-fast-path-keeps-document-order)).

## Batch examples

A GraphQL `<table>_batch` mutation runs mixed actions in one transaction and returns the total rows affected:

```graphql
mutation {
  products_batch(actions: [
    { insert: { name: "Widget", price: 9.99 } },
    { update: { productId: 42, price: 12.99 } },
    { delete: { productId: 43 } }
  ])
}
```

Server-side callers and protocol adapters call `IMutationIntentExecutor.ExecuteBatchAsync` directly, skipping GraphQL document parsing:

```csharp
using BifrostQL.Core.Resolvers;

var result = await mutationIntentExecutor.ExecuteBatchAsync(new MutationBatchIntent
{
    Table = "dbo.products",
    Actions = new[]
    {
        new MutationBatchAction(MutationIntentAction.Insert, new Dictionary<string, object?> { ["name"] = "Widget", ["price"] = 9.99m }),
        new MutationBatchAction(MutationIntentAction.Update, new Dictionary<string, object?> { ["productId"] = 42, ["price"] = 12.99m }),
        new MutationBatchAction(MutationIntentAction.Delete, new Dictionary<string, object?> { ["productId"] = 43 }),
    },
    UserContext = userContext,
}, cancellationToken);
// result.TotalAffected is the total number of rows affected.
```

## When the fast path runs

The fast path engages when all of these hold; anything else falls back to the per-row loop (the same semantics, apart from the [exception below](#how-the-fast-path-keeps-document-order), just slower — falling back is normal operation):

- the provider has a bulk executor (SQL Server, PostgreSQL, MySQL — SQLite deliberately stays per-row: a single in-process writer has no round trips to save),
- the batch does not carry an `_operationId` / `Idempotency-Key`: such a batch runs per row on the transaction that also writes its operation record,
- the batch has at least `bulk-batch-threshold` actions (default 50; `0` or a negative value disables per table) and at most `batch-max-size` (`DeltaAsync` has no size cap),
- no before-commit or in-transaction mutation hook applies to the table (approval workflows, change history, CDC outbox need per-row before-images and identities). Applicability, not registration: every host registers the built-in hooks unconditionally and each one no-ops for tables that did not opt in, so the gate asks whether a registered hook can act on *this* table. A hook that does not declare applicability counts as applying, so an unrecognised third-party hook still forces the per-row path,
- no registered mutation transformer requires the write transaction for the table (`IMutationTransformer.RequiresWriteTransaction(table)` returns `true`, because the bulk plan transforms rows before opening a write transaction). Built-in example: a table with a database foreign key referencing a `tenant-filter` parent table requires the write transaction for its cross-tenant parent check,
- no upsert actions (the upsert existence probe is per-row by design),
- no empty-column inserts (a default-values insert `insert: {}` has no columns to stage),
- the table has no state machine,
- every row's transformer filter (tenant scope, policy row scope, soft-delete guard) renders identically — true for normal tenant/policy filters; per-row-varying filters (e.g. optimistic-concurrency tokens at *different* versions in one batch) fall back,
- the document has at most 8 runs (see [How the fast path keeps document order](#how-the-fast-path-keeps-document-order)).

### Inside a server operation

Available since `v0.4.33` (NuGet `0.4.867`). `BifrostOperationContext.DeltaAsync` in a mutation [server operation](/BifrostQL/guides/server-operations/) takes the same fast path under the same rules, on the operation's own connection and transaction instead of one of its own:

- The staging tables are created and loaded under a savepoint. If staging fails, BifrostQL rolls back to the savepoint, logs the `Bulk batch staging failed` warning, and writes the delta per row on the same transaction. Nothing the operation wrote before is lost.
- The set-based statements run with no `BEGIN` or `COMMIT` of their own. They commit when the operation commits, and an exception later in the operation rolls them back with everything else.
- The staging tables are dropped before `DeltaAsync` returns.
- Observers fire after the operation commits.
- On MySQL the staging table declares its index in the `CREATE TEMPORARY TABLE` itself, because `ALTER TABLE` and `CREATE INDEX` commit implicitly even on a temporary table.

A delta of 120 updates and 60 deletes on PostgreSQL is one `UPDATE` and one `DELETE` statement. Below the threshold, or on a table outside the rules above, the delta runs per row as before.

## Duplicate keys in a batch

Duplicate update or delete keys never reach either execution path raw: `batch-duplicate-policy` resolves them deterministically in Core before any SQL runs, on both the per-row and set-based paths.

| `batch-duplicate-policy` | Effect |
|--------------------------|--------|
| `last-wins` (default) | Collapses duplicates to their sequential net effect: `update` + `update` merges per column with the later action winning; `update` + `delete` and `delete` + `update` both net to the delete; `delete` + `delete` is one delete. Collapsed intermediates never execute, so the transformer chain, hooks and history never see them. An `update` + `update` merge keeps only the later action's concurrency token. An `insert` that names the full key ends that key's chain: `[delete k, insert k, update k]` runs all three in order and the new row survives. |
| `reject` | Refuses the batch with a `BifrostExecutionError` and writes nothing. An insert between the two actions does not change this. |

A collision involving an `upsert` is always refused under both policies because its net effect depends on whether the row already exists.

The refusal messages:

- `Batch for '<schema>.<table>' contains multiple actions for the same key and 'batch-duplicate-policy' is 'reject'.`
- `Batch for '<schema>.<table>' contains an upsert and another action for the same key; an upsert's net effect depends on row existence, so the duplicate cannot be collapsed deterministically. Split the batch.`

### How keys are compared

- **PostgreSQL `uuid` and SQL Server `uniqueidentifier`:** valid UUID spellings differing in case, hyphens, or braces normalise to one key on both paths, including a hyphenless spelling SQL Server itself refuses.
- **SQLite and MySQL:** SQLite keeps a column declared `UUID` as text and MySQL has no UUID type, so each spelling stays its own key.
- **All other types:** keys compare as text. A `citext` or case-insensitive-collation key differing only in case, or a numeric key written `1.0` and `1.00`, is not detected as a duplicate; on the fast path two actions reach one row, the database picks the winner, and the count reads `2`.

## How the fast path keeps document order

The fast path merges only **adjacent** rows with the same verb, the same columns and the same filter. Each such run is one set-based statement, and the runs apply in document order, so `[insert x, delete y, insert y]` is three statements and gives the per-row result across PostgreSQL, MySQL, and SQL Server.

**What this costs.** One statement per run, so the fast path pays off when runs are long. 10,000 rows of one verb and one column set are one statement. A batch that changes verb or column set on every row is one statement per row, and past 8 runs the whole batch takes the per-row loop, so it gets no speedup. That includes an insert-only batch that alternates an optional column. Send rows with the same columns next to each other if the batch has a choice.

**The exception.** Constraints are checked per statement, and a run is one statement on the fast path and one per row on the per-row path (except a run of inserts on PostgreSQL, below). Inside a run the two can part:

- A foreign key is checked when the statement ends. Deletes that satisfy it only together, such as `[delete parent, delete child]` on a self-referencing table, apply on the fast path and fail per row, with `FOREIGN_KEY_VIOLATION` on PostgreSQL and `DATABASE_ERROR` on a dialect that reports no SQLSTATE. Inserts that satisfy it only together, such as `[insert child, insert parent]`, apply on both paths on PostgreSQL, where the per-row loop writes the run as one statement too, and fail per row on the other dialects. The key holds afterwards either way. Nothing in the response tells a caller which path ran, so a document that relies on this works only above the threshold, or for inserts on PostgreSQL.
- A non-deferrable unique index is checked per row, in the order the query plan visits them, which the statement does not fix to document order. Update chains that hand a value down (`[a -> z, b -> a]`, and the same in reverse) matched the per-row result in every case we measured, up to 5,000 rows on PostgreSQL, but no test can pin a planner's choice. A document that depends on the order inside one update run should set `bulk-batch-threshold: 0` on that table.

## Insert runs on the per-row loop

Available since `v0.4.29` (NuGet `0.4.819`). On a database that returns a multi-row insert's keys in row order (PostgreSQL), the per-row loop writes a run of adjacent inserts as one `INSERT … VALUES (…),(…) RETURNING <keys>` per column set, inside the batch's transaction. The transformer chain and the before-commit hooks still run once per row, before the statement, and a refusal of any row refuses the batch. The run is split only when an in-transaction hook that is not set-aware applies to the table, because such a hook is called before the next row's statement. A hook that implements `IInTransactionSetMutationHook` gets every row once the batch is written, so a table whose hooks are all set-aware keeps its insert runs in one statement. The same loop writes an operation's `DeltaAsync`, inside the operation's transaction (see [server operations](/BifrostQL/guides/server-operations/)).

## Streaming staging loads

The staging load streams where the engine allows, and falls back to chunked parameterized INSERTs otherwise. A streamed load writes the same rows as a chunked one; if streaming fails or warns, it is discarded and re-run parameterized:

| Provider | Streaming API | Requirement |
|----------|---------------|-------------|
| SQL Server | `SqlBulkCopy` (TDS bulk load) | none — always streams |
| PostgreSQL | binary `COPY` | none — always streams; falls back if a column type is unmappable |
| MySQL | `MySqlBulkCopy` (`LOAD DATA LOCAL INFILE`) | `AllowLoadLocalInfile=true` in the connection string **and** `local_infile=1` on the server; otherwise chunked INSERTs (still fast) |

On PostgreSQL, binary `COPY` refuses text for most non-text columns, and the chunked load then fails too, so the batch takes the per-row loop with no error in the reply (the log carries a warning, below). Measured with text values, as GraphQL sends them, on `date`, `timestamp`, `timestamptz`, `time`, `interval`, `inet`, `cidr`, `macaddr`, `bytea` and `money`. Canonical `uuid` text is converted and stays on the fast path.

Every fallback is logged under the `BifrostQL.BulkBatch` category, so you can see which load ran:

- **Debug** `Bulk batch for <table> streamed <n> rows into staging`: the stream ran.
- **Warning** `Bulk batch for <table> loaded <n> rows with the chunked INSERT, not the streaming load: <reason>`: the chunked load ran. The reason names the cause, for example a MySQL connection string without `AllowLoadLocalInfile=true`, or a server with `local_infile` off ("Loading local data is disabled").
- **Warning** `Bulk batch staging failed for <table>; running the <n>-row batch on the per-row path instead`: staging failed outright, with the exception attached.
- **Debug** `Bulk batch fast path skipped for <table>: <reason>`: the batch never qualified (see [When the fast path runs](#when-the-fast-path-runs)).

## Tuning guidance

Configure batch limits and fast-path thresholds per table in `BifrostQL:Metadata` (see [Metadata Key Reference](/BifrostQL/reference/metadata-keys/#batch)):

| Key | Scope | Type / valid values | Default | Invalid value behavior |
|-----|-------|---------------------|---------|------------------------|
| [`batch-max-size`](/BifrostQL/reference/metadata-keys/#batch) | table | positive integer (`> 0`) | `100` | Fails model load (`ModelConfigValidationException`) and runtime batch execution (`BifrostExecutionError`: `Metadata 'batch-max-size' must be a positive integer, but was '<value>'.`) |
| [`bulk-batch-threshold`](/BifrostQL/reference/metadata-keys/#batch) | table | integer (`<= 0` disables fast path) | `50` | Fails model load (`ModelConfigValidationException`) and runtime batch execution (`BifrostExecutionError`: `Metadata 'bulk-batch-threshold' must be an integer, but was '<value>'.`) |
| [`batch-duplicate-policy`](/BifrostQL/reference/metadata-keys/#batch) | table | `last-wins` \| `reject` | `last-wins` | Fails model load (`ModelConfigValidationException`: `Metadata 'batch-duplicate-policy' must be 'last-wins' or 'reject', but was '<value>'.`) |

Example table metadata rule:

```text
dbo.orders { batch-max-size: 5000; bulk-batch-threshold: 50; batch-duplicate-policy: last-wins }
```

- Raise `batch-max-size` (default 100) on tables that receive genuine bulk traffic — the fast path's advantage grows with batch size, and 100-row batches leave most of it on the table.
- Lower `bulk-batch-threshold` (default 50) toward 1 if your batches are small but frequent; set `0` to pin a table to the per-row path.
- On PostgreSQL, an insert-heavy table can raise `bulk-batch-threshold` instead: the per-row loop writes an insert run as one statement with no staging, and it measured faster than the fast path at 100 and 1,000 inserts. Updates and deletes still gain 24–30x from the fast path there, so leave the threshold alone on tables that take mixed batches.
- For machine-driven ingest, prefer the intent API (or a protocol adapter) over GraphQL text to skip document parsing.
- The RESP (Redis-protocol) adapter's multi-key `MSET` and `DEL` route as one batch per table, so a command with ≥ threshold keys rides the fast path automatically (see the [RESP guide's write-command table](/BifrostQL/guides/resp/#optional-writes) for their semantics).
- Tables with approval/history/CDC hooks always take the per-row loop. On PostgreSQL that loop still writes a run of inserts as one statement when every in-transaction hook on the table is set-aware; the built-in history and CDC hooks are per-row, so their tables write row by row. For bulk loads there, batch into a staging table of your own and promote via a hook-free table, or disable the feature for the load window deliberately.

## Measured results

- **Method:** median of 5 iterations after 1 warmup, wall clock, via `dotnet run -c Release -- --bulk-paths` in `benchmarks/BifrostQL.Benchmarks`.
- **Table shape:** four-column table (`INT` PK, `INT`, `VARCHAR(100)`, `DECIMAL(18,2)`), no hooks or tenancy configured. Transformer-heavy tables (tenancy, policy, encryption) add per-row CPU that shifts bulk numbers down somewhat, and hook-bearing tables use the per-row path entirely (see [When the fast path runs](#when-the-fast-path-runs)).
- **Environment:** one machine (WSL2, 12 cores, load average 3–5 during the run), .NET 10, database servers in local Docker containers.
- **Images:** `mcr.microsoft.com/mssql/server:2022-latest`, `postgres:16`, and `mysql:8.4` with `--local-infile=1` and `AllowLoadLocalInfile=true` on the connection string (required by the MySQL floor and streaming load).
- **Date:** 2026-11-20.
- **Caveat:** treat these numbers as relative, not absolute — loopback networking flatters round-trip costs, and your hardware, network, and schema will shift everything. Re-run the harness against your own environment for capacity planning.

The three series:

- **per-row** — the batch pipeline with the fast path disabled (`bulk-batch-threshold: 0`): one statement per row on a shared transaction. Every deployment gets at least this. On PostgreSQL the per-row loop writes a run of adjacent inserts as one multi-row `INSERT … RETURNING` (see [Insert runs on the per-row loop](#insert-runs-on-the-per-row-loop)), so its "insert per-row" rows are one statement per run, not per row. (In an A/B/A/B check on the same machine, 1,000 PostgreSQL per-row inserts dropped from 1,055–1,127 ms before insert runs to 51–53 ms after — about 21x — while updates at 1,082–1,136 ms vs 1,116–1,121 ms and deletes at 1,058–1,068 ms vs 1,024–1,050 ms were unchanged.)
- **bulk** — the set-based fast path (full transformer chain per row, staging, set-based apply).
- **floor** — the provider's native bulk API (`SqlBulkCopy`, binary `COPY`, `MySqlBulkCopy`) writing straight into the target table with no pipeline, transactions-per-op, or result accounting. No pipeline path can be faster than this; the gap between bulk and floor is the cost of the security and consistency pipeline.

| Provider | Scenario | Rows | Median ms | Rows/s |
|----------|----------|------|-----------|--------|
| SQL Server | insert per-row | 100 | 173.5 | 577 |
| SQL Server | insert per-row | 1,000 | 1319.4 | 758 |
| SQL Server | insert bulk | 100 | 62.7 | 1,595 |
| SQL Server | insert bulk | 1,000 | 72.8 | 13,732 |
| SQL Server | insert bulk | 10,000 | 268.4 | 37,258 |
| SQL Server | insert floor | 1,000 | 19.8 | 50,505 |
| SQL Server | insert floor | 10,000 | 99.1 | 100,882 |
| SQL Server | update per-row | 1,000 | 1274.9 | 784 |
| SQL Server | update bulk | 1,000 | 120.6 | 8,295 |
| SQL Server | delete per-row | 1,000 | 1272.4 | 786 |
| SQL Server | delete bulk | 1,000 | 125.3 | 7,983 |
| SQL Server | insert graphql+bulk | 1,000 | 143.5 | 6,969 |
| PostgreSQL | insert per-row | 100 | 7.2 | 13,906 |
| PostgreSQL | insert per-row | 1,000 | 35.5 | 28,200 |
| PostgreSQL | insert bulk | 100 | 26.0 | 3,851 |
| PostgreSQL | insert bulk | 1,000 | 52.0 | 19,227 |
| PostgreSQL | insert bulk | 10,000 | 195.1 | 51,267 |
| PostgreSQL | insert floor | 1,000 | 9.5 | 105,332 |
| PostgreSQL | insert floor | 10,000 | 43.4 | 230,235 |
| PostgreSQL | update per-row | 1,000 | 1101.3 | 908 |
| PostgreSQL | update bulk | 1,000 | 46.5 | 21,490 |
| PostgreSQL | delete per-row | 1,000 | 1044.9 | 957 |
| PostgreSQL | delete bulk | 1,000 | 35.0 | 28,606 |
| PostgreSQL | insert graphql+bulk | 1,000 | 74.1 | 13,499 |
| MySQL | insert per-row | 100 | 199.4 | 501 |
| MySQL | insert per-row | 1,000 | 1322.5 | 756 |
| MySQL | insert bulk | 100 | 24.8 | 4,035 |
| MySQL | insert bulk | 1,000 | 44.7 | 22,394 |
| MySQL | insert bulk | 10,000 | 229.8 | 43,521 |
| MySQL | insert floor | 1,000 | 26.9 | 37,145 |
| MySQL | insert floor | 10,000 | 94.1 | 106,292 |
| MySQL | update per-row | 1,000 | 1345.4 | 743 |
| MySQL | update bulk | 1,000 | 59.7 | 16,746 |
| MySQL | delete per-row | 1,000 | 1249.3 | 800 |
| MySQL | delete bulk | 1,000 | 52.2 | 19,143 |
| MySQL | insert graphql+bulk | 1,000 | 106.5 | 9,390 |

## Reading the numbers

- **The fast path is 18–30x the per-row path for inserts at 1,000 rows on SQL Server and MySQL** (18x SQL Server, 30x MySQL) and keeps climbing with batch size — the per-row path is flat (round trips dominate) while the bulk path amortizes its fixed cost. On PostgreSQL the per-row loop writes an insert run as one statement too, and at 100 and 1,000 rows it beat the bulk path (35.5 ms against 52.0 ms at 1,000), which pays for staging.
- **The pipeline reaches roughly 22–41% of the raw floor at 10,000 rows** (bulk/floor: 37% SQL Server, 22% PostgreSQL, 41% MySQL). That gap is real work the floor skips: the per-row transformer chain, staging-table DDL, the transactional set-based apply with joins, the conflict probe, and per-row affected accounting. If you need raw driver speed without the pipeline, use the driver's bulk API directly; this path delivers 22–41% of that speed while keeping tenancy, policy, soft-delete, and concurrency checks.
- **GraphQL document parsing is the tax on very large `_batch` mutations.** At 1,000 actions the GraphQL layer added roughly 20–70ms on top of the pipeline in our runs (this number is the noisiest in the suite). Server-side callers and protocol adapters (RESP, gRPC, MCP) go through `IMutationIntentExecutor` and skip document parsing entirely; prefer that seam for machine-generated bulk traffic.
- **Updates and deletes gain 10–30x at 1,000 rows** (SQL Server ~10x, PostgreSQL 24–30x, MySQL 22–24x) — the staged join replaces a thousand keyed statements.
- **PostgreSQL staging is ANALYZEd after load by design.** Without statistics on the freshly-filled temp table, the planner's join choice for the set-based UPDATE/DELETE was a coin flip between a hash join (~30ms) and a catastrophic nested loop (~200ms). The executor runs `ANALYZE <staging>` after every load, which pinned the fast plan across repeated runs; the ~1ms it costs is included in the numbers above.

## Reproducing

```bash
export BIFROST_BENCH_SQLSERVER="Server=...;User Id=...;Password=...;TrustServerCertificate=True"
export BIFROST_BENCH_POSTGRES="Host=...;Username=...;Password=..."
export BIFROST_BENCH_MYSQL="Server=...;Uid=...;Pwd=..."
dotnet run --project benchmarks/BifrostQL.Benchmarks -c Release -- --bulk-paths
```

Sample output (one markdown table row per provider and scenario):

```text
| Provider | Scenario | Rows | Median ms | Rows/s |
|----------|----------|------|-----------|--------|
| PostgreSQL | insert per-row | 100 | 7.2 | 13,906 |
| PostgreSQL | insert bulk | 1,000 | 52.0 | 19,227 |
```

Each provider gets a throwaway database (`bifrost_bench_<guid>`), dropped afterward. Unset providers are skipped. Without a `BIFROST_BENCH_*` variable, the harness reads the matching `BIFROST_TEST_*` one.

The harness adds `AllowLoadLocalInfile=true` to the MySQL connection string itself. The MySQL server must still run with `local_infile=1` (`--local-infile=1`, as `docker-compose.test.yml` does).

A scenario that throws prints a `FAILED` row naming the exception type, writes the full error to stderr, and the remaining scenarios still run. A bulk scenario also fails when any of its batches did not stream the staging load, so a "bulk" row never times the chunked fallback or the per-row path. The process exits 1 when any scenario failed.

## Related

- [Batch Mutations](/BifrostQL/guides/mutations/#batch-mutations) — `<table>_batch`, `delta`, operation ids, and mutation error codes.
- [Server Operations](/BifrostQL/guides/server-operations/) — `DeltaAsync` and transactional application-defined mutations.
- [Mutation Hooks](/BifrostQL/guides/mutation-hooks/) — `AppliesTo` applicability gating and `IInTransactionSetMutationHook`.
- [Redis Wire Protocol (RESP)](/BifrostQL/guides/resp/#optional-writes) — `MSET` and `DEL` batch routing semantics.
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/#batch) — all batch metadata keys and scopes.
- [Configuration Reference](/BifrostQL/reference/configuration/) — `BifrostQL:Metadata` rule syntax and connection strings.
