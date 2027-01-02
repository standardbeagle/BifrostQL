---
title: "Extend BifrostQL with C# Hooks and Transformers"
description: "Add custom C# logic to BifrostQL: filter and mutation transformers, mutation hooks, async validation, computed column providers, and query observers."
---

Suppose your shop API needs a rule that metadata alone can't express, such as blocking new line items on shipped orders or enforcing a credit limit under concurrent writes. BifrostQL exposes C# extension points across its query and write pipeline, resolved through the host's dependency injection (DI). For zero-code rules driven by metadata (tenant isolation, soft delete, audit columns, or state machines), use the [Module System](/BifrostQL/guides/modules/) first.

## Pick the right extension point

The walkthrough below builds a mutation transformer; if you need a different extension point, jump straight to its row:

| What you want to do | Interface | Section |
| --- | --- | --- |
| Inject a `WHERE` clause on every read of a table | `IFilterTransformer` (`SingleColumnFilterTransformerBase`) | [Filter transformers](#filter-transformers) |
| Rewrite a mutation payload or type, or block a write earlier in the pipeline | `IMutationTransformer` (`MetadataMutationTransformerBase`) | [Mutation transformers](#mutation-transformers) |
| Allow or veto a write after all transformers have changed the data, before SQL runs | `IBeforeCommitMutationHook` | [Before-commit veto hooks](#before-commit-veto-hooks) |
| Write dependent rows after SQL executes in the same transaction, or react after commit | `IInTransactionMutationHook`, `IInTransactionSetMutationHook`, `IMutationObserver` | [Mutation Hooks](/BifrostQL/guides/mutation-hooks/) |
| Run async field- or row-level validation wired up by metadata | `IServerValidationProvider` | [Async server validation](#async-server-validation) |
| Expose a virtual read-only GraphQL field computed in C# | `IComputedColumnProvider` (`IBatchComputedColumnProvider`) | [Provider-backed computed columns](#provider-backed-computed-columns) |
| Log, trace, or measure query phases without changing the query | `IQueryObserver` | [Query observers](#query-observers) |

## Block line items on closed orders

Start with the `shop` database from the [Quickstart](/BifrostQL/getting-started/) (`customers`, `products`, `orders`, `order_items`). Say you want to refuse any new `order_items` row whose parent order in `orders` isn't `"open"`, and you want that check to hold inside single inserts, batches, and nested writes.

A mutation transformer (`IMutationTransformer`) runs on a write before SQL executes, where it can rewrite the payload or block the operation. Because this rule needs the parent order's current `status`, the transformer calls `context.LoadRowForUpdateAsync`, which locks that order row until commit so nobody can ship the order while the line is being added:

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;

public sealed class OpenOrderTransformer : IMutationTransformer
{
    public int Priority => 210;

    public bool AppliesTo(IDbTable table, MutationType mutationType, MutationTransformContext context) =>
        mutationType == MutationType.Insert && table.Metadata.ContainsKey("x-open-orders-only");

    public async ValueTask<MutationTransformResult> TransformAsync(
        IDbTable table,
        MutationType mutationType,
        Dictionary<string, object?> data,
        MutationTransformContext context)
    {
        if (!data.TryGetValue("order_id", out var orderId) || orderId is null)
        {
            return new MutationTransformResult
            {
                MutationType = mutationType,
                Data = data,
                Errors = new[] { "The order is not available." },
            };
        }

        var orders = context.Model.GetTableFromDbName("dbo", "orders");
        var order = await context.LoadRowForUpdateAsync(
            orders,
            new[] { "status" },
            new Dictionary<string, object?> { ["id"] = orderId });

        var errors = order is null
            ? new[] { "The order is not available." }
            : !Equals(order["status"], "open")
                ? new[] { $"Order {orderId} is {order["status"]}; lines can only be added to open orders." }
                : Array.Empty<string>();

        return new MutationTransformResult
        {
            MutationType = mutationType,
            Data = data,
            Errors = errors,
        };
    }

    public bool RequiresWriteTransaction(IDbTable table) =>
        table.Metadata.ContainsKey("x-open-orders-only");

    public bool ChecksBatchBeforeWriting(IDbTable table) => true;
}
```

`Priority => 210` puts the transformer in the application band, after BifrostQL's built-in security and data-filtering transformers (see [Priority bands](#priority-bands)). A missing `order_id` deliberately gets the same message as an order that doesn't exist, so callers can't tell the two cases apart.

This example assumes the single-tenant `shop` database. `LoadRowForUpdateAsync` matches only the columns you pass and applies no tenant or policy filter. In an application with tenant or policy scopes, check access first and return the same error for a missing row and an out-of-reach row so callers can't probe for IDs.

Turn the rule on for `dbo.order_items` by adding this `Metadata` array into the `BifrostQL` section you already have in `appsettings.json` from the [Quickstart](/BifrostQL/getting-started/#configure) (see [Configuration & Metadata Syntax](/BifrostQL/reference/configuration/#metadata-rule-syntax) for the rule grammar):

```json
"Metadata": [
  "dbo.order_items { x-open-orders-only: true }"
]
```

Any metadata key that isn't built in must start with `x-` (such as `x-open-orders-only` or `x-region-filter`), so BifrostQL treats it as a custom key rather than a typo in a built-in name (see [Metadata Key Reference](/BifrostQL/reference/metadata-keys/)). Both `OpenOrderTransformer` and the `InvoiceLockTransformer` example below check only whether the key is present, so setting `x-open-orders-only: false` or `x-invoice-lock: false` still enables the rule; remove the key to switch it off.

Register `OpenOrderTransformer` inside `AddBifrostQL` in `Program.cs`:

```csharp
using BifrostQL.Server;

builder.Services.AddBifrostQL(o => o
    .BindStandardConfig(builder.Configuration)
    .AddMutationTransformer<OpenOrderTransformer>());
```

Restart the host and run this mutation in the playground (GraphiQL) to add a line item to order 2, which is already shipped in the seeded `shop` database:

```graphql
mutation {
  order_items(insert: { order_id: 2, product_id: 1, quantity: 1 })
}
```

BifrostQL refuses the insert and rolls back the transaction before any `INSERT` runs:

```json
{
  "errors": [
    {
      "message": "Order 2 is shipped; lines can only be added to open orders.",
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

Inserting on open order 1 succeeds and returns the new line's ID in `data.order_items`. Inserting on a missing order ID like `99` returns `"The order is not available."`.

A `_batch` mutation runs every action in one transaction. Its set-based fast path normally runs transformers before that transaction opens, where there is nothing to lock. Overriding `RequiresWriteTransaction` puts the check inside the transaction. Because `OpenOrderTransformer` reads only `orders`, which an `order_items` batch doesn't write, returning `true` from `ChecksBatchBeforeWriting` lets BifrostQL check every line first and keep the batch on the fast path (see [Reading inside the write transaction](#reading-inside-the-write-transaction)). Send a batch whose first line targets open order 1 and whose second targets shipped order 2:

```graphql
mutation {
  order_items_batch(actions: [
    { insert: { order_id: 1, product_id: 2, quantity: 1 } },
    { insert: { order_id: 2, product_id: 2, quantity: 1 } }
  ])
}
```

The second action trips `OpenOrderTransformer`, so BifrostQL rolls back the entire batch and neither row lands in `order_items`. The error includes `"actionIndex": 1` (zero-based) so the caller knows which action failed:

```json
{
  "errors": [
    {
      "message": "Order 2 is shipped; lines can only be added to open orders.",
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

Nested tree writes (`orders(sync: ...)`) run the same transformer on child `order_items` rows, so adding a child line to shipped order 2 through `orders(sync: ...)` is refused with the same message.

If your transformer didn't fire, check two things: make sure you registered it with `AddMutationTransformer<T>()` inside `AddBifrostQL` (direct `AddSingleton<IMutationTransformer, T>()` registrations aren't picked up), and verify the metadata rule on `dbo.order_items` is present and valid. If the key name is invalid, every request answers with the invalid-configuration error covered in [Startup and configuration errors](#startup-and-configuration-errors).

## Filter transformers

A filter transformer injects a `WHERE` clause on every read of a matching table, including nested joins. Extend `SingleColumnFilterTransformerBase` when your filter compares one column named by a metadata rule.

A claim without a mapping of its own arrives in `UserContext` as a `string[]`, because a token can carry it more than once. Passing that raw array directly to `TableFilterFactory.Equals` fails SQL parameter binding with `DATABASE_ERROR`, so `RegionFilter` unwraps a single-element array first:

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

public sealed class RegionFilter : SingleColumnFilterTransformerBase
{
    public RegionFilter() : base("x-region-filter", priority: 150) { }

    public override string ModuleName => "region-filter";

    protected override TableFilter BuildFilter(
        IDbTable table, string columnName, QueryTransformContext context)
    {
        context.UserContext.TryGetValue("region", out var claim);
        var region = claim is string[] { Length: 1 } one ? one[0] : claim as string;
        if (region is null)
            throw new BifrostExecutionError("Region context is required.");

        return TableFilterFactory.Equals(table, columnName, region);
    }
}
```

Priority `150` places `RegionFilter` in the data-filtering band (see [Priority bands](#priority-bands)). Because the [Quickstart](/BifrostQL/getting-started/) runs with `DisableAuth: true`, turn authentication on and send a [JWT bearer token](/BifrostQL/guides/authentication/#jwt-bearer-tokens) whose `region` claim is `west` (see [The shared identity contract](/BifrostQL/guides/authentication/#the-shared-identity-contract) for how claims map into `UserContext`).

Bind the filter to `dbo.customers` in `BifrostQL:Metadata`:

```text
dbo.customers { x-region-filter: region }
```

`shop.customers` has no `region` column yet, so add it and set customer 2 to `east`:

```sql
ALTER TABLE customers ADD region NVARCHAR(20) NOT NULL DEFAULT 'west';
GO
UPDATE customers SET region = 'east' WHERE id = 2;
```

The host needs a restart to see a new column, so restart after registering `RegionFilter`.

Register it inside `AddBifrostQL`:

```csharp
o.AddFilterTransformer<RegionFilter>();
```

Query `customers` with that token:

```graphql
{
  customers {
    data {
      id
      name
      region
    }
    total
  }
}
```

Only the two west-region customers come back, with `total` scoped to the filter:

```json
{
  "data": {
    "customers": {
      "data": [
        {
          "id": 1,
          "name": "Ada Park",
          "region": "west"
        },
        {
          "id": 3,
          "name": "Chloe Webb",
          "region": "west"
        }
      ],
      "total": 2
    }
  }
}
```

The filter also runs on nested joins, so `{ orders(filter: { id: { _lte: 2 } }) { data { id customers { name region } } } }` returns Ada Park on order 1 and `null` for `customers` on order 2 (an east-region customer).

Throwing a `BifrostExecutionError` from a filter transformer aborts the query so you can fail closed on missing security context. A caller without a `region` claim querying `customers` receives `"Region context is required."` (`BIFROST_EXECUTION_ERROR`).

## Mutation transformers

The walkthrough built a guard with `IMutationTransformer`; this section covers the rest of the contract, including custom error codes, soft-delete ordering, transaction timing, and nested writes. `TransformAsync` receives `Data` keyed by database column names (on a delete, `Data` holds only the primary key columns) and returns a `MutationTransformResult`. If a request repeats an operation ID that BifrostQL has already recorded, it returns the recorded answer and runs no transformers.

The `invoices`, `events`, and `contacts` tables used in the samples below aren't part of `shop`; those examples show the shape of each interface so you can adapt them to your own schema.

The transformer below checks an external ledger service injected through DI before allowing an invoice update:

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;

public interface IInvoiceLedger
{
    ValueTask<bool> IsPostedAsync(object? invoiceId);
}

public sealed class InvoiceLockTransformer : IMutationTransformer
{
    private readonly IInvoiceLedger _ledger;

    public InvoiceLockTransformer(IInvoiceLedger ledger) => _ledger = ledger;

    public int Priority => 200;

    // Applies only to tables with x-invoice-lock metadata, and only on updates.
    public bool AppliesTo(IDbTable table, MutationType mutationType, MutationTransformContext context) =>
        mutationType == MutationType.Update && table.Metadata.ContainsKey("x-invoice-lock");

    public async ValueTask<MutationTransformResult> TransformAsync(
        IDbTable table,
        MutationType mutationType,
        Dictionary<string, object?> data,
        MutationTransformContext context)
    {
        data.TryGetValue("id", out var id);
        var posted = await _ledger.IsPostedAsync(id);

        return new MutationTransformResult
        {
            MutationType = mutationType,
            Data = data,
            Errors = posted ? new[] { "Posted invoices cannot be edited." } : Array.Empty<string>(),
            ErrorCode = posted ? "INVOICE_POSTED" : null,
        };
    }
}
```

`InvoiceLockTransformer` queries the external ledger at the time `TransformAsync` runs. The SQL transaction doesn't lock that ledger, so an invoice can still be posted between the check and the database update.

Because `AppliesTo` checks `mutationType == MutationType.Update`, a real delete passes this transformer. On a soft-delete table, however, BifrostQL's soft-delete transformer has already rewritten `Delete` to `Update` at priority `100`, so every later transformer, hook, and observer sees `MutationType.Update`, and `InvoiceLockTransformer` at priority `200` refuses it with `"Posted invoices cannot be edited."`. To see the original `Delete` on a soft-delete table, a transformer needs a priority below `100` and must opt into the security band (see [Priority bands](#priority-bands), [Soft delete: hooks see Update, not Delete](/BifrostQL/guides/mutation-hooks/#soft-delete-hooks-see-update-not-delete), and [block deleting posted invoices](/BifrostQL/guides/mutation-hooks/#example-block-deleting-posted-invoices)). Because a delete passes only primary key columns in `data`, a delete guard also has to load the row's status with `LoadRowForUpdateAsync`.

When a transformer returns a non-empty `Errors` array, the chain stops at that transformer and refuses the write with a `BifrostExecutionError` whose message joins `Errors` with `"; "` and copies `ErrorCode` into `extensions.code`. If the write transaction is already open, BifrostQL rolls it back; on a batch's set-based fast path, transformers usually run before the transaction opens, so there is nothing to roll back:

```json
{
  "errors": [
    {
      "message": "Posted invoices cannot be edited.",
      "path": ["invoices"],
      "extensions": {
        "code": "INVOICE_POSTED",
        "codes": ["INVOICE_POSTED", "BIFROST_EXECUTION_ERROR"]
      }
    }
  ],
  "data": {
    "invoices": null
  }
}
```

Updating a draft invoice succeeds, and in `invoices_batch` a single posted invoice aborts the whole batch with `extensions.actionIndex` naming the failing item. See [GraphQL API Contract](/BifrostQL/reference/graphql-api/#error-codes) for built-in error codes.

For a synchronous transformer gated on one metadata key whose value names a column, extend `MetadataMutationTransformerBase` instead. Pass the key and priority to its constructor, implement `ModuleName`, and override `TransformCore(table, mutationType, data, context, columnName)`. Its `AppliesTo` already checks that the key is present.

### Reading inside the write transaction

Single-row writes (insert, update, delete, and upsert), batches that run row by row, `updateWhere`, `save`, and `sync` all run transformers inside the write's transaction. The set-based fast path for batches normally runs transformers before its transaction opens, so `Connection` is `null` there.

If your guard reads rows that the same batch might write, override only `RequiresWriteTransaction(table)` using the same table check as `AppliesTo`. BifrostQL then runs batches for that table row by row inside the write transaction, so each row is checked and written in turn and later rows see what earlier rows wrote.

If your guard reads only other rows that the batch won't modify, override both `RequiresWriteTransaction(table)` and `ChecksBatchBeforeWriting(table)` (BifrostQL only asks `ChecksBatchBeforeWriting` when `RequiresWriteTransaction` returns `true`). The batch fast path stays active and checks every row inside the transaction before writing the first one; if a row is refused, that row is checked again on the per-row path.

`MutationTransformContext` hands over `Connection`, `Transaction`, `Dialect`, and `CancellationToken`, so a guard that depends on database state should read through them instead of opening its own connection. That way it sees rows the same mutation already wrote, and its reads commit or roll back with the write.

To read a row and keep it from changing until commit, call `LoadRowForUpdateAsync`. It matches the row by column equality using database column names and takes the dialect's update lock: `WITH (UPDLOCK)` on SQL Server, `FOR UPDATE` on PostgreSQL and MySQL, and no lock syntax on SQLite (which serializes writers):

```csharp
var evt = await context.LoadRowForUpdateAsync(
    eventsTable,
    new[] { "capacity" },
    new Dictionary<string, object?> { ["id"] = data["event_id"] });

if (evt is null)
{
    return new MutationTransformResult
    {
        MutationType = mutationType,
        Data = data,
        Errors = new[] { "The event is not available." },
    };
}
```

Remember that `LoadRowForUpdateAsync` applies no tenant or policy filter (see the scope note under [Block line items on closed orders](#block-line-items-on-closed-orders)). It throws when `Connection` is `null`, instead of silently reading outside the transaction.

### Nested mutations run the full pipeline

When you write a parent row and its children in one mutation (tree-sync via `save` or `sync`), every nested operation flows through the same transformer pipeline. BifrostQL manages the whole tree in one SQL-level transaction (`BEGIN` and `COMMIT`, rolled back on any failure), so `context.Transaction` is `null` while `context.Connection` is set. Commands created on `Connection` join that ambient transaction, and assigning `null` to a command's `Transaction` property is safe, so `LoadRowForUpdateAsync` and the `CreditLimitHook` sample below both work unchanged on nested saves.

BifrostQL reads the existing rows used to compute the diff inside that transaction under the engine's update lock, so no other writer can change a loaded row between the diff and the writes. On PostgreSQL, the lock on the root row also holds a concurrent insert of a child under that root until the sync commits. SQLite has no row locks and lets one writer in at a time, so a second writer waits or gets `SQLITE_BUSY` depending on its busy timeout. Tenant filters, soft-delete rewrites, audit columns, validators, and before-commit hooks all apply to children just as they do to top-level rows.

## Before-commit veto hooks

Pick a before-commit hook (`IBeforeCommitMutationHook`) over a mutation transformer when your rule needs to see the data after every transformer has finished modifying it and only needs to say yes or no. A mutation transformer can change the payload or stop a write earlier in the pipeline; a before-commit hook can't rewrite `context.Data` or `MutationType`. Despite its name, it runs inside the open write transaction right before the write's SQL executes rather than right before `COMMIT`, so `context.Result` is always `null` here.

Suppose each customer has a $10,000 credit limit. To try this hook on the `shop` database, add a nullable `amount` column to `orders` and restart the host so it reloads the schema:

```sql
ALTER TABLE orders ADD amount DECIMAL(10,2) NULL;
```

A plain `SUM` inside the transaction takes no lock on the customer, so two orders arriving at the same moment both read the old total and both commit past the limit. Because a hook's context has no `LoadRowForUpdateAsync`, the hook below locks the `dbo.customers` row by hand for SQL Server (for another database, swap in its [update lock syntax](#reading-inside-the-write-transaction)):

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;

public sealed class CreditLimitHook : IBeforeCommitMutationHook
{
    private static bool IsOrders(IDbTable table) =>
        string.Equals(table.TableSchema, "dbo", StringComparison.OrdinalIgnoreCase)
        && string.Equals(table.DbName, "orders", StringComparison.OrdinalIgnoreCase);

    public bool AppliesTo(IDbTable table) => IsOrders(table);

    public async ValueTask<IReadOnlyList<string>> BeforeCommitAsync(MutationObserverContext context)
    {
        // Guards inserts only; an update that raises amount needs its own check.
        if (!IsOrders(context.Table) || context.MutationType != MutationType.Insert)
            return Array.Empty<string>();

        if (context.Connection is null)
            return new[] { "The credit limit could not be checked." };

        // TryGetValue avoids KeyNotFoundException when a request omits the nullable amount column.
        if (!context.Data.TryGetValue("customer_id", out var customerId) || customerId is null
            || !context.Data.TryGetValue("amount", out var rawAmount) || rawAmount is null)
            return Array.Empty<string>();

        // Lock the customer row first so two concurrent orders for one customer serialize.
        await using (var lockCmd = context.Connection.CreateCommand())
        {
            lockCmd.Transaction = context.Transaction;
            lockCmd.CommandText = "SELECT id FROM dbo.customers WITH (UPDLOCK) WHERE id = @id";
            var lockId = lockCmd.CreateParameter();
            lockId.ParameterName = "@id";
            lockId.Value = customerId;
            lockCmd.Parameters.Add(lockId);
            await lockCmd.ExecuteScalarAsync();
        }

        await using var cmd = context.Connection.CreateCommand();
        cmd.Transaction = context.Transaction;
        cmd.CommandText = "SELECT COALESCE(SUM(amount), 0) FROM dbo.orders WHERE customer_id = @id";
        var id = cmd.CreateParameter();
        id.ParameterName = "@id";
        id.Value = customerId;
        cmd.Parameters.Add(id);

        var existing = Convert.ToDecimal(await cmd.ExecuteScalarAsync());
        var amount = Convert.ToDecimal(rawAmount);
        return existing + amount > 10_000m
            ? new[] { "Order would exceed the customer credit limit." }
            : Array.Empty<string>();
    }
}
```

Under SQL Server's `READ COMMITTED` isolation, if a customer has no other order amounts and two $6,000 inserts arrive at the same time, the first commits while the second waits for the customer lock, reads the updated sum, and fails with `"Order would exceed the customer credit limit."`. As written, `CreditLimitHook` checks inserts only, so an `orders(update: ...)` that raises `amount` passes unless you guard `MutationType.Update` as well (excluding the row being updated and loading its `customer_id` if omitted). Every write path that can raise the sum has to take the same customer lock.

Register the hook in DI:

```csharp
builder.Services.AddSingleton<IBeforeCommitMutationHook, CreditLimitHook>();
```

Restart the host and try inserting an order over the limit:

```graphql
mutation {
  orders(insert: { customer_id: 1, region: "west", status: "open", amount: 20000 })
}
```

The hook vetoes the insert before SQL runs, and the client gets `BIFROST_EXECUTION_ERROR`:

```json
{
  "errors": [
    {
      "message": "Order would exceed the customer credit limit.",
      "path": ["orders"],
      "extensions": {
        "code": "BIFROST_EXECUTION_ERROR",
        "codes": ["BIFROST_EXECUTION_ERROR"]
      }
    }
  ],
  "data": {
    "orders": null
  }
}
```

Returning a non-empty list rolls back the transaction before the write runs and joins errors from all applying hooks with `"; "` into a `BifrostExecutionError`. Throwing any exception other than `BifrostExecutionError` rolls back the transaction and returns `DATABASE_ERROR` with `"A database error occurred while processing the request."`.

When a hook applies to a table, `updateWhere` (filtered updates, enabled with `filtered-update: enabled`) is refused on that table and batches run row by row. Always override `AppliesTo(IDbTable)` on custom hooks, because leaving the default `true` applies the hook to every table and imposes both limits across the entire model. For `IInTransactionMutationHook` (acting on a newly generated insert ID in the same transaction), `IInTransactionSetMutationHook`, `IMutationObserver`, and full `AppliesTo` rules, see [Mutation Hooks](/BifrostQL/guides/mutation-hooks/).

## Async server validation

For field- or row-level validation that needs I/O (such as checking uniqueness in an external directory or calling a policy service), implement `IServerValidationProvider`, register it in DI, and point a table or column at it with `validation-plugin`:

```csharp
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Validation;

public interface IContactDirectory
{
    ValueTask<bool> EmailExistsAsync(object? email, CancellationToken ct);
}

public sealed class ContactRules : IServerValidationProvider
{
    private readonly IContactDirectory _contacts;

    public ContactRules(IContactDirectory contacts) => _contacts = contacts;

    public string Name => "custom-contact-rules";

    public IReadOnlyList<string> Validate(ServerValidationContext context) => Array.Empty<string>();

    public async ValueTask<IReadOnlyList<string>> ValidateAsync(
        ServerValidationContext context,
        CancellationToken cancellationToken = default)
    {
        if (context.MutationType != MutationType.Insert)
            return Array.Empty<string>();

        if (context.Data.TryGetValue("email", out var email)
            && await _contacts.EmailExistsAsync(email, cancellationToken))
            return new[] { "Email is already registered." };

        return Array.Empty<string>();
    }
}
```

`ContactRules` checks inserts only so an update that keeps a contact's existing email isn't refused. Two inserts with the same email arriving at the same moment can both pass this check, so a unique index on `email` is what guarantees uniqueness.

Register the provider and bind it in `BifrostQL:Metadata`:

```csharp
builder.Services.AddSingleton<IServerValidationProvider, ContactRules>();
```

```text
dbo.contacts { validation-plugin: custom-contact-rules }
```

`IServerValidationProvider` declares both synchronous `Validate` and asynchronous `ValidateAsync` (whose default implementation calls `Validate`). Async providers override `ValidateAsync` and return `Array.Empty<string>()` from `Validate`.

`ServerValidationContext` supplies `Model`, `Table`, `MutationType`, `Data` (keyed by database column names), `UserContext`, `ColumnName` (`null` for a table-level `validation-plugin`, or the database column name when declared on a column), and `Services`. If a table names a `validation-plugin` that isn't registered in DI, writes fail at request time (see [Startup and configuration errors](#startup-and-configuration-errors)).

Declarative validation rules (`required`, `min`, `max`, `pattern`) are enforced on the server by default and published in `_dbSchema` for generated forms. GraphQL's own input validation refuses inserts that omit a `NOT NULL` column before server validation runs. Setting `server-validation: off` turns off server-side enforcement while `_dbSchema` still publishes the rules. See [Computed Columns & Validation](/BifrostQL/concepts/computed-columns-and-validation/).

## Provider-backed computed columns

To expose a virtual read-only GraphQL field whose value is computed in C# after SQL returns, implement `IComputedColumnProvider`, register it in DI, and bind it on a table with `computed-plugin`.

`shop.orders` has no `destination_zip` column yet, so add it first:

```sql
ALTER TABLE orders ADD destination_zip NVARCHAR(10) NULL;
```

Then, as a separate batch, populate order 1 and restart the host so it reloads the schema:

```sql
UPDATE orders SET destination_zip = '98101' WHERE id = 1;
```

Now implement the provider:

```csharp
using BifrostQL.Core.Modules.ComputedColumns;

public sealed class ShippingEstimateProvider : IComputedColumnProvider
{
    public string Name => "shipping-api";

    public ValueTask<object?> ComputeAsync(
        ComputedColumnContext context,
        CancellationToken cancellationToken = default)
    {
        var zip = context.Row["destination_zip"] as string;
        return ValueTask.FromResult<object?>(string.IsNullOrWhiteSpace(zip) ? null : "2 business days");
    }
}
```

Register the provider and declare the virtual column in `BifrostQL:Metadata`:

```csharp
builder.Services.AddSingleton<IComputedColumnProvider, ShippingEstimateProvider>();
```

```text
dbo.orders { computed-plugin: shippingEstimate:String:shipping-api:depends=id,destination_zip }
```

Querying `{ orders(filter: { id: { _eq: 1 } }) { data { id shippingEstimate } } }` returns `"shippingEstimate": "2 business days"` when `destination_zip` is present, or `null` when it's empty.

`ComputedColumnContext` supplies `Model`, `Table`, `Column`, `Row`, `UserContext`, `Services`, and `ConnFactory`. If you omit `depends=`, BifrostQL projects the table's primary key columns. Per-row providers run with up to 8 concurrent workers; implement `IBatchComputedColumnProvider` (`ComputeBatchAsync(ComputedColumnBatchContext, CancellationToken)`) to compute an entire result set in one call. If the named provider isn't registered in DI, queries selecting that field fail at request time (see [Startup and configuration errors](#startup-and-configuration-errors)). See [Computed Columns & Validation](/BifrostQL/concepts/computed-columns-and-validation/) for `computed-expr` and `file-folder` columns.

## Query observers

Query observers (`IQueryObserver`) run pure side effects like logging, metrics, and tracing across four query phases (`Parsed`, `Transformed`, `BeforeExecute`, and `AfterExecute`). An observer can't modify the query, and if an observer throws, BifrostQL catches and logs the exception while the query still completes and returns its rows:

```csharp
using BifrostQL.Core.Modules;
using Microsoft.Extensions.Logging;

public sealed class SlowQueryLogger : IQueryObserver
{
    private readonly ILogger<SlowQueryLogger> _log;

    public SlowQueryLogger(ILogger<SlowQueryLogger> log) => _log = log;

    public QueryPhase[] Phases { get; } = [QueryPhase.AfterExecute];

    public ValueTask OnQueryPhaseAsync(QueryPhase phase, QueryObserverContext context)
    {
        if (phase == QueryPhase.AfterExecute && context.Duration is { } duration && duration > TimeSpan.FromSeconds(1))
            _log.LogWarning("Slow query on {Table}: {Ms}ms", context.Table.DbName, duration.TotalMilliseconds);

        return ValueTask.CompletedTask;
    }
}
```

Register it inside `AddBifrostQL`:

```csharp
o.AddQueryObserver<SlowQueryLogger>();
```

| Phase | When it fires |
| --- | --- |
| `Parsed` | After a GraphQL request becomes the internal query tree (GraphQL requests only; protocol-adapter reads start at `Transformed`). |
| `Transformed` | After every filter transformer has run. |
| `BeforeExecute` | After SQL is built, right before it executes; `Sql` holds a copy of the statement so the observer can't alter what runs. |
| `AfterExecute` | After SQL execution finishes, with `RowCount` and `Duration` populated. |

`QueryObserverContext` carries these members:

| Member | Type | Populated in |
| --- | --- | --- |
| `Table` | `IDbTable` | All phases |
| `Model` | `IDbModel` | All phases |
| `UserContext` | `IDictionary<string, object?>` | All phases |
| `QueryType` | `QueryType` | All phases |
| `Path` | `string` | All phases |
| `Filter` | `TableFilter?` | `Transformed` and later |
| `Sql` | `string?` | `BeforeExecute` and `AfterExecute` |
| `RowCount` | `int?` | `AfterExecute` only |
| `Duration` | `TimeSpan?` | `AfterExecute` only |

## Startup and configuration errors

When a metadata rule is invalid, the web host process still starts, yet BifrostQL serves nothing on that endpoint. Every request gets HTTP 200 with one error, `The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem.`, because BifrostQL raised `ModelConfigValidationException` while building the model. Common causes include:

- A `computed-sql` expression has a typo.
- An `auto-filter` mapping names a missing column.
- A state-machine transition is malformed.
- A metadata key isn't recognized (for example, a custom key without an `x-` prefix).

Check the server log for the schema, table, key, and reason:

```text
dbo.customers [region-filter]: unrecognized table metadata key. Every built-in key is a fixed name, so this is treated as a typo that would silently do nothing. If it is a deliberate custom key, prefix it with 'x-' (e.g. 'x-region-filter').
```

Unregistered DI providers fail at request time instead. Because no DI container exists during model validation, `validation-plugin` and `computed-plugin` names aren't checked until a request hits that table or field. When a name is missing, a write aborts with `Server validation provider '<name>' is not registered.`, and a query selecting the virtual field fails with `Computed column provider '<name>' is not registered.`

Unlike those two cases, a custom transformer with a reserved priority stops the host process at startup; see [Priority bands](#priority-bands).

## Registering and unit-testing extensions

Transformers and query observers register on `AddBifrostQL` options, while mutation hooks, validation providers, and computed column providers register directly on `IServiceCollection`.

BifrostQL resolves every extension as a DI singleton, so one instance serves all requests at the same time. Keep per-request data out of fields; it arrives on the context passed to each call. A scoped service can't go into an extension's constructor. A singleton dependency (such as `IInvoiceLedger` or `IContactDirectory`) can, and a transient service can too, though the extension keeps that one instance for its lifetime, so it must be safe to share across concurrent requests.

When you need a scoped service at call time, `MutationTransformContext`, `ServerValidationContext`, `ComputedColumnContext`, and `ComputedColumnBatchContext` expose `Services` (`IServiceProvider`). The mutation hook, mutation observer, and query observer contexts don't carry `Services`.

Register your dependencies and wire up transformers and query observers inside `AddBifrostQL`:

```csharp
using BifrostQL.Server;

builder.Services.AddSingleton<IInvoiceLedger, ErpInvoiceLedger>();
builder.Services.AddSingleton<IContactDirectory, CrmContactDirectory>();

builder.Services.AddBifrostQL(o => o
    .BindStandardConfig(builder.Configuration)
    .AddFilterTransformer<RegionFilter>()
    .AddMutationTransformer<InvoiceLockTransformer>()
    .AddQueryObserver<SlowQueryLogger>());
```

To register instances built at runtime, use the non-generic overloads:

```csharp
o.AddFilterTransformers(sp => new IFilterTransformer[] { new RegionFilter() });
o.AddMutationTransformers(new IMutationTransformer[] { new OpenOrderTransformer() });
```

:::tip[Built-ins register themselves]
The shipped filter and mutation transformers (tenant isolation, policy, read-only caller, auto-filter, state machine, encryption-on-write, audit, optimistic concurrency, soft delete, enum value, tenant foreign key guard, and server validation) auto-register from metadata. You only call `Add...<T>()` for your own classes; built-ins wire themselves up as soon as their metadata key appears.
:::

### Unit-test extensions in memory

You can run transformers in memory without a database by constructing a `DbTable`, a `DbModel`, and a `MutationTransformersWrap`, which is the class BifrostQL itself uses to run mutation transformers in priority order:

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using Xunit;

public class InvoiceLockTransformerTests
{
    [Fact]
    public async Task Posted_invoice_is_refused()
    {
        var idColumn = new ColumnDto
        {
            ColumnName = "id",
            GraphQlName = "id",
            DataType = "int",
            IsPrimaryKey = true,
        };
        var table = new DbTable
        {
            TableSchema = "dbo",
            DbName = "invoices",
            GraphQlName = "invoices",
            ColumnLookup = new Dictionary<string, ColumnDto>(StringComparer.OrdinalIgnoreCase) { ["id"] = idColumn },
            GraphQlLookup = new Dictionary<string, ColumnDto>(StringComparer.OrdinalIgnoreCase) { ["id"] = idColumn },
            Metadata = new Dictionary<string, object?> { ["x-invoice-lock"] = "true" },
        };
        var model = new DbModel { Tables = new[] { table } };
        var fakeLedger = new FakeInvoiceLedger();
        var pipeline = new MutationTransformersWrap
        {
            Transformers = new IMutationTransformer[] { new InvoiceLockTransformer(fakeLedger) },
        };

        var result = await pipeline.TransformAsync(
            table,
            MutationType.Update,
            new Dictionary<string, object?> { ["id"] = 42 },
            new MutationTransformContext { Model = model, UserContext = new Dictionary<string, object?>() });

        var error = Assert.Single(result.Errors);
        Assert.Equal("Posted invoices cannot be edited.", error);
        Assert.Equal("INVOICE_POSTED", result.ErrorCode);
    }

    private sealed class FakeInvoiceLedger : IInvoiceLedger
    {
        public ValueTask<bool> IsPostedAsync(object? invoiceId) =>
            ValueTask.FromResult(Equals(invoiceId, 42));
    }
}
```

Test filter transformers the same way with `FilterTransformersWrap` (the class that runs filter transformers in order) by calling `GetCombinedFilter(table, new QueryTransformContext { Model = model, UserContext = ..., QueryType = QueryType.Standard })`.

## Reference

### Registration methods

| Registration | Purpose | Interface |
| --- | --- | --- |
| `o.AddFilterTransformer<T>()` | `WHERE`-clause injector | `IFilterTransformer` |
| `o.AddMutationTransformer<T>()` | Mutation rewriter or guard | `IMutationTransformer` |
| `o.AddQueryObserver<T>()` | Query lifecycle side effect | `IQueryObserver` |
| `o.AddFilterTransformers(...)` / `AddMutationTransformers(...)` / `AddQueryObservers(...)` | Prebuilt collections or DI factories | `IFilterTransformer`, `IMutationTransformer`, `IQueryObserver` |
| `services.AddSingleton<IBeforeCommitMutationHook, T>()` | In-transaction pre-write veto hook | `IBeforeCommitMutationHook` |
| `services.AddSingleton<IInTransactionMutationHook, T>()` | In-transaction post-write hook | `IInTransactionMutationHook` |
| `services.AddSingleton<IInTransactionSetMutationHook, T>()` | In-transaction post-write hook for a set of rows; a class with only this interface is never called and must implement `IInTransactionMutationHook` too | `IInTransactionSetMutationHook` |
| `services.AddSingleton<IMutationObserver, T>()` | Post-commit mutation observer; runs after commit and only when at least one row changed | `IMutationObserver` |
| `services.AddSingleton<IServerValidationProvider, T>()` | Named `validation-plugin` provider | `IServerValidationProvider` |
| `services.AddSingleton<IComputedColumnProvider, T>()` | Named `computed-plugin` provider (register `IBatchComputedColumnProvider` implementations under `IComputedColumnProvider` too) | `IComputedColumnProvider`, `IBatchComputedColumnProvider` |

### Priority bands

Filter and mutation transformers run in ascending `Priority` order, so lower numbers run first:

- **Security (`0` to `99`):** BifrostQL's own security transformers run here.
- **Data filtering (`100` to `199`):** Soft delete, validation, and data-scoping filters such as `RegionFilter` run here.
- **Application (`200+`):** Domain rules and custom transformers belong here.

Your own filter or mutation transformer can enter the `0` to `99` band only if it also implements the marker interface `IAllowSecurityBandPriority`. Without it, composition throws `InvalidOperationException` and the host refuses to start, naming the offending type and priority. Built-in types in `BifrostQL.Core` are exempt from this check.

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;

public sealed class PreSoftDeleteAuditTransformer : IMutationTransformer, IAllowSecurityBandPriority
{
    public int Priority => 90;

    public bool AppliesTo(IDbTable table, MutationType mutationType, MutationTransformContext context) =>
        mutationType == MutationType.Delete;

    public ValueTask<MutationTransformResult> TransformAsync(
        IDbTable table, MutationType mutationType, Dictionary<string, object?> data, MutationTransformContext context) =>
        ValueTask.FromResult(new MutationTransformResult { MutationType = mutationType, Data = data });
}
```

| Pipeline | Security (`0` to `99`) | Data filtering (`100` to `199`) |
| --- | --- | --- |
| Filter transformers | Tenant (`0`), Policy (`1`), Auto-filter (`1`), Encryption guards (`40`) | Soft delete (`100`) |
| Mutation transformers | Policy (`0`), Read-only caller (`1`), Auto-filter (`1`), Tenant (`1`), State machine (`2`), Encryption on write (`40`), Audit (`50`), Optimistic concurrency (`60`) | Soft delete (`100`), Enum value (`150`), Tenant foreign key guard (`155`), Server validation (`199`) |

## Related

- [Module System](/BifrostQL/guides/modules/): zero-code modules driven by metadata rules.
- [Mutation Hooks](/BifrostQL/guides/mutation-hooks/): hook timing, insert IDs in the same transaction, `AppliesTo`, and soft-delete ordering.
- [State Machines](/BifrostQL/guides/state-machines/): lifecycle transition rules built on the mutation pipeline.
- [Computed Columns & Validation](/BifrostQL/concepts/computed-columns-and-validation/): virtual fields, `computed-expr`, `file-folder`, and declarative rules.
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/): built-in metadata keys and the `x-` custom key prefix.
