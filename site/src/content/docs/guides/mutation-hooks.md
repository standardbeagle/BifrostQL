---
title: "BifrostQL Mutation Hooks: Timing, AppliesTo & Soft Delete"
description: "Write C# before-commit and in-transaction mutation hooks in BifrostQL: read generated insert IDs, scope tables with AppliesTo, and handle soft-delete rewrites."
---

Use a mutation hook to write a dependent row in the same transaction as an insert, veto a write before SQL runs, or react after commit. BifrostQL gives host code four seams to act on a write. Three of their behaviours are easy to misread, and each one costs correctness or performance when it is.

| Seam | Interface | Runs | Can abort? |
|------|-----------|------|-----------|
| Mutation transformer | `IMutationTransformer` | Before any SQL, in priority order | Yes (returned `Errors`) |
| Before-commit hook | `IBeforeCommitMutationHook` | Inside the transaction, immediately **before** the write | Yes (returned errors or a throw) |
| In-transaction hook | `IInTransactionMutationHook` (`IInTransactionSetMutationHook` for set writes) | Inside the transaction, immediately **after** the write | Yes (a throw) |
| Mutation observer | `IMutationObserver` | After commit | No (failures are swallowed) |

All of these interfaces live in `BifrostQL.Core.Modules`.

## Read a generated insert id inside the transaction

A before-commit hook cannot see a generated id: it runs before the `INSERT`, and the pipeline passes it `Result = null`. A post-commit observer can see the id, but the transaction has already committed, so anything it writes is not atomic with the row.

`IInTransactionMutationHook.AfterWriteInTransactionAsync(MutationObserverContext)` runs between the two. The pipeline executes the write, then calls the hook on the same connection and transaction, with `context.Result` set to the write's result:

- **Insert:** the scalar the dialect's identity read returns. For a table with a single-column, database-generated key, that is the new key.
- **Update / delete:** the affected-row count. A count of `0` means the write was scoped away (tenant, policy, soft-delete filter) or matched nothing. Do not act on it.

For a composite key, or a key the client supplied, read the key columns from `context.Data` instead of `Result`. The built-in CDC outbox writer does the same: it takes the key from `Result` only on an insert into a single-key table.

`context.Data` holds the post-transformer payload, keyed by **database column names**.

The ambient state in this phase:

| Property | Value in the in-transaction phase |
|----------|-----------------------------------|
| `Connection` | The open connection carrying the write |
| `Transaction` | The `DbTransaction` wrapping the write. **`null` on the nested-mutation (tree-sync) path**, which runs its transaction as SQL `BEGIN`/`COMMIT` on the connection. A command run on `Connection` there still joins that transaction. Check `Connection`, not `Transaction`, to tell whether you are in a transaction. |
| `Dialect` | The `ISqlDialect` for that connection |
| `Model` | The `IDbModel` |
| `MutationState` | Per-action scratchpad shared with the same action's before-commit phase |
| `TransactionState` | Scratchpad shared by every action of the transaction (a batch's rows, a tree's nodes) |

The hook runs on every write path that executes a per-row write: single-row insert, update and delete (soft and hard); every row of a batch mutation; and every node of a nested tree mutation. It does **not** run when the approval gate diverts a write into a pending change (no write happened), or on a path that refuses or skips per-row hooks (see [Limit a hook to specific tables with AppliesTo](#limit-a-hook-to-specific-tables-with-appliesto)).

### Example: create a dependent row with the new id

```csharp
using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

public sealed class OrderTimelineHook : IInTransactionMutationHook
{
    // The hook is called only for a table AppliesTo accepts (section 2).
    private static bool IsOrders(IDbTable table) =>
        string.Equals(table.TableSchema, "dbo", StringComparison.OrdinalIgnoreCase)
        && string.Equals(table.DbName, "orders", StringComparison.OrdinalIgnoreCase);

    public bool AppliesTo(IDbTable table) => IsOrders(table);

    public async ValueTask AfterWriteInTransactionAsync(MutationObserverContext context)
    {
        if (context.MutationType != MutationType.Insert)
            return;

        if (context.Connection is null || context.Dialect is null || context.Result is null)
            throw new BifrostExecutionError("Order timeline could not be recorded.");

        var dialect = context.Dialect;
        var p = dialect.ParameterPrefix;
        await using var cmd = context.Connection.CreateCommand();
        cmd.Transaction = context.Transaction; // null on tree-sync; the connection carries the transaction
        cmd.CommandText =
            $"INSERT INTO {dialect.TableReference("dbo", "order_timeline")} " +
            $"({dialect.EscapeIdentifier("order_id")}, {dialect.EscapeIdentifier("event")}) " +
            $"VALUES ({p}order_id, {p}event)";

        AddParameter(cmd, $"{p}order_id", context.Result);   // the generated orders.id
        AddParameter(cmd, $"{p}event", "created");
        await cmd.ExecuteNonQueryAsync();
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

**A throw rolls the write back.** The hook composite does not catch, so the exception leaves the transaction scope and the pipeline rolls back the `INSERT` together with anything the hook already wrote. Throw `BifrostExecutionError` to choose the message; any other exception type is wrapped as a database error.

**Set `ErrorCode` to give the refusal a code.** A `BifrostExecutionError` thrown by a hook, or a transformer result carrying `Errors` and `ErrorCode`, reaches a `/graphql` client with that code in `errors[].extensions.code` and the message unchanged, on single-row writes and `_batch` alike. Set `ErrorCode` on a refusing `MutationTransformResult` directly:

```csharp
return new MutationTransformResult
{
    MutationType = mutationType,
    Data = data,
    Errors = new[] { "The booking was refused." },
    ErrorCode = "BOOKING_REFUSED",
};
```

`MutationTransformersWrap.TransformAsync` stops at the first transformer that returns non-empty `Errors`; later transformers do not run. The error message joins that single transformer's `Errors` array with `; `, and `extensions.code` carries its `ErrorCode`. A client branches on the code instead of matching message text:

```json
{ "errors": [ { "message": "The booking was refused.",
                "extensions": { "code": "BOOKING_REFUSED" } } ] }
```

A `BifrostExecutionError` without a code answers `BIFROST_EXECUTION_ERROR`. Any other exception a hook throws answers `DATABASE_ERROR` with a generic message.

## One call per write: IInTransactionSetMutationHook

Available since NuGet `0.4.819` (`v0.4.29`). A hook that writes a sibling row per written row costs one statement per row when it is called once per row. Implement `IInTransactionSetMutationHook` instead and it is called **once per write**, after the write and before commit, on the write's connection and transaction, with every written row in row order. Each `MutationSetRow` carries the row's own `MutationType` (a batch can mix verbs), its `Data` as written, its `Key` (the generated identity on an insert, the key value(s) otherwise) and its own `MutationState`. A throw rolls the whole write back.

| Write path | How `AfterSetWriteInTransactionAsync` is called |
|---|---|
| Single-row write | Once with a one-row `Rows` list |
| `<table>_batch`, `delta`, or `DeltaAsync` | Once with every row the write changed, in row order |
| `save` or `sync` | Once per level, with one table's rows at one depth of the tree |
| Any write that changed zero rows | Not called |

```csharp
using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;

public sealed class ActivityHook : IInTransactionSetMutationHook
{
    public bool AppliesTo(IDbTable table) =>
        string.Equals(table.DbName, "time_entries", StringComparison.OrdinalIgnoreCase);

    public async ValueTask AfterSetWriteInTransactionAsync(MutationSetContext context)
    {
        if (context.Dialect is null)
            throw new BifrostExecutionError("Activity events could not be recorded.");

        var dialect = context.Dialect;
        var p = dialect.ParameterPrefix;
        await using var cmd = context.Connection.CreateCommand();
        cmd.Transaction = context.Transaction;

        var tuples = new List<string>(context.Rows.Count);
        for (var i = 0; i < context.Rows.Count; i++)
        {
            var row = context.Rows[i];
            tuples.Add($"({p}k{i}, {p}op{i})");
            AddParameter(cmd, $"{p}k{i}", row.Key);
            AddParameter(cmd, $"{p}op{i}", row.MutationType.ToString().ToLowerInvariant());
        }

        cmd.CommandText =
            $"INSERT INTO {dialect.TableReference("dbo", "activity_log")} " +
            $"({dialect.EscapeIdentifier("entry_id")}, {dialect.EscapeIdentifier("op")}) " +
            $"VALUES {string.Join(", ", tuples)}";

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

builder.Services.AddSingleton<IInTransactionMutationHook, ActivityHook>();
```

Register it as an `IInTransactionMutationHook`, like any in-transaction hook: the composite sees the set form and never also calls it per row. A hook that implements only `IInTransactionMutationHook` keeps one call per row on every path, each before the next row's statement. A table whose applying in-transaction hooks are all set-aware keeps a run of inserts in one statement on PostgreSQL; one per-row hook on the table sends its rows one by one.

## Before-commit hooks and post-commit observers

### Before-commit veto hook: `IBeforeCommitMutationHook`

`IBeforeCommitMutationHook` runs inside the transaction immediately before the write executes:

```csharp
public interface IBeforeCommitMutationHook
{
    ValueTask<IReadOnlyList<string>> BeforeCommitAsync(MutationObserverContext context);
    bool AppliesTo(IDbTable table) => true;
}
```

In this phase `context.Result` and `context.AffectedRows` are `null`. `Connection`, `Transaction` (`null` on tree-sync), `Dialect`, `Model`, `ConnFactory`, `MutationState` and `TransactionState` are populated.

`BeforeCommitMutationHooks` runs every applying hook in registration order and aggregates returned errors; when any hook returns a non-empty list, the pipeline throws a `BifrostExecutionError` joining them with `; ` and rolls back the transaction. Throw `BifrostExecutionError` directly when you need a custom `ErrorCode`.

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;

public sealed class NonNegativeOrderTotalHook : IBeforeCommitMutationHook
{
    public bool AppliesTo(IDbTable table) =>
        string.Equals(table.DbName, "orders", StringComparison.OrdinalIgnoreCase);

    public ValueTask<IReadOnlyList<string>> BeforeCommitAsync(MutationObserverContext context)
    {
        if (context.MutationType is MutationType.Insert or MutationType.Update
            && context.Data.TryGetValue("total", out var raw)
            && raw is not null
            && Convert.ToDecimal(raw) < 0m)
        {
            return ValueTask.FromResult<IReadOnlyList<string>>(
                new[] { "Order total cannot be negative." });
        }

        return ValueTask.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
    }
}
```

### Post-commit observer: `IMutationObserver`

`IMutationObserver` runs after the transaction commits and cannot abort the write:

```csharp
public interface IMutationObserver
{
    ValueTask OnMutationAsync(MutationObserverContext context);
}
```

Observers are notified only when a write changed at least one row (and not while workflow-trigger suppression is active). `IMutationObserver` has no `AppliesTo` method; filter on `context.Table` inside `OnMutationAsync`.

Because the transaction has already committed, `Connection`, `Transaction`, `Dialect` and `ConnFactory` are `null`, and `MutationState` is an empty bag. `Table`, `MutationType`, `Data`, `Result`, `AffectedRows` (`null` on tree `save`/`sync`), `UserContext` and `Model` are populated. Any exception an observer throws is swallowed so other observers still run; the default host does not log it, so catch and log inside the observer.

```csharp
using BifrostQL.Core.Modules;
using Microsoft.Extensions.Logging;

public sealed class OrderMutationLogger : IMutationObserver
{
    private readonly ILogger<OrderMutationLogger> _logger;

    public OrderMutationLogger(ILogger<OrderMutationLogger> logger) => _logger = logger;

    public ValueTask OnMutationAsync(MutationObserverContext context)
    {
        if (string.Equals(context.Table.DbName, "orders", StringComparison.OrdinalIgnoreCase))
            _logger.LogInformation("Committed {MutationType} on {Table} ({Rows} rows)",
                context.MutationType, context.Table.DbName, context.AffectedRows);

        return ValueTask.CompletedTask;
    }
}
```

## Register hooks and observers

Register hooks and observers as DI services. The pipeline resolves the composites `BeforeCommitMutationHooks`, `InTransactionMutationHooks` and `MutationObservers`, which `AddBifrostQL` registers as **singletons** built from every registered `IBeforeCommitMutationHook`, `IInTransactionMutationHook` and `IMutationObserver`. Register yours as singletons too, so the singleton composites do not capture scoped instances:

```csharp
builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration));
builder.Services.AddSingleton<IBeforeCommitMutationHook, NonNegativeOrderTotalHook>();
builder.Services.AddSingleton<IInTransactionMutationHook, OrderTimelineHook>();
builder.Services.AddSingleton<IMutationObserver, OrderMutationLogger>();
```

The composites collect the services the first time they are resolved, so a hook or observer registered after `AddBifrostQL` is still picked up. Hooks run in DI registration order: registered after `AddBifrostQL`, yours run after the built-ins it adds (change history, approval, deferred effects, CDC outbox). `MutationObserverContext` carries no `IServiceProvider` (unlike `MutationTransformContext.Services`); keep per-action data in `MutationState` and per-transaction data in `TransactionState`.

### Unit-testing a hook

Construct `MutationObserverContext` directly with its six `required` members, using `MutationObserverContext.NewMutationState()` for `MutationState` (`TransactionState` defaults to a fresh bag):

```csharp
var context = new MutationObserverContext
{
    Table = ordersTable,
    MutationType = MutationType.Insert,
    Data = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["total"] = -5m },
    Result = null,
    UserContext = new Dictionary<string, object?>(),
    MutationState = MutationObserverContext.NewMutationState(),
};

var errors = await new NonNegativeOrderTotalHook().BeforeCommitAsync(context);
```

To test composite filtering (`AppliesTo`) and error aggregation, wrap hook instances directly in `new BeforeCommitMutationHooks(hooks)`, `new InTransactionMutationHooks(hooks)` or `new MutationObservers(observers)`.

## Limit a hook to specific tables with AppliesTo

Both hook interfaces carry a default method:

```csharp
bool AppliesTo(IDbTable table) => true;
```

Every write path reads it. The composites call a hook only for a table its `AppliesTo` accepts, so a hook that refuses a table is never called for that table's writes, on any path, and its body need not check the table again. Two set-based write paths also ask it, through `BeforeCommitMutationHooks.AnyApplies(table)` and `InTransactionMutationHooks.AnyApplies(table)`, because they cannot run per-row hooks:

- **Bulk batch fast path.** If any registered hook applies to the table, the batch runs row by row instead. The [bulk-batch reference](/BifrostQL/reference/bulk-batch-performance/) lists this among the fast-path gates.
- **Filtered update (`updateWhere`).** If any registered hook applies to the table, the request is refused with "Filtered update ... is not available while a mutation hook (approval, history, CDC) applies to this table".

The gate asks whether a hook applies to the table. Registering a hook does not close the fast path by itself. Every host registers the built-in hooks, and each one overrides `AppliesTo` to answer `true` only for tables carrying its own metadata (`emit-events`, history, approval, deferred). So in a host with only built-ins, the fast path stays open for every table that did not opt in.

**A host hook that does not override `AppliesTo` applies to every table.** One such hook turns off the bulk fast path, and refuses `updateWhere`, on every table in the model. The default is fail-closed: running a hook on the slow path is only slower, while skipping a hook that should have run is a correctness bug (a missing audit row, a missing event).

### Narrowing correctly

Override `AppliesTo` with the table predicate the hook acts on, as `OrderTimelineHook` does in [Read a generated insert id inside the transaction](#read-a-generated-insert-id-inside-the-transaction) with `IsOrders`. That one predicate decides both whether the hook is called and whether the table can take the bulk fast path, so the per-row and set-based paths agree: a table where `AppliesTo` returns `false` gets no hook call on either.

:::note[Changed in NuGet 0.4.819 (v0.4.29)]
Through NuGet `0.4.740` (`v0.4.28`), the per-row path called every registered hook regardless of what `AppliesTo` returned, so hooks had to repeat the table check in their bodies. Starting in NuGet `0.4.819` (`v0.4.29`), the composites filter per-row calls by `AppliesTo`; repeating the check inside the body is harmless but no longer needed.
:::

Keep the predicate per **table**, not per operation. Applicability is asked once for a whole batch, which can mix inserts, updates and deletes. The built-in CDC writer follows this rule:

```csharp
public bool AppliesTo(IDbTable table) => CdcEventConfig.FromTable(table).EmitsEvents;
```

Its body no-ops on that same `EmitsEvents` check, then decides per operation.

## Soft delete: hooks see Update, not Delete

On a table with `soft-delete` metadata, `SoftDeleteMutationTransformer` (priority **100**) turns a `Delete` into an `Update` that stamps the soft-delete column (and `soft-delete-by`, when configured, with the `user-audit-key` actor) and adds a "not already deleted" filter. The one exception is a permitted `_hardDelete`, which stays a real `DELETE`.

`MutationTransformersWrap.TransformAsync` runs transformers in ascending `Priority` order. Before each one it re-checks `AppliesTo(table, currentType, context)` against the **current** mutation type, and passes that type to `TransformAsync`. So after the soft-delete transformer:

- **Transformers with priority above 100** see `MutationType.Update`. A transformer that gates on `MutationType.Delete` never fires for a soft-deleted row.
- **Before-commit hooks, in-transaction hooks and post-commit observers** see `MutationType.Update` too. The soft-delete path builds its hook context as an update and notifies observers with `MutationType.Update`. The CDC outbox records it as an `update` event.

A transformer that must observe the original delete has to sit **strictly below 100**. Equal priorities have no guaranteed order. The built-in `AuditMutationTransformer` sits at 50 for this reason.

`ModulePriorityFloorGuard` reserves priorities `0–99` for built-in security transformers and throws `InvalidOperationException`, the first time the host composes its transformers, for any consumer-registered `IMutationTransformer` with `Priority < 100` unless it also implements `IAllowSecurityBandPriority`.

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;

public sealed class NoDeleteOfPostedInvoices : IMutationTransformer, IAllowSecurityBandPriority
{
    // Below SoftDeleteMutationTransformer (100): this sees MutationType.Delete
    // before the rewrite to Update.
    public int Priority => 90;

    public bool AppliesTo(IDbTable table, MutationType mutationType, MutationTransformContext context) =>
        mutationType == MutationType.Delete
        && string.Equals(table.DbName, "invoices", StringComparison.OrdinalIgnoreCase);

    public ValueTask<MutationTransformResult> TransformAsync(
        IDbTable table, MutationType mutationType,
        Dictionary<string, object?> data, MutationTransformContext context)
    {
        // data is keyed by database column names.
        var posted = data.TryGetValue("status", out var status) && Equals(status, "posted");
        return ValueTask.FromResult(new MutationTransformResult
        {
            MutationType = mutationType,
            Data = data,
            Errors = posted ? new[] { "Posted invoices cannot be deleted." } : Array.Empty<string>(),
        });
    }
}
```

```csharp
builder.Services.AddBifrostQL(o => o
    .BindStandardConfig(builder.Configuration)
    .AddMutationTransformer<NoDeleteOfPostedInvoices>());
```

Put a transformer below priority 100 only when it needs the original verb. A transformer in the security band runs before soft-delete and before the data-filtering band (`100–199`); keep it to the decision that needs the original verb.

| Built-in mutation transformer | Priority | Band |
|---|---|---|
| `PolicyMutationTransformer` | 0 | Security (`0–99`) |
| `TenantMutationTransformer` | 1 | Security (`0–99`) |
| `StateMachineMutationTransformer` | 2 | Security (`0–99`) |
| `EncryptOnWriteMutationTransformer` | 40 | Security (`0–99`) |
| `AuditMutationTransformer` | 50 | Security (`0–99`) |
| `ConcurrencyMutationTransformer` | 60 | Security (`0–99`) |
| `SoftDeleteMutationTransformer` | 100 | Data filtering (`100–199`) |

### No public "logical verb" for hooks

Hooks get no public signal that an `Update` started as a soft delete. Internally the pipeline records the logical verb in `MutationState` for the approval gate, so a pending change is stored as a `delete`. That key and its accessors are `internal`, not a contract, so do not read them. A hook that must tell a soft delete from an ordinary update has to decide from the table's `soft-delete` metadata and the payload, or the decision belongs in a transformer below priority 100.

## See also

- [Extending the Pipeline with C# Hooks](/BifrostQL/guides/extensibility/) for the other extension points
- [Emitting Change Events (CDC)](/BifrostQL/guides/cdc-events/), the built-in in-transaction hook
- [Recording Change History](/BifrostQL/guides/change-history/), a hook that spans both in-transaction phases
- [Bulk batch performance](/BifrostQL/reference/bulk-batch-performance/) for the full fast-path gate list
