---
title: "GraphQL Queries: Filtering, Sorting, Paging, and Aggregates"
description: "Query BifrostQL tables with 22 filter operators, relationship filters, multi-column sorting, limit/offset paging, and per-row _agg rollups."
---

Suppose you have the [Quickstart](/BifrostQL/getting-started/) `shop` database (`customers`, `products`, `orders`, `order_items`) and your screens need filtered order lists, sorted pages, and per-order totals. BifrostQL gives each queryable table a typed GraphQL field for filtering, sorting, paging, and (on tables with a primary key) per-row rollups in one request. For nested parent and child rows see [Joins](/BifrostQL/guides/joins/), and for `GROUP BY` summaries or cross-tabs see [Aggregate Queries](/BifrostQL/guides/aggregate-queries/) or [Pivot / Cross-Tab](/BifrostQL/concepts/pivot/).

## Your first query

Start by reading a page of customers from `shop`:

```graphql
{
  customers(limit: 10, offset: 0) {
    data {
      id
      name
      email
    }
  }
}
```

Every table query returns a `<table>_paged` wrapper, so the rows sit inside `data` under the top-level GraphQL `data` object:

```json
{
  "data": {
    "customers": {
      "data": [
        { "id": 1, "name": "Ada Park", "email": "ada@example.com" },
        { "id": 2, "name": "Ben Ortiz", "email": "ben@example.com" },
        { "id": 3, "name": "Chloe Webb", "email": "chloe@example.com" }
      ]
    }
  }
}
```

### Selecting only the columns you need

BifrostQL projects only the columns you ask for instead of running `SELECT *`. Selecting `id` and `email` from `customers` produces this SQL on SQL Server:

```sql
SELECT [id] [id],[email] [email] FROM [dbo].[customers] ORDER BY [id] asc OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY
```

Identifier quoting matches the database dialect: `[id]` on SQL Server, `"id"` on PostgreSQL and SQLite, and `` `id` `` on MySQL.

### Looking up a row by primary key

When you know a row's key, pass `_primaryKey` as a list of strings in primary-key column order:

```graphql
{
  customers(_primaryKey: ["2"]) {
    data {
      id
      name
      email
    }
  }
}
```

That returns only Ben Ortiz (`id: 2`, `ben@example.com`). For a composite primary key (one spanning two or more columns), pass one string per key column in order, such as `_primaryKey: ["1", "2"]`. If you pass both `_primaryKey` and `filter`, BifrostQL combines them with AND, so a conflicting filter returns an empty `data` list.

Passing too few or too many values fails with `BIFROST_EXECUTION_ERROR` and names the expected columns, for example `_primaryKey for 'lines' expects 2 value(s) (order_id, line_no) but received 1.` Calling `_primaryKey` on a table without a primary key fails with `Table '<t>' has no primary key columns.`

## Filtering

Pass a `filter` argument that maps column names to operator objects. Columns at the same level combine with AND:

```graphql
{
  orders(filter: { status: { _eq: "shipped" }, id: { _gt: 2 } }) {
    data {
      id
      status
      region
    }
  }
}
```

On `shop`, that returns order `3` (`status: "shipped"`, `region: "west"`).

Multiple operators on the same column also combine with AND:

```graphql
{
  products(filter: { price: { _gte: 10, _lte: 70 } }) {
    data {
      id
      name
      price
    }
  }
}
```

That returns Camp stove (`"64.50"`) and Headlamp (`"32.00"`). Decimal columns arrive as exact JSON strings. See [Filter operators](#filter-operators) for all 22 operators and their escaping, case, emoji, and null rules.

### Combining filters with `and` and `or`

Use `or` when any branch can match:

```graphql
{
  products(filter: {
    or: [
      { price: { _lt: 40 } },
      { name: { _eq: "Trail tent" } }
    ]
  }) {
    data {
      name
    }
  }
}
```

On `shop`, that returns Trail tent and Headlamp.

You can nest `and` and `or` lists to build compound conditions:

```graphql
{
  products(filter: {
    or: [
      { and: [{ price: { _gt: 40 } }, { name: { _starts_with: "Camp" } }] },
      { price: { _lt: 40 } }
    ]
  }) {
    data {
      name
      price
    }
  }
}
```

On `shop`, that returns Camp stove (`"64.50"`) and Headlamp (`"32.00"`).

`TableFilter<table>Input` has no `not` combinator, so use negated operators (`_neq`, `_nin`, `_ncontains`, `_nstarts_with`, `_nends_with`, `_nlike`, `_nbetween`, or `_null: false`) instead. Passing `not`, an unknown column, or an unknown operator fails GraphQL validation before SQL runs (see [Query errors](#query-errors)).

### Filtering through relationships

To filter by a many-to-one (single-link) relationship, nest its field name inside `filter`:

```graphql
{
  orders(filter: { customers: { name: { _eq: "Ada Park" } } }) {
    data {
      id
      status
    }
  }
}
```

On `shop`, that returns Ada Park's orders (IDs `1` and `4`).

A relationship filter can follow more than one foreign-key hop:

```graphql
{
  order_items(filter: { orders: { customers: { name: { _eq: "Ben Ortiz" } } } }) {
    data {
      id
      order_id
    }
  }
}
```

That returns Ben Ortiz's line items (IDs `3`, `6`, and `7`).

You can also mix a relationship filter with the table's own columns inside `or`. The next example and some later ones use [the optional schema](#optional-schema-for-extended-examples), which is written for SQL Server. To find any project whose own name, code, or client name contains `"acme"`, nest the `clients` filter inside `or`:

```graphql
{
  projects(filter: {
    or: [
      { name: { _contains: "acme" } },
      { code: { _contains: "acme" } },
      { clients: { name: { _contains: "acme" } } }
    ]
  }) {
    data {
      id
      name
      code
    }
  }
}
```

On SQL Server and MySQL default collations, `_contains` ignores case, so that returns `Dock` (whose client is `Acme`) and `acme shed`. PostgreSQL's `_contains` is case-sensitive; see [Filter operators](#filter-operators) for case-insensitive operators. `and` and `or` nest freely around relationship filters.

#### Read rules and limits of relationship filters

The related table's tenant, soft-delete, and claim-based `auto-filter` rules ([Module System](/BifrostQL/guides/modules/)) and `policy-row-scope` ([Authorization Policies](/BifrostQL/guides/authorization/)) all apply inside every relationship filter, including inside `or`. A parent row the caller can't read never matches a relationship filter and never pulls a child row into the results.

One-to-many collections aren't filter targets and don't appear on `TableFilter<table>Input`, so filtering on one fails GraphQL validation (see [Query errors](#query-errors)). Relationships joined on a composite foreign key are refused too, failing with `Relationship '<link>' joins on a composite key, which a relationship filter does not support.` Finally, `updateWhere` (the mutation that updates all rows that match a filter) and pivots accept only the table's own columns, whether or not you use `or`.

### Full-text search (`_search`)

Tables that list searchable columns in `search` metadata (table configuration marking which columns take part in full-text search) get a table-scoped `_search: String` field on `TableFilter<table>Input` rather than on individual columns. Neither `shop` nor [the optional schema](#optional-schema-for-extended-examples) defines a full-text table; this example assumes an `articles` table with `search` metadata and a full-text index on its searchable columns:

```graphql
{
  articles(filter: { _search: "quick brown \"lazy dog\"" }) {
    data {
      id
      title
    }
  }
}
```

All whitespace-separated terms must match: each term matches whole words through the engine's full-text search rather than arbitrary substrings, and a quoted phrase matches adjacent words in one column. On PostgreSQL and MySQL, `_search: "qui"` returns no rows even when a row holds `"Quick"`, while `_search: "quick brown"` and `_search: "\"lazy dog\""` match. Stopwords (common words an engine skips), the shortest indexed word (3 letters on MySQL by default), and word forms are each engine's own. A stopword beside another term is ignored on PostgreSQL and MySQL (InnoDB's built-in list), and a search of stopwords alone finds nothing; on SQL Server a stopword still empties the result.

SQL Server, MySQL, and SQLite (FTS5) require the engine's full-text index on the searchable columns before `_search` runs; PostgreSQL answers without an index by reading the table. On SQL Server without that index, the query fails with `DATABASE_ERROR` and the message `A database error occurred while processing the request.` See [Full-Text Search](/BifrostQL/guides/full-text-search/) for metadata setup and per-database indexing steps.

### Using GraphQL variables

GraphQL variables let you reuse one query document with different inputs instead of building query strings by hand. Declare `filter` with the table's generated `TableFilter<table>Input` type:

```graphql
query ProductsInRange($filter: TableFilterproductsInput, $limit: Int, $offset: Int) {
  products(filter: $filter, sort: [price_asc], limit: $limit, offset: $offset) {
    total
    data {
      id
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
    "price": { "_gte": 10, "_lte": 100 }
  },
  "limit": 20,
  "offset": 0
}
```

On `shop`, that returns `total: 2` with Headlamp (`"32.00"`) first and Camp stove (`"64.50"`) second.

## Sorting

The `sort` argument takes a list of generated enum tokens, with `<column>_asc` and `<column>_desc` for every sortable column:

```graphql
{
  products(sort: [price_asc, name_desc]) {
    data {
      name
      price
    }
  }
}
```

On `shop`, that returns Headlamp (`"32.00"`), Camp stove (`"64.50"`), and Trail tent (`"249.00"`). Tokens apply in order, so later tokens break ties.

BifrostQL appends the table's primary-key columns ascending to `ORDER BY` after your `sort` tokens, and sorts by the primary key ascending when you omit `sort`. That makes row order deterministic for an unchanged set of rows across every sort, including the relationship sorts below, though offset pages can still shift if rows are inserted or deleted between requests. Views and tables without a primary key don't get this automatic tie-breaker, so pass an explicit `sort` ending in a unique column when you page through them.

If a column appears twice in `sort`, the first token wins and the repeat is dropped (`sort: [name_desc, name_asc]` sorts descending). If a table's own column has the same GraphQL name as a generated relationship or existence sort token (such as a column named `clients__name`), the table's own column keeps the name and the generated token is omitted.

### Sorting by a related row's column

A table with a many-to-one relationship gets sort tokens for the parent table's sortable columns, named `<relationship>__<column>_asc` and `<relationship>__<column>_desc` with two underscores. On [the optional schema](#optional-schema-for-extended-examples), this lists projects by client name and then by project name:

```graphql
{
  projects(sort: [clients__name_asc, name_asc]) {
    data {
      id
      name
      clients {
        name
      }
    }
  }
}
```

On SQL Server, that returns `Orphan` (where `clients` is `null`), followed by `acme shed`, `Dock`, `Roof`, and `Fence`.

Only columns in the parent's own sort enum get tokens, so hidden columns, encrypted columns, and [blind-index](/BifrostQL/concepts/field-encryption/) columns (hashed lookup columns paired with encrypted fields) can't be sorted by. BifrostQL reads the parent column under the parent table's read filters, so a parent row the caller can't see (such as a soft-deleted client) sorts as `NULL`, matching the `null` returned on the relationship field. `NULL` sorts first in ascending order on SQL Server and MySQL, and last in ascending order (first in descending order) on PostgreSQL.

Sorting by a parent column blocked by `policy-read-deny` (an authorization rule that denies reading a column; see [Authorization Policies](/BifrostQL/guides/authorization/)) fails with `ACCESS_DENIED` and the message `The query references a field that is not permitted by authorization policy.` The [`<table>History`](/BifrostQL/concepts/temporal-history/) field shares the sort enum, and refuses relationship sort tokens because history rows have no relationships.

### Sorting by whether a related row exists

An existence sort orders parent rows by whether at least one related child row exists. Any table with a one-to-many relationship, including polymorphic child links (where one child table points at more than one parent table), gets `<relationship>__exists_asc` and `<relationship>__exists_desc`.

`_desc` puts rows that have at least one readable related row first, and `_asc` puts rows without one first. On a table like `customers`, `sort: [orders__exists_desc]` puts customers with orders ahead of any customer without orders. Placed after another sort key, an existence sort uses the same order within ties on the earlier key: `_desc` puts matching rows first and `_asc` puts them last. On [the optional schema](#optional-schema-for-extended-examples), this orders projects by client name, puts pinned projects first within ties, and then orders by `id`:

```graphql
{
  projects(sort: [clients__name_asc, pins__exists_desc, id_asc]) {
    data {
      id
      name
      clients {
        name
      }
    }
  }
}
```

On SQL Server, that returns `Orphan` (`id: 4`), `acme shed` (`id: 3`, pinned), `Dock` (`id: 2`), `Roof` (`id: 1`), and `Fence` (`id: 5`). Without `pins__exists_desc`, `Dock` (`id: 2`) would sort ahead of `acme shed` (`id: 3`).

Only child rows that pass the child table's read filters count toward existence. With `pins { policy-row-scope: person_id = {person_id} }` (an authorization rule that limits a table to rows matching a caller claim; see [Authorization Policies](/BifrostQL/guides/authorization/)), `pins__exists` counts only the caller's own pins. Many-to-many relationships (joined through a junction table) get no existence token, so sort by the junction table's one-to-many relationship instead.

## Pagination

Use `limit` and `offset` to page through results, and select `total` when you need the count of all matching rows before paging:

```graphql
{
  orders(limit: 2, offset: 2) {
    total
    offset
    limit
    data {
      id
    }
  }
}
```

On `shop` (which has 5 orders), that returns the second page:

```json
{
  "data": {
    "orders": {
      "total": 5,
      "offset": 2,
      "limit": 2,
      "data": [
        { "id": 3 },
        { "id": 4 }
      ]
    }
  }
}
```

Omitting `limit` returns up to `100` rows. Passing `limit: 0` returns no rows, while `limit: -1` or any value above `max-query-rows` (the server's per-query ceiling, `10,000` by default) clamps to `max-query-rows`. If you configure `max-query-rows` below `100`, an omitted `limit` clamps to that lower ceiling too (see [Limits](/BifrostQL/reference/graphql-api/#limits)).

Because the server can clamp your requested `limit`, advance `offset` by the number of rows you actually received on each page, or query `{ _maxQueryRows }` to clamp your request size ahead of time. The `offset` and `limit` fields on `<table>_paged` echo what you sent and return `null` when omitted, instead of the resolved defaults. Running `{ orders { total offset limit } _maxQueryRows }` on `shop` returns `{"orders": {"total": 5, "offset": null, "limit": null}, "_maxQueryRows": 10000}`.

BifrostQL runs an extra count statement alongside the row `SELECT` only when you select `total`.

## Aggregates

Use `_agg` inside `data` on any root table field with a primary key (single-column or composite) to roll up a related collection per parent row in the same request. On `shop`, this sums line-item quantities for each order:

```graphql
{
  orders(limit: 2) {
    data {
      id
      units: _agg(value: { order_items: { column: quantity } }, operation: Sum)
    }
  }
}
```

Response:

```json
{
  "data": {
    "orders": {
      "data": [
        { "id": 1, "units": 3 },
        { "id": 2, "units": 1 }
      ]
    }
  }
}
```

`_agg` can follow multiple foreign-key hops and run several rollups on the same row. Alias each `_agg` (such as `sessionCount:`, `avgScore:`, and `maxScore:` below) when you request more than one. On [the optional schema](#optional-schema-for-extended-examples):

```graphql
{
  workshops {
    data {
      id
      sessionCount: _agg(value: { sessions: { column: id } }, operation: Count)
      avgScore:     _agg(value: { sessions: { entry: { column: score } } }, operation: Avg)
      maxScore:     _agg(value: { sessions: { entry: { column: score } } }, operation: Max)
    }
  }
}
```

Workshop 1 (`Knots`) has four sessions and two entry scores (`80.0` and `95.0`), while workshop 2 (`Maps`) has no sessions:

```json
{
  "data": {
    "workshops": {
      "data": [
        { "id": 1, "sessionCount": 4, "avgScore": "87.500000", "maxScore": "95.0" },
        { "id": 2, "sessionCount": 0, "avgScore": null, "maxScore": null }
      ]
    }
  }
}
```

The `value` argument names the foreign-key path ending in a column (`{ joinTable: { column: <columnName> } }`), nested as deep as the relationships go, and `operation` is one of `Count`, `Sum`, `Avg`, `Min`, or `Max`. Each `_agg` field returns an `AggregateNumber`: `Count` returns a JSON integer (`0` when a row has no related children), while `Sum`, `Avg`, `Min`, and `Max` return `null` when a row has no related children. Integer sums return a JSON number, and decimal averages and maxima return exact decimal strings such as `"87.500000"` or `"95.0"`.

Common `_agg` errors:

- **Table has no primary key:** fails with `Aggregate queries require a primary key on table '<t>'; ...` Define a primary key on the table before using per-row `_agg`.
- **Placed under a nested collection:** fails with `_agg is supported only on root table fields, not under 'orders'.` Move `_agg` to the root table's `data` selection, or query the child table as its own root field.
- **Bare column with no foreign-key hop (such as `value: { column: id }`):** fails with ``Aggregate value must include at least one nested-FK link (e.g. `value: { joinTable: { column: foo } }`); bare-column aggregates without a join are not supported on `_agg` inside the per-row `data` selection.`` Nest the column inside at least one relationship hop (such as `value: { order_items: { column: quantity } }`), or use [Aggregate Queries](/BifrostQL/guides/aggregate-queries/) for summaries over the table's own columns.

See [SQL Dialects](/BifrostQL/reference/dialects/) for engine-specific `_agg` SQL generation.

## Reference

### Root field shape and arguments

Each queryable table gets a root field and paged wrapper. Tables that store change history for another table, hidden tables, and tables marked unpublished in metadata don't get query fields. Soft-delete tables add `_includeDeleted` and `_onlyDeleted` arguments ([Module System](/BifrostQL/guides/modules/), [GraphQL API Contract](/BifrostQL/reference/graphql-api/)).

```graphql
<table>(
  limit: Int
  offset: Int
  sort: [<table>SortEnum!]
  filter: TableFilter<table>Input
  _primaryKey: [String]
): <table>_paged

type <table>_paged {
  data: [<table>]
  total: Int!
  offset: Int
  limit: Int
}
```

| Argument | Type | Default | Description |
|----------|------|---------|-------------|
| `limit` | `Int` | `100` | The query returns at most this many rows per page (see [Pagination](#pagination) for the server ceiling). |
| `offset` | `Int` | `0` | The query skips this many rows before returning the page. |
| `sort` | `[<table>SortEnum!]` | Primary key ascending | Column or relationship sort tokens order the results in sequence. |
| `filter` | `TableFilter<table>Input` | None | Column predicates, `and`/`or` groups, single-link relationship filters, and `_search` narrow the rows. |
| `_primaryKey` | `[String]` | None | String values in primary-key column order look up one row (combined with `filter` using AND). |

### Filter operators

`String` columns expose all 22 operators below. Other non-enum scalar columns (such as integers and decimals) expose the 11 non-string operators, and [lookup-table enum](/BifrostQL/concepts/lookup-table-enums/) columns expose only `_eq`, `_neq`, `_in`, and `_nin`.

| Operator | Applies to | Description | Example |
|----------|------------|-------------|---------|
| `_eq` | Scalar and lookup-enum columns | The column equals the value. | `{ status: { _eq: "open" } }` |
| `_neq` | Scalar and lookup-enum columns | The column does not equal the value. | `{ status: { _neq: "shipped" } }` |
| `_gt` | Non-enum scalar columns | The column is greater than the value. | `{ price: { _gt: 50 } }` |
| `_gte` | Non-enum scalar columns | The column is greater than or equal to the value. | `{ price: { _gte: 50 } }` |
| `_lt` | Non-enum scalar columns | The column is less than the value. | `{ price: { _lt: 100 } }` |
| `_lte` | Non-enum scalar columns | The column is less than or equal to the value. | `{ price: { _lte: 100 } }` |
| `_in` | Scalar and lookup-enum columns (`[T!]`) | The column matches any value in the list. | `{ status: { _in: ["open", "shipped"] } }` |
| `_nin` | Scalar and lookup-enum columns (`[T!]`) | The column matches none of the values in the list. | `{ status: { _nin: ["canceled"] } }` |
| `_contains` | `String` columns | The column contains the literal substring. | `{ name: { _contains: "smith" } }` |
| `_ncontains` | `String` columns | The column does not contain the literal substring. | `{ name: { _ncontains: "test" } }` |
| `_starts_with` | `String` columns | The column starts with the literal prefix. | `{ name: { _starts_with: "A" } }` |
| `_nstarts_with` | `String` columns | The column does not start with the literal prefix. | `{ name: { _nstarts_with: "A" } }` |
| `_ends_with` | `String` columns | The column ends with the literal suffix. | `{ email: { _ends_with: ".com" } }` |
| `_nends_with` | `String` columns | The column does not end with the literal suffix. | `{ email: { _nends_with: ".test" } }` |
| `_icontains` | `String` columns | The column contains the substring, ignoring case. | `{ name: { _icontains: "smith" } }` |
| `_istarts_with` | `String` columns | The column starts with the prefix, ignoring case. | `{ name: { _istarts_with: "a" } }` |
| `_iends_with` | `String` columns | The column ends with the suffix, ignoring case. | `{ email: { _iends_with: ".COM" } }` |
| `_like` | `String` columns | The column matches the raw SQL `LIKE` pattern. | `{ name: { _like: "A%" } }` |
| `_nlike` | `String` columns | The column does not match the raw SQL `LIKE` pattern. | `{ name: { _nlike: "A%" } }` |
| `_null` | Non-enum scalar columns (`Boolean`) | The column is `NULL` (`true`) or `NOT NULL` (`false`). | `{ deleted_at: { _null: true } }` |
| `_between` | Non-enum scalar columns (`[T!]`) | The column falls between two bounds, inclusive. | `{ price: { _between: [10, 50] } }` |
| `_nbetween` | Non-enum scalar columns (`[T!]`) | The column falls outside the inclusive range. | `{ price: { _nbetween: [10, 50] } }` |

`_contains`, `_ncontains`, `_starts_with`, `_nstarts_with`, `_ends_with`, `_nends_with`, `_icontains`, `_istarts_with`, and `_iends_with` escape SQL `LIKE` wildcards (`%`, `_`, `\`, and `[` on SQL Server) so input matches literally. `_contains: "50%"` matches `"50% off"` and skips `"500 off"`, and `_contains: "a_b"` matches only `"a_b"`. `_like` and `_nlike` pass `%` and `_` wildcards through unescaped, so `_like: "50%"` matches both `"50% off"` and `"500 off"`.

Text comparisons (`_contains`, `_starts_with`, `_ends_with`, their negations, `_like`, `_eq`, and `_neq`) follow your database engine and column collation (the database's rules for comparing text). SQL Server and MySQL default collations ignore case, while PostgreSQL's `_contains` is case-sensitive (`_contains: "smith"` matches `"smith"` and skips `"Smith"`). Use `_icontains`, `_istarts_with`, or `_iends_with` for case-insensitive matching: PostgreSQL runs `ILIKE`, and SQL Server, MySQL, and SQLite run `LOWER(column) LIKE LOWER(pattern)` (note that SQLite's `LOWER()` folds ASCII letters only).

Default collations on SQL Server and the `utf8mb4_general_ci` collation on MySQL normally ignore or equate emoji. When your filter value contains an emoji, BifrostQL compares that value exactly, so that only rows with that emoji match: `_icontains: "😀"` matches only rows holding `😀`, `"ABC😀"` still matches `abc😀`, and `_eq: "ab😀"` doesn't match `ab`. When your filter value has no emoji, SQL Server uses the column's own collation, so `_eq: "ab"` matches both `ab` and `a😀b`.

Passing `_in: []` matches no rows, and passing `_nin: []` matches all rows instead of failing on an empty SQL `IN` list. `_between` and `_nbetween` require two inclusive values (`[low, high]`); passing any other count fails execution with a message such as `Operator '_between' requires exactly two values (lower and upper bound); got 1.` For null checks, `_null: true` and `_eq: null` both emit `IS NULL`, and `_null: false` and `_neq: null` both emit `IS NOT NULL`.

### Query errors

See [Error codes](/BifrostQL/reference/graphql-api/#error-codes) for the full code list.

| Error code | When it happens |
|------------|-----------------|
| `ARGUMENTS_OF_CORRECT_TYPE` | The query passes an unknown column (`Argument 'filter' has invalid value. In field 'nope': Unknown field.`), an unknown operator (`In field 'price': [In field '_nope': Unknown field.]`), `not` (`In field 'not': Unknown field.`), or a one-to-many collection (`In field 'orders': Unknown field.`) inside `filter`, returning `data: null` before SQL runs. |
| `BIFROST_EXECUTION_ERROR` | The query passes the wrong number of values in `_primaryKey`. |
| `ACCESS_DENIED` | The query sorts by a parent column blocked by `policy-read-deny`. |
| `DATABASE_ERROR` | The query runs `_search` on SQL Server without a full-text index on the searchable columns. |
| `INVALID_FILTER_OPERATOR` | A programmatic caller or protocol adapter passes an unrecognized operator directly to SQL generation. |

### Optional schema for extended examples

<details>
<summary>SQL Server schema extension for projects and workshops examples</summary>

```sql
CREATE TABLE clients (id INT IDENTITY PRIMARY KEY, name NVARCHAR(100) NOT NULL);
CREATE TABLE projects (id INT IDENTITY PRIMARY KEY, client_id INT NULL REFERENCES clients(id), name NVARCHAR(100) NOT NULL, code NVARCHAR(20) NOT NULL);
CREATE TABLE pins (id INT IDENTITY PRIMARY KEY, project_id INT NOT NULL REFERENCES projects(id), person_id INT NOT NULL);
CREATE TABLE workshops (id INT IDENTITY PRIMARY KEY, title NVARCHAR(100) NOT NULL);
CREATE TABLE sessions (id INT IDENTITY PRIMARY KEY, workshop_id INT NOT NULL REFERENCES workshops(id));
CREATE TABLE entry (id INT IDENTITY PRIMARY KEY, session_id INT NOT NULL REFERENCES sessions(id), score DECIMAL(5,1) NOT NULL, points INT NOT NULL);
INSERT INTO clients (name) VALUES ('Acme'), ('Birch'), ('Cedar');
INSERT INTO projects (client_id, name, code) VALUES (2,'Roof','R1'), (1,'Dock','D1'), (1,'acme shed','S1'), (NULL,'Orphan','O1'), (3,'Fence','F1');
INSERT INTO pins (project_id, person_id) VALUES (3, 1);
INSERT INTO workshops (title) VALUES ('Knots'), ('Maps');
INSERT INTO sessions (workshop_id) VALUES (1), (1), (1), (1);
INSERT INTO entry (session_id, score, points) VALUES (1, 80.0, 1), (2, 95.0, 2);
```

</details>

## Related

- [Full-Text Search](/BifrostQL/guides/full-text-search/): That guide walks through `search` metadata and the per-engine indexes that `_search` requires.
- [Mutations](/BifrostQL/guides/mutations/): Mutations insert, update, upsert, delete, and batch-write rows through the same schema.
- [GraphQL API Contract: Limits](/BifrostQL/reference/graphql-api/#limits): Row ceilings, query depth, and complexity limits live here.
