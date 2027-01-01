---
title: "Server Operations: Custom Secured GraphQL Fields"
description: "Add custom C# GraphQL query and mutation fields to BifrostQL with grant checks, tenant isolation, row locking, and one transaction per mutation."
---

Generated fields cover single-table reads and writes. A business operation — price a claim
line, import a CSV of lines, renew a membership — needs code. A **server operation** is that
code as an ordinary root field of the endpoint's schema. It appears in introspection, it can
share one request with generated fields, and its errors reach the client the same way.

## Declare the operation in C#

```csharp
using BifrostQL.Core.Operations;
using BifrostQL.Core.Resolvers;

public sealed class ImportClaimLines : IBifrostOperation
{
    public string Name => "importClaimLines";
    public BifrostOperationKind Kind => BifrostOperationKind.Mutation;
    public string Signature => "(claimId: Int!, csv: String!): ImportResult!";
    public string TypeDefinitions => "type ImportResult { imported: Int! claimTitle: String }";

    public async ValueTask<object?> ExecuteAsync(BifrostOperationContext context)
    {
        var claimId = context.GetArgument<int>("claimId");

        // Read as the caller: another tenant's claim is simply not found.
        var claim = (await context.QueryAsync("claim", new Dictionary<string, object?> { ["id"] = claimId }))
            .SingleOrDefault() ?? throw new BifrostExecutionError("The claim is not available.");

        var imported = 0;
        foreach (var line in context.GetArgument<string>("csv")!.Split('\n'))
        {
            var cells = line.Split(',');
            // Write as the caller: tenant pinned, audit columns stamped, policy enforced.
            await context.InsertAsync("claim_line", new Dictionary<string, object?>
            {
                ["claim_id"] = claimId,
                ["code"] = cells[0],
                ["units"] = int.Parse(cells[1]),
            });
            imported++;
        }
        return new Dictionary<string, object?> { ["imported"] = imported, ["claimTitle"] = claim["title"] };
    }
}
```

- `Signature` is the field's SDL after its name: the argument list, then the return type.
- `TypeDefinitions` holds any types, inputs or enums the signature uses. A field of a declared
  object type resolves from a returned dictionary's key, or from a returned object's property.
- An operation is stateless. `AddOperation<T>()` constrains `T` to `class, IBifrostOperation, new()`, so `T` must have a public parameterless constructor and is instantiated directly rather than resolved from DI. Resolve per-request dependencies from `context.Services`.

Register it:

```csharp
builder.Services.AddBifrostQL(o => o
    .BindStandardConfig(builder.Configuration)
    .AddOperation<ImportClaimLines>());
```

### Query operations

Set `Kind => BifrostOperationKind.Query` to publish a read-only field on the root query type. Query operations run without a shared write transaction and refuse calls to write methods or `LockRowAsync`.

```csharp
using BifrostQL.Core.Operations;

public sealed class ClaimSummary : IBifrostOperation
{
    public string Name => "claimSummary";
    public BifrostOperationKind Kind => BifrostOperationKind.Query;
    public string Signature => "(claimId: Int!): ClaimSummaryResult";
    public string TypeDefinitions => "type ClaimSummaryResult { claimTitle: String lineCount: Int! totalUnits: Int! }";

    public async ValueTask<object?> ExecuteAsync(BifrostOperationContext context)
    {
        var claimId = context.GetArgument<int>("claimId");
        var claim = (await context.QueryAsync("claim", new Dictionary<string, object?> { ["id"] = claimId }))
            .SingleOrDefault();
        if (claim is null)
            return null;

        var lines = await context.QueryAllAsync(
            "claim_line",
            where: new Dictionary<string, object?> { ["claim_id"] = claimId },
            columns: new[] { "units" });

        return new Dictionary<string, object?>
        {
            ["claimTitle"] = claim["title"],
            ["lineCount"] = lines.Count,
            ["totalUnits"] = lines.Sum(row => Convert.ToInt32(row["units"])),
        };
    }
}
```

## Expose it with metadata

Registration alone does not publish anything. The endpoint lists the operations it exposes and
who may call them:

```text
:root { operations: importClaimLines[estimator], priceLine[estimator,manager] }
:root { operations-tenant: required }
```

Register every operation the rule lists with `AddOperation<T>()`, then place the rules in the `BifrostQL:Metadata` array in `appsettings.json` (or any registered `IMetadataSource`; see [Metadata rule syntax](/BifrostQL/reference/configuration/#metadata-rule-syntax)):

```json
{
  "BifrostQL": {
    "Path": "/graphql",
    "Metadata": [
      ":root { operations: importClaimLines[estimator], claimSummary[estimator,manager] }",
      ":root { operations-tenant: required }"
    ]
  }
}
```

| Key | Values | Meaning |
|---|---|---|
| `operations` | `name` or `name[grant,list]`, comma-separated | The operations in this endpoint's schema. A registered operation that is not listed is absent. A listed name with no registration fails the schema build. |
| `operations-tenant` | `required` / `optional` | `required` refuses a caller with no tenant claim (under `tenant-context-key`). Absent: `required` when any table declares `tenant-filter`, `optional` otherwise. |

A bracket uses the same grammar as `policy-actions` and the same rule as the
[policy engine](/BifrostQL/guides/authorization/): the caller must hold one of the listed roles
or permissions, or the [admin role](/BifrostQL/guides/authorization/#the-admin-role) the model names. An entry without a bracket admits every caller the endpoint
admits. A malformed entry or an empty bracket (`name[]`) fails model load.

Both checks run before `ExecuteAsync`. A grant denial returns
`Access denied: the caller may not run operation '…'.`; a missing required tenant returns
`Access denied: operation '…' requires a tenant context.` In either case, the operation's code never runs.

## What the context gives you

| Member | Behavior | Error codes |
|---|---|---|
| `IBifrostOperation Operation { get; }` | The operation being executed. | — |
| `IDbModel Model { get; }` | The endpoint model (tables, columns, metadata) for this request's profile. | — |
| `AppIdentity Identity { get; }` | The caller as the policy engine sees them: id, tenant, roles, permissions. | — |
| `IReadOnlyDictionary<string, object?> UserContext { get; }` | The caller's user context, read-only. | — |
| `IServiceProvider? Services { get; }` | The request's service provider, nullable (`null` when the host built no request scope). | — |
| `CancellationToken CancellationToken { get; }` | The request's cancellation token. | — |
| `bool HasArgument(string name)`, `T? GetArgument<T>(string name)` | Check for and read the GraphQL field's arguments. | — |
| `Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryAsync(string table, IReadOnlyDictionary<string, object?>? where = null, IReadOnlyCollection<string>? columns = null, int? limit = null, IReadOnlyCollection<string>? sort = null)` | Reads rows as the caller. See [Reading rows](#reading-rows). Tenant isolation, row scope, soft delete, column read guards and decryption apply. Rows are keyed by GraphQL field name. | `ACCESS_DENIED`, `INVALID_VALUE`, `STATEMENT_TIMEOUT`, `DATABASE_ERROR` |
| `Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryAllAsync(string table, IReadOnlyDictionary<string, object?>? where = null, IReadOnlyCollection<string>? columns = null, IReadOnlyCollection<string>? sort = null)` | Reads every row `QueryAsync` would read, with no row window, as one statement. See [Reading a whole set](#reading-a-whole-set). | `ACCESS_DENIED`, `INVALID_VALUE`, `STATEMENT_TIMEOUT`, `DATABASE_ERROR` |
| `Task<object?> InsertAsync(string table, IReadOnlyDictionary<string, object?> values, IReadOnlyDictionary<string, object?>? state = null)` | Inserts one row through the full mutation pipeline and returns the new key. Optional `state` seeds `MutationState` for that write's transformers and both hook phases. | `ACCESS_DENIED`, `OPERATION_ID_REQUIRED`, `CONFLICT`, `EXCLUSION_VIOLATION`, `FOREIGN_KEY_VIOLATION`, `INVALID_VALUE`, `STATEMENT_TIMEOUT`, `DATABASE_ERROR` |
| `Task<int> DeltaAsync(string table, BifrostDelta delta)` | Writes many rows through the batch pipeline in the operation's transaction and returns the rows affected. See [Writing many rows](#writing-many-rows). | `ACCESS_DENIED`, `OPERATION_ID_REQUIRED`, `PARTIAL_PRIMARY_KEY`, `NO_UPDATE_COLUMNS`, `CONFLICT`, `EXCLUSION_VIOLATION`, `FOREIGN_KEY_VIOLATION`, `INVALID_VALUE`, `STATEMENT_TIMEOUT`, `DATABASE_ERROR` |
| `Task<int> UpdateAsync(string table, IReadOnlyDictionary<string, object?> values, IReadOnlyDictionary<string, object?>? state = null)` | Updates one row keyed by the key columns in `values` and returns the rows changed (`0` when out of scope or when `values` has no key). Optional `state` seeds `MutationState`, as on `InsertAsync`. | `ACCESS_DENIED`, `OPERATION_ID_REQUIRED`, `PARTIAL_PRIMARY_KEY`, `NO_UPDATE_COLUMNS`, `CONFLICT`, `EXCLUSION_VIOLATION`, `FOREIGN_KEY_VIOLATION`, `INVALID_VALUE`, `STATEMENT_TIMEOUT`, `DATABASE_ERROR` |
| `Task<int> DeleteAsync(string table, IReadOnlyDictionary<string, object?> key, IReadOnlyDictionary<string, object?>? state = null)` | Deletes one row (soft where the table declares it) and returns the rows affected. Optional `state` seeds `MutationState`, as on `InsertAsync`. | `ACCESS_DENIED`, `OPERATION_ID_REQUIRED`, `PARTIAL_PRIMARY_KEY`, `FOREIGN_KEY_VIOLATION`, `INVALID_VALUE`, `STATEMENT_TIMEOUT`, `DATABASE_ERROR` |
| `Task LockRowAsync(string table, IReadOnlyDictionary<string, object?> key)` | Locks one row until the transaction ends. See [Serializing on a row](#serializing-on-a-row). | `LOCK_ROW_NOT_FOUND`, `ROW_LOCK_UNSUPPORTED`, `PARTIAL_PRIMARY_KEY`, `ACCESS_DENIED`, `INVALID_VALUE`, `STATEMENT_TIMEOUT`, `DATABASE_ERROR` |

Data-access methods can also throw an uncoded `BifrostExecutionError` (the client sees `extensions.code` `BIFROST_EXECUTION_ERROR`) for an unknown table or column, an invalid sort token, a write or lock called from a query operation, an approval-gated table, or validation refusals; state-machine refusals carry `VALIDATION_FAILED`.

Passing `state` to `InsertAsync`, `UpdateAsync`, or `DeleteAsync` copies those entries into that write's `MutationTransformContext.MutationState` and `MutationObserverContext.MutationState`, so transformers and hooks can reuse a row the operation already read without querying it again.

There is no way to act as a different user, and no raw SQL. Every read goes through the read
seam protocol adapters use, and every write through the pipeline generated mutations use.
`LockRowAsync` is the one call that takes less of the caller's scope: it applies the caller's tenant
but not read or write policy, and it returns no data and grants no write. A query operation can only
read; calling a write method or `LockRowAsync` from one is refused.

## Reading rows

```csharp
var latestStopped = await context.QueryAsync(
    "time_entries",
    where: new Dictionary<string, object?>
    {
        ["person_id"] = personId,                       // person_id = @p
        ["stopped_at"] = BifrostOperationContext.NotNull, // stopped_at IS NOT NULL
        ["note"] = null,                                // note IS NULL
    },
    columns: new[] { "id", "stopped_at" },
    limit: 1,
    sort: new[] { "stopped_at_desc", "id_desc" });
```

- `where` is an AND of column tests. There is no OR and only the one comparison below: anything
  richer belongs in a view or a generated field.
- `BifrostOperationContext.LessThan(value)` tests that the column is less than `value`. It runs the
  same `_lt` a generated filter runs, on the same caller scope, so a read-denied column is refused
  and the value binds as any other, text or typed. A row whose column is null does not match.
  `LessThan(null)` is refused with `INVALID_VALUE` before any SQL runs, because nothing is less than
  null and the read would quietly find nothing; catching it leaves a mutation transaction usable.
  A value the column cannot read at execution time, such as a malformed date, fails with
  `INVALID_VALUE` on PostgreSQL, SQL Server, and MySQL and ends a mutation operation even if caught
  (see [One transaction per mutation operation](#one-transaction-per-mutation-operation)). MySQL
  compares text with a number leniently, so that comparison is no error, while a bad date is.

  To find a person's latest date before a target:

  ```csharp
  var previous = await context.QueryAsync(
      "time_entries",
      where: new Dictionary<string, object?>
      {
          ["person_id"] = personId,
          ["date"] = BifrostOperationContext.LessThan(target),
      },
      columns: new[] { "date" },
      limit: 1,
      sort: new[] { "date_desc" });
  ```
- `sort` takes the tokens a generated field's `sort` argument takes: `<column>_asc` or
  `<column>_desc`, most significant first. A token without a direction, or for a column the table
  does not have, is refused. The primary key is appended as a tie-break.
- `limit` behaves as it does on a generated field. Leaving it out reads the default window of 100
  rows, **not every row**. `-1` reads up to the endpoint's `max-query-rows` ceiling, and a larger
  limit is capped at that ceiling.
- `columns` defaults to every column, so on a table with a read-denied column you must name the
  columns you want or the read is refused.
- A column named in `where` or `sort` passes the same read guard as a selected one. Testing or
  ordering by a column the caller may not read is refused with `ACCESS_DENIED`, because either
  would reveal it.

### Reading a whole set

`QueryAllAsync(table, where, columns, sort)` reads every row `QueryAsync` would, with no row
window: the same caller, scope, guards and decryption, and inside a mutation operation the same
transaction and its uncommitted writes. It is one statement, so every row comes from one snapshot.
Paging with `limit` cannot give you that: each window is its own snapshot under READ COMMITTED, so
a row that leaves the set between two windows moves the next window past a row you never read.

The `max-query-rows` ceiling exists so a client cannot pull a whole table over the wire. An
operation is your own code, and `QueryAllAsync` is not reachable from a request. `QueryAsync` and
every generated read keep the ceiling. Keep `where` narrow: the rows are held in memory.

### Writing many rows

`DeltaAsync(table, delta)` takes the shape of a table's `delta` argument, a `BifrostDelta` of
`Inserted`, `Updated` and `Deleted` rows, and runs it through the same batch pipeline as
`<table>_batch` and `delta`, as the caller, on the operation's open connection and transaction. It
issues no `BEGIN` or `COMMIT` of its own, so a later throw in the operation rolls its rows back. It
returns the number of rows affected.

```csharp
var written = await context.DeltaAsync("time_entries", new BifrostDelta
{
    Inserted = yesterday.Select(e => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
    {
        ["project_id"] = e.ProjectId,
        ["minutes"] = e.Minutes,
    }).ToList(),
});
```

A refusal of any row refuses the whole call. How the rows are written depends on the delta's size
and the table:

- **Set-based** (since `v0.4.33`, NuGet `0.4.867`; SQL Server, PostgreSQL and MySQL): a delta of at least the table's
  `bulk-batch-threshold` rows (default 50) on a table the
  [fast-path rules](/BifrostQL/reference/bulk-batch-performance/#when-the-fast-path-runs) allow is
  staged into a temp table and written as one set-based statement per run of rows with the same
  verb and columns, all on the operation's transaction. 500 updates and 200 deletes are two
  statements. The transformer chain runs for every row first, before any write, so it sees no
  `Connection`; a table with a transformer that requires the write transaction never takes this
  path. See [Inside a server operation](/BifrostQL/reference/bulk-batch-performance/#inside-a-server-operation).
- **Row by row** otherwise. Each row runs the transformer chain with the write's `Connection` and
  its own `MutationState`, so a transformer that requires the write transaction runs as it does on
  `InsertAsync`. On a database that returns a multi-row insert's keys in row order (PostgreSQL), a
  run of inserted rows naming the same columns is still one `INSERT … VALUES (…),(…) RETURNING`,
  whatever its size, when every in-transaction hook on the table implements
  `IInTransactionSetMutationHook`; such hooks are called once with every row (see
  [mutation hooks](/BifrostQL/guides/mutation-hooks/)). A per-row hook keeps one call per row, so
  its table's rows go one by one. Updates and deletes are one statement per row.

The table's `batch-max-size` does not apply: it bounds a client's request, and this set is your
own, as `QueryAllAsync`'s read is. `bulk-batch-threshold` applies only as the size at which the
set-based path starts. `DeltaAsync` refuses writes to an
approval-gated table before the batch runs, just like `InsertAsync`, `UpdateAsync`, and
`DeleteAsync`. A trigger that drops an inserted row fails the call, because the run's keys could no
longer be matched to its rows.

## Serializing on a row

An operation that reads to decide what to write can race. Two concurrent "start timer" calls both
read "nothing running", and the second insert fails on the unique index instead of stopping the
first entry. Lock a row they all share before the read:

```csharp
public async ValueTask<object?> ExecuteAsync(BifrostOperationContext context)
{
    // The caller's own person, from their session. See "Who may lock" before using a client's id.
    var personId = int.Parse(context.Identity.Id);
    await context.LockRowAsync("people", new Dictionary<string, object?> { ["id"] = personId });

    var running = await context.QueryAsync(
        "time_entries",
        new Dictionary<string, object?> { ["person_id"] = personId, ["stopped_at"] = null },
        columns: new[] { "id" });
    foreach (var entry in running)
        await context.UpdateAsync("time_entries",
            new Dictionary<string, object?> { ["id"] = entry["id"], ["stopped_at"] = DateTime.UtcNow });

    await context.InsertAsync("time_entries", new Dictionary<string, object?> { ["person_id"] = personId });
    return running.Count;
}
```

The lock is held until the operation's transaction commits or rolls back. Concurrent calls wait
their turn, so of 20 concurrent starts, one entry is left running and 19 are stopped.

### Who may lock

The lock is bound by the caller's tenant and by nothing else. On a table with a
`tenant-filter`, a row in another tenant answers `LOCK_ROW_NOT_FOUND`, the same code as a missing row,
and a caller with no tenant claim is denied. The code is the same on every database; the wait before
it is not (see [Row locks by database](#row-locks-by-database)). Read and write policy do not apply,
so a member with no read or write on `people` can still lock a `people` row in their own tenant. The
lock returns no data and grants nothing, and the `UpdateAsync` beside it still runs as the caller.

Within a tenant, that leaves two things a caller can do with an id they choose: learn whether the
row exists, and hold up other writers to it until the operation ends. So take the id from the
caller's session, as above, or check that the caller may act on that row before locking it. Do not
pass a client's id straight through.

- Tenant scope comes from `tenant-filter` metadata only. A table isolated by a policy row scope
  such as `tenant_id = {tenant_id}` has no tenant bound on its lock, so check the row first.
- A change-history table, a deferred store and the approval queue are refused with `ACCESS_DENIED`.

### Errors

| Code | Constant | When |
|---|---|---|
| `LOCK_ROW_NOT_FOUND` | `BifrostOperationContext.LockRowNotFoundCode` | The caller's tenant has no row with that key. The message names the table, not the key. The operation may catch it and carry on; on MySQL, finish quickly, because the attempt can leave locks behind. |
| `ROW_LOCK_UNSUPPORTED` | `BifrostOperationContext.RowLockUnsupportedCode` | The dialect has no row lock. `LockRowAsync` throws before issuing a lock statement. The error does not fault the transaction, so catching it lets the operation continue without that lock. |
| `PARTIAL_PRIMARY_KEY` | `MutationArgumentBinder.PartialPrimaryKeyCode` | `key` is anything other than the table's whole primary key, including a table with none. |

### What row locks do not do

- It serializes only the code paths that take the same lock. A generated `time_entries` update
  from elsewhere does not wait for it; keep a unique index as the backstop.
- On PostgreSQL an insert whose foreign key references the locked row waits until the lock is
  released, even from code that never asks for a lock. Keep the transaction short.
- An operation that locks several rows should lock them in the same order everywhere, or two
  operations can deadlock, and the database will fail one of them.

For lock statements per engine, cross-tenant wait behavior on MySQL and SQL Server, and PostgreSQL
key-type coercion, see [Row locks by database](#row-locks-by-database).

## One transaction per mutation operation

A mutation operation's reads and writes share one connection and one transaction from the
endpoint's connection factory. The transaction commits when `ExecuteAsync` returns and rolls back
when it throws. The operation reads its own uncommitted writes. Database errors are reported
exactly as they are for a generated mutation. Anything else the operation's code throws, other
than a `BifrostExecutionError` (a `FormatException` from bad input, a bug), fails it with
`OPERATION_FAILED` (`BifrostOperationContext.OperationFailedCode`) and the constant message "The
operation failed, so it was rolled back." The exception is kept as the inner exception for your
logs and never reaches the client. Throw a `BifrostExecutionError` to give the caller a message.

- Mutation observers and state-transition observers run after the commit, never for a
  rolled-back write.
- Writes to [undo-window](/BifrostQL/guides/deferred-effects/) tables record their reverse deltas
  in one change set for the whole operation, so a reviewer approves or undoes the operation as a
  unit.
- Writes to an [approval-gated](/BifrostQL/guides/approval-workflows/) table are refused inside an
  operation. A gated write queues a pending change and reports it as an error, which cannot be
  one step of an all-or-nothing operation.
- The transaction is open before `ExecuteAsync` starts. On PostgreSQL that is new: `BEGIN` used to
  reach the server with your first statement. Work you do before it, such as a call to another
  system, now holds the session idle in transaction. That occupies a server connection in a pooler
  that shares them per transaction, counts against `idle_in_transaction_session_timeout`, and sets
  `now()` to the moment the operation started. Keep slow calls out of the operation, or make them
  before the mutation is sent. A before-commit hook and a workflow transaction behave the same way.

When a failure marks the transaction faulted, later statements are refused, the transaction rolls
back, the client gets the first failure's code, and no observer runs. This holds on every database,
including those that could continue after a failed statement. To treat a value as optional, check
it before the statement rather than catching the failure.

| Failure | Error code | Ends the operation if caught? |
|---|---|---|
| A read, write, or lock SQL statement fails (constraint violation, timeout, database conversion error such as a malformed date or `uuid`) | `CONFLICT`, `EXCLUSION_VIOLATION`, `FOREIGN_KEY_VIOLATION`, `INVALID_VALUE`, `STATEMENT_TIMEOUT`, `DATABASE_ERROR` | Yes |
| A write is refused inside its transaction by policy, the validator, the state machine, a concurrency token, an invalid update/delete key shape, or a table that requires an operation id | `ACCESS_DENIED`, `CONFLICT`, `PARTIAL_PRIMARY_KEY`, `NO_UPDATE_COLUMNS`, `OPERATION_ID_REQUIRED`, or none | Yes |
| `LockRowAsync` finds no row in the caller's tenant, gets a partial/missing key, runs on a dialect with no row lock, or targets a forbidden table or missing tenant | `LOCK_ROW_NOT_FOUND`, `PARTIAL_PRIMARY_KEY`, `ROW_LOCK_UNSUPPORTED`, `ACCESS_DENIED` | No (on MySQL, finish quickly after `LOCK_ROW_NOT_FOUND`) |
| A read is refused before SQL runs: read-denied column in `columns`, `where`, or `sort`, a change-history table, an unknown table or column, an invalid sort token, or `LessThan(null)` | `ACCESS_DENIED`, `INVALID_VALUE` (`LessThan(null)`), or none | No |
| A write is refused before it starts: an unknown table, an approval-gated table, or a history, deferred-effects, or approval-queue table | `ACCESS_DENIED` (module-owned table) or none (unknown or approval-gated table) | No |

### Operation ids

Set `:root { operation-id: optional }` or `:root { operation-id: required }` (default `none`)
alongside `:root { operation-id-store: <schema.table> }` to record mutation server operations for
idempotent retries:

```text
:root { operations: importClaimLines[estimator]; operation-id: required; operation-id-store: public.operation_ids }
```

- Mutation operations read the operation id from the request's `Idempotency-Key` HTTP header (up to
  200 non-blank characters); they do not add a `_operationId` GraphQL argument. Query operations do
  not use operation ids.
- The claim, every write the operation makes, and the recorded JSON result commit in the operation's
  transaction. Every write inside a recorded operation counts as carrying an operation id, so it can
  write tables configured with `operation-id: required`.
- Retrying with the same `Idempotency-Key` and identical arguments returns the recorded result
  without running `ExecuteAsync`. The operation's grant and tenant checks still run on every
  request, including replays.
- Missing a header under `required` fails before `ExecuteAsync` with `OPERATION_ID_REQUIRED`.
  Reusing an id with different arguments fails with `OPERATION_ID_REUSED`. Calling with an id and no
  `user_id` fails with `OPERATION_ID_ANONYMOUS`. A blank id or one over 200 characters fails with
  `INVALID_VALUE`. A run that throws rolls back its claim, so a retry runs normally.

See [Operation ids](/BifrostQL/guides/mutations/#operation-ids) for the `operation-id-store` table
schema.

## Calling it

An operation is a normal field, so it can share a request with generated fields:

```graphql
mutation {
  importClaimLines(claimId: 7, csv: "A1,2\nB4,1") { imported claimTitle }
  claim(update: { id: 7, status: "priced" })
}
```

Response:

```json
{
  "data": {
    "importClaimLines": { "imported": 2, "claimTitle": "Roof repair" },
    "claim": 7
  }
}
```

GraphQL runs mutation fields in order. Each one has its own transaction, so the generated
update commits separately from the operation.

If the caller does not hold the `estimator` grant (or the model's admin role), the resolver refuses
the call before `ExecuteAsync` runs:

```json
{
  "data": null,
  "errors": [
    {
      "message": "Access denied: the caller may not run operation 'importClaimLines'.",
      "extensions": { "code": "ACCESS_DENIED" }
    }
  ]
}
```

A query operation is called like any other root query field:

```graphql
query {
  claimSummary(claimId: 7) { claimTitle lineCount totalUnits }
}
```

```json
{
  "data": {
    "claimSummary": { "claimTitle": "Roof repair", "lineCount": 2, "totalUnits": 3 }
  }
}
```

## Row locks by database

### Lock statements by database

| Database | Statement | Note |
|---|---|---|
| PostgreSQL | `SELECT ... FOR UPDATE` | The login needs `UPDATE` on the table, not only `SELECT`. |
| MySQL | `SELECT ... FOR UPDATE` | Lock **before** any read. Under the default `REPEATABLE READ` the first plain read fixes the snapshot, so a read after a late lock still misses rows committed before it. |
| SQL Server | `SELECT ... WITH (UPDLOCK)` | |
| SQLite | none | Refused with `ROW_LOCK_UNSUPPORTED`. |

### Another tenant's row, by database

| Database | While that tenant holds the row | After the caller catches `LOCK_ROW_NOT_FOUND` |
|---|---|---|
| PostgreSQL | Answers at once. | Holds nothing. |
| MySQL | Waits until that tenant's lock is released, then answers. | Keeps a lock on the other tenant's row, so that tenant's writers wait until the operation ends. A key with no row locks the gap around it, so inserts into that gap wait too, from any tenant. |
| SQL Server | Waits until that tenant's lock is released, then answers. | Holds nothing. |

So tenant isolation does not make the lock silent. On MySQL and SQL Server a missing id answers at
once and a row another tenant holds does not. The delay tells the caller that the row exists, and the
caller's operation is held up for as long as the other tenant keeps the lock.

MySQL's locks come from InnoDB at repeatable read, which holds every row its index scan reaches even
when the tenant test then refuses the row. An uncaught `LOCK_ROW_NOT_FOUND` rolls back and releases
them at once. An operation on MySQL that catches it should finish quickly, because they stay held
until it ends.

### PostgreSQL key-type coercion

- A PostgreSQL `uuid` key can be a `Guid` or its text, as in every other call here. A malformed
  one fails with `INVALID_VALUE`, which ends the operation even if its code catches it.
- Any other PostgreSQL key value binds as its own type and compares by the database's rules, so pass
  the column's own type:
  - A decimal or double on an integer key compares as that type, so PostgreSQL scans the whole table
    rather than using the key's index. `1.5` there finds no row: `LOCK_ROW_NOT_FOUND`.
  - A double or decimal on a `real` key is narrowed to `real`. Past `real`'s precision it reaches
    another row: 16777217 locks, updates or deletes the row holding 16777216.
  - A long, double or decimal on `money`, an int on a `boolean` and a bool on an integer column have
    no comparison, and fail with `DATABASE_ERROR`, which ends the operation.

## Choosing an extension point

| Mechanism | Surface | Transaction scope | When to use |
|---|---|---|---|
| Server operation (`IBifrostOperation`) | Custom root query or mutation field on `/graphql` (in introspection) | One shared transaction for all reads and writes in a mutation operation | Multi-step business logic that must commit or roll back as a unit and be callable on `/graphql` |
| Mutation hook (`IBeforeCommitMutationHook`, `IInTransactionMutationHook`) | Runs on existing generated table mutations | Joins the table mutation's transaction | Enforcing invariants, vetoing writes, or writing dependent rows whenever any caller mutates a table |
| Workflow (`IBifrostWorkflowExecutor`) | Sidecar ASP.NET route or app-metadata workflow definition | One transaction for the calls inside `RunInTransactionAsync` and for the steps of a declared workflow; otherwise each call commits on its own | Multi-step orchestration outside `/graphql` |

## Limits

- Operations are GraphQL-only. Protocol adapters and MCP do not expose them.
- Multi-database endpoints (`AddBifrostEndpoints`) do not expose operations.
- Stored procedures and database functions are not exposed: BifrostQL does not load them, and
  the operation context has no raw-SQL call. Logic that lives in
  a database function stays reachable only through a table the operation reads or writes
  (a view, or a trigger on a table it writes).

## Related

- [Authorization policies](/BifrostQL/guides/authorization/) — grant brackets, admin role, row scope, and column read/write guards.
- [Mutation hooks](/BifrostQL/guides/mutation-hooks/) — before-commit and in-transaction hooks, set-aware hooks, and `MutationState`.
- [Extending BifrostQL](/BifrostQL/guides/extensibility/) — custom filter transformers, mutation transformers, and query observers.
- [Workflow mutations](/BifrostQL/guides/workflow-mutations/) and [Workflows](/BifrostQL/guides/workflows/) — sidecar and metadata-driven workflows.
- [Operation ids](/BifrostQL/guides/mutations/#operation-ids) — `operation-id-store` setup and idempotency semantics.
- [Deferred effects](/BifrostQL/guides/deferred-effects/) — undo windows and shared change sets across an operation.
- [Approval workflows](/BifrostQL/guides/approval-workflows/) — maker-checker pending changes on approval-gated tables.
