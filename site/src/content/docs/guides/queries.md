---
title: "GraphQL Filtering, Sorting, Paging, and Aggregates"
description: "Query BifrostQL tables with 22 filter operators, and/or logic, multi-column sorting, limit/offset paging with total counts, and per-row _agg rollups."
---

Every table in your database gets a typed GraphQL query field named after the table, with 22 column filter operators, multi-column sorting, `limit`/`offset` paging, primary-key lookup, and inline `_agg` rollups. Results are wrapped in a `<table>_paged` object with rows inside `data`. See the [GraphQL API Contract](/BifrostQL/reference/graphql-api/) for the generated schema rules and [Joins](/BifrostQL/guides/joins/) for querying related tables.

## Basic query

For each queryable table, BifrostQL generates a root field and paged wrapper with this shape (tables with modules such as soft-delete add module arguments like `_includeDeleted` and `_onlyDeleted`):

```graphql
<tableName>(
  limit: Int
  offset: Int
  sort: [<tableName>SortEnum!]
  filter: TableFilter<tableName>Input
  _primaryKey: [String]
): <tableName>_paged

type <tableName>_paged {
  data: [<tableName>]
  total: Int!
  offset: Int
  limit: Int
}
```

| Argument | Type | Default | Description |
|----------|------|---------|-------------|
| `limit` | `Int` | `100` (clamped to `max-query-rows`) | Maximum rows to return. `0` returns no rows; `-1` or values above the ceiling clamp to `max-query-rows` (default `10,000`). |
| `offset` | `Int` | `0` | Number of rows to skip before returning results. |
| `sort` | `[<table>SortEnum!]` | Primary key ascending | Column sort tokens (`<column>_asc` or `<column>_desc`) applied in order. |
| `filter` | `TableFilter<table>Input` | None | Column predicates, `and`/`or` groups, single-link relationship filters, and `_search` on searchable tables. |
| `_primaryKey` | `[String]` | None | Primary-key values as strings in key-column order; combined with `filter` using AND when both are passed. |

```graphql
{
  users(limit: 10, offset: 0) {
    data {
      userId
      name
      email
    }
  }
}
```

Example response (note the `data` array nested inside the top-level GraphQL `data` envelope):

```json
{
  "data": {
    "users": {
      "data": [
        {
          "userId": 1,
          "name": "Alice",
          "email": "alice@example.com"
        }
      ]
    }
  }
}
```

The `limit` and `offset` parameters control pagination. Without `limit`, a query returns at most 100 rows, and any `limit` is capped at the model's `max-query-rows` ceiling (default 10,000; see [Limits](/BifrostQL/reference/graphql-api/#limits)). `limit: 0` returns no rows.

### Primary-key lookup

Fetch a row by primary key with `_primaryKey`. Pass key values as strings in primary-key column order:

```graphql
{
  users(_primaryKey: ["42"]) {
    data {
      userId
      name
      email
    }
  }
}
```

For a composite primary key, pass one string per key column in order (for example, `_primaryKey: ["1001", "2"]`). If `_primaryKey` is passed alongside `filter`, both predicates are combined with AND. Passing the wrong number of key values or using `_primaryKey` on a table with no primary key fails execution.

## Filtering

Pass a `filter` argument mapping column names to operator objects:

```graphql
{
  orders(filter: { status: { _eq: "shipped" }, total: { _gt: 100 } }) {
    data {
      orderId
      total
      status
    }
  }
}
```

### Filter operators

| Operator | Applies to | Description | Example |
|----------|------------|-------------|---------|
| `_eq` | Every scalar column | Equal | `{ status: { _eq: "active" } }` |
| `_neq` | Every scalar column | Not equal | `{ status: { _neq: "deleted" } }` |
| `_gt` | Every scalar column | Greater than | `{ price: { _gt: 50 } }` |
| `_gte` | Every scalar column | Greater than or equal | `{ price: { _gte: 50 } }` |
| `_lt` | Every scalar column | Less than | `{ price: { _lt: 100 } }` |
| `_lte` | Every scalar column | Less than or equal | `{ price: { _lte: 100 } }` |
| `_in` | Every scalar column (`[T!]`) | In list | `{ status: { _in: ["active", "pending"] } }` |
| `_nin` | Every scalar column (`[T!]`) | Not in list | `{ status: { _nin: ["deleted"] } }` |
| `_contains` | `String` columns | Contains substring | `{ name: { _contains: "smith" } }` |
| `_ncontains` | `String` columns | Does not contain | `{ name: { _ncontains: "test" } }` |
| `_starts_with` | `String` columns | Starts with | `{ name: { _starts_with: "A" } }` |
| `_nstarts_with` | `String` columns | Does not start with | `{ name: { _nstarts_with: "A" } }` |
| `_ends_with` | `String` columns | Ends with | `{ email: { _ends_with: ".com" } }` |
| `_nends_with` | `String` columns | Does not end with | `{ email: { _nends_with: ".test" } }` |
| `_icontains` | `String` columns | Contains substring, ignoring case | `{ name: { _icontains: "smith" } }` |
| `_istarts_with` | `String` columns | Starts with, ignoring case | `{ name: { _istarts_with: "a" } }` |
| `_iends_with` | `String` columns | Ends with, ignoring case | `{ email: { _iends_with: ".COM" } }` |
| `_like` | `String` columns | SQL LIKE pattern | `{ name: { _like: "A%" } }` |
| `_nlike` | `String` columns | Negated SQL LIKE | `{ name: { _nlike: "A%" } }` |
| `_null` | Every scalar column (`Boolean`) | Is null (`true`) / is not null (`false`) | `{ deletedAt: { _null: true } }` |
| `_between` | Every scalar column (`[T!]`) | Between two values, inclusive | `{ price: { _between: [10, 50] } }` |
| `_nbetween` | Every scalar column (`[T!]`) | Not between two values | `{ price: { _nbetween: [10, 50] } }` |

Lookup-table enum columns expose `_eq`, `_neq`, `_in`, and `_nin`.

Operator details:

- **Wildcard escaping:** `_contains`, `_ncontains`, `_starts_with`, `_nstarts_with`, `_ends_with`, `_nends_with`, `_icontains`, `_istarts_with`, and `_iends_with` escape SQL `LIKE` metacharacters (`%`, `_`, `\`, and `[` on SQL Server) in the bound parameter so input matches literally. `_like` and `_nlike` pass your pattern through unescaped so you control `%` and `_` wildcards.
- **Case sensitivity:** `_contains`, `_starts_with`, `_ends_with`, their negations, `_like`, `_eq` and `_neq` compile to SQL `LIKE` / `NOT LIKE` and `=` / `!=`, so case sensitivity follows the database engine and column collation. PostgreSQL's `LIKE` is case-sensitive on `text`, so `_contains: "smith"` misses "Smith" there. For search, use `_icontains`, `_istarts_with` or `_iends_with`: they ignore case on every database. PostgreSQL runs them as `ILIKE`; SQL Server, MySQL and SQLite run them as `LOWER(column) LIKE LOWER(pattern)`, which ignores case even on a case-sensitive collation. SQLite's `LOWER()` folds only ASCII letters.
- **Characters a collation ignores:** SQL Server's default collation (`SQL_Latin1_General_CP1_CI_AS`, and every collation before version 100) gives emoji, the zero-width joiner and many symbols no weight, and MySQL's `utf8mb4_general_ci` and `utf8mb4_unicode_ci` give every emoji the same weight. When your text holds such a character, the column is compared under a collation that weighs it and keeps the column's case and accent sensitivity: the column's `_100_…_SC` collation on SQL Server (`Latin1_General_100_CI_AS_SC` for the default), `utf8mb4_unicode_520_ci` on MySQL. So `_icontains: "😀"` finds only the rows holding 😀, `"ABC😀"` still matches `abc😀`, and `_eq: "ab😀"` does not match `ab`. A character even that collation ignores (on SQL Server ✨ and the zero-width joiner) must also occur in the value exactly as you sent it. Updates and deletes by such a key do the same. The extra `COLLATE` stops the database seeking an index on that column, so only text holding such a character pays for it. Text without one compares under the column's own collation, which still ignores those characters in the stored value: `_eq: "ab"` matches a stored `a😀b`, as the column's unique index does. The orderings (`_lt`, `_lte`, `_gt`, `_gte`, `_between`) always compare under the column's own collation, so they agree with the sort order. PostgreSQL and SQLite compare every character.
- **Empty `_in` / `_nin`:** `_in: []` evaluates to false (`1 = 0`, matching no rows) and `_nin: []` evaluates to true (`1 = 1`, matching all rows) instead of generating invalid `IN ()` SQL.
- **`_between` / `_nbetween` bounds:** Pass two values (`[low, high]`). Passing any other number of values fails execution.
- **Null checks:** `_null: true` emits `IS NULL` and `_null: false` emits `IS NOT NULL`. Passing `_eq: null` or `_neq: null` emits the same `IS NULL` / `IS NOT NULL` predicates.

### Combining filters

Multiple fields at the same level are combined with AND:

```graphql
{
  products(filter: { price: { _gt: 10 }, category: { _eq: "electronics" } }) {
    data { productId name price }
  }
}
```

Multiple operators on the same column are also combined with AND:

```graphql
{
  products(filter: { price: { _gte: 10, _lte: 50 } }) {
    data { productId name price }
  }
}
```

Use `and` and `or` for explicit boolean logic:

```graphql
{
  products(filter: {
    or: [
      { price: { _lt: 10 } },
      { category: { _eq: "sale" } }
    ]
  }) {
    data { productId name price category }
  }
}
```

Nest `and` and `or` lists to express compound conditions:

```graphql
{
  products(filter: {
    or: [
      { and: [{ category: { _eq: "electronics" } }, { price: { _lt: 50 } }] },
      { category: { _eq: "sale" } }
    ]
  }) {
    data { productId name price category }
  }
}
```

There is no `not` combinator in `TableFilter<table>Input`. Use the negated operators (`_neq`, `_nin`, `_ncontains`, `_nstarts_with`, `_nends_with`, `_nlike`, `_nbetween`, or `_null: false`) instead.

### Filtering through relationships

Filter on a single-link (many-to-one) relationship by nesting the link field name inside `filter`:

```graphql
{
  orders(filter: { customers: { name: { _eq: "Acme" } } }) {
    data { orderId total status }
  }
}
```

Multiple column predicates inside one relationship filter are combined with AND. A relationship filter can follow more than one link (`orders(filter: { customers: { regions: { name: { _eq: "North" } } } })`).

A relationship filter can also be one branch of an `or`, next to the table's own columns. This is what a search over "a project's name, its code, or its client's name" sends:

```graphql
{
  projects(filter: {
    or: [
      { name: { _contains: "acme" } },
      { code: { _contains: "acme" } },
      { clients: { name: { _contains: "acme" } } }
    ]
  }) {
    data { id name code }
  }
}
```

The related table's own row rules apply inside the relationship filter, in an `or` as everywhere else: a parent row the caller cannot read (another tenant's, a soft-deleted one, one outside a `policy-row-scope`) never matches, so it cannot make a child row appear. `or` and `and` nest freely around relationship filters.

One-to-many (collection) relationships are not filter targets: the filter input has no field for them. A link on a composite foreign key is refused with `"Relationship '<link>' joins on a composite key, which a relationship filter does not support."`. Filtered updates (`updateWhere`) and pivots accept only the table's own columns, with or without `or`.

### Full-text search (`_search`)

Tables that declare searchable columns with `search` metadata get a table-scoped `_search: String` field on `TableFilter<table>Input` (not on individual column filter inputs):

```graphql
{
  articles(filter: { _search: "quick brown \"lazy dog\"" }) {
    data { id title }
  }
}
```

Whitespace-separated terms are ANDed across the table's searchable columns, double-quoted phrases match as contiguous substrings, and matching is case-insensitive. See [Full-Text Search](/BifrostQL/guides/full-text-search/) for metadata setup and per-database indexing details.

### Using GraphQL variables

Pass `filter`, `limit`, and `offset` as GraphQL variables using the table's generated `TableFilter<table>Input` type:

```graphql
query ProductsByCategory($filter: TableFilterproductsInput, $limit: Int, $offset: Int) {
  products(filter: $filter, sort: [price_asc], limit: $limit, offset: $offset) {
    total
    data {
      productId
      name
      price
    }
  }
}
```

Variables:

```json
{
  "filter": {
    "category": { "_eq": "electronics" },
    "price": { "_gte": 10, "_lte": 50 }
  },
  "limit": 20,
  "offset": 0
}
```

### Filter errors

Unknown column names or unrecognized operators inside a GraphQL `filter` argument are rejected during GraphQL schema validation before SQL executes. Runtime shape violations — such as `_between` with a single bound — return a GraphQL error entry:

```json
{
  "errors": [
    {
      "message": "Operator '_between' requires exactly two values (lower and upper bound); got 1.",
      "extensions": {
        "code": "BIFROST_EXECUTION_ERROR"
      }
    }
  ],
  "data": {
    "products": null
  }
}
```

When an unrecognized operator reaches SQL generation directly (for example from a programmatic caller or protocol adapter), BifrostQL rejects it with `extensions.code` set to `INVALID_FILTER_OPERATOR` instead of falling back to `=`. See [Error codes](/BifrostQL/reference/graphql-api/#error-codes) for the full code list.

## Sorting

Sort uses an enum list. Each column has `_asc` and `_desc` variants:

```graphql
{
  products(sort: [price_asc, name_desc]) {
    data {
      productId
      name
      price
    }
  }
}
```

Sort fields are applied in order. The first field is the primary sort, subsequent fields break ties.

### Sorting by a related row's column

A table with a to-one relationship (a foreign key to a parent table) also gets sort members for the parent's columns, named `<relationship>__<column>_asc` and `_desc`, with two underscores. To list projects by client name, then by project name:

```graphql
{
  projects(sort: [clients__name_asc, name_asc]) {
    data { id name clients { name } }
  }
}
```

`<relationship>` is the single-link field name the row type uses (`clients` above). The parent's columns are those its own sort enum lists: hidden and blind-index columns are left out, and polymorphic links get no members.

- **Read scope applies.** The parent value is read with the parent table's own read filters: tenant filter, `auto-filter`, soft delete and policy row scope. A parent row the caller cannot see sorts as `NULL`, as the relationship field reads `null`. Where `NULL` sorts depends on the database: first in ascending order on SQL Server, MySQL and SQLite, last on PostgreSQL.
- **Column policy applies.** A parent column the caller may not read, or reads masked, is refused as a sort input with `ACCESS_DENIED`, as an own masked column is. An encrypted parent column cannot be sorted by.
- **Stable pages.** The primary key is still appended as the tie-breaker.
- **Name collisions.** If the table has its own column whose GraphQL name equals a generated member (a column literally named `clients__name`), the own column keeps the name and the relationship member is left out. A name two relationships would both produce is left out too.
- The `<table>History` field shares the sort enum but refuses relationship members, since trail rows have no relationships.

### Sorting by whether a related row exists

A table with a to-many relationship (another table's foreign key, or a polymorphic child, points at it) gets the sort members `<relationship>__exists_asc` and `_desc`. The value is 1 when the row has at least one related row the caller can read, else 0, so `_desc` puts rows that have one first. Placed after a group's sort key, it orders rows within each group: to list projects by client, with the caller's pinned projects first within each client:

```graphql
{
  projects(sort: [clients__name_asc, pins__exists_desc, name_asc]) {
    data { id name clients { name } }
  }
}
```

`<relationship>` is the collection field name the row type uses (`pins` above; a self-referencing link's is `<table>_children`).

- **Read scope applies, and makes it per caller.** Only related rows the child table's read filters let the caller see count: tenant filter, `auto-filter`, soft delete and policy row scope. With `pins { policy-row-scope: person_id = {person_id} }`, `pins__exists` reads "the caller has pinned this row"; another person's pin does not move it.
- **Polymorphic links are included.** The discriminator is part of the test (`entity_type = 'project'` for `polymorphic-map: project=projects`), as it is for the collection field, so a pin on another kind of row with the same id does not count.
- **Column policy applies.** The test reads the child's foreign key column (and a polymorphic link's type column); a caller who may not read them, or may not read the child table, is refused, as for any sort column.
- **Stable pages.** The primary key is still appended as the tie-breaker.
- **Name collisions.** An own column, or a to-one member, of the same name keeps it, and the existence member is left out.
- Many-to-many bridges get no existence member; sort by the junction table's to-many relationship instead.

## Pagination

Page through results by advancing `offset` by `limit`:

```graphql
# Page 1
{ users(limit: 20, offset: 0) { data { userId name } } }

# Page 2
{ users(limit: 20, offset: 20) { data { userId name } } }
```

The `total` field on the page type returns the count of all matching rows (before pagination):

```graphql
{
  users(limit: 20, offset: 0) {
    total
    data {
      userId
      name
    }
  }
}
```

Example response:

```json
{
  "data": {
    "users": {
      "total": 142,
      "data": [
        { "userId": 1, "name": "Alice" },
        { "userId": 2, "name": "Bob" }
      ]
    }
  }
}
```

Paging behavior:

- **Echoed `offset` and `limit`:** `<table>_paged` also exposes `offset: Int` and `limit: Int`, which echo the values sent on the query (returning `null` when omitted, not the resolved defaults).
- **Row ceiling:** `limit: -1` and any `limit` above the model's `max-query-rows` ceiling clamp to `max-query-rows` (default `10,000`). If `max-query-rows` is set below `100`, an omitted `limit` also clamps to that ceiling. Read the active ceiling from the root `_maxQueryRows` field.
- **Default order and stable pages:** BifrostQL appends the table's primary-key columns ascending to `ORDER BY` as a tie-breaker after any columns in `sort`. When `sort` is omitted, rows are ordered by primary key ascending. Views and keyless tables have no primary-key tie-breaker, so pass an explicit deterministic `sort` to keep offset pages from overlapping or skipping rows.
- **A column named twice in `sort`:** the first token wins. `sort: [name_desc, name_asc]` orders by `name_desc`; the repeat is dropped on every engine.
- **Total count query:** A root paged query runs a count statement alongside the row `SELECT` only when `total` is selected: `SELECT COUNT(*)` with the active filter, or SQL Server's partition-catalog count when no filter is active.

## Selecting fields

Request only the fields you need. BifrostQL selects only the requested columns in SQL, so narrower queries read less data from the database.

```graphql
{
  users {
    data {
      userId
      email
    }
  }
}
```

The generated query projects only `userId` and `email` rather than `SELECT *`, followed by the default primary-key `ORDER BY` and 100-row window. Identifier quoting matches the configured dialect (`[userId]` on SQL Server, `"userId"` on PostgreSQL and SQLite, `` `userId` `` on MySQL).

## Aggregates

Roll up related rows inline with `_agg`. It computes one aggregate over a related collection per parent row in the same request:

```graphql
{
  workshops {
    data {
      id
      sessionCount: _agg(value: { sessions: { column: id } }, operation: Count)
      avgScore:     _agg(value: { sessions: { entry: { column: score } } }, operation: Avg)
    }
  }
}
```

Example response:

```json
{
  "data": {
    "workshops": {
      "data": [
        {
          "id": 1,
          "sessionCount": 4,
          "avgScore": 87.5
        }
      ]
    }
  }
}
```

- `value` names the path to aggregate — `{ joinTable: { column: <columnName> } }`, nested as deep as the relationship goes.
- `operation` is one of `Count`, `Sum`, `Avg`, `Min`, `Max` (`AggregateOperations`).
- Alias each `_agg` (e.g. `sessionCount:`) when you request more than one.
- The result type is `AggregateNumber`, written by the same rule as the grouped [`<table>Aggregate`](/BifrostQL/guides/aggregate-queries/) fields. `Count` is a JSON integer; `Sum`, `Avg`, `Min`, and `Max` over a `decimal`, `numeric`, or `bigint` column (or a SQL Server `money` or `smallmoney` column) return an exact decimal string (`"1029.98"`), and over any other numeric column return a JSON number.

`_agg` runs across all four engines — SQL Server, PostgreSQL, MySQL, and SQLite — through the [dialect layer](/BifrostQL/reference/dialects/). It is supported on root table fields that have a single-column primary key. Aggregating a column requires at least one foreign-key hop in `value`; a bare-column `value: { column: id }` fails execution with `"Aggregate value must include at least one nested-FK link"`.

## Related

- [Joins](/BifrostQL/guides/joins/) — select related parent rows, paged child collections, and many-to-many bridges.
- [Aggregate Queries (GROUP BY)](/BifrostQL/guides/aggregate-queries/) — group a single table with `<table>Aggregate`.
- [Pivot / Cross-Tab](/BifrostQL/concepts/pivot/) — cross-tabulate rows into dynamic columns with `<table>Pivot`.
- [Full-Text Search](/BifrostQL/guides/full-text-search/) — configure and query `_search` across all four SQL dialects.
- [Mutations](/BifrostQL/guides/mutations/) — insert, update, upsert, delete, and batch writes.
- [GraphQL API Contract — Limits](/BifrostQL/reference/graphql-api/#limits) — row ceilings, query depth, and complexity limits.
