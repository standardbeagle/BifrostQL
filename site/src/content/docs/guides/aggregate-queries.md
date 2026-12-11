---
title: "GraphQL GROUP BY Aggregate Queries in BifrostQL"
description: "Run server-side SQL GROUP BY queries with count, count distinct, sum, avg, min, and max through BifrostQL's <table>Aggregate GraphQL field, with date-period grouping, top-N ordering, paging and security filters."
---

Every published table (except change-history target tables) gets a
grouped-aggregate root field, `<table>Aggregate`, that runs `GROUP BY` with
`count`, `sum`, `avg`, `min`, and `max` on the server and returns one row per
group. Use it for totals, breakdowns, and count cards instead of summing page
rows on the client.

For per-row rollups across a nested foreign-key relationship inside a row query,
use the row-level [`_agg`](/BifrostQL/guides/queries/#aggregates) field instead;
`<table>Aggregate` summarizes a single table directly without a row wrapper.

## The `<table>Aggregate` field

```graphql
type database {
  ordersAggregate(
    limit: Int
    offset: Int
    filter: TableFilterordersInput
    groupBy: [ordersEnum!]
    # only when the table has a date or date-time column
    groupByGrain: [orders_groupByGrain!]
    orderBy: [orders_aggregateOrder!]
  ): [orders_aggregate!]!
}

input orders_groupByGrain {
  column: orders_dateColumnEnum!   # the table's date and date-time columns
  grain: DateGrain!                # year | quarter | month | week | day | hour
}

input orders_aggregateOrder {
  measure: AggregateMeasure!       # count | countDistinct | sum | avg | min | max
  column: ordersEnum               # every measure but count names a column
  direction: AggregateDirection! = asc
}

type orders_aggregate {
  # one nullable group-key field per visible column
  status: String
  region: String
  # count of rows in the group
  _count: Int!
  # value op groups (present only when the table has numeric columns)
  _sum: orders_aggregateFields
  _avg: orders_aggregateFields
  _min: orders_aggregateFields
  _max: orders_aggregateFields
  # COUNT(DISTINCT col), one Int field per visible column
  _countDistinct: orders_countDistinctFields
}

type orders_aggregateFields {
  amount: Decimal   # a decimal column
  units: Decimal    # a bigint column
  quantity: Float   # an integer column
}
```

- **`groupBy`** takes a list of the schema-derived column enum
  (`<table>Enum`), so a caller can never pass a name that is not a real,
  visible column. Only columns supplied in `groupBy` carry values on each group
  row; selecting any other column on `<table>_aggregate` throws
  `Aggregate field '<column>' is not in groupBy; only grouped columns, _count, and selected _sum/_avg/_min/_max/_countDistinct may be read on a group row.`.
  Selecting no group keys, no `_count`, and no value columns throws
  `Aggregate query selects no aggregate data; request at least one of a groupBy column, _count, or a _sum/_avg/_min/_max/_countDistinct value.`.
- **`_count`** is always available and returns a GraphQL `Int!` (32-bit signed
  integer). If a group exceeds `Int32.MaxValue` (`2,147,483,647`), execution
  fails with
  `Aggregate count <count> exceeds the Int range of the _count field.`.
- **`_countDistinct`** counts the distinct non-null values of each selected
  column in the group (`COUNT(DISTINCT col)`), as an `Int`: customers, not
  orders. Any visible column can be counted; the same `Int` range rule applies,
  naming `_countDistinct`.
- **`_sum` / `_avg` / `_min` / `_max`** are only emitted when the table has at
  least one numeric column; each resolves to an object with one field per
  numeric column. A `decimal`/`numeric`/`money` or `bigint` column's field is
  `Decimal`, so its totals arrive as exact decimal strings; every other numeric
  column's field is `Float` (JSON numbers). `_min` and `_max` cover numeric
  columns only; date and string columns are not supported.

### Example

Count orders and total their amount, broken down by status and region:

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

Response:

```json
{
  "data": {
    "ordersAggregate": [
      {
        "status": "open",
        "region": "us-east",
        "_count": 42,
        "_sum": { "amount": "12450.00" },
        "_avg": { "amount": "296.428571" }
      },
      {
        "status": "shipped",
        "region": "eu-west",
        "_count": 118,
        "_sum": { "amount": "38910.50" },
        "_avg": { "amount": "329.75" }
      }
    ]
  }
}
```

`ordersAggregate` returns an array directly rather than the `{ data, total }`
wrapper used by row queries. `_count` is a JSON integer, `Decimal` fields such
as `amount` arrive as quoted decimal strings, and `Float` fields (such as
`quantity` in the schema above) arrive as JSON numbers.

### Filtering before grouping

Pass `filter` with the same `TableFilter<table>Input` syntax row queries use.
When `groupBy` is set and no rows match the filter, the field returns `[]`:

```graphql
{
  ordersAggregate(
    filter: { status: { _eq: "shipped" } }
    groupBy: [region]
  ) {
    region
    _count
    _sum { amount }
    _avg { quantity }
  }
}
```

```json
{
  "data": {
    "ordersAggregate": [
      {
        "region": "eu-west",
        "_count": 118,
        "_sum": { "amount": "38910.50" },
        "_avg": { "quantity": 3.5 }
      },
      {
        "region": "us-east",
        "_count": 64,
        "_sum": { "amount": "21040.00" },
        "_avg": { "quantity": 2.75 }
      }
    ]
  }
}
```

### Whole-table aggregate (no `groupBy`)

Omit `groupBy` to summarize all matching rows into a single result row for
count cards and totals:

```graphql
{
  ordersAggregate(filter: { status: { _eq: "open" } }) {
    _count
    _sum { amount }
  }
}
```

```json
{
  "data": {
    "ordersAggregate": [
      {
        "_count": 42,
        "_sum": { "amount": "12450.00" }
      }
    ]
  }
}
```

When no rows match the filter, a query without `groupBy` still returns one row
with `_count: 0` and `null` for each selected `_sum`, `_avg`, `_min`, or `_max`
column.

## Paging the groups

`limit` and `offset` page the group window, ordered ascending by the `groupBy`
columns in request order. Ordering is deterministic while the matching groups
stay unchanged, so consecutive pages do not overlap on a static result set;
because each request runs its own `OFFSET` query without a shared snapshot,
inserting or removing an earlier group between requests can shift the next
page:

```graphql
{
  ordersAggregate(groupBy: [status, region], limit: 50, offset: 50) {
    status
    region
    _count
  }
}
```

Rows with `NULL` in a `groupBy` column collapse into their own group whose key
field is `null` in the response. There is no `HAVING` filter.

A group key is answered in the column's own GraphQL type, as a row read of the
column answers it. A `uuid` (PostgreSQL) or `uniqueidentifier` (SQL Server)
key is lower-case text, and a `date` column that maps to `String` reads as
`yyyy-MM-dd`, so a key from `ordersAggregate(groupBy: [customer_id])` matches
the `customer_id` the rows carry and can be merged with them by value.

The window is bounded whether or not the caller asks for it. A `groupBy` on a
high-cardinality column — `groupBy: [id]` is one group per row — would
otherwise read the whole table through the aggregate surface:

- With no `limit`, the aggregate returns at most 100 groups, the same default
  a row query takes.
- With `groupBy` set, `limit: 0` returns an empty array `[]`.
- `limit` is clamped by the model's
  [`max-query-rows`](/BifrostQL/reference/metadata-keys/#model) ceiling
  (default 10000), set in `BifrostQL:Metadata` with
  `:root { max-query-rows: 5000 }`. A caller may narrow the window; a `limit`
  above the ceiling, and the no-limit sentinel `limit: -1`, clamp back to it.
  A ceiling lower than 100 also lowers the default.
- The root field `_maxQueryRows: Int!` reports the ceiling, so a client can
  ask for one group more than it shows (at most `_maxQueryRows`) and read the
  extra group as "more groups match".
- An aggregate with no `groupBy` or `groupByGrain` returns one whole-table
  row and ignores `limit`, `offset` and `orderBy`.

### Top-N: ordering by a measure

`orderBy` orders the groups by a measure before the group keys, which stay the
tiebreak. With `limit` it is a top-N, computed by the database:

```graphql
{
  # the ten products with the highest revenue
  orderLinesAggregate(
    groupBy: [product_id]
    orderBy: [{ measure: sum, column: amount, direction: desc }]
    limit: 10
  ) {
    product_id
    _sum { amount }
  }
}
```

- `measure` is `count` (no `column`), `countDistinct` (any visible column), or
  `sum`, `avg`, `min`, `max` (a numeric column, as under `_sum`). A wrong pairing
  is refused before any SQL runs: `orderBy measure 'count' takes no column ...`,
  `orderBy measure 'sum' needs a numeric column; ...`.
- The measure does not have to be selected.
- Groups whose measure is `NULL` (a `SUM` over only `NULL` values) come last in
  both directions, on every engine.
- Several entries order by each in turn. The `limit` ceiling below applies
  unchanged, so ask for one group past the N you show to learn whether more
  exist.

## Grouping by a date period

A `groupBy` on a timestamp is one group per distinct instant, which no chart can
draw. `groupByGrain` groups a date or date-time column by the period it falls in
instead, and each group's key is the first instant of that period:

```graphql
{
  ordersAggregate(
    groupByGrain: [{ column: placed_at, grain: month }]
    limit: 101
  ) {
    placed_at       # "2025-04-01T00:00:00" for every order placed in April 2025
    _count
    _sum { amount }
  }
}
```

- `grain` is `year`, `quarter`, `month`, `week`, `day` or `hour`. A week starts
  on Monday (ISO 8601): Sunday 2025-01-05 is in the week of Monday 2024-12-30.
- `column` lists only the table's visible date and date-time columns (each
  engine's own types: `date`, `datetime`, `datetime2`, `smalldatetime`,
  `datetimeoffset` on SQL Server; `date`, `timestamp`, `timestamptz` on
  PostgreSQL; `date`, `datetime`, `timestamp` on MySQL and SQLite). A table
  without one has no `groupByGrain` argument. `_dbSchema` reports each column's
  `supportsDateGrain`.
- Values are bucketed as stored, never shifted through the session's time zone.
  A column that carries an offset (`datetimeoffset`, `timestamptz`) is bucketed
  on its UTC instant: 01:30 on New Year's Day at `+02:00` is in the previous year.
- The key reads back in the column's own field type: a `DateTime` value, or ISO
  text on a string-typed field (`2025-04-01` for a `date` column,
  `2025-04-01T00:00:00` otherwise).
- `groupByGrain` combines with `groupBy` (month by region); one column may be
  grouped only one way. Groups are ordered by the keys, oldest period first,
  after any `orderBy` measures.

## Security: filters apply before grouping

Rows excluded by tenant-isolation, soft-delete, and policy row-scope filter
transformers are excluded from the aggregate. The resolver applies the same
transformer-derived filters as the row query before the `GROUP BY`, so a count
or sum can never include rows the caller cannot read. When table-level read
access is denied, execution fails with `Access denied by authorization policy.`
(`extensions.code: ACCESS_DENIED`).

Column-level read guards (`IColumnReadGuard`, see
[Row and column authorization policies](/BifrostQL/guides/authorization/)) and
filter guards (`IColumnFilterGuard`) are enforced against `filter`, `groupBy`,
`groupByGrain`, `orderBy`, `_countDistinct`
and `_sum`/`_avg`/`_min`/`_max` columns. A column denied by policy — including
a column configured with `deny-mode: null` for row masking — is refused with
`The query references a field that is not permitted by authorization policy.`
(`extensions.code: ACCESS_DENIED`). An encrypted column used in `groupBy` or an
aggregate value op is refused with
`A requested column may not be used in a filter, sort, or aggregate.`
(`extensions.code: ACCESS_DENIED`).

Only the sub-fields the client selects under each op group are aggregated and
guarded. For example, if a caller can read `amount` but is denied `cost`,
selecting `_sum { amount }` succeeds because `cost` is neither computed nor
checked; selecting `_sum { cost }`, `_countDistinct { cost }`, `groupBy: [cost]`
or an `orderBy` on `cost` is refused: a top-N order reveals the values as
surely as a sum.

All identifiers are schema-derived and all values are parameterized; no
user-supplied string is ever concatenated into the generated SQL. A
`groupBy` value or value sub-field that is not a column of the table fails
GraphQL validation before any SQL is built.
The field works on SQL Server, PostgreSQL, MySQL, and SQLite.

## Related

- [Filtering, sorting, and paging](/BifrostQL/guides/queries/#aggregates) —
  per-row `_agg` rollups across foreign-key relationships inside a row query.
- [Pivot / cross-tab queries](/BifrostQL/concepts/pivot/) — one output column
  per distinct value instead of one row per group.
- [Row and column authorization policies](/BifrostQL/guides/authorization/) —
  `policy-row-scope`, `policy-read-deny`, and `read-requires` enforcement.
- [Chart panel](/BifrostQL/guides/workbench/charts/) and
  [grid grouping](/BifrostQL/guides/workbench/grouping/) — desktop workbench
  surfaces that consume this field.

Source: [`AggregateSurface.cs`](https://github.com/standardbeagle/BifrostQL/blob/main/src/BifrostQL.Core/Schema/AggregateSurface.cs), [`AggregateTableResolver.cs`](https://github.com/standardbeagle/BifrostQL/blob/main/src/BifrostQL.Core/Resolvers/AggregateTableResolver.cs).
