# BifrostQL Module System

The module system provides hooks for cross-cutting concerns through an event-driven architecture.

## Module Types

### Filter Transformers (`IFilterTransformer`)

Inject additional WHERE clause filters into queries. Used for:
- Tenant isolation
- Soft-delete filtering
- Row-level security
- Custom data filtering

**Base Classes:**
- `SingleColumnFilterTransformerBase` - For single-column filters based on metadata
- `ContextValueFilterTransformerBase` - For filters that need values from user context

**Priority Ranges:**
- 0-99: Security/tenant filters (innermost)
- 100-199: Data filtering (soft-delete, etc.)
- 200+: Application-specific filters

### Mutation Transformers (`IMutationTransformer`)

Transform mutation operations before execution. Used for:
- Converting DELETE to UPDATE (soft-delete)
- Adding audit timestamps
- Validating mutation data

**Base Classes:**
- `MetadataMutationTransformerBase` - For metadata-driven transformations
- `SoftDeleteMutationTransformerBase` - For soft-delete implementations

**The write's transaction.** Every chain run on a write path (single-row
insert/update/delete/upsert, the per-row batch path, the filtered set-update,
tree-sync, and the row-scope probe ahead of a state load) happens inside the
write's transaction, and `MutationTransformContext` carries it:
`Connection`, `Transaction`, `Dialect`, `CancellationToken`. A guard that must
read database state — a parent row, a reservation count — reads through these,
so it sees the mutation's own uncommitted rows and its read commits or rolls
back with the write; it never opens a second connection.
`context.LoadRowForUpdateAsync(table, columns, keyColumns)` reads one row by
column equality AND takes the dialect's update lock (`WITH (UPDLOCK)` /
`FOR UPDATE`; SQLite serializes writers) so the row cannot change before
commit. Its predicate is exactly the supplied columns — apply your own scope
and answer missing and out-of-scope rows identically.

Two exceptions, both documented on the members: tree-sync manages its
transaction with SQL `BEGIN`/`COMMIT`, so `Transaction` is null there while
`Connection` is set (commands run on the ambient transaction); and the bulk
set-based batch fast path transforms its rows before any transaction exists,
so `Connection` is null there. A transformer that reads through the connection
overrides `RequiresWriteTransaction(table)` with the same predicate its body
uses, which keeps that table on the per-row batch path, unless it also returns
true from `ChecksBatchBeforeWriting(table)` (its reads never depend on the
batch's own rows); the fast path then transforms the rows inside the write's
transaction.

### Query Observers (`IQueryObserver`)

Lifecycle hooks for side effects. Used for:
- Auditing
- Metrics collection
- Caching
- Logging

**Phases:**
- `Parsed` - Query parsed from GraphQL
- `Transformed` - After all transformers applied
- `BeforeExecute` - SQL built, about to execute
- `AfterExecute` - Execution complete, results available

### Before-Commit Mutation Hooks (`IBeforeCommitMutationHook`)

A **veto** phase that runs immediately *before* the write, distinct from the
post-commit `IMutationObserver` (which fires *after* the write and swallows
failures — fine for metrics, useless for outbox/domain-event/veto patterns).

```csharp
public interface IBeforeCommitMutationHook
{
    ValueTask<IReadOnlyList<string>> BeforeCommitAsync(MutationObserverContext context);
}
```

**Contract:**
- Runs after the mutation transform pipeline and immediately **before** the
  single-statement write (`Insert`, `Update`, `Delete`, soft-delete-as-`Update`,
  and the inline `upsert`) in `DbTableMutateResolver`.
- Returning a **non-empty** error list — or **throwing** — aborts the mutation:
  the resolver raises `BifrostExecutionError` and the write never executes, so
  **no row is written or changed**. Unlike `MutationObservers`, the composite
  (`BeforeCommitMutationHooks`) does **not** swallow: thrown exceptions
  propagate and aggregated errors abort.
- `context.Result` is **always null** in this phase — the write has not happened
  yet, so no generated id / affected-row count is available.

**Transactional guarantee (read this):** the write runs inside a DB transaction
(`MutationCommandExecutor.RunInTransactionAsync`), and this hook runs inside it,
before the write. A veto therefore prevents the write from executing at all, and
anything a hook itself writes on `context.Connection`/`context.Transaction`
commits or rolls back with the data change. Post-write `IMutationObserver`s run
**only after** a successful commit, so a veto prevents both the write and the
post-commit observers from firing.

The matching after-write phase is `IInTransactionMutationHook`
(`AfterWriteInTransactionAsync`): same transaction, but *after* the write, so
`context.Result` carries the outcome — the generated identity of an `INSERT`, the
affected-row count of an `UPDATE`/`DELETE`. A throw there rolls the mutation back.
The two phases are the two halves of one mutation's in-transaction observation and
share a per-mutation scratchpad, `context.MutationState`: the change-history writer
reads the row's before-image in the before-commit phase and records it in the
after-write phase, where it finally knows whether anything actually changed.

Hooks resolve from DI (`BeforeCommitMutationHooks`, built from every registered
`IBeforeCommitMutationHook`). They run in registration order, each only for a table
its `AppliesTo` accepts, and their errors are aggregated. Neither in-transaction phase is gated by the `WorkflowTriggerHost`
suppression guard — that guard exists to stop a workflow trigger from re-firing
itself, and it is applied where that recursion happens: in the post-commit mutation
observer path, and in `WorkflowTriggerHost` for state transitions, whose audit
observer still runs. Gating these phases instead would let a workflow-triggered write bypass every
veto hook, and would leave the two halves out of step (a suppressed before-commit
phase with an unsuppressed after-write phase means a history write with no
before-image). A hook that must stand down inside a workflow can check
`MutationNotifier.IsWorkflowTriggerSuppressed(context.UserContext)` itself.

> Wired on every write path: the single-row pipeline (`TableMutationPipeline`), each
> action of `DbTableBatchResolver`, and each operation of `TreeSyncExecutor`. A batch and
> a nested sync are each ONE transaction, so a veto there rolls back every sibling row —
> a rejected row cannot leave the rest committed.

### Audit Columns (`AuditMutationTransformer`)

Auto-populating audit columns is a mutation transformer (`IMutationTransformer`),
not a separate hook system. `AuditMutationTransformer` stamps created-on/by,
updated-on/by, and deleted-on/by from `populate` column metadata plus the
model-level `user-audit-key`, overwriting any client-supplied value. It runs at
priority 50 so it sees the original DELETE intent before the soft-delete
transformer (100) rewrites DELETE into UPDATE. See `AuditMutationTransformer.cs`.

## Module API Surface (`IModuleApi`)

Modules expose their client-facing controls as GraphQL arguments through
`ModuleApiRegistry` (`ModuleApi.cs`). Each `IModuleApi` declares per-table
arguments (only emitted when the module's metadata is present on the table);
schema generation emits them and the resolvers capture supplied values back
into the transform pipeline — query arguments land in the user context under
table-scoped keys (`{contextKey}:{schema}.{table}`), mutation arguments land
in `MutationTransformContext.ModuleArguments`.

Soft delete is the reference implementation. With
`"dbo.users { soft-delete: deleted_at }"`:

```graphql
# Queries: deleted rows are hidden by default
{ users { data { id } } }
{ users(_includeDeleted: true) { data { id } } }   # deleted included
{ users(_onlyDeleted: true) { data { id } } }      # only deleted (wins over _includeDeleted)

# Mutations: delete soft-deletes by default
mutation { users(delete: { id: 5 }) }                      # sets deleted_at
```

Hard delete is off by default: `_hardDelete` is absent from the schema unless the
table opts in by naming the role allowed to use it —
`"dbo.users { soft-delete: deleted_at; soft-delete-hard-role: admin }"`. On an
opted-in table, callers holding that role in `UserContext["roles"]` may run a
real DELETE (which also purges already-soft-deleted rows); everyone else, and any
programmatic intent on a table without the opt-in, gets an access-denied error.

```graphql
mutation { users(delete: { id: 5 }, _hardDelete: true) }   # real DELETE; opted-in table + role only
```

Server-side overrides still work via the user context: globally
(`UserContext["include_deleted"] = true`) or per table
(`UserContext["include_deleted:dbo.users"] = true`).

To give a new module a client-facing surface, implement `IModuleApi` and add
it to `ModuleApiRegistry.BuiltIns` — emission and capture follow automatically.
Modules with no client surface (tenant, policy, audit) return no arguments.

## Authorization Policy Engine

The policy engine is an always-on, opt-in-per-table authorization layer. A table
is governed by policy only when it carries `policy-*` metadata; a table with no
policy metadata is unrestricted (the documented opt-in default). It is split
across two transformers that share one `TablePolicy` (parsed by
`PolicyConfigCollector`):

- `PolicyFilterTransformer` (`IFilterTransformer`, priority 1) — the query path.
  Enforces table read-deny, compiles the row-scope expression into a filter
  ANDed alongside the tenant filter, and — through the `IColumnReadGuard` seam
  called by `QueryTransformerService` — enforces column read-deny.
- `PolicyMutationTransformer` (`IMutationTransformer`, priority 1) — the
  mutation path. Enforces table action-deny, column write-deny, and row scope on
  update/delete.

Both run inside the 0-99 security range, immediately after the tenant filter at
priority 0. Identity is read from the per-request user context (`user_id`,
`roles`). The `admin` role bypasses every check.

**Enforcement mechanism — reject, not hide.** A request that references a denied
table, column, or action is rejected with a clear, generic error rather than
having the denied field silently stripped. Every policy error message is
non-leaking: it never names the table, column, or action, so error output cannot
be used to probe the schema. Enforcement lives in the query/mutation pipeline,
so a direct GraphQL request cannot bypass it — there is no UI-only check.

### Policy metadata

| Key | Scope | Effect |
|-----|-------|--------|
| `policy-actions` | table | Comma-separated permitted actions: `read`, `create`, `update`, `delete`. Unrecognized tokens are ignored. |
| `policy-read-deny` | table | Comma-separated columns that may not be read. A query selecting one is rejected. |
| `policy-write-deny` | table | Comma-separated columns that may not be written. A mutation writing one is rejected. |
| `policy-row-scope` | table | Row-scope expression `column = {context-key}`, ANDed onto every read and onto update/delete. |

```csharp
// dbo.orders permits read + update only; the ssn column is read-denied;
// non-admins are scoped to their own tenant's rows.
"dbo.orders { policy-actions: read,update }"
"dbo.orders { policy-read-deny: ssn }"
"dbo.orders { policy-row-scope: tenant_id = {tenant_id} }"
```

Both policy transformers are registered automatically by the BifrostQL host —
no explicit `AddFilterTransformer`/`AddMutationTransformer` call is needed.

## Creating a Filter Transformer

Using the base class:

```csharp
public sealed class MyFilterTransformer : SingleColumnFilterTransformerBase
{
    public MyFilterTransformer() : base("my-metadata-key", priority: 100)
    {
    }
    
    public override string ModuleName => "my-filter";
    
    protected override TableFilter BuildFilter(IDbTable table, string columnName, QueryTransformContext context)
    {
        var value = GetValueFromContext(context);
        return TableFilterFactory.Equals(table.DbName, columnName, value);
    }
}
```

## Creating a Mutation Transformer

Using the soft-delete base class:

```csharp
public sealed class MySoftDeleteTransformer : SoftDeleteMutationTransformerBase
{
    public MySoftDeleteTransformer() : base("deleted_at_column", priority: 100)
    {
    }
    
    public override string ModuleName => "my-soft-delete";
    
    protected override MutationTransformResult TransformDelete(
        IDbTable table,
        Dictionary<string, object?> data,
        MutationTransformContext context,
        string columnName,
        TableFilter softDeleteFilter)
    {
        var transformedData = new Dictionary<string, object?>(data)
        {
            [columnName] = DateTimeOffset.UtcNow
        };
        
        return new MutationTransformResult
        {
            MutationType = MutationType.Update,
            Data = transformedData,
            AdditionalFilter = softDeleteFilter
        };
    }
}
```

## Registration

Register modules in your service configuration:

```csharp
builder.Services.AddBifrostQL(o => o
    .BindStandardConfig(builder.Configuration)
    .AddFilterTransformer<MyFilterTransformer>()
    .AddMutationTransformer<MyMutationTransformer>()
    .AddQueryObserver<MyQueryObserver>());
```

## Building portable SQL expressions

When a module needs a column-level SQL expression (a computed column, a custom projection, a
derived filter value), do not concatenate SQL strings. Use the public `SqlExprBuilder`
(`BifrostQL.Core.QueryModel`) to build an immutable, dialect-agnostic `SqlExpr` tree once and let
each dialect lower it to correct, parameterized SQL:

```csharp
var b = SqlExprBuilder.For(table);
SqlExpr expr = b.Coalesce(b.Col("status").Upper(), b.Lit("UNKNOWN"))
    .Concat(b.Lit(" #"), b.Col("id").Cast(SqlExprType.Text));

var parameters = new SqlParameterCollection();
string sql = dialect.LowerExpression(expr, table, parameters); // parameterized fragment
```

The builder validates eagerly: an unknown column, an unknown function, or a wrong-arity call throws
`SqlExprBuildException` at build time naming the offending symbol — never a deferred SQL error. This
whole surface is public (no `InternalsVisibleTo` needed) so an external module assembly can consume
it. `ISqlDialect.LowerExpression` (implemented by `SqlDialectBase`) is the extension point a
third-party dialect overrides. See the [Building SQL Expressions
guide](../../../site/src/content/docs/guides/expression-builder.md) for the node set, the
per-dialect support matrix, and a worked example.
