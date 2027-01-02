---
title: "BifrostQL GraphQL Mutations: Insert, Update, Batch & Save"
description: "Insert, update, upsert and delete SQL rows with generated GraphQL mutations, plus batch saves, nested graph writes, idempotent retries and optimistic locking."
---

BifrostQL exposes one mutation field per table that has a primary key, plus a batch field. Together they cover six write shapes:

| Recipe | Shape | When to use |
|--------|-------|-------------|
| Single row | `<t>(insert:/update:/upsert:/delete:)` | One row, one verb |
| Entity list + ops | `<t>_batch(actions: [...])` | Mixed per-row operations, one transaction, [set-based fast path](/BifrostQL/reference/bulk-batch-performance/) at scale |
| Collection diff | `<t>(delta: { inserted, updated, deleted })` | A grid save or sync loop's computed diff, sent as one document — flattens onto the batch pipeline (same transaction, caps, duplicate policy, fast path) |
| Explicit-ops graph | `<t>(save: { ..., _op, children })` | A nested document where every node states its own operation; unlisted children are untouched |
| Inferred reconcile | `<t>(sync: { ... })` | Make the database match the submitted tree: ops inferred from key presence, orphans deleted |
| Filtered set-update | `<t>(updateWhere: { set, where })` | `UPDATE ... SET ... WHERE` semantics — opt-in per table, capped |

Model-level `mutation-forms` controls which generated write forms are exposed across all tables (`insert`, `update`, `upsert`, `delete`, `sync`, `save`, `delta`, `_primaryKey`, `batch`):

```text
":root { mutation-forms: insert, update, delete, batch }"
```

When `mutation-forms` is absent, all forms are offered. `insert` covers `insertWithFiles`, which a table with a [file column](/BifrostQL/guides/file-storage/#create-a-row-with-its-file) also takes. An unlisted form's argument, `<table>_batch` field (when `batch` is omitted), and input types are left out of the generated schema. Server-side writes are unaffected.

## Return values

Table mutation fields return scalar values, not row objects. The field's GraphQL scalar follows a single-column primary key (`Int`, `BigInt`, `Decimal`, `Float`, or `String`) and is `Int` for composite keys:

- **Insert**: generated identity value when available, or the client-supplied key value for a single non-identity key
- **Update**: on a single-column-key table, the primary-key value when a row matched or `0` when no row matched (missing or scoped away); on a composite-key table, the affected-row count (`0` or `1`)
- **Upsert**: follows the insert or update return rule depending on which branch ran; returns `0` when an existing row is outside caller scope or when a key-only input matches an existing row
- **Delete**: affected-row count
- **Batch (`<table>_batch`)**: total rows affected across all actions
- **Delta (`delta`)**: total rows affected across all actions (`0` for an empty delta)
- **Save (`save`)**: root primary-key value (generated key on insert, submitted single-column key on update or delete; `null` for an empty input or a composite-key non-insert)
- **Sync (`sync`)**: root primary-key value (generated key on insert, submitted single-column key on update; `null` for an empty input or a composite-key non-insert)
- **Filtered set-update (`updateWhere`)**: affected-row count

A count is of the rows the statement itself matched. On SQL Server, `SET NOCOUNT ON` and rows a trigger writes
do not change it; behind an `INSTEAD OF` trigger it stays the matched rows, whatever the trigger does with them.

A row the database drops without an error (a unique index with `IGNORE_DUP_KEY`, a trigger) is not counted and raises
no event, except that a [set-based batch](/BifrostQL/reference/bulk-batch-performance/) on PostgreSQL or MySQL still
raises one for a row a trigger dropped. A `save` or `sync` that puts other rows under such a row fails and saves nothing.
On PostgreSQL, inserts of a `<table>_batch`, `save` or `sync` that share one statement are refused whole when a trigger
drops one of them: the mutation fails and saves nothing.

## Insert

Pass field values through the table's `insert` argument. Auto-increment and computed columns are excluded from the insert input type. The mutation returns the inserted identity value when the dialect can report one.

```graphql
mutation {
  products(insert: { name: "Widget", price: 9.99, category: "hardware" })
}
```

Response:

```json
{
  "data": { "products": 101 }
}
```

You can pass inputs with GraphQL variables using the generated `Insert_<table>` input type:

```graphql
mutation CreateProduct($input: Insert_products!) {
  products(insert: $input)
}
```

```json
{
  "input": { "name": "Widget", "price": 9.99, "category": "hardware" }
}
```

## Update

Update uses the table's `update` argument. The primary key can be supplied either inside the update input or through `_primaryKey` for composite-key workflows. Only non-key fields in the input are updated. On a single-column-key table, the mutation returns the primary-key value when a row matched and `0` when no row matched; on a composite-key table, it returns the affected-row count (`0` or `1`).

```graphql
mutation {
  products(update: {
    productId: 42,
    name: "Updated Widget",
    price: 12.99
  })
}
```

Response:

```json
{
  "data": { "products": 42 }
}
```

BifrostQL uses the primary key value(s) to locate the row. If the row does not exist or is filtered out by tenant, policy, or soft-delete scope, no update occurs and the field returns `0`.

## Upsert

Upsert inserts the row if the primary key does not exist, or updates it if it does. It uses the table's `upsert` argument:

```graphql
mutation {
  products(upsert: {
    productId: 42,
    name: "Widget",
    price: 9.99,
    category: "hardware"
  })
}
```

Response:

```json
{
  "data": { "products": 42 }
}
```

On every dialect (SQL Server, PostgreSQL, MySQL, and SQLite), upsert probes row existence by primary key (`SELECT 1`) and dispatches to the ordinary insert or update path rather than issuing `MERGE`, `ON CONFLICT DO UPDATE`, or `ON DUPLICATE KEY UPDATE`. That keeps tenant, policy, soft-delete, audit, and state-machine transformers active on both branches. If the row physically exists but is outside your scope, the update branch affects no rows and returns `0`. Under a concurrent race, the database's primary-key or unique constraint remains the authority.

## Delete

Delete uses the table's `delete` argument. The delete input makes primary-key fields required and non-key fields optional, so primary-key deletes are the normal path. It returns the count of deleted rows.

A non-key field narrows the delete: the row goes only if it holds that value. Such a field follows the same column rules as a field in a query's `filter`, in a single delete and in a batch. One you may not read is refused with `ACCESS_DENIED`.

```graphql
mutation {
  products(delete: { productId: 42 })
}
```

Response:

```json
{
  "data": { "products": 1 }
}
```

For composite primary keys, pass all key values in declaration order through `_primaryKey`:

```graphql
mutation {
  orderItems(delete: {}, _primaryKey: ["42", "7"])
}
```

## Batch mutations

By default, every table also gets a `<table>_batch` field (unless `batch` is omitted from model-level `mutation-forms`). Each action can contain one operation. The actions run in one transaction, and the field returns the total number of rows affected.

```graphql
mutation {
  products_batch(actions: [
    { insert: { name: "Widget", price: 9.99 } },
    { update: { productId: 42, price: 12.99 } },
    { delete: { productId: 43 } }
  ])
}
```

Response:

```json
{
  "data": { "products_batch": 3 }
}
```

Rules for the `actions` list:

- **One verb per action.** Each action must carry exactly one of `insert`, `update`, `delete` or `upsert`. An action with none (`{}`) or with two is refused before anything runs, with code `INVALID_BATCH_ACTION` and the message `Batch action <i> must contain exactly one of insert, update, delete or upsert, but contains <n>.` (`<i>` counts from 0). Releases up to `v0.4.32` skipped such an action silently.
- **Size.** A batch of more than the table's `batch-max-size` actions (default 100) is refused whole, with `Batch size <n> exceeds maximum allowed size of <max>.` The count is the actions as sent, before duplicate keys collapse.
- **Duplicate keys.** Several actions on one key resolve by the table's `batch-duplicate-policy`, before any SQL runs: by default to the net effect of running them in order. See [Duplicate keys in a batch](/BifrostQL/reference/bulk-batch-performance/#duplicate-keys-in-a-batch).
- **Actions that write nothing.** These run the transformer chain (so a refusal still refuses the batch) and then add 0 to the total, with no error: an `update` that names no key column, an empty `delete: {}`, an empty `upsert: {}`, and an `upsert` that names only the key of a row that exists. An `update` with part of a composite key, or with no column to set, is refused (`NO_UPDATE_COLUMNS`). The total is the only sign that an action wrote nothing.
- **Module arguments** declared on the batch field, such as `_hardDelete`, apply to every `delete` in the batch.

### Which action failed

An error raised while one action runs carries `extensions.actionIndex`: that action's 0-based position in the `actions` list you sent. It covers database refusals (`CONFLICT`, `FOREIGN_KEY_VIOLATION`, `CHECK_VIOLATION`, `EXCLUSION_VIOLATION`, `INVALID_VALUE`, a `db-error-passthrough` `VALIDATION_FAILED`, a host mapper's own code), transformer refusals such as `ACCESS_DENIED`, `INVALID_BATCH_ACTION`, and a duplicate key refused by `batch-duplicate-policy` (the later duplicate). The batch still rolls back whole:

```json
{
  "errors": [{
    "message": "A record with this Sku already exists.",
    "path": ["products_batch"],
    "extensions": { "code": "CONFLICT", "constraint": "products_sku_unique", "columns": ["sku"], "actionIndex": 2 }
  }],
  "data": { "products_batch": null }
}
```

The index counts actions as sent, so it does not move when earlier duplicate keys collapse. It is a position only: no value from the row travels with it.

- **Consecutive inserts** share one `INSERT … RETURNING` statement on PostgreSQL, and the database does not say which row it refused. The statement runs under a savepoint (one extra statement before it and one after), and a refusal rolls back to it and retries the rows one at a time, so the error names the first row the database refuses. The other databases insert row by row, so every insert names itself.
- **The set-based fast path** (`bulk-batch-threshold`) cannot name a row either. When the database refuses one of its statements on a constraint, a value, a stale concurrency token, or with a code listed in `db-error-passthrough` (a trigger's refusal), nothing has been written, and BifrostQL runs the batch again on the per-row path, which names the action. Inside a server operation's `DeltaAsync` there is no rerun and no index.
- **No index** on a refusal of the batch as a whole: too many actions, a lost connection, a statement timeout outside one action.
- **`save` and `sync`** carry no `actionIndex`. A tree has no flat position, and `sync` writes rows the document does not list (its deletes).
- Non-GraphQL front doors (gRPC, OData, MCP, pgwire and the other adapters) don't send it. The index is on the server-side `BifrostExecutionError.ActionIndex` for a host that runs batches through `IMutationIntentExecutor`.

## Collection-diff saves (`delta`)

A grid editor or sync loop that computes a diff sends it as one document:

```graphql
mutation {
  products(delta: {
    inserted: [ { name: "New", price: 5.0 } ],
    updated:  [ { productId: 42, price: 12.99 } ],
    deleted:  [ { productId: 17 } ]
  })
}
```

Response:

```json
{
  "data": { "products": 3 }
}
```

Sections apply in `inserted` → `updated` → `deleted` order inside ONE transaction — a failure anywhere applies nothing. The reply is the total affected count. Because the delta flattens onto the batch pipeline, `batch-max-size`, `batch-duplicate-policy`, and the set-based bulk fast path all apply unchanged.

## Explicit-ops graph saves (`save`)

Where `sync` infers operations by diffing against database state and deletes orphans, `save` executes only the operations stated in the document:

```graphql
mutation {
  blogs(save: {
    id: 1, name: "renamed",
    posts: [
      { title: "brand new" },              # no key → insert (FK auto-wired to the parent)
      { id: 11, title: "edited" },         # key present → update
      { id: 12, _op: delete }              # explicit delete needs only the key
    ]
  })
}
```

Response:

```json
{
  "data": { "blogs": 1 }
}
```

Rules:

- `_op` (`insert`, `update`, or `delete`) takes precedence; when absent, a node carrying its full primary key updates and one without inserts.
- Unlisted children are untouched; `save` never infers deletes.
- Root delete is legal and returns the submitted key.
- The whole graph runs in one transaction, and each node runs the full transformer chain (a soft-delete table's `_op: delete` becomes a soft-delete UPDATE).
- A newly inserted parent's generated key flows into its children's foreign keys.
- `save` skips `sync`'s current-state load, so it is the faster graph write.

`save` and `sync` write level by level. On a database that returns a multi-row insert's keys in row order (PostgreSQL), the new nodes of one table at one depth are one `INSERT … RETURNING`, and each returned key goes to that node's own children, so a root with 20 children of 3 grandchildren each is 3 INSERTs. A table with an in-transaction hook that is not set-aware (history, CDC, deferred effects) writes its nodes one by one. Updates and deletes are one statement per node. The root table's `batch-max-size` (default 100) bounds a tree's writes as it bounds a batch's actions: a larger tree is refused before anything is written.

## Reconcile a tree (`sync`)

Use `sync` to make the stored subtree match a submitted nested document:

```graphql
mutation {
  blogs(sync: {
    id: 1,
    name: "Engineering",
    posts: [
      { id: 11, title: "Updated post" },
      { title: "New post" }
    ]
  })
}
```

Response:

```json
{
  "data": { "blogs": 1 }
}
```

Rules:

- When the root carries a primary key, BifrostQL loads the existing subtree inside the write transaction (taking update locks on read rows and retrying up to 3 attempts if chosen as a deadlock victim) and diffs the submitted tree against it. Without a root primary key, the whole tree is inserted.
- Nodes matching an existing primary key are updated only when scalar columns changed; nodes without a key are inserted with parent foreign keys (and polymorphic discriminators, if configured) populated automatically.
- Existing child rows absent from a submitted child collection are deleted as orphans; omitting a child collection field leaves that collection untouched.
- Every inferred insert, update, and orphan delete runs through the mutation transformer chain inside one transaction, so soft-delete tables convert orphan deletes into soft-delete updates and policy, tenant, and audit rules apply.
- A sync reconciles three levels: the root, its children, and their children. A deeper tree is refused before anything is written, with `Sync tree exceeds the maximum depth of 3.` (`save` answers `Save tree exceeds the maximum depth of 3.`), so send a deeper tree as separate mutations. The root table's `batch-max-size` (default 100) caps the total operations.
- The mutation returns the root primary-key value (generated key on insert, or submitted single-column key on update).

## Filtered set-updates (`updateWhere`)

Filtered set-updates run SQL `UPDATE ... SET ... WHERE` as a single mutation. Tables must opt in:

```
"dbo.products { filtered-update: enabled; filtered-update-max-affected: 500 }"
```

```graphql
mutation {
  products(updateWhere: {
    set: { discontinued: true },
    where: { category: { _eq: "legacy" }, price: { _lt: 1.0 } }
  })
}
```

Response:

```json
{
  "data": { "products": 4 }
}
```

The `where` grammar is the table's read-side filter type; the reply is the affected-row count. Every guard fails closed:

- The `updateWhere` argument exists only on opted-in tables (`filtered-update: enabled`).
- Your filter ANDs into (never replaces) tenant, policy, and soft-delete scope.
- Filter columns clear the same column-permission guards as reads; a denied column errors and is never stripped.
- An empty `where` or a relationship-traversing `where` is refused, and `set` must supply at least one non-key column.
- A `COUNT` precheck inside the update's own transaction enforces `filtered-update-max-affected` (default 100) and rolls back if exceeded.
- Tables with applicable approval, history, or CDC hooks, state machines, or concurrency tokens refuse the set-based form; use `_batch` instead.

## Required fields

BifrostQL determines required fields from database nullability and column defaults:

- **Insert**: A column is required only when it is NOT NULL and the database cannot fill it — no declared default. Identity / auto-increment columns are excluded, and so are computed (generated) columns on every dialect and SQL Server `rowversion` columns, which the engine assigns on every write; a NOT NULL column with a default (`DEFAULT 'new'`, `DEFAULT now()`) is optional and takes its default when omitted.
- **Update**: Only the primary key is required, to identify the target row. Every other field is optional, and the UPDATE sets only the fields you supply — send just the columns that changed. An update must set at least one non-key column: one that supplies only the key is refused with `NO_UPDATE_COLUMNS` ("An update must set at least one non-key column.") on every update path — single-row, `_batch` and the protocol-adapter write seam — and writes nothing. Columns a transformer stamps (audit `updated_at`) do not count; only the fields you send do.
- **Upsert**: The primary key stays required (identity keys are optional when the database can generate them); the other fields follow the insert rule, since an upsert may insert. An upsert that supplies only the key of an existing row is insert-or-nothing: it changes nothing and returns `0`, without an error.
- **Delete**: Primary-key fields are required unless `_primaryKey` supplies them.

Example error response for a key-only update:

```json
{
  "data": { "products": null },
  "errors": [
    {
      "message": "An update must set at least one non-key column.",
      "extensions": { "code": "NO_UPDATE_COLUMNS" }
    }
  ]
}
```

Columns the database computes are never write inputs; a write that names one the caller can read is refused with `COLUMN_READ_ONLY` (`Column '<column>' on '<table>' is read-only.`), as is an identity column on insert. Do not rely on a computed column being absent from (or required in) an input type to stop writes — use `policy-write-deny`, which the policy transformer enforces on every write path.

## Mutations with modules

The module system can transform mutations before they hit the database.

**Soft delete** converts DELETE operations into UPDATE operations that set a timestamp column (see [Soft delete](/BifrostQL/guides/modules/#soft-delete) and [`_hardDelete`](/BifrostQL/guides/modules/#hard-delete-is-off-by-default) for administrative purging):

```
":root { user-audit-key: user_id }"
"dbo.orders { soft-delete: deleted_at; soft-delete-by: deleted_by_user_id; }"
```

With this configured, `orders(delete: ...)` becomes an UPDATE that sets `deleted_at = NOW()` and `deleted_by_user_id` to the current user: the claim the model-level `user-audit-key` names. Without `user-audit-key`, model load fails, because the column could never be stamped.

**Audit columns** auto-populate fields like `created_by` and `updated_on` from the authenticated user context:

```
":root { user-audit-key: user_id }"
"dbo.*.createdOn { populate: created-on; }"
"dbo.*.updatedOn { populate: updated-on; }"
"dbo.*.createdBy { populate: created-by; }"
```

These columns are populated automatically during insert and update, and are optional in the GraphQL input types. The `*-by` columns are stamped from the claim `user-audit-key` names; a model with a `*-by` column and no `user-audit-key` fails to load. Use `user_id` (or `id`), the caller's subject as the identity mapper writes it: a raw token claim such as `sub` is an array in the user context, and a write whose actor claim is not a single value is refused. A client-supplied value is overwritten, and an update drops a client-supplied `created-*` value.

## Operation ids

A client that loses the response to a write cannot tell whether the write landed. An operation id
names the attempt, so the server can keep a record of it. A table opts in with `operation-id`,
and the model names the table the records live in with `operation-id-store`:

```
":root { operation-id-store: public.operation_ids }"
"public.operation_ids { visibility: hidden }"
"public.invoices { operation-id: optional }"
```

The host creates the store table. It must be `visibility: hidden`, because its rows hold every
tenant's write results, and it needs these columns and a primary key or unique index over
exactly `(tenant, caller, operation_id, field_name)`. The model refuses to load without that key,
because it is what makes two concurrent writes under one id commit once. For example:

```sql
CREATE TABLE operation_ids (
    tenant       TEXT        NOT NULL,
    caller       TEXT        NOT NULL,
    operation_id TEXT        NOT NULL,
    field_name   TEXT        NOT NULL,
    table_name   TEXT        NOT NULL,
    action       TEXT        NOT NULL,
    target_key   TEXT        NOT NULL,
    input_hash   TEXT        NOT NULL,
    result       TEXT        NULL,
    created_at   TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (tenant, caller, operation_id, field_name));
```

On MySQL the key must fit InnoDB's 3072-byte limit, which is 768 `utf8mb4` characters across
the four columns: for example `VARCHAR(200)` for `tenant`, `caller` and `operation_id`, and
`VARCHAR(128)` for `field_name`.

The id rides the `_operationId` argument, which only opted-in tables have, or the
`Idempotency-Key` header on a `/graphql` request:

```graphql
mutation {
  invoices(insert: { customer_id: 7, total: 120 }, _operationId: "7b0c1f0e-checkout-1")
}
```

An `insert`, `update`, `upsert` or `delete` that carries an id writes one store row on the
write's own transaction. The row holds the caller's tenant (empty when there is none) and user
id, the id, the field's response name (its alias, else its name), the table, the verb, the key the write addressed (`{}` for a key the database generates), a
SHA-256 of the write's arguments and the field's result. A write the database refuses leaves no
record. On an `optional` table a write without an id runs exactly as before.

### Batch and save

A `<table>_batch` field and a `save` take one id for the whole request:

```graphql
mutation {
  invoices_batch(actions: [
    { insert: { customer_id: 7, total: 120 } },
    { insert: { customer_id: 8, total: 80 } }
  ], _operationId: "7b0c1f0e-import-1")
}
```

The claim, every action (or every node of the saved tree) and the record share one transaction:
the batch commits with its record or rolls back with it, so a batch that fails leaves no record
and the id stays free. The record's verb is `batch` or `save`. A batch's target key is `{}`; a
save's is the root's key.

- **Bulk fast path**: a batch with an id takes the set-based fast path under the [same rules](/BifrostQL/reference/bulk-batch-performance/#with-an-operation-id) as one without.
- **Approval tables refused**: a `save` whose tree reaches a table that requires `approval` is refused with `OPERATION_ID_UNSUPPORTED` and writes nothing, because a pending change cannot outlive a write whose record must commit with it.
- **Per-item replay policy**: a retry of a batch or save passes the policy for every action or node it recorded.

### Required mode

A table that sets `operation-id: required` refuses every write that carries no id with
`OPERATION_ID_REQUIRED`, and writes nothing. The check runs on every write path. Only a
GraphQL `insert`, `insertWithFiles`, `update`, `upsert`, `delete`, `_batch` or `save`, a `_fileUpload` with an
`uploadToken` (in the `Idempotency-Key` header only), or a recorded server
operation (below), can carry an id, so `sync`, `delta`, `updateWhere`, `_fileUpload` with the content inline, `_fileDelete`, an
unrecorded server operation, LLM chat plan writes and protocol adapter writes cannot write such
a table. A `save` with an id covers its whole tree, so the
tree's nested writes to a required table are recorded with it. That needs a root table that opts
in: a `save` rooted on a table without `operation-id` takes no id, so its nested writes to a
required table are refused. Model load refuses
`required` beside `retain`, `ttl`, `deferrable`, an `encrypt` column, `chat-conversations` or
`chat-messages`, because those features' engines write the table without an id. A hidden table
cannot set `operation-id` at all. Like every metadata key, the mode belongs to one endpoint's
model: another endpoint over the same database that does not declare it writes as usual.

To cover every table, opt them in with a wildcard rule and take out, with `none`, the tables
that cannot record: the hidden store, a table that requires `approval`, and a `required` table's
engine-written neighbours (`retain`, `ttl`, `deferrable`, `encrypt`, chat stores). Later rules
override earlier ones:

```
":root { operation-id-store: public.operation_ids }"
"public.* { operation-id: required }"
"public.operation_ids { visibility: hidden; operation-id: none }"
"public.expense_reports { operation-id: none }"
```

### Server operations

`:root { operation-id: ... }` sets the mode of every mutation server operation
(`IBifrostOperation`). It takes the same values as a table, and needs the store:

```
":root { operations: startTimer[writer]; operation-id: required; operation-id-store: public.operation_ids }"
```

An operation's id is the request's `Idempotency-Key` header; an operation has no `_operationId`
argument. A run with an id is recorded like a generated write: the claim, every write the
operation makes and the record share the operation's transaction. The record's table is
`operation:<name>`, its verb `operation`, its target key `{}`, and its hash covers every argument
the field carries. A retry with the same arguments answers the recorded result and runs nothing.
Other arguments answer `OPERATION_ID_REUSED`. A run that throws records nothing, so its retry
runs. Under `required` an operation without an id is refused with `OPERATION_ID_REQUIRED` before
it runs. The operation's grant check runs on every request, the retry included.

Every write a recorded run makes counts as carrying the id, so it reaches a `required` table.
The result is recorded as JSON: an object result replays as a map whose keys match the result
type's fields case-insensitively, a list as a list. A value JSON turns into text (a date, a
GUID) replays as that text, and the field's scalar parses it again.

### Retries and concurrent requests

A retry that carries the same id and the same request (table, verb, target key and arguments)
answers with the recorded result, generated key included. Nothing else runs: no SQL write, no
transformer and no hook, so a retry leaves no second row and no second audit line. The retry
still passes the table's policy for its verb (`policy-actions`, `policy-write-deny`,
`writable-values`), so a caller who has lost the grant gets the same `ACCESS_DENIED` a fresh
write would. An `upsert` retry must pass both the create and the update check, because the record
does not say which branch ran. Row scope, the tenant filter and host security transformers are not
checked again. A record answers only its owner (tenant and user id), so it answers only the caller that
wrote it.

A write that changes no row, such as an `update` or `delete` whose target does not exist, is
recorded like any other. Its retry answers what the first attempt answered, even if the row
exists by then: the write does not run late. To apply it to the row that now exists, send a new
id.

Two requests that carry the same id at the same time commit one effect. The second waits for
the first to commit, then answers as a retry would: the recorded result for the same request,
`OPERATION_ID_REUSED` for a different one. If the first rolls back, the second claims the id and
writes, and any others answer from its record. On MySQL two requests waiting on a claim that rolls
back can deadlock; the one the database rolls back runs once more and answers from the record too.

### Caller identity and `Idempotency-Key` header

Each tenant and user has its own id space: two users may send the same id without colliding.
A write that carries an id from a caller without a user id is refused with
`OPERATION_ID_ANONYMOUS` and writes nothing. Such callers cannot be told apart, so a shared id
space would answer one of them with another's recorded result. The same caller's write without
an id runs as usual on an `optional` table; a `required` table cannot be written without a user
id.

The `Idempotency-Key` header applies to every opted-in mutation field in the request. Each field
is its own record, keyed by its response name (its alias, else its name), so a document with two
such fields records both under one id, and a retry of the document replays each. The response
name is part of the record's identity: a retry must keep the fields' aliases. A field whose
`_operationId` differs from the header is refused with `INVALID_VALUE`.

### Operation ids on other front doors

Every front door that can carry an id feeds it to the same record, so a retry replays and a
refusal reads the same wherever the write came from. A record is bound to its wire: an id first
used through GraphQL text and then through gRPC or MCP (or the reverse) answers
`OPERATION_ID_REUSED`, because the two describe the write differently. Binary and
`UseBifrostGraphQL` share GraphQL's records.

| Front door | Where the id goes |
|------|--------|
| `/graphql` and `UseBifrostGraphQL` mounts | `_operationId` argument or `Idempotency-Key` header |
| [Binary WebSocket](/BifrostQL/guides/binary-transport/#mutations) | Frame field `operation_id`; `@bifrostql/binary-client` maps `Idempotency-Key` onto it |
| [gRPC](/BifrostQL/guides/grpc/) | `idempotency-key` request metadata on `Insert`/`Update`/`Delete` |
| [MCP](/BifrostQL/guides/mcp-server/) | `operation_id` argument of `bifrost_insert`/`bifrost_update`/`bifrost_delete` |
| [RESP](/BifrostQL/guides/resp/) | None: the command grammar has no slot. A `required` table refuses RESP writes |
| [S3](/BifrostQL/guides/s3/) | None: the S3 API has no such header. A `PUT` updates the file column of a row its key already names, so a retry stores the same object again rather than adding a row. A `required` table refuses S3 writes |
| pgwire, OData, LDAP | Read-only |
| Batch intents (`IMutationIntentExecutor.ExecuteBatchAsync`, RESP `MSET`) | None: use GraphQL `_batch` with `_operationId` |

### Operation id error reference

| Case | Answer |
|------|--------|
| Argument and header both present with different values | `INVALID_VALUE`, nothing written |
| A blank id, or one longer than 200 characters | `INVALID_VALUE`, nothing written |
| `Idempotency-Key` sent more than once | HTTP 400 |
| A known id with a different table, verb, target key or arguments | `OPERATION_ID_REUSED`, nothing written or replayed |
| A retry of a write that changed no row | The recorded answer, nothing written |
| An id on `sync`, `delta` or `updateWhere` | `OPERATION_ID_UNSUPPORTED`, nothing written |
| An id on a `save` whose tree reaches an `approval` table | `OPERATION_ID_UNSUPPORTED`, nothing written |
| No id on a write to an `operation-id: required` table | `OPERATION_ID_REQUIRED`, nothing written |
| An id from a caller without a user id | `OPERATION_ID_ANONYMOUS`, nothing written |
| The header on a table that does not opt in | Ignored |

A table that also sets `approval` cannot opt in, and the model fails to load. Model load also
checks that the store exists, is hidden and carries every column.

### Retention

The store keeps every record until something removes it, so without retention it grows without
bound. To bound it, give the store a [`ttl`](/BifrostQL/guides/retention/) anchored on
`created_at`, which must then be a timestamp column:

```
"public.operation_ids { visibility: hidden; ttl: 30d after created_at }"
```

The retention purge deletes records older than the window. A retry of a purged id runs as a
fresh write, so pick a window longer than any client keeps retrying. Model load checks the store's
`ttl` like any other table's and refuses an invalid one.

## Optimistic concurrency

Optimistic concurrency prevents *lost updates* — two clients read the same row, both edit it, and the second write silently overwrites the first. Opt in per table with the `concurrency-token` metadata, naming a column that versions the row:

```
"dbo.orders { concurrency-token: row_version }"
```

With this configured, every `update` must carry the token value the row was read at. BifrostQL ANDs `row_version = <the value you sent>` into the UPDATE's WHERE clause and, on success, advances the token in the same statement. Omitting the token is rejected — you cannot update a token-guarded row without declaring which version you are editing.

A row can read `null` for its token, for example when the column was added after the row. In versions after NuGet `0.4.1326`, send that `null` back: the update runs only while the row still holds no token, and it sets the first one. On a column that cannot hold `null`, and on a SQL Server `rowversion`, sending `null` is rejected like a missing token.

```graphql
mutation {
  orders(update: {
    id: 42,
    status: "shipped",
    row_version: 7   # the value you last read
  })
}
```

If nobody else has written the row, the token still matches, the row updates, and `row_version` advances (to `8`, or to a fresh timestamp for a datetime token). If another writer got there first, the stored token has already moved, the guarded WHERE matches zero rows, and the write is rejected; the row keeps the other writer's value.

### Conflict error response

A stale-token write fails with a `BifrostExecutionError` whose `ErrorCode` is `CONFLICT`, returned to GraphQL clients in `errors[].extensions.code`. Detect this code and prompt the user to reload and retry:

> The concurrency token no longer matches — the row was modified or removed since it was read. Reload and retry.

The message carries no current column values.

### Supported token types

| Token type | On each write |
|------------|---------------|
| Numeric (`int`, `bigint`, `decimal`, …) | Incremented by 1 (checked arithmetic; an at-max token returns an overflow error instead of wrapping) |
| Datetime (`datetime`, `datetime2`, `datetimeoffset`, `timestamp`, `timestamptz`) | Restamped to the current UTC time |
| SQL Server `rowversion` (catalog type `timestamp`) | Advanced by the database; BifrostQL only guards |

A SQL Server `rowversion` column (bare `timestamp` in SQL Server is the same type) is binary, not a date: it reads as a base64 string, it is read-only (absent from insert inputs), and it appears in the update, `sync` and `save` inputs only when it is the table's `concurrency-token`. Send back the base64 value you read; BifrostQL compares it as binary in the WHERE and leaves the column out of the SET, because the database advances it on every write. On MySQL, PostgreSQL and SQLite, `timestamp` keeps its date-time meaning.

A datetime token is only as fine as its column: in one that keeps whole seconds, such as MySQL's `DATETIME`, two writes within one second carry the same token, and the second is not seen as a conflict. Use a column with a fraction (`DATETIME(6)`) or a numeric token.

PostgreSQL's `xmin` is not supported as a token; naming it fails model load.

### Upserts and batch writes on token tables

A batch containing any `upsert` action bypasses the set-based bulk fast path and runs row by row. Each upsert probes for the row by primary key inside the batch transaction: if the row exists, it delegates to the per-row update path, where `concurrency-token` is enforced and a stale token fails the batch with `CONFLICT` and rolls back; if the row does not exist, it delegates to insert. A batch of `update` actions on a token-guarded table enforces each action's token the same way, falling back to the per-row path whenever rows carry different token values.

### Tree syncs on token tables

A `sync` writes only the columns that differ from the stored row, and each existing row it changes, nested rows included, must carry its own token. A stale token answers `CONFLICT` and rolls the whole tree back; a changed row without a token is refused. A row whose token is current and whose other columns are unchanged is not written, so its token stays as it is.

## A save chosen as a deadlock victim

Two saves that each hold a row the other needs next are a deadlock, and the database ends one of
them. The whole victim rolls back: every row of its batch, save or operation. The caller gets
`SAVE_CONFLICT` with this message, never the database's own deadlock text:

> Another save conflicted with yours. Nothing was saved. Reload the document, review the changes and try again.

PostgreSQL `40P01`, SQL Server error 1205 and MySQL error 1213 all answer this way, listed in
`db-error-passthrough` or not. gRPC answers `ABORTED` and pgwire `40P01`, both with the same
sentence. A serialization failure (PostgreSQL `40001`) or a lock-wait timeout is not a deadlock and
keeps its own answer, and a stale `concurrency-token` still answers `CONFLICT`. A `sync` runs up to
three times in all before it answers.

BifrostQL does not order the locks a save takes: parent-first locking (locking a document before
its lines, so that two saves of one document queue instead of deadlocking) is not in this release.
Two saves of one document can still deadlock, and one of them is then refused as above.

## A dead pooled connection

A connection pool hands out an idle connection without knowing whether the database ended it
meanwhile (a restart, a failover, a killed session). Before a write's own work starts, BifrostQL
waits for the server's answer on the connection it drew. If the connection proves dead, the
transaction starts on a new one, and the caller sees nothing of it. This covers every mutation form
(`insert`, `update`, `delete`, `upsert`, `updateWhere`, `_batch`, `delta`, `save`, `sync`), server
operations and workflow transactions, with or without an operation id. It also covers the approval
mutations (`approve`, `reject`), the review and undo of
[deferred effects](/BifrostQL/guides/deferred-effects/), [inbound hooks](/BifrostQL/guides/inbound-hooks/), the lookup
of API tokens and connection secrets, password logins, the records of hosted uploads, and `OutboxRequeue`.

Only the start is repeated. A dead connection never makes your hooks, transformers or operation code
run twice. Two other rules can run a transformer again for the same row, so one that acts outside the
database must allow for it:

- **A large batch that leaves the set-based path** (`bulk-batch-threshold`) runs its transformers once
  to plan and again for each row it then writes one by one. This happens when the rows can't be
  staged, when two keys are spellings of one row, or when the database refuses a row.
- **A `sync` chosen as a [deadlock victim](#a-save-chosen-as-a-deadlock-victim)** runs its transformers
  and hooks again on each of its up to three runs.

The write is not started again, and answers `DATABASE_ERROR` or the error's own code, when:

- **The connection breaks later:** while the write runs, or during its commit. After a broken commit
  the write may or may not be stored; an [operation id](/BifrostQL/guides/mutations/#operation-ids) makes it
  safe to send again.
- **The server answers with an error**, such as a constraint violation or a serialization failure.
- **The start times out**, or the caller cancels.
- **No connection can be opened**, because the database is down now.
- **The new connection is dead too.**
- **The driver does not say that the connection is dead.** See
  [how each database's driver shows it](/BifrostQL/reference/dialects/#dead-pooled-connections).

## Constraint violations

A write the database refuses for a constraint answers with a code per kind of constraint and the
constraint's name in `extensions.constraint`, so a client can tell which rule the write broke:

| SQLSTATE | Constraint | `extensions.code` | Message |
|----------|------------|-------------------|---------|
| `23505` | unique or primary key | `CONFLICT` | A record with this *fields* already exists. |
| `23P01` | exclusion (`EXCLUDE`) | `EXCLUSION_VIOLATION` | The change conflicts with an existing record. |
| `23503` | foreign key | `FOREIGN_KEY_VIOLATION` | A write naming a missing row: *Columns* must match an existing *Parent* record. A delete of a row still referenced: This *Parent* record is still referenced by *Child* (*Columns*). Delete or reassign those *Child* first. Tables and columns read as the editor labels them (`order_lines` reads "Order Lines", a column's `label` metadata wins). When the driver does not say which side (a PostgreSQL server whose messages are not English): This change breaks the link between *Child* and *Parent*: *Columns* on *Child* must match an existing *Parent* record. |
| `23514` | `CHECK` | `CHECK_VIOLATION` | The change does not satisfy a rule the database checks. |

```json
{ "message": "The change conflicts with an existing record.",
  "extensions": { "code": "EXCLUSION_VIOLATION", "constraint": "bookings_no_overlap" } }
```

A unique or foreign-key refusal that no `constraint-messages` entry words names its fields, and
carries their GraphQL names in `extensions.columns` so a form can show it under them
(`@bifrostql/react`'s `fieldErrors`): a unique key names its columns as the editor labels them ("A record with this Email
already exists.", "A record with this Region and Code already exists."), a foreign key its two
tables and the child's key columns. BifrostQL finds the key in the model by the constraint or index
name the database reports (SQLite reports the columns instead). The names appear only when the
caller may read that table and those columns; otherwise, or when the key is not in the model, the
answer is the generic sentence ("A conflicting record already exists.", "The change refers to a
record that does not exist, or removes one that is still referenced."). SQLite does not name a
foreign key, so its foreign-key refusals stay generic.

Name constraints for the rule they hold: the name is the one schema detail that reaches the client.
The statement and the refused values never do.

The SQLSTATE column is PostgreSQL's. SQL Server and SQLite give no SQLSTATE, and MySQL gives
`23000` for every integrity violation, so on those dialects each kind is recognized by the driver's
own error code. A unique violation is `CONFLICT`, with `extensions.constraint` naming the
constraint (SQL Server error 2627) or unique index (2601, MySQL 1062; MySQL calls a primary key
`PRIMARY`). SQLite names the columns, not a constraint, so its `CONFLICT` has no `constraint`. An exclusion constraint
exists only on PostgreSQL. Any other integrity violation (a `NOT NULL`) is `DATABASE_ERROR` on
every dialect.

A foreign key is `FOREIGN_KEY_VIOLATION` on every dialect, either way it refuses (a row naming a
parent that does not exist, or a delete of a row still referenced):

| Dialect | Recognized by | `extensions.constraint` |
|---------|---------------|-------------------------|
| PostgreSQL | SQLSTATE `23503` | the constraint's name |
| MySQL | error 1451 or 1452 (1217 or 1216 on old servers) | the constraint's name |
| SQL Server | error 547 with the engine's `FOREIGN KEY constraint "…"` or `REFERENCE constraint "…"` wording (`FOREIGN KEY SAME TABLE` / `SAME TABLE REFERENCE` for a key to its own table) | the constraint's name |
| SQLite | extended code 787 (`SQLITE_CONSTRAINT_FOREIGNKEY`) | absent: SQLite names no constraint |

A `CHECK` is `CHECK_VIOLATION` with `extensions.constraint` on every dialect, recognized by each
driver's code:

| Dialect | Recognized by | `extensions.constraint` |
|---------|---------------|-------------------------|
| PostgreSQL | SQLSTATE `23514` | the constraint's name |
| MySQL | error 3819 | the constraint's name |
| MariaDB | error 4025 | the constraint's name (a column-level check is named after its column) |
| SQL Server | error 547 with the engine's `CHECK constraint "…"` wording (547 also covers a foreign key) | the constraint's name |
| SQLite | extended code 275 (`SQLITE_CONSTRAINT_CHECK`) | the constraint's name, or its expression when the check is unnamed |

SQL Server reports a check and a foreign key under the same error 547, so its English message
wording tells them apart. On a server whose messages are in another language, both stay
`DATABASE_ERROR`.

A unique violation is recognized by the driver's own error code, never its message: MySQL error
1062, SQL Server error 2627 or 2601, SQLite extended code 2067 or 1555, PostgreSQL `23505`. Drivers
quote the refused value in other errors, so a value that happens to read "duplicate key" never
turns an invalid-value or truncation error into `CONFLICT`.

### Wording a constraint refusal

The generic sentences above can't say "This client still has projects", and a form can't tell
which field to show them under. List the constraint on a table with `constraint-messages`:

```
public.clients { constraint-messages: projects_client_fk = This client still has projects. Archive it instead. | clients_email_unique[email] = Another client already uses this email. }
```

Entries are separated by `|`, each `constraint_name[column, ...] = Sentence.`:

- The constraint name is the database's name for it, matched without regard to case.
- The bracket is optional. It names database columns of the table carrying the key, and the
  error lists their GraphQL field names in `extensions.columns`.
- The sentence is everything after the first `=`, trimmed. It cannot contain `|`. A sentence with
  `;` needs the whole value in backticks, like any metadata value.

`|` separates entries, as in `transitions`, because a sentence has commas. The bracket is the
`name[list]` form `operations` and `policy-actions` use.

A write refused by a listed unique, foreign-key, check or exclusion constraint answers with the
sentence. It keeps its `extensions.code` and `extensions.constraint`:

```json
{ "message": "Another client already uses this email.",
  "extensions": { "code": "CONFLICT", "constraint": "clients_email_unique", "columns": ["email"] } }
```

A sentence answers only for the table the refusal is about. Two tables can each have a constraint
of the same name (PostgreSQL names are unique per table, SQL Server names per schema), and a
refusal by the one nobody listed keeps the generic sentence, with no `extensions.columns`:

- Where the database names the table (PostgreSQL, and SQL Server for a check or a foreign key),
  the constraint must be listed on that table. A foreign key may also be listed on the other
  table of the key: `projects_client_fk`, which refuses deleting a client, can be worded on
  `clients`, and the sentence answers both a project naming a missing client and a client delete.
- Where it names none (MySQL, MariaDB, SQLite), a foreign key whose name the model knows on one
  key matches a sentence on either of its tables. When several keys share the name, the database
  did not say which one refused, so none of them is worded. A check is matched by name alone.

Each constraint name may be listed on one table only, because the database does not always say
which table a violation belongs to. Model load refuses an entry with no `=` or no sentence, an empty or
malformed bracket, a column the table does not have, and a constraint listed twice, on one table
or on two.

It works where the database names the constraint: every kind on PostgreSQL, a unique key, a
foreign key and a check on MySQL and SQL Server, and a check on SQLite (see the tables above).
SQLite reports only the columns of a unique violation, so there the name to list is that of the
unique index on those columns (`CREATE UNIQUE INDEX clients_email_unique ON clients (email)`).

### Giving a unique constraint its own code

Every unique violation answers `CONFLICT`. To let a client act on one of them ("this slot is
taken, pick another"), declare a code for the constraint on its table (from v0.4.56;
v0.4.55 and earlier do not know the key):

```
public.bookings { db-refusal-constraint: bookings_slot_unique -> slot_taken; constraint-messages: bookings_slot_unique[slot] = That slot is taken. }
```

```json
{ "message": "That slot is taken.",
  "extensions": { "code": "slot_taken", "constraint": "bookings_slot_unique", "columns": ["slot"] } }
```

- Entries are separated by `|`, each `constraint_name -> code`. The name is matched as
  `constraint-messages` matches it, on PostgreSQL, SQL Server, MySQL and SQLite.
- The sentence comes from `constraint-messages`. Without an entry there, the answer keeps the
  sentence BifrostQL writes ("A record with this Slot already exists.").
- A code is letters, digits and `_`, starts with a letter, and cannot be one of BifrostQL's own.
- The table's own entry answers. MySQL before 8.0.19 does not say which table refused the write,
  so there the code is used only when one table of the model has a unique index of that name.
- SQL Server gives the constraint's name only inside its message, which BifrostQL reads in
  English. A login with another language keeps `CONFLICT`.
- A unique constraint you do not list keeps `CONFLICT`. A client that treats `CONFLICT` as
  "already exists" must learn the new code before you declare it.

A registered `IDatabaseErrorMapper` that answers the violation wins over the sentence. The
sentence also wins over `db-error-passthrough` for these four kinds. It applies to every GraphQL
field, a `_batch` included (with `extensions.actionIndex`). Other front doors (gRPC, OData, MCP,
pgwire, RESP and the other adapters) keep their own refusal text: they never forward an error's
message, and they have no slot for the columns.

### Passing a trigger's message through

A trigger or a function that refuses a write with its own sentence ("This week is locked. Ask an
administrator to unlock it.") can show that sentence to the person. List the error's code at the
root of the model:

```
:root { db-error-passthrough: P0001 }
```

A write that fails with a listed code answers `extensions.code: VALIDATION_FAILED`, and the message
is the one the SQL wrote, word for word. On PostgreSQL, `RAISE ... USING CONSTRAINT` sets
`extensions.constraint`:

```sql
RAISE EXCEPTION 'This week is locked. Ask an administrator to unlock it.'
    USING CONSTRAINT = 'entries_week_unlocked';
```

```json
{ "message": "This week is locked. Ask an administrator to unlock it.",
  "extensions": { "code": "VALIDATION_FAILED", "constraint": "entries_week_unlocked" } }
```

The value is a comma-separated list. Each entry is matched against the error's SQLSTATE, or
against the dialect's error number when the dialect has one:

| Dialect | The SQL that raises | List | Message | `constraint` |
|---------|---------------------|------|---------|--------------|
| PostgreSQL | `RAISE EXCEPTION '…'` | `P0001` (or the `ERRCODE` you give) | the message text, without the SQLSTATE or `DETAIL` | from `USING CONSTRAINT` |
| MySQL | `SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '…'` | `45000` (or MySQL's error number `1644`) | `MESSAGE_TEXT` | none |
| SQL Server | `THROW 51000, '…', 1` | each `THROW` number you use, such as `51000`; `RAISERROR('…', 16, 1)` raises `50000` | the first error's message | none |
| SQLite | `RAISE(ABORT, '…')` in a trigger | `1811` (`SQLITE_CONSTRAINT_TRIGGER`) | the text, without the driver's `SQLite Error 19:` wrapper | none |

Codes are matched exactly. SQL Server has no range: list each `THROW` number your SQL raises. An
entry is letters and digits, at most 10 of them. Model load refuses any other entry, or a list
with no entry.

An error whose code is not listed keeps its sanitized answer, so the database's text reaches the
client only for the codes you name. List only codes your own SQL raises with a message written for
the person. An engine error's text (a listed `23514`, say) names tables and columns, and some
engine messages quote the refused value. The answer is logged at Debug through BifrostQL's
error sink, with the original error kept for the server log. A registered `IDatabaseErrorMapper`
answers a constraint violation first, so a listed code that a mapper answers gets the mapper's
answer.

The passthrough applies to every GraphQL field, over HTTP and over the binary WebSocket transport:
a generated write, a `_batch`, `save`/`sync`, a server operation, and a read whose SQL raises a
listed code. Other front doors (gRPC, pgwire, RESP, the MCP and protocol adapters) keep the
sanitized answer, because they never forward a database message.

### Answering a trigger's refusal with a code

`db-error-passthrough` answers `VALIDATION_FAILED` for everything its codes cover, and passes on
every message raised with them. To give a trigger's refusal its own code, start the message with
a prefix and declare the prefix at the root of the model (from v0.4.56; v0.4.55 and
earlier do not know the key):

```
:root { db-refusal: 23514 prefix booking_refused: | P0001 prefix Locked: -> week_locked }
```

```sql
RAISE EXCEPTION 'booking_refused: The studio is closed that day.' USING ERRCODE = '23514';
```

```json
{ "message": "The studio is closed that day.",
  "extensions": { "code": "booking_refused" } }
```

- Entries are separated by `|`, each `<database error code> prefix <text> [-> code]`. The database
  error code is the one `db-error-passthrough` takes: a SQLSTATE, or the dialect's error number
  (SQL Server's `THROW 51000, 'booking_refused: …', 1` is `51000`; `RAISERROR` with a string is
  `50000`).
- The message must start with the text, in the same case. The client gets what follows it. A
  message with nothing after the prefix is not matched.
- Without `-> code` the code is the prefix less its trailing colon. A code is letters, digits and
  `_`, starts with a letter, and cannot be one of BifrostQL's own.
- An error no entry matches is answered as before: `DATABASE_ERROR` with the fixed sentence, or
  what `constraint-messages` and `db-error-passthrough` say. PostgreSQL's `DETAIL` and `HINT` are
  never sent.
- The database's own deadlock errors (`40P01`, `1205`, `1213`) are refused at model load: they
  always answer `SAVE_CONFLICT`.
- When several prefixes match, the longest answers. The entry wins over `constraint-messages` and
  `db-error-passthrough`, and a registered `IDatabaseErrorMapper` wins over the entry.

Put no value a caller may not see in the message: BifrostQL sends the text as your SQL wrote it.
Like the passthrough, this applies to every GraphQL field, a `_batch` included (with
`extensions.actionIndex`), and other front doors keep the sanitized answer.

### Answering a violation with your own code

A host can answer a constraint violation itself, so it doesn't have to read first to repeat the
constraint as a check (that read races and costs a statement). Register an `IDatabaseErrorMapper`:

```csharp
builder.Services.AddBifrostDatabaseErrorMapper<ProjectErrors>();

sealed class ProjectErrors : IDatabaseErrorMapper
{
    public BifrostExecutionError? Map(DatabaseConstraintViolation violation)
        => violation is { Kind: DatabaseConstraintKind.Unique, ConstraintName: "projects_name_unique" }
            ? new BifrostExecutionError("name: a project with this name already exists.") { ErrorCode = "validation_failed" }
            : null;
}
```

The mapper gets the kind (`Unique`, `ForeignKey`, `Check`, `Exclusion`), the constraint's name
and the table's schema and name. PostgreSQL reports both names for every kind. Other dialects
report a unique violation with no names, and a check with the constraint's name but no table. The
error it returns replaces BifrostQL's answer, and its message and code reach the client verbatim.
Return null to keep BifrostQL's answer, including `CHECK_VIOLATION` for an unmapped check. Mappers
are asked in registration order, and the first non-null answer wins.

The mapping applies to every GraphQL mutation field: a generated write, a `_batch`, `save`/`sync`
and a server operation. A violation inside an operation still rolls the operation back. Inside
the operation's own code, the error from `InsertAsync` and the other write methods is still
BifrostQL's; the mapper answers when that error leaves the field. Other front doors (gRPC,
pgwire, RESP, the MCP and protocol adapters) keep BifrostQL's answer.

## Statement timeouts

A statement the database ends at its own time limit covers PostgreSQL's `statement_timeout`
(SQLSTATE `57014`, including a statement that waited on a row lock until then) and a driver's
command timeout (Npgsql and MySqlConnector raise a `TimeoutException`, SQL Server a Win32
`WAIT_TIMEOUT`). The statement's transaction rolls back. It doesn't matter whether BifrostQL, a
transformer or a hook issued the statement on the write's connection.

By default the GraphQL HTTP endpoint answers it like any other database condition: HTTP 200 with a
GraphQL error whose `extensions.code` is `STATEMENT_TIMEOUT` and whose message is a sentence a client
can show ("This took too long, so the database stopped it. Nothing it was changing was saved; try
again."). The caller may retry it.

To answer timeouts yourself (a 503, say), set `BifrostHttpOptions.ThrowStatementTimeoutToHost`. The
GraphQL HTTP middleware then throws `BifrostStatementTimeoutException` before it writes anything, and
a middleware ahead of BifrostQL answers it. A host that sets the option and does not catch the
exception answers an empty HTTP 500.

```csharp
builder.Services.Configure<BifrostHttpOptions>(o => o.ThrowStatementTimeoutToHost = true);

app.Use(async (context, next) =>
{
    try { await next(context); }
    catch (BifrostStatementTimeoutException)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.WriteAsJsonAsync(new { error = "request_timeout" });
    }
});
```

With the option set, any timed-out field throws, so a sibling mutation field that already
committed is reported by the host, not by a GraphQL body. A request cancelled by its own token is
the client leaving: it writes nothing and never raises the exception. Every other front door
answers the timeout with `extensions.code` `STATEMENT_TIMEOUT` and the same message. MySQL's server-side `max_execution_time` (error 3024) shares
SQLSTATE `HY000` with unrelated errors, so it stays `DATABASE_ERROR`. A timeout while the schema
loads, on a server's first request, still answers "Database connection failed."

## Error codes

Common `errors[].extensions.code` values returned by mutations (see the full generated list in [GraphQL API Contract](/BifrostQL/reference/graphql-api/#error-codes)):

| `extensions.code` | When it occurs |
|-------------------|----------------|
| `NO_UPDATE_COLUMNS` | An update supplied nothing the caller may set: only key columns, or only columns the server owns |
| `PARTIAL_PRIMARY_KEY` | A write supplied only part of a composite primary key |
| `CONFLICT` | Unique/primary-key violation, stale `concurrency-token`, or concurrent state-machine change |
| `SAVE_CONFLICT` | The database chose the write as a deadlock victim; nothing of it was saved and it may be retried ([details](#a-save-chosen-as-a-deadlock-victim)) |
| `EXCLUSION_VIOLATION` | PostgreSQL exclusion constraint violation (`23P01`) |
| `FOREIGN_KEY_VIOLATION` | Foreign-key constraint violation, on every dialect (`23503` on PostgreSQL) |
| `CHECK_VIOLATION` | `CHECK` constraint violation, with the constraint's name, on every dialect |
| `VALIDATION_FAILED` | A database error whose code is listed in `db-error-passthrough`, with the database's message |
| `ACCESS_DENIED` | Refused by policy, tenant check, or read-only internal table guard |
| `INVALID_VALUE` | Value cannot be converted to its column type, or invalid `_operationId` / header mismatch |
| `PENDING_APPROVAL` | Write diverted to the approval queue on an approval-gated table |
| `OPERATION_ID_*` | `OPERATION_ID_REQUIRED`, `OPERATION_ID_REUSED`, `OPERATION_ID_UNSUPPORTED`, `OPERATION_ID_ANONYMOUS` |
| `PERMISSION_DENIED` | The database login the connection uses lacks the privilege, such as a read-only login writing |
| `DATABASE_ERROR` | Any other database error |
| `STATEMENT_TIMEOUT` | Statement cancelled at database time limit (non-HTTP-GraphQL front doors) |

## See also

- [Bulk Batch Performance](/BifrostQL/reference/bulk-batch-performance/) — when the set-based batch fast path runs and how to tune it.
- [Mutation Hooks: Timing, Applicability, and Soft-Delete](/BifrostQL/guides/mutation-hooks/) — before-commit, in-transaction, and post-commit write hooks.
- [Module System](/BifrostQL/guides/modules/) — tenant isolation, soft delete, and audit columns.
- [Authorization Policies](/BifrostQL/guides/authorization/) — table, row, and column write policies.
- [State Machines](/BifrostQL/guides/state-machines/) — metadata-defined lifecycle transitions on writes.
- [Server Operations](/BifrostQL/guides/server-operations/) — custom application-defined mutations sharing one transaction.
- [Data Retention & Right-to-Erasure](/BifrostQL/guides/retention/) — `ttl` and `retain` policies for purging records such as `operation_ids`.
