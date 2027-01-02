---
title: "Mutation Hooks: Timing, AppliesTo, and Soft Delete"
description: "Write C# mutation hooks in BifrostQL to veto bad writes, insert dependent rows in the same transaction, scope tables with AppliesTo, and guard soft deletes."
---

A mutation hook is a C# class that BifrostQL calls while it runs a database write. Write one when you need to reject a bad write before its target `INSERT`, `UPDATE`, or `DELETE` executes, insert companion rows using a newly generated ID in the same transaction, or react after the write commits. If you only need built-in audit logs or Change Data Capture (CDC) outbound events, use [Recording Change History](/BifrostQL/guides/change-history/) or [Emitting Change Events (CDC)](/BifrostQL/guides/cdc-events/); for query filters and other extension points, see [Extending the Pipeline with C# Hooks](/BifrostQL/guides/extensibility/).

## When each hook runs

All mutation hook interfaces live in `BifrostQL.Core.Modules`. Pick one by when it runs and what it can still stop:

| Stage | Interface | When it runs | What it can still stop |
| --- | --- | --- | --- |
| Mutation transformer | `IMutationTransformer` | It runs before the target write in ascending priority order, inside the write's transaction on single writes and batches so it can read stored rows. | It can rewrite the payload or mutation type, or return `Errors` to refuse the write and roll the transaction back. |
| Before-commit hook | `IBeforeCommitMutationHook` | It runs inside the transaction right before the row's own write statement. | It can roll back the transaction, including earlier rows in a batch, `save`, or `sync`, by returning error strings or throwing. |
| Per-row in-transaction hook | `IInTransactionMutationHook` | It runs inside the transaction right after that row's write statement. | It can roll back the write and any SQL the hook already ran by throwing an exception. |
| Set in-transaction hook | `IInTransactionSetMutationHook` | It runs inside the transaction once, after the write's rows are written (one level of a `save` or `sync` at a time). | It can roll back the whole write and any SQL the hook already ran by throwing an exception. |
| Mutation observer | `IMutationObserver` | It runs after the transaction commits, only when at least one row changed, only for the root row of a `save` or `sync`, and not for writes made by a workflow that a trigger started. | It can't abort the write; BifrostQL catches and logs any exception it throws so other observers still run. |

Transformers and hooks may run SQL of their own, such as reading a stored row. What a refusal stops is the target `INSERT`, `UPDATE`, or `DELETE`. Note also that "before commit" really means immediately before the row's own write statement, which is why a before-commit hook can't see a database-generated ID.

## Veto a write on the shop database

The samples on this page use SQL Server, the `shop` database from the [Quickstart](/BifrostQL/getting-started/) (`customers`, `products`, `orders`, `order_items`), schema `dbo`, and a BifrostQL host whose `Program.cs` you can edit. If you're running on another database engine, adjust the DDL syntax and schema name in each sample to match.

Suppose you want to refuse any insert or update on `order_items` whose `quantity` is below `1`. A before-commit hook inspects `context.Data` (keyed by database column names) and returns a list of error strings, or an empty list to allow the write; BifrostQL defines this interface and your class implements it:

```csharp
public interface IBeforeCommitMutationHook
{
    ValueTask<IReadOnlyList<string>> BeforeCommitAsync(MutationObserverContext context);
    bool AppliesTo(IDbTable table) => true;
}
```

Override `AppliesTo` to match both `TableSchema` and `DbName` so the hook only runs on `dbo.order_items` and leaves other tables untouched (see [Limit a hook to specific tables with AppliesTo](#limit-a-hook-to-specific-tables-with-appliesto)):

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;

public sealed class ShopQuantityHook : IBeforeCommitMutationHook
{
    public bool AppliesTo(IDbTable table) =>
        string.Equals(table.TableSchema, "dbo", StringComparison.OrdinalIgnoreCase)
        && string.Equals(table.DbName, "order_items", StringComparison.OrdinalIgnoreCase);

    public ValueTask<IReadOnlyList<string>> BeforeCommitAsync(MutationObserverContext context)
    {
        if (context.MutationType is MutationType.Insert or MutationType.Update
            && context.Data.TryGetValue("quantity", out var raw)
            && raw is not null
            && Convert.ToInt32(raw) < 1)
        {
            return ValueTask.FromResult<IReadOnlyList<string>>(
                new[] { "Quantity must be at least 1." });
        }

        return ValueTask.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
    }
}
```

Add the hook to `Program.cs` against `IBeforeCommitMutationHook` (see [Register and unit-test hooks](#register-and-unit-test-hooks) for the full setup):

```csharp
builder.Services.AddSingleton<IBeforeCommitMutationHook, ShopQuantityHook>();
```

Now try inserting an item with `quantity: 0`:

```graphql
mutation {
  order_items(insert: { order_id: 1, product_id: 1, quantity: 0 })
}
```

BifrostQL refuses the write and rolls back the transaction before executing the `INSERT`:

```json
{
  "errors": [
    {
      "message": "Quantity must be at least 1.",
      "path": ["order_items"],
      "extensions": {
        "code": "BIFROST_EXECUTION_ERROR",
        "codes": ["BIFROST_EXECUTION_ERROR"]
      }
    }
  ],
  "data": {
    "order_items": null
  }
}
```

Nothing is written, and neither in-transaction hooks nor post-commit observers run. When multiple before-commit hooks apply to a table, they run in DI registration order and BifrostQL joins all returned error strings with `; ` into a single `BifrostExecutionError`.

### How a veto rolls back a batch, save, or sync

A `_batch` mutation runs all of its actions in one transaction. Send a batch where the first action is valid and the second has `quantity: 0`:

```graphql
mutation {
  order_items_batch(actions: [
    { insert: { order_id: 1, product_id: 1, quantity: 5 } },
    { insert: { order_id: 1, product_id: 1, quantity: 0 } }
  ])
}
```

The first row inserts inside the transaction, the second row hits `ShopQuantityHook`, and BifrostQL rolls back the entire batch so neither row lands in `order_items`. The refusal adds `"actionIndex": 1` to `extensions` so the caller knows which action failed:

```json
{
  "errors": [
    {
      "message": "Quantity must be at least 1.",
      "path": ["order_items_batch"],
      "extensions": {
        "code": "BIFROST_EXECUTION_ERROR",
        "codes": ["BIFROST_EXECUTION_ERROR"],
        "actionIndex": 1
      }
    }
  ],
  "data": {
    "order_items_batch": null
  }
}
```

The same rollback holds for nested graph writes (`save` and `sync`, covered in [Mutations](/BifrostQL/guides/mutations/)). If `orders(sync: ...)` includes a child item with `quantity: 0`, the parent order, its valid child items, and any companion rows all roll back.

## Write a dependent row in the same transaction

Suppose every new row in `orders` needs a `"created"` entry in an `order_timeline` table atomically. Add `order_timeline` to the `shop` database and restart the host so BifrostQL loads the new table:

```sql
CREATE TABLE order_timeline (
    id       INT IDENTITY PRIMARY KEY,
    order_id INT NOT NULL REFERENCES orders(id),
    event    NVARCHAR(50) NOT NULL
);
```

A before-commit hook can't read a database-generated ID because it runs before the `INSERT`, while `context.Result` and `context.AffectedRows` are still `null`. A post-commit observer sees the ID, yet the transaction has already committed, so anything it writes wouldn't be atomic with the order.

`IInTransactionMutationHook.AfterWriteInTransactionAsync(MutationObserverContext)` runs between them, on the same open connection and transaction, right after the write executes. Use `context.AffectedRows` to check whether a row changed, and use `context.Result` only for the new ID of an insert on a table with one key column:

| Write case | `context.AffectedRows` | `context.Result` and key |
| --- | --- | --- |
| Insert on one key column | `1` | `Result` holds the generated ID; read `Data` for a client-supplied key. |
| Insert on a composite key | `1` | Read the key columns from `Data` instead of `Result`. |
| Update | Count of updated rows | `Result` holds that same affected-row count; read the key from `Data`. |
| Delete | Count of deleted rows | `Result` holds that same affected-row count; read the key from `Data`. |
| Nothing matched (or filtered out by tenant, policy, or soft delete) | `0` | `Result` is `0`. A per-row in-transaction hook is still called with `AffectedRows` `0`, so your hook shouldn't act; a set hook isn't called. |

Implement `OrderTimelineHook` using `context.Connection`, `context.Transaction`, and `context.Dialect` (the dialect helper for quoting identifiers, table references, and parameter prefixes):

```csharp
using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;

public sealed class OrderTimelineHook : IInTransactionMutationHook
{
    public bool AppliesTo(IDbTable table) =>
        string.Equals(table.TableSchema, "dbo", StringComparison.OrdinalIgnoreCase)
        && string.Equals(table.DbName, "orders", StringComparison.OrdinalIgnoreCase);

    public async ValueTask AfterWriteInTransactionAsync(MutationObserverContext context)
    {
        if (context.MutationType != MutationType.Insert)
            return;

        if (context.Connection is null || context.Dialect is null || context.Result is null)
            throw new BifrostExecutionError("Order timeline could not be recorded.");

        var dialect = context.Dialect;
        var p = dialect.ParameterPrefix;
        await using var cmd = context.Connection.CreateCommand();
        cmd.Transaction = context.Transaction;
        cmd.CommandText =
            $"INSERT INTO {dialect.TableReference("dbo", "order_timeline")} " +
            $"({dialect.EscapeIdentifier("order_id")}, {dialect.EscapeIdentifier("event")}) " +
            $"VALUES ({p}order_id, {p}event)";

        AddParameter(cmd, $"{p}order_id", context.Result);
        AddParameter(cmd, $"{p}event", "created");
        await cmd.ExecuteNonQueryAsync(context.CancellationToken);
    }

    private static void AddParameter(DbCommand cmd, string name, object? value)
    {
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(parameter);
    }
}
```

Add `OrderTimelineHook` in `Program.cs`:

```csharp
builder.Services.AddSingleton<IInTransactionMutationHook, OrderTimelineHook>();
```

Insert an order on `shop`:

```graphql
mutation {
  orders(insert: { customer_id: 1, region: "west", status: "open" })
}
```

On a fresh `shop` database (which starts with five orders), this mutation returns `6`. Query `order_timeline` using the ID your own mutation returned:

```graphql
{
  order_timeline(filter: { order_id: { _eq: 6 } }) {
    data {
      id
      order_id
      event
    }
  }
}
```

On an empty `order_timeline` table, `data.order_timeline.data` returns a list with one row: `[{ "id": 1, "order_id": 6, "event": "created" }]`, written in the same transaction as the order.

If `AfterWriteInTransactionAsync` throws, BifrostQL doesn't catch it: the exception leaves the transaction scope and rolls back the `orders` insert along with anything the hook already wrote.

Per-row in-transaction hooks run on every single-row insert, update, and delete, every row of a `_batch` mutation, and every node of a nested `save` or `sync`. A soft delete reaches hooks as `Update`; see [Soft delete: hooks see Update, not Delete](#soft-delete-hooks-see-update-not-delete). An applying hook registered under its own interface is never skipped on a write path (see [Limit a hook to specific tables with AppliesTo](#limit-a-hook-to-specific-tables-with-appliesto) for how applying hooks affect `updateWhere` and the bulk fast path); however, a set hook registered under the wrong interface is never called and the host starts without an error (see [Register and unit-test hooks](#register-and-unit-test-hooks)). The [approval gate](/BifrostQL/guides/approval-workflows/), which holds writes for human review, is the one case where hooks wait; the write becomes a pending change, and hooks run when it is approved.

On nested `save` and `sync` writes, BifrostQL runs the transaction as SQL `BEGIN`/`COMMIT` on the connection, so `context.Transaction` is `null` even though commands executed on `context.Connection` still join that transaction. Check `context.Connection`, rather than `context.Transaction`, to tell whether you're inside a transaction.

## Run once per write with `IInTransactionSetMutationHook`

BifrostQL calls a per-row `IInTransactionMutationHook` once for every written row. If your hook writes a companion row on each call, a batch incurs one extra SQL statement and round trip per row. Implement `IInTransactionSetMutationHook` instead and BifrostQL calls it once per write, after the write and before commit, on the write's connection and transaction, with every changed row in `context.Rows` in row order. Because `IInTransactionSetMutationHook` extends `IInTransactionMutationHook` and provides a default for the per-row method, your class only writes `AfterSetWriteInTransactionAsync` (and `AppliesTo`).

Each `MutationSetRow` carries its own `MutationType` (a batch can mix inserts, updates, and deletes), its `Data` as written, its `Key`, and its own `MutationState`. On a table with one key column, `Key` is the plain value (the generated ID on an insert, or the key value on an update or delete). On a table with a composite key, an update or delete holds a case-insensitive dictionary mapping column names to their values. A throw rolls the whole write back.

| Write path | How `AfterSetWriteInTransactionAsync` runs |
| --- | --- |
| Single-row write | The hook runs once with a one-row `Rows` list. |
| `<table>_batch`, [`delta`](/BifrostQL/guides/mutations/#collection-diff-saves-delta) (a collection-diff mutation sending inserted, updated, and deleted rows together), or [`DeltaAsync`](/BifrostQL/guides/server-operations/) (the method server operations use to write a delta) | The hook runs once with every row the write changed, in row order. |
| `save` or `sync` | The hook runs once per level of the `save` or `sync`, with one table's rows at one depth. |
| Any write that changed zero rows | The hook doesn't run. |

Add an `order_item_log` table to `shop` to record every changed line item in chunked `INSERT` statements:

```sql
CREATE TABLE order_item_log (
    id      INT IDENTITY PRIMARY KEY,
    item_id INT NOT NULL,
    op      NVARCHAR(20) NOT NULL
);
```

SQL Server accepts at most 1,000 rows in a single `INSERT ... VALUES` statement and 2,100 parameters per command. Because `OrderItemActivityHook` binds two parameters per row, sending chunks of 500 rows stays safely under both limits on the same connection and transaction. The sample binds `row.Key` as it is, so it is for tables with one key column:

```csharp
using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;

public sealed class OrderItemActivityHook : IInTransactionSetMutationHook
{
    private const int ChunkSize = 500;

    public bool AppliesTo(IDbTable table) =>
        string.Equals(table.TableSchema, "dbo", StringComparison.OrdinalIgnoreCase)
        && string.Equals(table.DbName, "order_items", StringComparison.OrdinalIgnoreCase);

    public async ValueTask AfterSetWriteInTransactionAsync(MutationSetContext context)
    {
        if (context.Dialect is null)
            throw new BifrostExecutionError("Order item activity could not be recorded.");

        var dialect = context.Dialect;
        var p = dialect.ParameterPrefix;

        for (var offset = 0; offset < context.Rows.Count; offset += ChunkSize)
        {
            var end = Math.Min(offset + ChunkSize, context.Rows.Count);
            await using var cmd = context.Connection.CreateCommand();
            cmd.Transaction = context.Transaction;

            var tuples = new List<string>(end - offset);
            for (var i = offset; i < end; i++)
            {
                var row = context.Rows[i];
                tuples.Add($"({p}k{i}, {p}op{i})");
                AddParameter(cmd, $"{p}k{i}", row.Key);
                AddParameter(cmd, $"{p}op{i}", row.MutationType.ToString().ToLowerInvariant());
            }

            cmd.CommandText =
                $"INSERT INTO {dialect.TableReference("dbo", "order_item_log")} " +
                $"({dialect.EscapeIdentifier("item_id")}, {dialect.EscapeIdentifier("op")}) " +
                $"VALUES {string.Join(", ", tuples)}";

            await cmd.ExecuteNonQueryAsync(context.CancellationToken);
        }
    }

    private static void AddParameter(DbCommand cmd, string name, object? value)
    {
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(parameter);
    }
}
```

Add the set hook in `Program.cs` against `IInTransactionMutationHook`:

```csharp
builder.Services.AddSingleton<IInTransactionMutationHook, OrderItemActivityHook>();
```

Always register a set hook under `IInTransactionMutationHook`, never under `IInTransactionSetMutationHook`. If you register it under `IInTransactionSetMutationHook`, the host starts with no error and BifrostQL never calls the hook. When registered under `IInTransactionMutationHook`, BifrostQL detects `IInTransactionSetMutationHook` and calls only `AfterSetWriteInTransactionAsync` without also calling it per row.

Restart the host and run a mixed batch on `order_items`:

```graphql
mutation {
  order_items_batch(actions: [
    { insert: { order_id: 1, product_id: 2, quantity: 1 } },
    { update: { id: 1, quantity: 3 } }
  ])
}
```

Then query `order_item_log`:

```graphql
{
  order_item_log(sort: [id_asc]) {
    data {
      id
      item_id
      op
    }
  }
}
```

On a fresh `shop` database (which starts with seven line items), the insert creates item `8`, so `data.order_item_log.data` returns two rows: `{ "id": 1, "item_id": 8, "op": "insert" }` and `{ "id": 2, "item_id": 1, "op": "update" }`, both written by a single `INSERT`. Your `item_id` is the new line's own number (`8` on a fresh database); if you ran the earlier refused batch, SQL Server doesn't give back identity values after a rollback, so the number will be higher.

Keep two batch speedups distinct. The bulk fast path executes a whole large batch as one set of statements, and any applying hook turns it off, including set hooks (see [Limit a hook to specific tables with AppliesTo](#limit-a-hook-to-specific-tables-with-appliesto)). Combined inserts on PostgreSQL are separate: neighboring inserts of an ordinary batch share one `INSERT` statement, and only per-row in-transaction hooks turn that off, so tables whose in-transaction hooks are all set hooks keep combined inserts. Post-commit observers still fire once per written row on a batch.

## Return custom error codes

When GraphQL clients need a machine-readable error code instead of matching message text, throw `BifrostExecutionError` with `ErrorCode` set from your hook. For example, in `ShopQuantityHook.BeforeCommitAsync`, replace the returned error list with a throw:

```csharp
using BifrostQL.Core.Resolvers;

if (context.MutationType is MutationType.Insert or MutationType.Update
    && context.Data.TryGetValue("quantity", out var raw)
    && raw is not null
    && Convert.ToInt32(raw) < 1)
{
    throw new BifrostExecutionError("Quantity must be at least 1.")
    {
        ErrorCode = "INVALID_QUANTITY",
    };
}
```

In a mutation transformer, return `ErrorCode` on a refusing `MutationTransformResult` instead:

```csharp
return new MutationTransformResult
{
    MutationType = mutationType,
    Data = data,
    Errors = new[] { "Quantity must be at least 1." },
    ErrorCode = "INVALID_QUANTITY",
};
```

Both forms reach `/graphql` clients with the message unchanged and your code in `extensions.code` on single writes, `_batch` (where `extensions` also carries `actionIndex`), `save`, and `sync`:

```json
{
  "errors": [
    {
      "message": "Quantity must be at least 1.",
      "path": ["order_items"],
      "extensions": {
        "code": "INVALID_QUANTITY",
        "codes": ["INVALID_QUANTITY", "BIFROST_EXECUTION_ERROR"]
      }
    }
  ],
  "data": {
    "order_items": null
  }
}
```

What the client sees depends on how a write fails:

| Failure source | Client message | `extensions.code` |
| --- | --- | --- |
| Transformer `Errors` | The first transformer that refuses stops the chain, and its `Errors` are joined with `"; "`. | The transformer's `ErrorCode`. |
| Strings returned from `BeforeCommitAsync` | Every applying hook's strings are joined with `"; "`. | `BIFROST_EXECUTION_ERROR` |
| Thrown `BifrostExecutionError` | The exception's message. | Its `ErrorCode`, or `BIFROST_EXECUTION_ERROR` if none is set. |
| Any other exception before commit | `"A database error occurred while processing the request."` (internal details never reach the client). | `DATABASE_ERROR` |
| Observer exception | The write has already committed, so the host only logs the exception and the client sees no error. | None |

## React after commit with `IMutationObserver`

BifrostQL defines `IMutationObserver` for you to implement; it runs after the transaction commits and can't abort the write:

```csharp
public interface IMutationObserver
{
    ValueTask OnMutationAsync(MutationObserverContext context);
}
```

`IMutationObserver` has no `AppliesTo` method, so filter on `context.Table` inside `OnMutationAsync`:

```csharp
using BifrostQL.Core.Modules;
using Microsoft.Extensions.Logging;

public sealed class OrderMutationLogger : IMutationObserver
{
    private readonly ILogger<OrderMutationLogger> _logger;

    public OrderMutationLogger(ILogger<OrderMutationLogger> logger) => _logger = logger;

    public ValueTask OnMutationAsync(MutationObserverContext context)
    {
        if (string.Equals(context.Table.TableSchema, "dbo", StringComparison.OrdinalIgnoreCase)
            && string.Equals(context.Table.DbName, "orders", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("Committed {MutationType} on {Table} ({Rows} rows)",
                context.MutationType, context.Table.DbName, context.AffectedRows);
        }

        return ValueTask.CompletedTask;
    }
}
```

Observers run only when a write changed at least one row. They don't run for writes made by a [workflow](/BifrostQL/guides/workflows/) that a trigger started, though [state-transition observers](/BifrostQL/guides/state-machines/) still do. On a nested `save` or `sync`, BifrostQL calls observers once for the root row (with `AffectedRows` populated), and nested child rows raise no observer calls even though before-commit and in-transaction hooks run for every node.

Because the transaction has already committed, `Connection`, `Transaction`, `Dialect`, and `ConnFactory` are `null`, and both `MutationState` and `TransactionState` are new empty bags. `Table`, `MutationType`, `Data`, `Result`, `AffectedRows`, `UserContext`, and `Model` stay populated. If an observer throws, BifrostQL catches the exception so other observers still run and the committed write stays intact. The default host logs the failure at `Error` under `BifrostQL.Core.Modules.MutationObservers` (for example, `Mutation observer ThrowingObserver threw on Insert of orders.`) with the exception attached; catch inside your observer only if you want custom recovery.

## Limit a hook to specific tables with AppliesTo

Both `IBeforeCommitMutationHook` and `IInTransactionMutationHook` are library interfaces that declare a default method you can override:

```csharp
bool AppliesTo(IDbTable table) => true;
```

Every write path checks `AppliesTo`, and BifrostQL calls a hook only for tables where `AppliesTo` returns `true`, so you don't need to repeat the table check inside your hook body. A custom hook that leaves `AppliesTo` unoverridden applies to every table in the model. The default is fail-closed on purpose: running a table on the slower row-by-row path costs speed, while skipping a hook that should have run drops an audit row or event.

When any hook applies to a table, two set-based write paths change behavior:

| Write path | What changes when any hook applies to the table |
| --- | --- |
| `updateWhere` (requires [`filtered-update`](/BifrostQL/reference/metadata-keys/#filtered-update) set to `enabled`) | BifrostQL refuses `updateWhere` with `"Filtered update of 'dbo.orders' is not available while a mutation hook (approval, history, CDC) applies to this table — they need per-row semantics. Use the batch mutation instead."` |
| `_batch` bulk fast path | The bulk fast path turns off (set hooks included), and `_batch` runs on the ordinary batch path instead; see [Bulk Batch Performance](/BifrostQL/reference/bulk-batch-performance/) for the full list of fast-path gates. |

Every host registers the built-in hooks, and each built-in overrides `AppliesTo` to return `true` only on tables that carry its own metadata ([`emit-events`](/BifrostQL/reference/metadata-keys/#cdc-outbound-events), history, approval, and [deferred effects](/BifrostQL/guides/deferred-effects/), which hold writes during an undo window). Registering a hook doesn't close the fast path by itself.

Keep a hook's `AppliesTo` predicate per table, never per operation. BifrostQL asks hooks once for the table (including batches that mix inserts, updates, and deletes); mutation transformers receive the mutation type too and may use it. The built-in CDC writer follows this pattern, deciding per table in `AppliesTo` and then filtering by operation inside its body:

```csharp
public bool AppliesTo(IDbTable table) => CdcEventConfig.FromTable(table).EmitsEvents;
```

## Soft delete: hooks see Update, not Delete

On a table with [`soft-delete`](/BifrostQL/reference/metadata-keys/#soft-delete) metadata (which marks rows deleted in a column instead of removing them), `SoftDeleteMutationTransformer` (priority `100`) rewrites a `Delete` into an `Update`. It stamps the soft-delete column (and [`soft-delete-by`](/BifrostQL/reference/metadata-keys/#soft-delete) with the [`user-audit-key`](/BifrostQL/reference/metadata-keys/#audit) actor when configured) and adds a "not already deleted" filter, so deleting an already soft-deleted row returns `0`. The one exception is a permitted `_hardDelete`, which stays a real `DELETE`.

BifrostQL runs transformers in ascending `Priority` order. Before each transformer it re-checks `AppliesTo(table, currentType, context)` against the current mutation type and passes that type to `TransformAsync`. After `SoftDeleteMutationTransformer` runs, transformers with priority above `100` see `MutationType.Update`, so a transformer gated on `MutationType.Delete` never fires for a soft-deleted row. Before-commit hooks, in-transaction hooks, and post-commit observers also see `MutationType.Update` with the stamped soft-delete column in `Data`, and the CDC outbox records an `update` event.

To see the original `Delete` before `SoftDeleteMutationTransformer` rewrites it, your transformer must run below priority `100` (equal priorities have no guaranteed order; `AuditMutationTransformer` sits at `50` for this reason). Priorities `0` to `99` belong to BifrostQL's built-in security transformers, so a custom transformer opts into that range by implementing `IAllowSecurityBandPriority`.

:::caution
If you register a custom `IMutationTransformer` with `Priority < 100` without implementing `IAllowSecurityBandPriority`, BifrostQL throws `InvalidOperationException` and the process exits at startup.
:::

### Example: block deleting posted invoices

Add an `invoices` table to your database, enable soft delete in `BifrostQL:Metadata` (`"dbo.invoices { soft-delete: deleted_at }"`), and restart the host so BifrostQL loads the table and rule:

```sql
CREATE TABLE invoices (
    id         INT IDENTITY PRIMARY KEY,
    status     NVARCHAR(20) NOT NULL,
    deleted_at DATETIME2 NULL
);

INSERT INTO invoices (status) VALUES ('posted'), ('posted'), ('draft');
```

On `dbo.invoices`, the primary key is `id`, so a delete's `data` carries `data["id"]` and never the stored `status`. Checking `data.TryGetValue("status", ...)` would always miss and let posted invoices be deleted. Read the stored row inside the write's transaction with `context.LoadRowForUpdateAsync`.

:::caution
`LoadRowForUpdateAsync` reads by the columns you pass and isn't narrowed by tenant or policy filters. On a multi-tenant or policy-scoped table, load the row's own tenant column, compare it with the caller's claim from `context.UserContext`, and answer the same text as for a missing row so out-of-reach rows don't leak through a refusal message.
:::

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;

public sealed class NoDeleteOfPostedInvoices : IMutationTransformer, IAllowSecurityBandPriority
{
    // Runs before SoftDeleteMutationTransformer (100), so it still sees MutationType.Delete.
    public int Priority => 90;

    public bool AppliesTo(IDbTable table, MutationType mutationType, MutationTransformContext context) =>
        mutationType == MutationType.Delete
        && string.Equals(table.TableSchema, "dbo", StringComparison.OrdinalIgnoreCase)
        && string.Equals(table.DbName, "invoices", StringComparison.OrdinalIgnoreCase);

    public async ValueTask<MutationTransformResult> TransformAsync(
        IDbTable table, MutationType mutationType,
        Dictionary<string, object?> data, MutationTransformContext context)
    {
        // On dbo.invoices, delete data carries the key (id), not the stored status.
        var row = await context.LoadRowForUpdateAsync(
            table,
            new[] { "status" },
            new Dictionary<string, object?> { ["id"] = data["id"] });

        var posted = row is not null && Equals(row["status"], "posted");
        return new MutationTransformResult
        {
            MutationType = mutationType,
            Data = data,
            Errors = posted ? new[] { "Posted invoices cannot be deleted." } : Array.Empty<string>(),
        };
    }
}
```

Add the transformer to your `AddBifrostQL` options in `Program.cs` (registering `IMutationTransformer` in DI isn't picked up; see [Register and unit-test hooks](#register-and-unit-test-hooks)):

```csharp
// Inside builder.Services.AddBifrostQL(o => ...):
o.AddMutationTransformer<NoDeleteOfPostedInvoices>();
```

Calling `mutation { invoices(delete: { id: 1 }) }` on a posted invoice now fails with `"Posted invoices cannot be deleted."` (`BIFROST_EXECUTION_ERROR`), and deleting it in `invoices_batch` refuses with `"actionIndex": 0`. Deleting draft invoice `3` succeeds and returns `1`.

Priority `90` puts this guard after the built-in policy (`0`), tenant (`1`), and concurrency (`60`) checks, and before `SoftDeleteMutationTransformer` (`100`). Run a transformer below priority `100` only when it needs the original verb, and keep it focused on that check.

### No public logical verb for hooks

Hooks receive no public signal that an `Update` started as a soft delete. Internally the pipeline records the logical verb in `MutationState` for the approval gate so a pending change is stored as a `delete`, yet that key and its accessors are `internal` and aren't a public contract. A hook that must tell a soft delete from an ordinary update has to check the table's `soft-delete` metadata and payload, or the check belongs in a transformer below priority `100`.

## Register and unit-test hooks

BifrostQL builds the mutation transformer chain from the `AddBifrostQL` options, while it reads hooks and observers from the service provider into singleton wrappers. Register your hooks and observers as singletons too so those wrappers don't capture scoped services:

```csharp
builder.Services.AddBifrostQL(o => o
    .BindStandardConfig(builder.Configuration)
    .AddMutationTransformer<NoDeleteOfPostedInvoices>());
builder.Services.AddSingleton<IBeforeCommitMutationHook, ShopQuantityHook>();
builder.Services.AddSingleton<IInTransactionMutationHook, OrderTimelineHook>();
builder.Services.AddSingleton<IInTransactionMutationHook, OrderItemActivityHook>();
builder.Services.AddSingleton<IMutationObserver, OrderMutationLogger>();
```

BifrostQL collects the registered hooks and observers the first time those wrappers are resolved, so services registered after `AddBifrostQL` are picked up. Hooks run in DI registration order, meaning hooks registered after `AddBifrostQL` run after the built-ins (change history, approval, deferred effects, and CDC outbox).

`MutationObserverContext` carries no `IServiceProvider` (unlike `MutationTransformContext.Services`). Keep per-action scratch data in `MutationState` and per-transaction scratch data in `TransactionState`.

### Unit-test a hook directly

Construct `MutationObserverContext` directly with its six `required` members, using `MutationObserverContext.NewMutationState()` for `MutationState` (`TransactionState` defaults to a fresh bag). Here's an xUnit test covering both a refused write and an allowed write:

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using Xunit;

public sealed class ShopQuantityHookTests
{
    private static MutationObserverContext ContextFor(int quantity) => new()
    {
        Table = new DbTable
        {
            TableSchema = "dbo",
            DbName = "order_items",
            GraphQlName = "order_items",
        },
        MutationType = MutationType.Insert,
        Data = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["quantity"] = quantity },
        Result = null,
        UserContext = new Dictionary<string, object?>(),
        MutationState = MutationObserverContext.NewMutationState(),
    };

    [Fact]
    public async Task Refuses_quantity_below_one()
    {
        var errors = await new ShopQuantityHook().BeforeCommitAsync(ContextFor(0));

        Assert.Equal("Quantity must be at least 1.", Assert.Single(errors));
    }

    [Fact]
    public async Task Allows_positive_quantity()
    {
        var errors = await new ShopQuantityHook().BeforeCommitAsync(ContextFor(2));

        Assert.Empty(errors);
    }
}
```

To test `AppliesTo` filtering and error aggregation across multiple hooks, wrap hook instances directly in `new BeforeCommitMutationHooks(hooks)`, `new InTransactionMutationHooks(hooks)`, or `new MutationObservers(observers)`.

## Troubleshooting

### If your hook didn't fire

Check the registration interface first: hooks must be registered against `IBeforeCommitMutationHook` or `IInTransactionMutationHook` (never the concrete class, and never `IInTransactionSetMutationHook`), and transformers must be added through `AddMutationTransformer<T>()` on the `AddBifrostQL` options rather than in DI. Then confirm your `AppliesTo` predicate matches both `table.TableSchema` and `table.DbName`.

### When a metadata rule is invalid

If a metadata rule (such as `approval`) is invalid, the web host process still starts, yet BifrostQL serves nothing on that endpoint. Every request gets HTTP 200 with one error: `The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem.` Check the server log for the table, the key, and what's wrong, for example `dbo.products [approval]: 'yes' - 'approval' on 'dbo.products' must be 'enabled'`.

## Reference

### `MutationObserverContext` properties by phase

| Property | Before-commit hook | In-transaction hook | Post-commit observer |
| --- | --- | --- | --- |
| `Table`, `MutationType`, `Data`, `UserContext`, `Model` | Populated (`Data` keyed by database column names) | Populated | Populated |
| `Connection` | Open write connection | Open write connection | `null` |
| `Transaction` | `DbTransaction` (`null` on `save` and `sync`) | Same as before-commit | `null` |
| `Dialect`, `ConnFactory` | Populated | Populated | `null` |
| `Result` | `null` | Identity scalar on insert into a table with one key column (read `Data` for composite or client-supplied keys); affected-row count on update or delete | Same as in-transaction |
| `AffectedRows` | `null` | Affected-row count (`0` when nothing matched) | Affected-row count (root row on `save` and `sync`) |
| `MutationState` | Per-action scratchpad | Same per-action scratchpad | New empty bag |
| `TransactionState` | Per-transaction scratchpad | Same per-transaction scratchpad | New empty bag |

### `MutationSetContext` and `MutationSetRow`

| `MutationSetContext` property | Value |
| --- | --- |
| `Table` | Target `IDbTable` |
| `Rows` | Non-empty `IReadOnlyList<MutationSetRow>` in caller order |
| `UserContext` | Caller claims dictionary |
| `Connection` | Open `DbConnection` carrying the write |
| `Transaction` | Same `DbTransaction` as `MutationObserverContext` |
| `Model` | `IDbModel` for the schema |
| `Dialect` | `ISqlDialect` for the connection |
| `ConnFactory` | `IDbConnFactory` for the connection |
| `TransactionState` | Per-transaction scratchpad shared across actions |
| `CancellationToken` | Request cancellation token |

| `MutationSetRow` property | Value |
| --- | --- |
| `MutationType` | Row verb (`Insert`, `Update`, or `Delete`) |
| `Data` | Post-transformer payload keyed by database column names |
| `Key` | Plain value on a table with one key column (generated ID on insert); on a composite key, an update or delete holds a case-insensitive dictionary from column name to value |
| `MutationState` | Per-row scratchpad from that row's transformer and before-commit phases |

### Built-in mutation transformer priorities

| Built-in mutation transformer | Priority | Band |
| --- | --- | --- |
| `PolicyMutationTransformer` | 0 | Security (`0` to `99`) |
| `TenantMutationTransformer` | 1 | Security (`0` to `99`) |
| `AutoFilterMutationTransformer` | 1 | Security (`0` to `99`) |
| `ReadOnlyCaller` | 1 | Security (`0` to `99`) |
| `StateMachineMutationTransformer` | 2 | Security (`0` to `99`) |
| `EncryptOnWriteMutationTransformer` | 40 | Security (`0` to `99`) |
| `AuditMutationTransformer` | 50 | Security (`0` to `99`) |
| `ConcurrencyMutationTransformer` | 60 | Security (`0` to `99`) |
| `SoftDeleteMutationTransformer` | 100 | Data filtering (`100` to `199`) |
| `EnumValueMutationTransformer` | 150 | Data filtering (`100` to `199`) |
| `TenantForeignKeyMutationTransformer` | 155 | Data filtering (`100` to `199`) |
| `ExtendedServerValidationTransformer` | 199 | Data filtering (`100` to `199`) |

## Related

- [Extending the Pipeline with C# Hooks](/BifrostQL/guides/extensibility/): query filters, custom resolvers, and the other pipeline extension points.
- [Emitting Change Events (CDC)](/BifrostQL/guides/cdc-events/): the built-in in-transaction hook that writes outbox events.
- [Recording Change History](/BifrostQL/guides/change-history/): the built-in hook that tracks changes across both in-transaction phases.
- [Bulk Batch Performance](/BifrostQL/reference/bulk-batch-performance/): the full list of gates that control the `_batch` fast path.
- [Mutations](/BifrostQL/guides/mutations/): single-row writes, `_batch`, `delta`, `updateWhere`, and nested `save`/`sync` syntax.
