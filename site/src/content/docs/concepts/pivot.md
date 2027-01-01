---
title: "GraphQL Pivot and Cross-Tab Queries for SQL"
description: "Run server-side pivot (cross-tab) queries with the generated <table>Pivot GraphQL field on SQL Server, PostgreSQL, MySQL and SQLite, with tenant-safe filtering."
---

BifrostQL generates a server-side pivot (cross-tab) query for every table through a
schema-generated root field, `<table>Pivot`. The server discovers the distinct
pivot-column values, generates a parameterized cross-tab, and returns the result.
The client never cross-tabs fetched rows itself.

The field calls
[`PivotSqlGenerator.GeneratePivot`](https://github.com/standardbeagle/BifrostQL/blob/main/src/BifrostQL.Core/QueryModel/PivotSqlGenerator.cs),
which emits one portable `CASE WHEN` cross-tab on all four dialects, SQL Server
included. The field name and aggregate-function enum both come from
[`PivotSurface`](https://github.com/standardbeagle/BifrostQL/blob/main/src/BifrostQL.Core/Schema/PivotSurface.cs),
so the SDL and the SQL use the same names.

## The `<table>Pivot` field

```graphql
type database {
  ordersPivot(
    rowKeys: [ordersEnum!]!
    pivotColumn: ordersEnum!
    valueColumn: ordersEnum!
    aggregate: PivotAggregate! = count
    filter: TableFilterordersInput
  ): JSON!
}

enum PivotAggregate { count sum avg min max }
```

- **`rowKeys`** — one or more columns that form the stable left-hand row group.
- **`pivotColumn`** — the column whose distinct values become output columns.
- **`valueColumn`** — the column the aggregate is computed over.
- **`aggregate`** — `count` (default), `sum`, `avg`, `min`, or `max`.
- **`filter`** — the same filter input the row query accepts, restricted to columns on the pivoted table itself.

The three column arguments (`rowKeys`, `pivotColumn`, `valueColumn`) use the
schema-derived column enum (`<table>Enum`), and `aggregate` uses the global
`PivotAggregate` enum, so a caller can never inject an arbitrary identifier into
the generated SQL.

All visible columns of the table appear in `<table>Enum`, regardless of type.
The pivot resolver does not restrict `valueColumn` by data type before building
SQL: `count`, `min`, and `max` work on any column type the database supports,
while `sum` and `avg` over a non-numeric column are engine-specific: engines that
refuse it return a database error, and SQLite returns `0`.

### Example

Cross-tab total order `amount` by `region` (rows) against `quarter` (columns):

```graphql
{
  ordersPivot(
    rowKeys: [region]
    pivotColumn: quarter
    valueColumn: amount
    aggregate: sum
  )
}
```

The result is a `JSON!` scalar with the shape `{ pivotColumn, rowKeys, columns, nullColumn, rows, truncated }`:

```json
{
  "data": {
    "ordersPivot": {
      "pivotColumn": "quarter",
      "rowKeys": ["region"],
      "columns": ["Q1", "Q2", "Q3", "Q4"],
      "nullColumn": null,
      "rows": [
        {
          "region": "east",
          "cells": { "Q1": 12400, "Q2": 15800, "Q3": 14100, "Q4": 19200 }
        },
        {
          "region": "west",
          "cells": { "Q1": 9800, "Q2": 11300, "Q3": 10900, "Q4": 14500 }
        }
      ],
      "truncated": false
    }
  }
}
```

Each entry in `rows` carries its row-key values keyed by GraphQL column name,
plus a `cells` object with one entry per label in `columns`.

To narrow the input rows before discovery and aggregation, pass `filter`. When
matching rows contain a `NULL` pivot value, it appears in `columns` and `cells`
under the literal label `"_null_"`, and `nullColumn` names that label:

```graphql
{
  ordersPivot(
    rowKeys: [region]
    pivotColumn: quarter
    valueColumn: amount
    aggregate: sum
    filter: { status: { _eq: "paid" } }
  )
}
```

```json
{
  "data": {
    "ordersPivot": {
      "pivotColumn": "quarter",
      "rowKeys": ["region"],
      "columns": ["_null_", "Q1", "Q2"],
      "nullColumn": "_null_",
      "rows": [
        {
          "region": "east",
          "cells": { "_null_": 650, "Q1": 12400, "Q2": 15800 }
        }
      ],
      "truncated": false
    }
  }
}
```

## Row ceiling

The cross-tab is a `GROUP BY` over the row keys, so `rowKeys: [id]` yields one
output row per table row. The pivot field has no `limit` or `offset` arguments;
it always obeys the model's [`max-query-rows`](/BifrostQL/reference/metadata-keys/)
ceiling (default 10000, minimum 2). The query fetches at most that many rows,
ordered by the row keys. The last fetched row is a truncation sentinel, so under
the default ceiling a pivot returns at most 9999 rows and sets `truncated: true`
when more rows exist. Narrow the scope with `filter` to see the rest.

## Security: distinct-value discovery is filtered

The column headers are data too: a distinct pivot value must not reveal a row
the caller cannot see.

### Row and column policy scoping

The resolver runs the tenant-isolation, soft-delete, and policy row-scope filter
transformers before the distinct-value discovery query, so a cross-tenant or
filtered-out pivot value never appears as an output column. This is the same
fail-closed filter path the row and
[aggregate](/BifrostQL/guides/aggregate-queries/) queries use.

Every column referenced by `rowKeys`, `pivotColumn`, `valueColumn`, or `filter`
is checked as a predicate column against both the column read guards and the
column filter guards:

- **Policy-denied and masked columns** are refused in every pivot position with:
  `The query references a field that is not permitted by authorization policy.`
- **Encrypted columns** are refused in `rowKeys`, `pivotColumn`, and
  `valueColumn` (and in `filter` unless routed through a blind-index equality
  rewrite) with:
  `A requested column may not be used in a filter, sort, or aggregate.`
- **Relationship filters** are refused because a join across another table would
  make the pivot's `CASE WHEN` and `GROUP BY` columns ambiguous. Passing a
  related-table filter returns:
  `Pivot filters can only reference the pivoted table's own columns, not related tables.`

### Parameterized SQL and positional aliases

Table and column identifiers are schema-derived, and filter values are
parameterized. On every dialect, each non-null pivot value is bound as a SQL
parameter in its own `CASE WHEN` arm and never appears in the SQL text. A `NULL`
pivot value is matched with `IS NULL`, and its label (`"_null_"`) only names the
key in the JSON result.

Output columns are aliased by position (`__pivot_0`, `__pivot_1`, …), so no
pivot value label ever becomes a SQL identifier. Because those positional
aliases are reserved in the result set, a table column named `__pivot_N`
matching any active output position cannot be used in `rowKeys`; passing one
returns:

```text
Pivot row key '<column>' collides with the pivot's reserved column names (__pivot_N).
```

A `pivotColumn` also cannot appear in `rowKeys`; repeating it returns:

```text
Pivot column '<pivotColumn>' must not appear in group-by columns. (Parameter 'groupByColumns')
```

### Label rules

`NULL` pivot values render under the literal label `"_null_"` in `columns` and
`cells`, distinct from the empty string `""`. `nullColumn` is that label when a
`NULL` pivot value is in scope and `null` otherwise, so a client tells the
`NULL` column from a text value `"_null_"` by `nullColumn`, never by the label.

An empty label, a label of any length, and labels that differ only in accents,
kana type, or width each get their own column, matched under the pivot column's
own collation.

Labels that are equal ignoring case (`A` and `a`, or a `NULL` alongside a
literal `"_null_"` value) would name the same result key twice, so the pivot is
refused before execution with:

```text
Pivot of '<pivotColumn>' produces two output columns named '<label>' (two pivot values sharing a label — e.g. a NULL and a literal null label). Filter or rename one of the colliding values before pivoting.
```

## Cardinality cap

A pivot expands one output column per distinct pivot value, so an unbounded
pivot column would generate a runaway-wide result set and SQL statement. The
resolver caps the number of distinct pivot-column values at
`PivotSurface.DefaultMaxPivotColumns` (100). This cap is a compile-time constant
wired directly in `PivotTableResolver` and is not configurable through metadata
or options.

The discovery query fetches at most 101 distinct values (the cap plus one) so
high-cardinality columns are never materialized in full. Above the cap the
resolver returns an error that says how to narrow the pivot, rather than
truncating, because a truncated pivot would silently drop columns and
misrepresent the data:

```text
Pivot column '<pivotColumn>' has more than 100 distinct values in scope, the most one pivot can have. Add a filter to narrow the pivot column, or pivot on a lower-cardinality column.
```

Add a `filter` to narrow the pivot column, or choose a lower-cardinality column.

## Related

- [Aggregate queries](/BifrostQL/guides/aggregate-queries/) — the `GROUP BY`
  companion surface for one row per group.
- [Pivot UI](/BifrostQL/guides/workbench/pivot-ui/) — the drag-and-drop pivot
  designer in the desktop workbench that drives this field.
