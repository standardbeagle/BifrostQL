---
title: "Extend BifrostQL with C# Hooks and Transformers"
description: "Add custom C# logic to BifrostQL: filter and mutation transformers, veto hooks, async validation, computed column providers, and query observers."
---

BifrostQL generates the GraphQL API from your schema. When metadata cannot express a rule, write it in C#: a filter transformer, a mutation transformer, a before-commit hook, a validation provider, a computed column provider, or a query observer.

This guide covers the programming surface. For the zero-code, metadata-driven modules (tenant isolation, soft-delete, audit columns), see the [Module System](/BifrostQL/guides/modules/).

## Registering your code

Every extension point has a generic `Add…<T>` overload on the `AddBifrostQL` options or a DI registration on `IServiceCollection`. Types are resolved from DI, so your classes can take constructor dependencies:

```csharp
using BifrostQL.Server;

builder.Services.AddBifrostQL(o => o
    .BindStandardConfig(builder.Configuration)
    .AddFilterTransformer<RegionFilter>()
    .AddMutationTransformer<InvoiceLockTransformer>()
    .AddQueryObserver<SlowQueryLogger>());
```

| Registration | Registers | Interface | Lifetime |
|--------------|-----------|-----------|----------|
| `o.AddFilterTransformer<T>()` | A WHERE-clause injector | `IFilterTransformer` | Singleton |
| `o.AddMutationTransformer<T>()` | A mutation rewriter or guard | `IMutationTransformer` | Singleton |
| `o.AddQueryObserver<T>()` | A query lifecycle side-effect | `IQueryObserver` | Singleton |
| `o.AddFilterTransformers(...)` / `AddMutationTransformers(...)` / `AddQueryObservers(...)` | Prebuilt collections or DI factories | Same as above | Singleton |
| `services.AddSingleton<IBeforeCommitMutationHook, T>()` | An in-transaction pre-write veto hook | `IBeforeCommitMutationHook` | Singleton |
| `services.AddSingleton<IInTransactionMutationHook, T>()` | An in-transaction post-write hook | `IInTransactionMutationHook` | Singleton |
| `services.AddSingleton<IServerValidationProvider, T>()` | A named `validation-plugin` provider | `IServerValidationProvider` | Singleton |
| `services.AddSingleton<IComputedColumnProvider, T>()` | A named `computed-plugin` provider | `IComputedColumnProvider` | Singleton |

:::tip[Built-ins register themselves]
The shipped transformers (tenant filter, auto-filter, soft-delete, audit, policy, state machine, enum value, server validation) auto-register from metadata. You only call `Add…<T>()` for your own classes — built-ins are wired up the moment their metadata key appears.
:::

To register instances built at runtime, use the non-generic overloads:

```csharp
o.AddFilterTransformers(sp => BuildTenantFilters(sp));      // Func<IServiceProvider, IReadOnlyCollection<IFilterTransformer>>
o.AddMutationTransformers(new[] { new AuditMutationTransformer() });
```

## Filter transformers

A filter transformer injects a `WHERE` clause on every read of a table. Extend `SingleColumnFilterTransformerBase` for the common single-column case:

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

public sealed class RegionFilter : SingleColumnFilterTransformerBase
{
    // Metadata key it reacts to (custom keys require the x- prefix) and priority (lower = applied closer to the query)
    public RegionFilter() : base("x-region-filter", priority: 150) { }

    public override string ModuleName => "region-filter";

    protected override TableFilter BuildFilter(IDbTable table, string columnName, QueryTransformContext context)
    {
        if (!context.UserContext.TryGetValue("region", out var region) || region is null)
            throw new BifrostExecutionError("Region context is required.");

        return TableFilterFactory.Equals(table, columnName, region);
    }
}
```

Custom metadata keys that are not built in must start with `x-` (for example `x-region-filter` or `x-invoice-lock`), or model load fails with a `ModelConfigValidationException`. See [Metadata Key Reference](/BifrostQL/reference/metadata-keys/).

Throwing from a filter transformer aborts the query — use that to fail closed on missing security context.

**Priority ranges** decide nesting order:

- `0–99` — security and tenant isolation (applied innermost; reserved for built-in transformers)
- `100–199` — data filtering (soft-delete, region)
- `200+` — application filters

Priorities `0–99` are reserved for built-in security transformers. If a consumer filter or mutation transformer declares a priority below `100` without implementing `IAllowSecurityBandPriority`, composition fails with `InvalidOperationException`.

## Mutation transformers

A mutation transformer can rewrite or block a mutation before SQL is generated. The pipeline is async — implement `IMutationTransformer.TransformAsync`. Return a `MutationTransformResult` carrying the (possibly rewritten) `MutationType` and `Data`; a non-empty `Errors` array aborts the mutation. `data` is keyed by database column names.

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;

// Your own service; AddMutationTransformer<T>() registers T as a DI singleton,
// so constructor dependencies are resolved for you.
public interface IInvoiceLedger
{
    ValueTask<bool> IsPostedAsync(object? invoiceId);
}

public sealed class InvoiceLockTransformer : IMutationTransformer
{
    private readonly IInvoiceLedger _ledger;
    public InvoiceLockTransformer(IInvoiceLedger ledger) => _ledger = ledger;

    public int Priority => 200;

    // Only tables that declare `x-invoice-lock` metadata, and only updates.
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
            MutationType = mutationType,   // unchanged
            Data = data,                   // unchanged
            Errors = posted ? new[] { "Posted invoices cannot be edited." } : Array.Empty<string>(),
            ErrorCode = posted ? "INVOICE_POSTED" : null,
        };
    }
}
```

When a transformer returns a non-empty `Errors` array, the chain stops at that transformer, rolls back the transaction, and throws a `BifrostExecutionError` whose message joins `Errors` with `"; "` and copies `ErrorCode` to `extensions.code`:

```json
{
  "data": { "invoices": null },
  "errors": [
    {
      "message": "Posted invoices cannot be edited.",
      "extensions": { "code": "INVOICE_POSTED" }
    }
  ]
}
```

See [GraphQL API Contract](/BifrostQL/reference/graphql-api/#error-codes) for built-in error codes.

For a synchronous transformer gated on one metadata key whose value names a column, extend `MetadataMutationTransformerBase` instead: pass the key and priority to its constructor, implement `ModuleName`, and override `TransformCore(table, mutationType, data, context, columnName)`. Its `AppliesTo` already checks the key is present.

A transformer can change the operation type: soft-delete turns a `DELETE` into an `UPDATE` this way. Soft-delete runs at priority 100, and every later transformer, hook and observer sees the rewritten `Update`; a transformer that must see the original `Delete` needs a priority below 100 and must implement `IAllowSecurityBandPriority` so composition does not reject it with `InvalidOperationException` (see [Mutation Hooks](/BifrostQL/guides/mutation-hooks/#soft-delete-hooks-see-update-not-delete)).

### Reading inside the write transaction

Every transformer chain on a write path — single-row insert, update, delete and upsert, the per-row batch path, `updateWhere`, and tree-sync — runs inside the write's own transaction, and `MutationTransformContext` hands it over: `Connection`, `Transaction`, `Dialect` and `CancellationToken`. A guard that depends on database state reads through them instead of opening its own connection, so it sees rows the same mutation already wrote and its read commits or rolls back with the write.

To read a row and keep it from changing until commit, use `LoadRowForUpdateAsync`. It matches the row by column equality (database column names) and takes the dialect's update lock — `WITH (UPDLOCK)` on SQL Server, `FOR UPDATE` on PostgreSQL and MySQL, nothing on SQLite, which serializes writers:

```csharp
var evt = await context.LoadRowForUpdateAsync(
    eventsTable, new[] { "capacity" }, new Dictionary<string, object?> { ["id"] = data["event_id"] });
if (evt is null) // answer a missing row exactly like an out-of-scope one
    return new MutationTransformResult
    {
        MutationType = mutationType,
        Data = data,
        Errors = new[] { "The event is not available." },
    };
```

The predicate is exactly the columns you pass; it is not narrowed by tenant or policy scope, so apply your own and answer "missing" and "not yours" with the same response.

Two paths differ. Tree-sync manages its transaction with SQL `BEGIN`/`COMMIT`, so `Transaction` is null while `Connection` is set; commands run on the connection's ambient transaction. The bulk set-based batch fast path transforms rows before its transaction exists, so `Connection` is null there. A transformer that reads through the connection overrides `RequiresWriteTransaction(table)`, using the same predicate its body uses, and the batch then stays on the per-row path for that table. If what it reads never depends on the rows the same batch writes, it can also return `true` from `ChecksBatchBeforeWriting(table)`: the fast path then runs it for every row inside the write's transaction, before the first row is written. `LoadRowForUpdateAsync` refuses to run without a write transaction rather than reading outside it.

## Before-commit veto hooks

Both mutation transformers and before-commit hooks run inside the open write transaction before the write SQL executes. A before-commit hook runs after every mutation transformer has finished, sees the final transformed payload (`context.Data`, keyed by database column names) and the open `context.Connection` / `context.Transaction`, and can only allow or veto the write — it cannot rewrite the payload or mutation type. Despite the name, "before-commit" means immediately before the write statement executes (not before `COMMIT`), so `context.Result` is always `null` here.

```csharp
public sealed class CreditLimitHook : IBeforeCommitMutationHook
{
    private static bool IsOrders(IDbTable table) =>
        string.Equals(table.DbName, "orders", StringComparison.OrdinalIgnoreCase);

    public bool AppliesTo(IDbTable table) => IsOrders(table);

    public async ValueTask<IReadOnlyList<string>> BeforeCommitAsync(MutationObserverContext context)
    {
        if (!IsOrders(context.Table) || context.MutationType != MutationType.Insert
            || context.Connection is null || context.Dialect is null)
            return Array.Empty<string>();

        var p = context.Dialect.ParameterPrefix;
        await using var cmd = context.Connection.CreateCommand();
        cmd.Transaction = context.Transaction;
        cmd.CommandText = $"SELECT COALESCE(SUM(amount), 0) FROM orders WHERE customer_id = {p}id";
        var id = cmd.CreateParameter();
        id.ParameterName = $"{p}id";
        id.Value = context.Data["customer_id"] ?? DBNull.Value;
        cmd.Parameters.Add(id);

        var existing = Convert.ToDecimal(await cmd.ExecuteScalarAsync());
        var amount = Convert.ToDecimal(context.Data["amount"]);
        return existing + amount > 10_000m
            ? new[] { "Order would exceed the customer credit limit." }
            : Array.Empty<string>();   // empty = allow the write
    }
}
```

Return a non-empty list (or throw) and the whole transaction rolls back before the write runs; an empty list lets the write proceed. Returned errors from all applying hooks are joined with `"; "` into a `BifrostExecutionError`; throwing any exception other than `BifrostExecutionError` rolls back the transaction and returns a `DATABASE_ERROR` with a generic message. Register the hook in DI as a singleton (the hook composite `AddBifrostQL` registers is itself a singleton):

```csharp
builder.Services.AddSingleton<IBeforeCommitMutationHook, CreditLimitHook>();
```

This is the right tool for business rules checked against current database state — "stock must stay non-negative", "credit limit not exceeded". To act on the write's result inside the same transaction (the generated id of an insert), use an `IInTransactionMutationHook` instead. Both hook types apply to **every table** unless they override `AppliesTo`, which disables the bulk-batch fast path and `updateWhere` model-wide. See [Mutation Hooks: Timing, Applicability, and Soft-Delete](/BifrostQL/guides/mutation-hooks/).

## Async server validation

For field- and row-level validation that may need I/O (uniqueness checks, an external policy service), implement `IServerValidationProvider`, register it as a singleton in DI, and point a table or column at it with the `validation-plugin` metadata key:

```csharp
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
        if (context.Data.TryGetValue("email", out var email)
            && await _contacts.EmailExistsAsync(email, cancellationToken))
            return new[] { "Email is already registered." };

        return Array.Empty<string>();
    }
}
```

```csharp
builder.Services.AddSingleton<IServerValidationProvider, ContactRules>();
```

```text
dbo.contacts { validation-plugin: custom-contact-rules }
```

`IServerValidationProvider` declares both synchronous `Validate` and asynchronous `ValidateAsync` (which defaults to calling `Validate`). Async providers override `ValidateAsync` and return `Array.Empty<string>()` from `Validate`. `ServerValidationContext` supplies `Model`, `Table`, `MutationType`, `Data` (keyed by database column names), `UserContext`, `ColumnName` (`null` for a table-level `validation-plugin`, or the database column name when declared on a column), and `Services`. If a table references a `validation-plugin` name that is not registered in DI, the write aborts with `Server validation provider '<name>' is not registered.`

The server enforces the declarative rules (`required`, `min`, `max`, `pattern`) and publishes the same rules to generated forms. See [Computed Columns & Validation](/BifrostQL/concepts/computed-columns-and-validation/).

## Provider-backed computed columns

To expose a virtual read-only GraphQL field whose value is computed in C# after SQL returns, implement `IComputedColumnProvider`, register it as a singleton in DI, and bind it on a table with `computed-plugin`:

```csharp
using BifrostQL.Core.Modules.ComputedColumns;

public sealed class ShippingEstimateProvider : IComputedColumnProvider
{
    public string Name => "shipping-api";

    public ValueTask<object?> ComputeAsync(
        ComputedColumnContext context,
        CancellationToken cancellationToken = default)
    {
        var zip = context.Row["destination_zip"];
        return ValueTask.FromResult<object?>(zip is null ? null : "2 business days");
    }
}
```

```csharp
builder.Services.AddSingleton<IComputedColumnProvider, ShippingEstimateProvider>();
```

```text
dbo.orders { computed-plugin: shippingEstimate:String:shipping-api:depends=id,destination_zip }
```

`ComputedColumnContext` supplies `Model`, `Table`, `Column`, `Row`, `UserContext`, `Services`, and `ConnFactory`. If you omit `depends=`, BifrostQL projects the table's primary key columns. Per-row providers run with up to 8 concurrent workers; implement `IBatchComputedColumnProvider` (`ComputeBatchAsync(ComputedColumnBatchContext, CancellationToken)`) to compute a whole result set in one call. If a referenced provider name is not registered, the query fails with `Computed column provider '<name>' is not registered.` See [Computed Columns & Validation](/BifrostQL/concepts/computed-columns-and-validation/) for `computed-expr` and `file-folder` columns.

## Query observers

Observers are pure side effects — logging, metrics, tracing. They fire at four phases (`Parsed`, `Transformed`, `BeforeExecute`, `AfterExecute`) and cannot modify the query; an observer that throws is logged and the query continues.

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

| Phase | When |
|-------|------|
| `Parsed` | After the GraphQL request becomes the internal query tree (GraphQL requests only; protocol-adapter reads start at `Transformed`) |
| `Transformed` | After all filter transformers have run |
| `BeforeExecute` | After the SQL is built, immediately before it runs. `Sql` holds the statement; the observer gets a copy of the text and cannot change what runs |
| `AfterExecute` | After SQL execution completes |

`QueryObserverContext` carries these members:

| Member | Type | Available in |
|--------|------|--------------|
| `Table` | `IDbTable` | All phases |
| `Model` | `IDbModel` | All phases |
| `UserContext` | `IDictionary<string, object?>` | All phases |
| `QueryType` | `QueryType` | All phases |
| `Path` | `string` | All phases |
| `Filter` | `TableFilter?` | `Transformed` and later |
| `Sql` | `string?` | `BeforeExecute` and `AfterExecute` |
| `RowCount` | `int?` | `AfterExecute` only |
| `Duration` | `TimeSpan?` | `AfterExecute` only |

## Nested mutations run the full pipeline

When you write a parent row and its children in one mutation (tree-sync), every nested operation flows through the same transformer pipeline and the whole tree commits in one SQL-level transaction (`BEGIN … COMMIT`, rolled back on any failure). The existing rows the diff is computed from are read inside that same transaction under an update lock (SQL Server `UPDLOCK`, Postgres/MySQL `FOR UPDATE`), so no other writer can change a loaded row between the diff and the writes. On Postgres the lock on the root row also holds a concurrent insert of a child under that root until the sync commits. SQLite has no row locks; a concurrent writer there gets `SQLITE_BUSY`. Tenant filters, soft-delete rewrites, audit columns, validators, and before-commit hooks all apply to children exactly as they do to top-level rows.

## Fail fast on bad config

BifrostQL validates all metadata at model build time. A typo in a `computed-sql` expression, an `auto-filter` mapping that names a missing column, a malformed state-machine transition, or an unrecognized metadata key that does not start with `x-` aborts startup with a single `ModelConfigValidationException` naming the schema, table, key, and offending value. Because no DI container exists at model build time, `validation-plugin` and `computed-plugin` provider registrations are checked at execution time rather than model load.

## Testing extensions

Transformers and wrappers run in memory without a database by constructing a `DbTable`, a `DbModel`, and the composite wrapper (`MutationTransformersWrap` or `FilterTransformersWrap`):

```csharp
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;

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
var pipeline = new MutationTransformersWrap
{
    Transformers = new IMutationTransformer[] { new InvoiceLockTransformer(fakeLedger) },
};

var result = await pipeline.TransformAsync(
    table,
    MutationType.Update,
    new Dictionary<string, object?> { ["id"] = 42 },
    new MutationTransformContext { Model = model, UserContext = new Dictionary<string, object?>() });
```

Test filter transformers the same way by calling `FilterTransformersWrap.GetCombinedFilter(table, new QueryTransformContext { Model = model, UserContext = ..., QueryType = QueryType.Standard })`.

## See also

- [Module System](/BifrostQL/guides/modules/) — the metadata-driven, zero-code modules
- [Mutation Hooks](/BifrostQL/guides/mutation-hooks/) — hook timing, insert ids in the transaction, `AppliesTo`, soft-delete ordering
- [State Machines](/BifrostQL/guides/state-machines/) — lifecycle enforcement built on the mutation pipeline
- [Computed Columns & Validation](/BifrostQL/concepts/computed-columns-and-validation/) — virtual fields and declarative rules
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/) — built-in metadata keys and the `x-` extension prefix
