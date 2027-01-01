---
title: "GROUP BY Aggregate Queries in BifrostQL"
description: "Run SQL GROUP BY queries (count, distinct count, sum, avg, min, max) on BifrostQL tables with date grains, top-N sorting, paging, and policies."
---

A dashboard needs order counts by status and region, and pulling every row to total them in the browser wastes bandwidth. BifrostQL adds a `<table>Aggregate` field to every table your API shows (except change-history tables) so the database runs `GROUP BY` and returns one row per group. For totals across child rows inside a row query, use [`_agg`](/BifrostQL/guides/queries/#aggregates) instead.

## Group and count rows

These examples run against the `shop` database from the [Quickstart](/BifrostQL/getting-started/). `<table>Aggregate` supports SQL Server, PostgreSQL, MySQL, and SQLite.

Count `orders` by `status` and `region`:

```graphql
{
  ordersAggregate(groupBy: [status, region]) {
    status
    region
    _count
  }
}
```

Response:

```json
{
  "data": {
    "ordersAggregate": [
      { "status": "open", "region": "east", "_count": 1 },
      { "status": "open", "region": "west", "_count": 2 },
      { "status": "shipped", "region": "east", "_count": 1 },
      { "status": "shipped", "region": "west", "_count": 1 }
    ]
  }
}
```

`ordersAggregate` returns a JSON array with no `{ data, total }` wrapper. Every table has `_count` (`Int!`). Without `orderBy`, groups sort ascending by the group keys in the order you list them. Without `limit`, you get at most 100 groups ([Paging](#paging)).

A group row holds only columns listed in `groupBy` or `groupByGrain`, plus aggregate fields. Passing a column that doesn't exist, like `groupBy: [nope]`, fails GraphQL validation.

## Query arguments

| Argument | What it does |
| --- | --- |
| `groupBy` | Groups rows by these columns. |
| `groupByGrain` | Buckets date or date-time columns by period, such as `month` or `day`. |
| `filter` | Filters input rows before grouping using [Queries filter syntax](/BifrostQL/guides/queries/#filtering). |
| `orderBy` | Sorts returned groups by a measure (a calculated value such as `_count` or `_sum { amount }`); `direction` defaults to `asc`. |
| `limit` | Caps the number of returned groups (defaults to `100`); `-1` asks for every group up to the ceiling. |
| `offset` | Skips this many groups before returning results. |

You can select any grouped column, `_count`, and `_countDistinct`; `_sum`, `_avg`, `_min`, and `_max` exist only on tables with a numeric column.

Rows with `NULL` in a group column group together under `null`. A `uniqueidentifier` key comes back in lowercase.

## Distinct counts

Inside `_countDistinct`, pick any column you can group by to count its distinct values (`Int`).

```graphql
{
  ordersAggregate(groupBy: [region]) {
    region
    _count
    _countDistinct { customer_id }
  }
}
```

Response:

```json
{
  "data": {
    "ordersAggregate": [
      { "region": "east", "_count": 2, "_countDistinct": { "customer_id": 1 } },
      { "region": "west", "_count": 3, "_countDistinct": { "customer_id": 2 } }
    ]
  }
}
```

## Filters and whole-table totals

With `groupBy` set, a `filter` that matches no rows returns `[]`. There's no argument for filtering groups after they're counted (SQL `HAVING`), so passing `having` fails GraphQL validation with `Unknown argument 'having' on field 'ordersAggregate' of type 'database'.` Instead, read the groups with `limit: -1` (up to the `max-query-rows` ceiling, `10000` by default; page with `offset` beyond that), then filter in your client.

Omit `groupBy` and `groupByGrain` to summarize all matching rows into one total row:

```graphql
{
  ordersAggregate(filter: { status: { _eq: "open" } }) {
    _count
  }
}
```

On `shop`, this returns `[{"_count": 3}]`. When no rows match, a whole-table query still returns one row with `_count: 0` and `null` sums. Whole-table queries ignore `limit`, `offset`, and `orderBy`.

## Sums and averages

`_sum`, `_avg`, `_min`, and `_max` work on numeric columns only (including integer ID and foreign-key columns), so you can't run `_min` or `_max` on dates or text. Tables without numeric columns omit all four fields. Decimal `_sum` and `_avg` values and `bigint` sums arrive as quoted strings (like `"501.25"` or `"1"`) so clients don't lose digits, while `int` and `float` values (including `int` averages) arrive as JSON numbers.

To try sums, averages, and date grouping on `shop`, add `amount` and `placed_at` to `orders`. This SQL Server script runs in `sqlcmd`; on other engines, the column types and `GO` separators differ:

```sql
ALTER TABLE orders
  ADD amount DECIMAL(10,2) NOT NULL DEFAULT 0,
      placed_at DATETIME2 NULL;
GO
UPDATE orders
  SET amount = id * 100.25,
      placed_at = DATEADD(month, id, '2025-01-05');
GO
```

Restart the host or [reload the schema](/BifrostQL/concepts/schema-generation/#reloading-the-schema), because BifrostQL reads the columns at startup; until then the new fields fail with "Cannot query field".

Query counts, sums, and averages by `status` and `region`:

```graphql
{
  ordersAggregate(groupBy: [status, region]) {
    status
    region
    _count
    _sum { amount }
    _avg { amount }
  }
}
```

The `open` / `west` group returns:

```json
{
  "status": "open",
  "region": "west",
  "_count": 2,
  "_sum": { "amount": "501.25" },
  "_avg": { "amount": "250.625000" }
}
```

SQL Server returned `"250.625000"` here; PostgreSQL returns more decimal places because scale follows the database engine.

## The top groups

Pair `orderBy` with `limit` to pull top-N groups on the database, like the two top-selling products on `shop`:

```graphql
{
  order_itemsAggregate(
    groupBy: [product_id]
    orderBy: [{ measure: sum, column: quantity, direction: desc }]
    limit: 2
  ) {
    product_id
    _sum { quantity }
  }
}
```

Response:

```json
{
  "data": {
    "order_itemsAggregate": [
      { "product_id": 2, "_sum": { "quantity": 4 } },
      { "product_id": 3, "_sum": { "quantity": 3 } }
    ]
  }
}
```

- `measure` takes `count` (with no `column`), `countDistinct` (any column you can group by), or `sum`, `avg`, `min`, and `max` (a numeric column).
- `direction` accepts `asc` (the default) or `desc`, with group keys ascending as tiebreakers.
- An `orderBy` measure doesn't have to appear in the selection set.
- Groups with a `NULL` measure (like a `SUM` over only `NULL` values) sort last in both `asc` and `desc`.

## Paging

Pass `limit` and `offset` (like `limit: 50, offset: 50`) to page groups. Each request runs its own `OFFSET` query with no shared snapshot, so adding or removing an earlier group can shift later pages.

- `limit: 0` with `groupBy` returns `[]`.
- The [`max-query-rows`](/BifrostQL/reference/metadata-keys/#model) ceiling defaults to `10000` and clamps larger `limit` values (including `-1`). Change it with `:root { max-query-rows: 5000 }` under `BifrostQL:Metadata` in `appsettings.json`.
- The ceiling caps returned groups while the database still reads every row `filter` lets through, so narrow large tables with `filter`.

The root field `_maxQueryRows` (`Int!`) reports the active ceiling. To check for another page, request one more group than your page size: for a 50-group page, pass `limit: 51`, and if 51 come back, show 50 and offer a next page. The requested `limit` (page size plus one) has to fit within `_maxQueryRows`, or the extra row is cut off; a `limit` equal to `_maxQueryRows` still works.

## Grouping by a date period

This example uses `placed_at` from [Sums and averages](#sums-and-averages). Grouping on a raw timestamp makes one group per instant, so `groupByGrain` buckets a date or date-time column by period and returns each period's first instant:

```graphql
{
  ordersAggregate(groupByGrain: [{ column: placed_at, grain: month }]) {
    placed_at
    _count
    _sum { amount }
  }
}
```

The first group on `shop` looks like this, followed by the remaining months:

```json
{
  "placed_at": "2025-02-01T00:00:00",
  "_count": 1,
  "_sum": { "amount": "100.25" }
}
```

- `grain` accepts `year`, `quarter`, `month`, `week`, `day`, or `hour`. Weeks start on Monday (ISO 8601), so Sunday `2025-01-05` belongs to the week that starts on Monday, `2024-12-30`.
- The stored value is used as it is, with no conversion to the session's time zone. Offset columns (`datetimeoffset`, `timestamptz`) bucket on UTC, so `2025-01-01 01:30+02:00` falls in `2024`.
- Key formats follow the engine: SQL Server `datetime2` returns `"2025-02-01T00:00:00"` and `datetimeoffset` returns `"2024-01-01T00:00:00+00:00"`; PostgreSQL `date` returns `"2025-01-01"` and `timestamptz` returns `"2024-01-01T00:00:00"`.
- `groupByGrain` combines with `groupBy` (like month by region), and groups sort by their keys unless you pass `orderBy`. Naming the same column in both fails with `Aggregate column 'placed_at' is grouped more than one way; name it once in groupBy or groupByGrain.`
- Tables without a date or date-time column omit `groupByGrain`. Query `_dbSchema { columns { supportsDateGrain } }` to see which columns qualify.

| Engine | Supported `groupByGrain` column types |
| --- | --- |
| SQL Server | `date`, `datetime`, `datetime2`, `smalldatetime`, `datetimeoffset` |
| PostgreSQL | `date`, `timestamp`, `timestamptz` |
| MySQL | `date`, `datetime`, `timestamp` |
| SQLite | `date`, `datetime`, `timestamp` |

## Security and authorization

Tenant-isolation, soft-delete, and policy row-scope filters run before `GROUP BY`, leaving out rows the caller can't read. When every row is soft-deleted, a whole-table query returns `_count: 0` and a grouped query returns `[]`.

Column-level read and filter policies ([Row and column authorization policies](/BifrostQL/guides/authorization/), set under `BifrostQL:Metadata` in `appsettings.json`) check every column a request names in `filter`, `groupBy`, `groupByGrain`, `orderBy`, or an aggregate field. A denied column stops a request only when the request names it. For example, on a table of your own with `policy-actions: read; policy-read-deny: cost` in `BifrostQL:Metadata`, `_sum { amount }` succeeds while referencing `cost` fails. Always include `policy-actions: read` on that table rule, because `policy-read-deny` alone denies every read on the table.

`deny-mode: null` returns `null` for a column the caller may not read instead of refusing, but aggregates refuse such a column.

## Errors

| Error | Cause and fix |
| --- | --- |
| Request refused before SQL runs, naming the column and what a group row can hold | The query selected a column not listed in `groupBy` or `groupByGrain`. Add that column to `groupBy` (or `groupByGrain`), or remove it from the selection. |
| `Aggregate query selects no aggregate data; request at least one of a groupBy column, _count, or a _sum/_avg/_min/_max/_countDistinct value.` | The query selected no data fields (such as only `__typename`). Add a grouped column, `_count`, or another aggregate field. |
| `Aggregate count <count> exceeds the Int range of the _count field.` | A group has more rows than a 32-bit signed `Int!` can hold. Narrow the query with `filter` or finer grouping. |
| `orderBy measure 'count' takes no column on aggregate of 'orders'.` | The query passed `column` with `measure: count`. Remove `column` from that `orderBy` entry. |
| `orderBy measure 'sum' needs a numeric column; 'status' is not one on aggregate of 'orders'.` | The query passed a non-numeric column to `sum`, `avg`, `min`, or `max`. Pick a numeric column or switch to `countDistinct`. |
| `Access denied by authorization policy.` (`ACCESS_DENIED`) | The caller lacks table read permission. Grant read access on the table policy. |
| `The query references a field that is not permitted by authorization policy.` (`ACCESS_DENIED`) | The query named a denied column in `filter`, `groupBy`, `groupByGrain`, `orderBy`, or an aggregate field. Remove that column from the request. |
| `A requested column may not be used in a filter, sort, or aggregate.` | The query named an encrypted column in a filter, sort, or aggregate. Remove it from the request. |

## Related

- [Pivot / cross-tab queries](/BifrostQL/concepts/pivot/): when you want one output column per distinct value instead of one row per group.
- [Row and column authorization policies](/BifrostQL/guides/authorization/): setting up table access, row scopes, and denied columns in metadata.
- [Chart panel](/BifrostQL/guides/workbench/charts/) and [grid grouping](/BifrostQL/guides/workbench/grouping/): charting or grouping results in the desktop workbench.

Source: [`AggregateSurface.cs`](https://github.com/standardbeagle/BifrostQL/blob/main/src/BifrostQL.Core/Schema/AggregateSurface.cs), [`AggregateTableResolver.cs`](https://github.com/standardbeagle/BifrostQL/blob/main/src/BifrostQL.Core/Resolvers/AggregateTableResolver.cs).
