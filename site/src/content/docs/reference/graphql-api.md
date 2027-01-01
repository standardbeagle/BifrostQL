---
title: BifrostQL GraphQL API Contract & Error Codes
description: "Client contract for BifrostQL GraphQL APIs: HTTP endpoint, generated queries and mutations, filter operators, paging limits, and extensions.code errors."
---

Write your GraphQL client against the contract on this page. BifrostQL builds its GraphQL schema from
your database and its [metadata](/BifrostQL/reference/metadata-keys/). The exact types depend on
your tables. The rules that produce them are the same for every database. Every code block and table between the
generated markers on this page is printed from the schema generator running over a sample database,
and a test fails when the page and the code disagree.

:::tip[Print your own schema]
Print the SDL your host serves with `bifrost schema --config bifrostql.json` (CLI:
`dotnet tool install -g BifrostQL.Tool`), or run standard GraphQL introspection against the
endpoint. Use this page for the rules and naming, and your printed schema for your tables.
:::

## Endpoint

- **Path.** One GraphQL endpoint per database, at `/graphql` unless the host sets `BifrostQL:Path`
  (multi-database hosts mount one per endpoint).
- **HTTP transport.** `POST` only, with `Content-Type: application/json` and a single JSON body
  `{ "query": "...", "variables": { ... }, "operationName": "..." }` (an `extensions` member is
  accepted but ignored). GET queries, request-array batching, and persisted queries are not handled by the
  GraphQL middleware.
- **Authentication and headers.** Authentication is enabled by default unless the host sets
  `BifrostQL:DisableAuth` to `true`. Clients authenticate with `Authorization: Bearer <token>` or a
  session cookie (see [Authentication](/BifrostQL/guides/authentication/)). Mutations against
  `operation-id` tables also accept a single `Idempotency-Key` header.
- **HTTP status codes.**
  - `200`: executed GraphQL operations, carrying `data` and/or `errors[]`. BifrostQL errors and
    GraphQL.NET validation or coercion errors carry `extensions.code` (see
    [Error codes](#error-codes)); an unexpected server fault returns
    `"An unexpected server error occurred."` with no `extensions.code`.
  - `400`: malformed or null JSON request body, or more than one `Idempotency-Key` header, returned
    as `{"errors":[{"message":"..."}]}` with no `extensions.code`.
  - `401`: unauthenticated API request (carrying `Authorization: Bearer` or an `Accept` header
    without `text/html`) when authentication is enabled. Browser requests accepting `text/html` are
    redirected to the OIDC login challenge.
  - `403`: authenticated caller whose identity cannot be projected (such as an unmapped OIDC issuer
    or missing subject claim), returned without `extensions.code`.
  - `503` with `Retry-After`: the caller's identity could not be checked because a server
    dependency failed (the database a `user-context-function` or grant resolver reads is
    unreachable, its pool is exhausted, a pooled connection was killed). Nothing was decided about
    the caller, so a client retries rather than signing the user out.
  - Statement timeout: `200` with `extensions.code` `STATEMENT_TIMEOUT`. With
    `BifrostHttpOptions.ThrowStatementTimeoutToHost` set, `BifrostHttpMiddleware` instead throws
    `BifrostStatementTimeoutException` to the ASP.NET Core pipeline before writing a response body
    so host middleware can answer it (for example HTTP 503).
- **Root types.** The query root type is `database` and the mutation root type is `databaseInput`.
  There is no subscription type.
- **Schema-description root fields.** `_dbSchema` (tables and columns as the caller may see them,
  see [_dbSchema Reference](/BifrostQL/reference/db-schema/)), `_grants` (the caller's own grants),
  `_policyGrants` (every grant name referenced by the model's policy metadata or listed in
  `policy-extra-grants`, regardless of who holds them), `_maxQueryRows` (the row ceiling), and
  `_canCreate(table: String!, values: JSON): Boolean!` (whether the caller's insert of those
  values would pass policy, see [Ask before a create](/BifrostQL/guides/authorization/#ask-before-a-create)).

The examples below come from this sample database and metadata:

<!-- generated:begin sample-ddl -->
```sql
CREATE TABLE customers (
    id INTEGER PRIMARY KEY,
    name TEXT NOT NULL,
    email TEXT,
    created_at TEXT NOT NULL
);
CREATE TABLE orders (
    id INTEGER PRIMARY KEY,
    customer_id INTEGER NOT NULL REFERENCES customers(id),
    status TEXT NOT NULL,
    total REAL NOT NULL,
    notes TEXT,
    deleted_at TEXT
);
```

```json
"Metadata": [
  "main.orders { soft-delete: deleted_at }"
]
```
<!-- generated:end sample-ddl -->

## Fields for one table

Every table gets a list query, an aggregate query, a pivot query, one mutation field and a batch
mutation field. Tables with [change history](/BifrostQL/concepts/temporal-history/) also get
`<table>History`. These are the root fields generated for `orders`:

<!-- generated:begin sample-orders-fields -->
```graphql
type database {
  orders(limit: Int, offset: Int, sort: [ordersSortEnum!], filter: TableFilterordersInput, _primaryKey: [String], _includeDeleted: Boolean, _onlyDeleted: Boolean): orders_paged
  ordersAggregate(limit: Int, offset: Int, filter: TableFilterordersInput, groupBy: [ordersEnum!], orderBy: [orders_aggregateOrder!]): [orders_aggregate!]!
  ordersPivot(rowKeys: [ordersEnum!]!, pivotColumn: ordersEnum!, valueColumn: ordersEnum!, aggregate: PivotAggregate! = count, filter: TableFilterordersInput): JSON!
}

type databaseInput {
  orders(insert: Insert_orders, update: Update_orders, upsert: Upsert_orders, delete: Delete_orders, sync: orders_sync_insert, save: orders_save, delta: orders_delta, _primaryKey: [String]): Int
  orders_batch(actions: [batch_orders!]!): Int
}
```
<!-- generated:end sample-orders-fields -->

### Reading

- **Paging.** The list field returns `<table>_paged { data total offset limit }`. `total` counts
  every row the filter matches, not just the page. Page with `limit` and `offset`; see
  [Limits](#limits) for what an omitted or oversized `limit` does.
- **Sorting.** `sort` takes a list of `<table>SortEnum` values, `<column>_asc` or
  `<column>_desc`, applied in order.
- **Fetching by key.** `_primaryKey` takes the key values as strings, in key-column order:
  `orders(_primaryKey: ["42"])`. There is no separate by-id field.
- **Relationships.** A row has one field per foreign key it holds, named after the referenced table
  (`orders.customers`), and one paged collection per foreign key that references it
  (`customers.orders`, which takes `filter`, `limit`, `offset` and `sort`). Name-based matching and
  `many-to-many` and `polymorphic-*` metadata add more. BifrostQL runs one SQL query per table in the selection, not one per row.
- **Filtering.** `filter` takes `TableFilter<table>Input`: one entry per column using the
  [operators below](#filter-operators), `and` / `or` lists that nest, and one entry per
  single-row relationship (`filter: { customers: { name: { _eq: "Acme" } } }`). Collection
  relationships are not filterable from the parent.
- **Module arguments.** Some metadata adds arguments. `soft-delete` adds `_includeDeleted` and
  `_onlyDeleted` (shown in the `orders` field signature under
  [Fields for one table](#fields-for-one-table)); a table with `search` metadata gets a table-level
  `_search` filter.
- **Aggregates.** `<table>Aggregate` returns `[<table>_aggregate!]!` — one row per group with the
  selected `groupBy` columns, `_count: Int!`, and (when the table has numeric columns) `_sum`,
  `_avg`, `_min`, and `_max` objects (`<table>_aggregateFields`). `Decimal` and `BigInt` columns
  aggregate as `Decimal`; other numeric columns aggregate as `Float`.
- **Pivot.** `<table>Pivot` returns a `JSON!` object with
  `{ pivotColumn, rowKeys, columns, nullColumn, rows, truncated }`. Each entry in `rows` holds its `rowKeys`
  values plus a `cells` map keyed by each label in `columns` (`NULL` pivot values use `"_null_"`,
  and `nullColumn` names that label when a `NULL` value is in scope, else it is `null`).
  A pivot column with more than 100 distinct values is refused with an error, and `rows` obeys `max-query-rows` with `truncated: true`
  when more rows exist.

Example query against the sample database:

```graphql
query {
  orders(filter: { status: { _eq: "open" } }, sort: [id_desc], limit: 2, offset: 0) {
    data {
      id
      total
      customers {
        name
      }
    }
    total
    offset
    limit
  }
}
```

Response:

```json
{
  "data": {
    "orders": {
      "data": [
        { "id": 14, "total": 125.5, "customers": { "name": "Acme" } },
        { "id": 9, "total": 42.0, "customers": { "name": "Globex" } }
      ],
      "total": 7,
      "offset": 0,
      "limit": 2
    }
  }
}
```

### Writing

- **Forms.** The table's mutation field takes one write form per call: `insert`, `update`, `upsert`,
  `delete`, or the tree forms `sync`, `save` and `delta` (plus `updateWhere` on tables with
  `filtered-update: enabled`, and `insertWithFiles` on tables with a
  [file column](/BifrostQL/guides/file-storage/#create-a-row-with-its-file)). Model metadata `mutation-forms` can remove forms, and a removed form
  is absent from the schema.
- **Inputs.** `Insert_<table>` requires NOT NULL columns that have no database default; it makes
  server-populated (`populate`), `tenant-filter`, and grant-conditional columns (`write-requires` or
  role-qualified `policy-write-deny`) optional, and omits identity, computed, hidden, `blind-index`,
  and unconditionally `policy-write-deny` columns. A write naming an omitted identity, computed or
  unconditionally `policy-write-deny` column the caller may read is refused with `COLUMN_READ_ONLY`
  (`Column '<column>' on '<table>' is read-only.`); any other name the input type lacks, hidden
  and `blind-index` columns included, gets GraphQL's unknown-field error. The same holds in the
  `save` and `sync` inputs (which also omit computed and unconditionally write-denied columns) and
  in `updateWhere`'s `set` (which also omits keys and identity columns). `Update_<table>` and `Delete_<table>` require the
  key (a `concurrency-token` such as SQL Server `rowversion` stays on `Update_<table>` even when
  computed). See `Insert_orders` and `Update_orders` in the
  [sample schema](/BifrostQL/reference/graphql-sample-schema/).
- **Primary key argument.** `_primaryKey` supplies key values positionally as strings in
  declared key-column order. On `update` and `delete` the key columns are required in the input
  object too; when the two name different rows, the write is refused with `INVALID_VALUE`. On
  `upsert`, `_primaryKey` overrides the input object's key columns for the existence check, the update and the insert, so
  when no row matches, the new row is created under the `_primaryKey` values. `insert`, `save`, `sync`, `delta`
  and `updateWhere` ignore `_primaryKey`.
- **Return values.** The table mutation field's scalar follows a single-column key (`Int`, `BigInt`,
  `Decimal`, `Float`, or `String`; `Int` for a composite key or no key). Read the row back with a
  query if you need more than the scalar result.

| Form | Returns | Zero-row or empty result |
|---|---|---|
| `insert` | Generated identity key, or the client-supplied key on a single non-identity key | `null` if no key is produced |
| `insertWithFiles` | As `insert` | An error if the database drops the row |
| `update` | Primary key on a single-column-key table; affected-row count (`0` or `1`) on a composite-key table | `0` when missing or scoped away (`NO_UPDATE_COLUMNS` error if no non-key column is sent) |
| `upsert` | Follows `insert` or `update` depending on whether the row existed | `0` when input is empty, the existing row is outside caller scope, or a key-only input matches an existing row |
| `delete` | Affected-row count | `0` |
| `delta` | Total affected-row count across `inserted`, `updated`, and `deleted` | `0` for an empty delta |
| `save` | Root primary key (generated on insert; submitted single-column key on update or delete) | `null` for an empty input or a composite-key non-insert |
| `sync` | Root primary key (generated on insert; submitted single-column key on update) | `null` for an empty input or a composite-key non-insert |
| `updateWhere` | Affected-row count | `0` |
| `<table>_batch` | Total rows affected across all actions in one transaction | `0` for an empty `actions` list |

- **Batch.** `<table>_batch(actions: [...])` runs every action in one transaction and returns the
  total rows affected. Each action is a `batch_<table>` entry naming its verb: `insert`, `update`,
  `upsert`, or `delete`.
- **Operation ids.** Tables with `operation-id` metadata take an `_operationId` argument (or the
  `Idempotency-Key` header) so a retried write returns the first result instead of running twice.

Example insert mutation against the sample database:

```graphql
mutation {
  orders(insert: { customer_id: 1, status: "open", total: 89.5 })
}
```

Response:

```json
{
  "data": {
    "orders": 15
  }
}
```

Full guides: [Queries](/BifrostQL/guides/queries/), [Mutations](/BifrostQL/guides/mutations/),
[Aggregate Queries](/BifrostQL/guides/aggregate-queries/), [Pivot](/BifrostQL/concepts/pivot/).

## Scalars

In addition to standard GraphQL scalars (`Int`, `Float`, `String`, `Boolean`, `ID`), BifrostQL
registers six custom scalars (see their SDL declarations in
[Sample Generated Schema](/BifrostQL/reference/graphql-sample-schema/)):

| Scalar | Direction | Wire format |
|---|---|---|
| `BigInt` | input & output | Returned as a decimal string. Accepts a JSON number or decimal string (up to 1,024 characters) so values above `2^53` stay exact in JSON clients. |
| `Decimal` | input & output | Returned as a decimal string preserving scale (for example `"12.50"`). Accepts a JSON number or decimal string. |
| `DateTime` | input & output | ISO-8601 date-time string; also serializes parseable SQLite text timestamps. |
| `JSON` | input & output | Returned as parsed JSON (numbers outside 64-bit integer range keep exact text). Accepts JSON values in variables or valid JSON text strings. |
| `Upload` | input | Base64-encoded file bytes in JSON requests (used by `_fileUpload` when file storage metadata is present). |
| `AggregateNumber` | output | Returned by per-row `_agg`: JSON integer for `Count`; decimal string for `Sum`/`Avg`/`Min`/`Max` on `Decimal` or `BigInt` columns; JSON number on other numeric columns. |

## Generated names

Every name below is generated for each table, with `<table>` replaced by the table's GraphQL name.

<!-- generated:begin generated-names -->
| Name (for table `orders`) | Kind | Pattern |
|---|---|---|
| `orders` | object type | `<table>` |
| `orders_paged` | object type | `<table>_paged` |
| `orders_aggregate` | object type | `<table>_aggregate` |
| `orders_aggregateFields` | object type | `<table>_aggregateFields` |
| `orders_countDistinctFields` | object type | `<table>_countDistinctFields` |
| `orders_aggregateOrder` | input type | `<table>_aggregateOrder` |
| `TableFilterordersInput` | input type | `TableFilter<table>Input` |
| `FilterTypeordersEnumInput` | input type | `FilterType<table>EnumInput` |
| `orders_AggregateValue` | input type | `<table>_AggregateValue` |
| `ordersEnum` | enum | `<table>Enum` |
| `ordersSortEnum` | enum | `<table>SortEnum` |
| `orders` | query field | `<table>` |
| `ordersAggregate` | query field | `<table>Aggregate` |
| `ordersPivot` | query field | `<table>Pivot` |
| `orders` | mutation field | `<table>` |
| `orders_batch` | mutation field | `<table>_batch` |
| `Insert_orders` | input type | `Insert_<table>` |
| `Update_orders` | input type | `Update_<table>` |
| `Upsert_orders` | input type | `Upsert_<table>` |
| `Delete_orders` | input type | `Delete_<table>` |
| `batch_orders` | input type | `batch_<table>` |
| `orders_delta` | input type | `<table>_delta` |
| `orders_sync_insert` | input type | `<table>_sync_insert` |
| `orders_save` | input type | `<table>_save` |
<!-- generated:end generated-names -->

Tables with `enum`, `history`, or `filtered-update` [metadata](/BifrostQL/reference/metadata-keys/)
generate additional names:

| Metadata | Generated names | Kind |
|---|---|---|
| `enum` (lookup table) | `<table>Values`, `FilterType<table>ValuesInput` | enum, input type |
| `history` (table writer) | `<table>History` | query field (see [Change History](/BifrostQL/concepts/temporal-history/)); history target tables omit root query and mutation fields |
| `filtered-update: enabled` | `<table>_set`, `<table>_update_where` | input types, used by the `updateWhere` mutation argument (see [Mutations](/BifrostQL/guides/mutations/)) |

## Filter operators

Each column's filter input is `FilterType<Scalar>Input`. `T` is the column's own GraphQL type.

<!-- generated:begin filter-operators -->
| Operator | Value type | Available on | Matches |
|---|---|---|---|
| `_eq` | `T` | every scalar column | Equal to the value. |
| `_neq` | `T` | every scalar column | Not equal to the value. |
| `_gt` | `T` | every scalar column | Greater than. |
| `_gte` | `T` | every scalar column | Greater than or equal to. |
| `_lt` | `T` | every scalar column | Less than. |
| `_lte` | `T` | every scalar column | Less than or equal to. |
| `_in` | `[T!]` | every scalar column | Equal to any value in the list. |
| `_nin` | `[T!]` | every scalar column | Equal to none of the values in the list. |
| `_between` | `[T!]` | every scalar column | Between the two list values, inclusive (`[low, high]`). |
| `_nbetween` | `[T!]` | every scalar column | Outside the two list values. |
| `_contains` | `T` | `String` columns | Contains the text (the value is matched literally; `%` and `_` are escaped). |
| `_ncontains` | `T` | `String` columns | Does not contain the text. |
| `_starts_with` | `T` | `String` columns | Starts with the text. |
| `_nstarts_with` | `T` | `String` columns | Does not start with the text. |
| `_ends_with` | `T` | `String` columns | Ends with the text. |
| `_nends_with` | `T` | `String` columns | Does not end with the text. |
| `_icontains` | `T` | `String` columns | Contains the text, ignoring case (`ILIKE` on PostgreSQL, `LOWER(col) LIKE LOWER(pattern)` on the others; escaped like `_contains`). |
| `_istarts_with` | `T` | `String` columns | Starts with the text, ignoring case. |
| `_iends_with` | `T` | `String` columns | Ends with the text, ignoring case. |
| `_like` | `T` | `String` columns | SQL `LIKE` with the client's own `%` / `_` wildcards. |
| `_nlike` | `T` | `String` columns | SQL `NOT LIKE`. |
| `_null` | `Boolean` | every scalar column | `true`: the column is NULL. `false`: it is not. |
<!-- generated:end filter-operators -->

## Limits

An omitted `limit` returns 100 rows, or `max-query-rows` if that is lower.

<!-- generated:begin limits -->
| Limit | Default | How to change |
|---|---|---|
| Rows returned when `limit` is omitted | 100 | send `limit` (`limit: 0` returns no rows) |
| Row ceiling (`limit: -1` and any larger `limit` are clamped to it) | 10,000 | model metadata `max-query-rows`; read it at runtime from `_maxQueryRows` |
| Actions in one `<table>_batch`, `delta`, `save` or `sync` | 100 | table metadata `batch-max-size` |
| Selection nesting depth | 20 | host setting `BifrostQL:MaxQueryDepth` |
| Query complexity (field count) | off | host setting `BifrostQL:MaxQueryComplexity` |
| Operation id length (`_operationId` / `Idempotency-Key`) | 200 characters | fixed |
<!-- generated:end limits -->

## Error codes

Each BifrostQL error is a GraphQL error whose `message` is safe to show and whose `extensions.code`
is one of the values below, or `BIFROST_EXECUTION_ERROR` for a refusal that has no specific code
(for example a batch over its maximum size). On PostgreSQL, a unique, exclusion or foreign-key violation also carries the violated constraint's
name in `extensions.constraint`, and a `CHECK_VIOLATION` carries it on every dialect; a not-null violation does not. Database driver text
never reaches the client, except for an error whose code the model lists in `db-error-passthrough` (answered `VALIDATION_FAILED` with the
database's message, see [Constraint violations](/BifrostQL/guides/mutations/#passing-a-triggers-message-through)) or when the server
sets `BIFROST_EXPOSE_DB_ERRORS` for local debugging. Validation and coercion errors carry
GraphQL.NET's own codes. An unexpected server fault returns `"An unexpected server error occurred."`
with no `extensions.code`. A `STATEMENT_TIMEOUT` is returned with its code on every front door; on
the GraphQL HTTP endpoint a host that sets `BifrostHttpOptions.ThrowStatementTimeoutToHost` gets
`BifrostStatementTimeoutException` thrown to the ASP.NET Core pipeline instead, so its middleware
can answer it (for example HTTP 503). `LOCK_ROW_NOT_FOUND` and
`ROW_LOCK_UNSUPPORTED` are raised to host operation code that locks rows. An operation that does
not catch one returns it to the client with that `extensions.code`.

`extensions.codes` lists the error's own code, plus `BIFROST_EXECUTION_ERROR` when BifrostQL raised it, and never names a .NET exception type; a host can change that by registering its own `IErrorInfoProvider` before `AddBifrostQL`.

Example error response for a PostgreSQL foreign-key violation:

```json
{
  "data": { "orders": null },
  "errors": [
    {
      "message": "Customer ID must match an existing Customers record.",
      "path": ["orders"],
      "extensions": {
        "code": "FOREIGN_KEY_VIOLATION",
        "constraint": "orders_customer_id_fkey",
        "columns": ["customer_id"]
      }
    }
  ]
}
```

<!-- generated:begin error-codes -->
| `extensions.code` | Meaning |
|---|---|
| `ACCESS_DENIED` | A read rejected by an authorization transformer (tenant scoping, row/column policy). It distinguishes a fail-closed access denial — which callers such as the MCP search tool treat as "table not visible, skip" — from validation or database failures, which must propagate rather than be swallowed as "no match". |
| `CHECK_VIOLATION` | A `CHECK` constraint violation: PostgreSQL SQLSTATE `23514`, SQL Server error 547 on a `CHECK` constraint, MySQL error 3819, MariaDB error 4025 and SQLite's `SQLITE_CONSTRAINT_CHECK`. The message is fixed text and `extensions.constraint` names the constraint; the database's own message is not forwarded. |
| `COLUMN_READ_ONLY` | A GraphQL write that names a column no write may set: one an unconditional `policy-write-deny` denies to every caller, a computed column, or an identity column on insert. The message is `Column '<column>' on '<table>' is read-only.` and `extensions.columns` names the column. A column the caller may not read, or a name that does not exist, gets GraphQL's own unknown-field error instead. |
| `CONFLICT` | A unique or primary-key violation (PostgreSQL SQLSTATE `23505`), and for other conflicts with the stored rows. |
| `CONNECTION_FAILED` | Set by `BifrostExecutionError.ConnectionFailed`: the database could not be reached. |
| `CONTENT_TYPE_NOT_ALLOWED` | The upload's content type is not in the bucket's `mimetypes` or the column's `accept` list. |
| `CONTENT_TYPE_REQUIRED` | The bucket or column sets an allowed-type list and the upload named no content type. |
| `DATABASE_ERROR` | A database failure no narrower code describes. The message is fixed text unless `BIFROST_EXPOSE_DB_ERRORS` is set (local debugging only). |
| `ERASED` | The code of a row an undo passes over because the row was erased (a retention purge removed it for good): the undo store holds none of its values. |
| `EXCLUSION_VIOLATION` | An exclusion-constraint violation (PostgreSQL SQLSTATE `23P01`): the row conflicts with a stored one under the constraint's operators, such as two overlapping bookings of one room. |
| `FILE_REFERENCE_NOT_ALLOWED` | A write set a file column to a reference the caller chose, not the one its row already holds. |
| `FILE_STORAGE_FAILED` | The storage provider failed to store the file, so nothing was written. |
| `FILE_TOO_LARGE` | The file is larger than the bucket's or the column's `maxsize`. |
| `FILE_TRANSFER_UNAVAILABLE` | The column, its storage provider or this host cannot make the address that was asked for. |
| `FILE_UPLOAD_ANONYMOUS` | An upload target was asked for by a caller without a user id, whom a token could not be bound to. |
| `FILE_UPLOAD_INCOMPLETE` | The upload's file is not in storage yet, or is not the size that was declared. |
| `FILE_UPLOAD_LIMIT` | The caller holds as many unused upload targets as one caller may. |
| `FILE_UPLOAD_TOKEN_INVALID` | The upload token cannot be used in this write: unknown, used, expired, or made for another caller, tenant, table or column. One answer for all, so a token says nothing about itself. |
| `FILE_UPLOAD_TOKEN_REQUIRED` | A write carried the bytes of a file column that declares `upload`; they go to the address `_fileUploadTarget` answers, and the write names the upload's token. |
| `FOREIGN_KEY_VIOLATION` | A foreign-key violation: the row refers to one that does not exist, or the write removes one still referenced. PostgreSQL SQLSTATE `23503`, MySQL errors 1451 and 1452, SQL Server error 547 on a `FOREIGN KEY` or `REFERENCE` constraint, and SQLite extended code 787. |
| `INVALID_BATCH_ACTION` | A batch action named none of insert, update, delete and upsert, or more than one. The whole batch is refused before any action runs. |
| `INVALID_FILTER_OPERATOR` | A filter that names an operator outside this vocabulary; the dialect attaches it instead of guessing. Programmatic `QueryModel.TableFilter` callers (protocol adapters) classify on it as retry-with-different-input; a silent fallback to `=` would match the wrong rows. |
| `INVALID_STORAGE_KEY` | A file key is absolute or contains a `..` segment, so it would resolve outside the bucket. |
| `INVALID_VALUE` | A value the database could not read as its column's type: a malformed uuid, a bad date, a number out of range. The caller can fix it, so it is not a `DATABASE_ERROR`. It is the code GraphQL.NET already answers with when a variable fails to coerce, so a client handles one word for both. |
| `LOCK_ROW_NOT_FOUND` | `BifrostOperationContext.LockRowAsync` raises when no row has the key. |
| `NOT_FOUND` | An address that names nothing the caller can see: an unknown table or key, a malformed address, or a row scoped away by the read pipeline. The file-object seam raises it so a wire mapper can answer "not found" by condition rather than by exception type, and tell it apart from a fault that must answer 500. |
| `NO_UPDATE_COLUMNS` | An update that supplies no non-key column. |
| `OPERATION_FAILED` | A mutation operation fails with when its own code throws something other than a `BifrostExecutionError` or a database exception. The message is constant; the thrown exception is the inner exception, for the server log. |
| `OPERATION_ID_ANONYMOUS` | An operation id from a caller without a user id: refused before the claim, so nothing is written. Such callers cannot be told apart, so a shared id space would answer one with another's recorded result. |
| `OPERATION_ID_REQUIRED` | A write without an operation id to a table that declares `required`: refused before any transformer runs, so nothing is written. |
| `OPERATION_ID_REUSED` | An id the caller already recorded for a different write (another table, verb, target key or arguments): refused, never replayed and never run, so a client can tell a reused id from a key collision. |
| `OPERATION_ID_UNSUPPORTED` | An operation id on a mutation that cannot record one (a sync, delta or filtered update, or a save whose tree reaches a table that requires approval): refused rather than run without the record the caller asked for. |
| `PARTIAL_PRIMARY_KEY` | A write whose primary key is incomplete. |
| `PENDING_APPROVAL` | A write to a table that requires approval: the target table is unchanged and one pending change was recorded, which runs only when an approver approves it. Transport gates map it by this code. |
| `PERMISSION_DENIED` | A statement the database refused because the login the connection uses lacks the privilege: PostgreSQL SQLSTATE `42501`, SQL Server errors 229, 230 and 262, MySQL errors 1142, 1143 and 1044, and SQLite's `SQLITE_READONLY` and `SQLITE_AUTH`. A read-only login trying to write gets this instead of `DATABASE_ERROR`. The message is `Permission denied: the database login this connection uses is not allowed to do this.`; the database's own text, which names the object, is not forwarded. |
| `QUERY_ERROR` | Set by `BifrostExecutionError.QueryError`: the query failed validation. |
| `ROW_LOCK_UNSUPPORTED` | `BifrostOperationContext.LockRowAsync` raises on a dialect with no row locks. |
| `SAVE_CONFLICT` | A write the database chose as a deadlock victim (`BifrostExecutionError.IsDeadlockVictim`): it rolled back whole, nothing of it was saved, and the same write may be sent again once the caller has reloaded what it changes. The message is `Another save conflicted with yours. Nothing was saved. Reload the document, review the changes and try again.`; the database's own text, which names relations, is not forwarded. Every other refusal, a stale `concurrency-token` (`CONFLICT`) or a state transition, keeps its own code. |
| `SCHEMA_ERROR` | Set by `BifrostExecutionError.SchemaError`: the schema could not be loaded or read. |
| `SCHEMA_RELOADED` | The `BifrostExecutionError.ErrorCode` of the `The schema was reloaded while this request ran; send the request again.` refusal. Every front door answers it as retryable rather than as an internal error: OData 503 with `Retry-After`, pgwire SQLSTATE 40001, RESP `-TRYAGAIN`, LDAP busy, gRPC UNAVAILABLE, MCP `schema_reloaded`. |
| `STATEMENT_TIMEOUT` | A statement the database cancelled at its own time limit (`BifrostExecutionError.IsStatementTimeout`). Every front door answers with this code, which the caller may retry; the GraphQL HTTP mount throws it to the host as `Resolvers.BifrostStatementTimeoutException` instead only when the host opted in (`BifrostHttpOptions.ThrowStatementTimeoutToHost`). |
| `TOKEN_READ_ONLY` | A read-only caller (a read-only API token, or a user-context row with `read_only` true) sent a mutation, `_batch` or file upload; queries are answered. |
| `VALIDATION_FAILED` | A database error whose code the model lists in `:root { db-error-passthrough: … }`, such as a trigger's `RAISE EXCEPTION` (`P0001`): the message is the one the SQL wrote, verbatim, and `extensions.constraint` carries the name given with `RAISE ... USING CONSTRAINT` when there is one. |
<!-- generated:end error-codes -->

## Related

- [Sample Generated Schema](/BifrostQL/reference/graphql-sample-schema/) — complete printed SDL for the sample `customers` and `orders` database.
- [_dbSchema Reference](/BifrostQL/reference/db-schema/) — per-caller schema introspection and grant fields.
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/) — every metadata key accepted at model, table, and column scope.
- [Queries](/BifrostQL/guides/queries/) and [Joins](/BifrostQL/guides/joins/) — filtering, sorting, paging, `_agg`, and nested relationships.
- [Mutations](/BifrostQL/guides/mutations/) — single-row writes, `_batch`, `delta`, `save`, `sync`, `updateWhere`, operation ids, and optimistic concurrency.
- [Aggregate Queries](/BifrostQL/guides/aggregate-queries/) and [Pivot](/BifrostQL/concepts/pivot/) — server-side `GROUP BY` and cross-tab queries.
- [Authentication](/BifrostQL/guides/authentication/) and [Host Options Reference](/BifrostQL/reference/host-options/) — bearer/cookie auth setup and host configuration.
