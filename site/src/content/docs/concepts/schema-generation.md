---
title: "Automatic GraphQL Schema Generation from SQL Databases"
description: "How BifrostQL introspects SQL Server, Postgres, MySQL, and SQLite schemas to generate GraphQL types, paged queries, aggregates, pivots, and mutations."
---

BifrostQL introspects your database tables, views, columns, keys, and foreign keys to generate a GraphQL schema with no mapping files or code-generation step.

## How it works

The first time an endpoint path's schema is needed, BifrostQL:

1. Connects to your database using the configured provider
2. Reads tables, views, columns, primary keys, indexes, and foreign key relationships
3. Applies metadata rules to hide tables and columns, configure modules, and adjust behavior
4. Maps SQL types to GraphQL types using the dialect's type mapper
5. Generates paged query, aggregate, pivot, and optional history root fields, relationship fields, mutation and batch fields, and filter, sort, and input types
6. Caches the built schema per endpoint path in memory

When you add a table or column to the database, restart the host or call `BifrostSetupOptions.ResetSchema` so the next request rebuilds the schema with the new field and nullability.

## Type mapping

Each SQL dialect defines its own type mapper:

| SQL Type | SQL Server | PostgreSQL | MySQL | SQLite |
|----------|------------|------------|-------|--------|
| `int`, `integer`, `int4`, `serial`, `mediumint` | `Int` (`int`) | `Int` (`integer`, `int`, `int4`, `serial`) | `Int` (`int`, `integer`, `mediumint`) | `Int` (`integer`, `int`, `mediumint`) |
| `smallint`, `int2`, `smallserial` | `Short` (`smallint`) | `Short` (`smallint`, `int2`, `smallserial`) | `Short` (`smallint`) | `Short` (`smallint`) |
| `tinyint` | `Byte` | — | `Boolean` | `Byte` |
| `bigint`, `int8`, `bigserial` | `BigInt` (`bigint`) | `BigInt` (`bigint`, `int8`, `bigserial`) | `BigInt` (`bigint`) | `BigInt` (`bigint`) |
| `decimal`, `numeric` | `Decimal` | `Decimal` | `Decimal` | `Decimal` |
| `money`, `smallmoney` | `Decimal` | `String` (`money`) | — | — |
| `float`, `real`, `double` (`float4`, `float8`, `double precision`) | `Float` | `Float` | `Float` | `Float` |
| `bit`, `boolean`, `bool` | `Boolean` (`bit`) | `Boolean` (`boolean`, `bool`; `bit` → `String`) | `Boolean` (`bit`, `boolean`, `bool`, `tinyint`) | `Boolean` (`boolean`, `bit`) |
| `date` | `String` | `String` | `String` | `String` |
| `datetime`, `datetime2`, `smalldatetime` | `DateTime` | — | `DateTime` (`datetime`) | `DateTime` (`datetime`) |
| `timestamp`, `timestamptz`, `rowversion` | `String` (`timestamp` / `rowversion`) | `String` (all temporal types) | `DateTime` (`timestamp`) | `DateTime` (`timestamp`) |
| `datetimeoffset` | `DateTimeOffset` | — | — | — |
| `json`, `jsonb` | `JSON` (`json`) | `JSON` (`json`, `jsonb`) | `JSON` (`json`) | `JSON` (`json`) |
| `uniqueidentifier`, `uuid` | `String` | `String` | `String` | `String` |
| `varchar`, `nvarchar`, `text`, `char` | `String` | `String` | `String` | `String` |
| `binary`, `varbinary`, `bytea`, `blob` | `String` | `String` | `String` | `String` |

`BigInt` and `Decimal` are returned as decimal strings (preserving scale for `Decimal`) and accept either a JSON number or a decimal string on input. In mutation inputs, `datetime`, `datetime2`, and `datetimeoffset` on SQL Server, and `datetime` and `timestamp` on MySQL and SQLite, map to `String`; PostgreSQL maps all temporal types to `String` on both reads and writes. All other unmapped database types default to `String`.

Columns that are `NOT NULL` in the database produce non-nullable (`!`) GraphQL output fields, unless column-level read masking (`read-requires`, or `policy-read-deny` with `deny-mode: null`) can replace the value with `null`. Database-computed and generated columns appear on output types and filters, and are excluded from mutation inputs (except a table's `concurrency-token` column, such as a SQL Server `rowversion`, which stays on `Update_<table>`).

## Generated query fields

For a table named `orders`, BifrostQL generates:

```graphql
type database {
  orders(
    limit: Int
    offset: Int
    sort: [ordersSortEnum!]
    filter: TableFilterordersInput
    _primaryKey: [String]
  ): orders_paged
}

type orders_paged {
  data: [orders]
  total: Int!
  offset: Int
  limit: Int
}
```

The sort enum contains one entry per column in both ascending and descending variants:

```graphql
enum ordersSortEnum {
  orderId_asc
  orderId_desc
  customerId_asc
  customerId_desc
  total_asc
  total_desc
}
```

Each published table also gets analytical root fields on `database`:

- `<table>Aggregate(limit, offset, filter, groupBy): [<table>_aggregate!]!` for server-side `GROUP BY` queries with `_count` and `_sum`/`_avg`/`_min`/`_max` over visible numeric columns (see [Aggregate Queries](/BifrostQL/guides/aggregate-queries/)).
- `<table>Pivot(rowKeys, pivotColumn, valueColumn, aggregate, filter): JSON!` for server-side cross-tabulation (see [Pivot](/BifrostQL/concepts/pivot/)).
- `<table>History(limit, offset, sort, filter): <target>_paged` on tables configured with `history` metadata using the default table writer (see [Change History](/BifrostQL/guides/change-history/)). History target tables are withheld from root query, aggregate, pivot, mutation, and relationship fields.

Foreign keys (plus name-based matches and `many-to-many` and polymorphic metadata) generate single-object parent fields and paged child or many-to-many collection fields on each table's GraphQL type, as well as single-link fields on `TableFilter<table>Input`. See [Automatic Table Joins](/BifrostQL/guides/joins/).

Every schema also exposes utility root fields on `database`: `_dbSchema(graphQlName: String): [dbTableSchema!]!` (see [_dbSchema Reference](/BifrostQL/reference/db-schema/)), `_grants: [String!]!`, `_policyGrants: [String!]!`, and `_maxQueryRows: Int!`. Optional root fields appear when enabled by metadata or host registration: `_rawQuery` (`raw-sql`), `_table` (`generic-table`), file-storage fields, `deferredReviewQueue`, and registered server operations listed in `:root { operations: ... }`.

All four dialect schema readers introspect both base tables and views. Views expose the same query, aggregate, and pivot fields as base tables; restrict writes on views with `policy-actions: read` or hide them with `visibility: hidden`.

## Generated mutation fields

For every published table that is not a history target, BifrostQL generates one mutation field on `databaseInput` and one batch field:

```graphql
type databaseInput {
  orders(
    insert: Insert_orders
    update: Update_orders
    upsert: Upsert_orders
    delete: Delete_orders
    sync: orders_sync_insert
    save: orders_save
    delta: orders_delta
    _primaryKey: [String]
  ): Int

  orders_batch(actions: [batch_orders!]!): Int
}
```

Tables with `filtered-update: enabled` also receive an `updateWhere: <table>_update_where` argument. To limit which write forms appear in the schema, set `:root { mutation-forms: ... }` to a comma-separated subset of `insert`, `update`, `upsert`, `delete`, `sync`, `save`, `delta`, `_primaryKey`, and `batch`; any unlisted form and its input types are omitted from the schema.

`Insert_<table>` excludes identity and computed columns and requires only `NOT NULL` columns that have no database default (and are not server-populated or tenant-pinned). `Update_<table>` and `Delete_<table>` require the table's primary-key columns and leave all other columns optional. `Upsert_<table>` makes identity columns optional, keeps non-identity primary keys required when non-nullable, and follows the insert rule for other columns.

The mutation field's return scalar tracks the table's primary-key type: `Int` (for `Int`, `Short`, or `Byte` single-column keys, composite keys, or tables without a primary key), `BigInt`, `Decimal`, `Float`, or `String` (for `String`, `uuid`/`uniqueidentifier`, and other scalar keys). `<table>_batch` always returns `Int` (the affected row count).

Tables without a primary key still receive a mutation field: `insert` works normally, `delete` filters by the columns supplied in the input, `update` returns `0` without modifying rows, and passing `_primaryKey` returns an error. See [Mutations](/BifrostQL/guides/mutations/) for usage details.

## Metadata overrides

You can control schema generation with metadata rules in your configuration:

```json
{
  "BifrostQL": {
    "Metadata": [
      "dbo.sys* { visibility: hidden; }",
      "dbo.*.__* { visibility: hidden; }",
      "dbo.*.password_hash { visibility: hidden; }"
    ]
  }
}
```

Hidden tables and columns are excluded from the generated schema entirely. See [Configuration](/BifrostQL/reference/configuration/) for the full metadata rule syntax.

## Schema caching

The schema is built once per endpoint path and cached in memory. The first registered endpoint's schema is built at host startup, because the CDC outbox dispatcher, deferred-outbox release and retention purge background loops read it; every other endpoint path builds its schema on its first request. A failed or canceled load is not cached, so the next request retries. BifrostQL does not refresh the schema automatically when the database changes; restart the host or call `BifrostSetupOptions.ResetSchema(IServiceProvider)` to clear the cache and rebuild on the next request.

## Naming conventions

Table and column names are sanitized to valid GraphQL identifiers while preserving their word structure:

- The first character is lowercased (`Orders` → `orders`, `UserId` → `userId`).
- Spaces and hyphens become underscores (`unit-price` → `unit_price`). ASCII letters, digits, and underscores are kept as-is; any other character is encoded as `_{hex}`.
- A name starting with a digit gets a leading `_`, and any name starting with `_` is prefixed with `tbl` for tables or `col` for columns (for example, column `_internal` becomes `col_internal` and table `2024_sales` becomes `tbl_2024_sales`).
- If two columns in the same table sanitize to the same GraphQL name, later columns get numeric suffixes (`_1`, `_2`, ...).

By default, tables keep bare names. If two schemas define tables with the same GraphQL name, the first keeps the bare name and subsequent collisions are prefixed as `{schema}_{name}` (with `_2`, `_3`, ... if that also collides).

To prefix all tables outside a default schema consistently, set `schema-prefix`, `schema-prefix-default`, and `schema-prefix-format` on `:root`:

```json
{
  "BifrostQL": {
    "Metadata": [
      ":root { schema-prefix: enabled; schema-prefix-default: public; schema-prefix-format: underscore; }"
    ]
  }
}
```

`schema-prefix` turns on only for `enabled` (off when absent). `schema-prefix-default` defaults to `dbo`. `schema-prefix-format` accepts `underscore` (default, e.g. `sales_orders`) or `camelcase` (e.g. `salesOrders`).

## Related

- [GraphQL API Contract](/BifrostQL/reference/graphql-api/)
- [Sample Generated Schema](/BifrostQL/reference/graphql-sample-schema/)
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/)
- [SQL Dialects](/BifrostQL/reference/dialects/)
- [Mutations](/BifrostQL/guides/mutations/)
- [Automatic Table Joins](/BifrostQL/guides/joins/)
