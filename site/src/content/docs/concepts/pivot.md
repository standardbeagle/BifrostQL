---
title: "GraphQL Pivot and Cross-Tab Queries for SQL"
description: "Run server-side cross-tab queries with the generated <table>Pivot GraphQL field, with tenant-scoped columns, parameterized SQL, and built-in caps."
---

Your dashboard needs order counts by `region` across `status` without pulling raw rows into the client to reshape them. BifrostQL generates a `<table>Pivot` GraphQL root field for every table, except tables that store [change history](/BifrostQL/concepts/temporal-history/), and runs the cross-tab in SQL. If you want one flat row per group instead of dynamic columns, use [Aggregate queries](/BifrostQL/guides/aggregate-queries/).

## Run a pivot query

These examples use the `shop` database from the [Quickstart](/BifrostQL/getting-started/). To count `orders` by `region` across `status`, query `ordersPivot`:

```graphql
{
  ordersPivot(rowKeys: [region], pivotColumn: status, valueColumn: id)
}
```

```json
{
  "data": {
    "ordersPivot": {
      "pivotColumn": "status",
      "rowKeys": ["region"],
      "columns": ["open", "shipped"],
      "nullColumn": null,
      "rows": [
        { "region": "east", "cells": { "open": 1, "shipped": 1 } },
        { "region": "west", "cells": { "open": 2, "shipped": 1 } }
      ],
      "truncated": false
    }
  }
}
```

The field returns one JSON value, so the query has no selection set; [`nullColumn`](#labels-and-null-values) and [`truncated`](#row-ceiling) are explained further down.

`rowKeys` become the rows, `pivotColumn` becomes the headers, and `valueColumn` is what each cell counts or sums (`count` needs one too). `aggregate` defaults to `count`. The first query fetches the distinct `status` values. The second runs one portable `CASE WHEN` query across all dialects (two SQL round trips).

Each entry in `rows` includes its `rowKeys` columns plus a `cells` map with one key per label in `columns`. Duplicate columns in `rowKeys` collapse into one, and putting `pivotColumn` inside `rowKeys` is refused. When no rows match, `columns` and `rows` come back as `[]`.

To narrow rows before the first query and aggregation, add `filter` on columns of the pivoted table. Passing `filter: { status: { _eq: "shipped" } }` shrinks `columns` to `["shipped"]`, with `1` for `east` and `1` for `west`. Filtering through a related table is refused with `Pivot filters can only reference the pivoted table's own columns, not related tables.`

### Sums and decimals

This SQL Server script adds `amount` and `quarter` to `orders` and changes the `shop` database, so run it on a copy if you use `shop` for other pages (`GO` is for `sqlcmd` or SSMS):

```sql
ALTER TABLE orders ADD amount DECIMAL(10,2) NOT NULL DEFAULT 0, quarter NVARCHAR(10) NULL;
GO
UPDATE orders SET amount = id * 100.25, quarter = CHOOSE(id, 'Q1','Q1','Q2','Q2',NULL);
```

Restart the host before you query, then sum `amount` by `region` across `quarter`:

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

```json
{
  "data": {
    "ordersPivot": {
      "pivotColumn": "quarter",
      "rowKeys": ["region"],
      "columns": ["_null_", "Q1", "Q2"],
      "nullColumn": "_null_",
      "rows": [
        { "region": "east", "cells": { "_null_": 501.25, "Q1": 200.5, "Q2": null } },
        { "region": "west", "cells": { "_null_": null, "Q1": 100.25, "Q2": 701.75 } }
      ],
      "truncated": false
    }
  }
}
```

Empty cells return `null` for `sum` and `0` for `count`. `DECIMAL` cells come back as JSON numbers (`501.25`), so use [Aggregate queries](/BifrostQL/guides/aggregate-queries/) when you need exact decimal strings for money.

Passing a non-numeric `valueColumn` to `sum` is refused on every engine with `Pivot value 'quarter' is not a number, so it cannot be summed. Choose a numeric value column, or count, min or max it.` Using `avg` returns the same message with `averaged` in place of `summed`, while `count`, `min`, and `max` accept non-numeric columns, including text.

## Labels and NULL values

When matching rows have a `NULL` in `pivotColumn`, BifrostQL labels that column `"_null_"` and sets `nullColumn` to `"_null_"` (otherwise `nullColumn` is `null`). Check `nullColumn` in your client rather than matching the string `"_null_"`.

An empty string `""` gets its own column distinct from `NULL`. On PostgreSQL, a date pivot column produces string labels like `"2024-12-30"`.

Your database's collation controls which distinct pivot values reach the cross-tab:

- **Accent differences:** Values such as `é` and `e` get separate columns when the column's collation distinguishes them.
- **Case-insensitive collations:** Under a case-insensitive collation like SQL Server's default, `DISTINCT` merges `a` and `A` into one column without error.
- **Colliding labels:** BifrostQL compares labels without regard to case, so two distinct values that differ only in case (such as `a` and `A` on PostgreSQL) are refused, and a `NULL` alongside a literal `"_null_"` is refused too. The error names both causes so you can filter or rename one of the values.

## Security and filtering

Column headers reveal data too, so the rows in scope are only the ones you may read. Tenant isolation, soft delete, and [authorization policies](/BifrostQL/guides/authorization/) run before the first query, so a cross-tenant, filtered-out, or soft-deleted value never appears as a column header.

A column you may not read can't be used in any argument (`rowKeys`, `pivotColumn`, `valueColumn`, or `filter`):

- **Denied and masked columns:** Columns blocked or masked by policy are refused in every argument with `The query references a field that is not permitted by authorization policy.`
- **Encrypted columns:** Encrypted columns are refused with `A requested column may not be used in a filter, sort, or aggregate.`, except for equality filters backed by a [blind index](/BifrostQL/concepts/field-encryption/).

Column arguments accept only the table's generated `<table>Enum` of visible columns (excluding GraphQL-reserved names starting with `__`), so callers can't pass arbitrary column names. Pivot values from the first query are bound as SQL parameters, and SQL output columns are aliased by position in [`PivotSqlGenerator.cs`](https://github.com/standardbeagle/BifrostQL/blob/main/src/BifrostQL.Core/QueryModel/PivotSqlGenerator.cs), so no pivot value ever becomes a SQL identifier.

## Row ceiling

`<table>Pivot` has no `limit` or `offset` arguments, and passing `limit` fails validation with `Unknown argument 'limit' on field 'ordersPivot' of type 'database'.`

Instead, every pivot obeys the model's [`max-query-rows`](/BifrostQL/reference/metadata-keys/) ceiling (default `10,000`, minimum `2`). Of the `10,000` rows read at the default ceiling, the last is only a signal that there are more, so you get up to `9,999` rows and `truncated: true` when more exist. For example, with `max-query-rows: 3` and three groups or more, you get `2` rows and `truncated: true`. If `truncated` is `true`, pivot a smaller part (one region, one year) with a `filter` that the row keys support, so each group is still complete.

## Cardinality cap

Each distinct pivot value adds an output column, so BifrostQL caps distinct values at `100`, a compile-time constant ([`PivotSurface.DefaultMaxPivotColumns`](https://github.com/standardbeagle/BifrostQL/blob/main/src/BifrostQL.Core/Schema/PivotSurface.cs)) that isn't configurable.

The first query fetches at most `101` distinct values and refuses anything above `100` (instead of dropping columns) with `Pivot column '<pivotColumn>' has more than 100 distinct values in scope, the most one pivot can have. Add a filter to narrow the pivot column, or pivot on a lower-cardinality column.`

## Field reference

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

| Argument | Purpose |
| --- | --- |
| `rowKeys` | These columns group the output rows. |
| `pivotColumn` | This column's distinct values become the output column headers. |
| `valueColumn` | The aggregate runs over this column. |
| `aggregate` | This chooses the aggregation function for `valueColumn`. |
| `filter` | This narrows rows on the pivoted table. |

## Related

- [Aggregate queries](/BifrostQL/guides/aggregate-queries/): flat grouped results when you don't need dynamic columns.
- [Pivot UI](/BifrostQL/guides/workbench/pivot-ui/): visual cross-tab queries in the desktop workbench.
- [Metadata keys](/BifrostQL/reference/metadata-keys/): `max-query-rows` and the tenant, soft-delete, and encryption rules that scope pivots.
