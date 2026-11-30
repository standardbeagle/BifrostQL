---
title: "Visual SQL Query Builder in the BifrostQL Desktop App"
description: "Design multi-table SQL SELECT queries visually with automatic FK joins, Access-style criteria grids, and dialect-aware parameterized SQL generation."
---

The visual query builder is a Microsoft Access–style query designer available only in the BifrostQL desktop app (`bifrostui`), not in hosted web deployments. You pick tables, configure joins, select columns, and enter sort orders and criteria in a grid. BifrostQL generates a parameterized `SELECT` statement for the active database dialect and runs it in-process over the desktop bridge.

## Build a query

1. Connect to a database in `bifrostui` and click **Query builder** in the top bar (or choose **Edit as query** from a table's menu in the data grid to start from that table).
2. In the left **Tables** palette, click **+** next to two related tables — for example, `dbo.Orders` and `dbo.Customers`.
3. When a single foreign key connects the two tables, the designer adds an `INNER` join automatically in the **Joins** panel. Switch the join dropdown to **LEFT** if you need unmatched rows, or pick a path if multiple foreign-key paths exist.
4. On each table card, check the columns to include in the result — for example, `OrderId`, `Status`, and `Total` from `dbo.Orders`, and `Name` from `dbo.Customers`.
5. In the bottom criteria grid, set **Sort** on `Total` to **Desc**. In the **Criteria** row, type `open` under `Status` (the operator defaults to `_eq`), then type `100` under `Total` and switch its operator to `_gt`. Type the value before choosing an operator: an operator picked on an empty cell resets to `_eq`. In the **or** row below it, type `priority` under `Status`.
6. Click **View SQL** to inspect the generated `SELECT` statement, then click **Run** to execute it into the result grid. Click **Save** or **Save as…** to persist the query to the **Saved queries** rail.

### Example `VisualQuerySpec` and generated SQL

The walkthrough above serializes to this `VisualQuerySpec` payload:

```json
{
  "tables": [
    { "table": "dbo.Orders", "alias": null },
    { "table": "dbo.Customers", "alias": null }
  ],
  "columns": [
    { "table": "dbo.Orders", "column": "OrderId", "alias": null, "show": true, "sort": "none", "sortOrder": null },
    { "table": "dbo.Orders", "column": "Status", "alias": null, "show": true, "sort": "none", "sortOrder": null },
    { "table": "dbo.Orders", "column": "Total", "alias": null, "show": true, "sort": "desc", "sortOrder": 1 },
    { "table": "dbo.Customers", "column": "Name", "alias": null, "show": true, "sort": "none", "sortOrder": null }
  ],
  "joins": [
    {
      "leftTable": "dbo.Orders",
      "leftColumns": ["CustomerId"],
      "rightTable": "dbo.Customers",
      "rightColumns": ["CustomerId"],
      "type": "inner"
    }
  ],
  "filter": {
    "op": "or",
    "children": [
      {
        "op": "and",
        "children": [
          {
            "op": "leaf",
            "criterion": { "table": "dbo.Orders", "column": "Status", "operator": "_eq", "value": "open" }
          },
          {
            "op": "leaf",
            "criterion": { "table": "dbo.Orders", "column": "Total", "operator": "_gt", "value": 100 }
          }
        ]
      },
      {
        "op": "leaf",
        "criterion": { "table": "dbo.Orders", "column": "Status", "operator": "_eq", "value": "priority" }
      }
    ]
  },
  "rowLimit": null
}
```

On SQL Server, `build-sql` returns `{ "sql": "...", "parameters": { ... } }` with the following parameterized query (wrapped across lines here for readability):

```sql
SELECT [t0].[OrderId], [t0].[Status], [t0].[Total], [t1].[Name]
FROM [dbo].[Orders] AS [t0]
INNER JOIN [dbo].[Customers] AS [t1] ON [t0].[CustomerId] = [t1].[CustomerId]
WHERE (([t0].[Status] = @p0 AND [t0].[Total] > @p1) OR [t0].[Status] = @p2)
ORDER BY [t0].[Total] DESC OFFSET 0 ROWS FETCH NEXT 1000 ROWS ONLY
```

```json
{
  "@p0": "open",
  "@p1": 100,
  "@p2": "priority"
}
```

On PostgreSQL, MySQL, and SQLite, the active `ISqlDialect` swaps identifier quoting (`"` or `` ` ``) and pagination (`LIMIT` instead of `OFFSET`/`FETCH`). The designer has no row-limit control and sends `rowLimit: null`, so the builder applies its 1000-row cap. When no sort column is set on SQL Server, the dialect supplies `ORDER BY (SELECT NULL)` to satisfy `OFFSET`/`FETCH` syntax.

## How it fits together

The builder has three layers:

1. **`VisualQuerySpec` contract** — a serializable description of the query (tables, columns, joins, an AND/OR filter tree, sort, row limit). The C# records (`BifrostQL.Core.QueryModel.VisualQuery`) and the TypeScript mirror (`src/BifrostQL.UI/frontend/src/lib/visual-query.ts`) are kept field-for-field identical so the spec round-trips over the bridge with no converters. Enum-like fields (sort, join type, filter op, operator) are plain strings to keep both ends in lockstep.

2. **Server-side SQL generation** — `VisualQueryBuilder.Build(spec, model, dialect)` resolves every table and column against the loaded `IDbModel`, which acts as an allow-list and rejects any name absent from the model. It escapes identifiers and paginates through the active `ISqlDialect`, emitting `INNER JOIN` or `LEFT JOIN` clauses with multi-column `ON` predicates for composite foreign keys. It builds the `WHERE` clause from the filter tree and appends `ORDER BY` with a clamped row limit. Identifiers come from the model and are escaped by the dialect; filter values bind as named parameters (`@p0`, `@p1`, …) rather than being concatenated into SQL text.

3. **The Photino bridge and React designer** — schema discovery, SQL generation, and query execution run over the Photino native bridge (the in-process message channel between the desktop host and its embedded web view) rather than through GraphQL. Three bridge handlers serve the designer:
   - `get-builder-schema` — tables, columns, FK relationships (composite FKs included), and many-to-many bridges from the cached `DbModel`. Tables and columns carry their database names (what the designer builds SQL from) and their `graphQlName`. **Visualize** (for single-table queries without joins), pivot, and dashboard tiles map a saved design onto GraphQL through the GraphQL names, so a sanitized name (`unit-price` → `unit_price`) or a table name repeated across schemas (`dbo.orders` / `sales.orders`) resolves to the right field.
   - `build-sql` — spec → `{ sql, parameters }` for the read-only SQL preview.
   - `build-and-exec` — spec → build → execute → `{ sql, columns, rows, rowsAffected, truncated }`, using the same columnar result shape the raw SQL console renders.

   Saved queries use the host's HTTP `/_saved-objects/query` endpoint to list, load, save, rename, and delete designs. For headless automated testing, starting `bifrostui` with `--enable-http-bridge` exposes the bridge handlers over loopback HTTP (`POST /_bridge/{kind}`, requiring `X-Bifrost-Bridge: 1` and `Content-Type: application/json`); that flag cannot be combined with `--expose` (startup exits with code `2`). Outside the desktop app (or without the testing bridge), the designer displays a notice that it is only available in the BifrostQL desktop app.

### Row limits, timeouts, and validation rules

- **Row cap:** `VisualQueryBuilder.MaxRows` is `1000`. Omitting `rowLimit` or passing `0` or a negative value defaults to `1000`, and values above `1000` clamp to `1000`.
- **Execution timeout and truncation:** `build-and-exec` executes through `RawSqlExecutor.ExecuteAsync` with a 30-second command timeout (`RawSqlQueryResolver.DefaultTimeoutSeconds`) and a 1000-row reader cap (`RawSqlQueryResolver.DefaultMaxRows`). Because the generated SQL already limits the result to 1000 rows, the reader cap is never exceeded: a result of exactly 1000 rows may have been cut off by the builder's limit, and `truncated` stays `false`.
- **Self-joins and aliases:** Every placed table receives a SQL alias (`t0`, `t1`, … when `alias` is omitted). Columns, joins, and criteria reference a table by its `alias` when set, or by its qualified `"schema.name"` otherwise. Adding the same table more than once requires distinct aliases; otherwise `VisualQueryBuilder.Build` throws `Table '<name>' is placed more than once; give each instance a distinct alias.` (or `Duplicate table alias '<alias>'.`). In the designer UI, adding a table again automatically assigns `<name>_2`, `<name>_3`, and so on.
- **Disconnected tables:** `VisualQueryBuilder.Build` starts from the first entry in `tables` and attaches each remaining table in order via a join to an already-joined table. Any unjoined table fails with `Table '<name>' is not connected to the query by any join.`

### Execution and security boundary

`build-and-exec` passes the generated SQL and parameters directly to `RawSqlExecutor.ExecuteAsync` on the desktop app's active database connection. Because execution bypasses the GraphQL pipeline, GraphQL filter transformers (`TenantFilterTransformer`, `SoftDeleteFilterTransformer`) and column read guards (`IColumnReadGuard`) do not apply. Like the raw SQL console, queries run under the permissions of the local connection configured in `bifrostui`.

## FK auto-join

When a related table is added to the canvas, the designer derives candidate `INNER` joins from the foreign-key relationships that `get-builder-schema` returns, in both directions, including composite foreign keys. A single FK path is wired automatically; multiple paths are surfaced as candidates for you to choose. When no direct foreign key exists, the designer checks for many-to-many bridges and offers to join through the junction table; otherwise you can wire a join manually in the **Joins** editor.

Two foreign keys from the same child table to the same parent table (for example a billing and a shipping address) each come back from `get-builder-schema` as their own relationship, so the designer offers both as candidates instead of wiring one.

## The criteria grid

The Access-style bottom grid maps directly to the filter tree: criteria in the same row are `AND`-ed across columns, and each additional **or** row becomes an `OR` group. Sort direction and order drive `ORDER BY`.

The builder supports a 10-operator subset of the [GraphQL filter operators](/BifrostQL/guides/queries/#filter-operators): `_eq`, `_neq`, `_lt`, `_lte`, `_gt`, `_gte`, `_contains`, `_in`, `_between`, and `_null`. GraphQL operators outside this subset (such as `_starts_with`, `_ends_with`, `_like`, `_nin`, `_nbetween`, and `_ncontains`) are rejected by `VisualQueryBuilder.Build`. In the grid, `_in` and `_between` take comma-separated values (sent as JSON arrays in `VisualQuerySpec`, with at least one element for `_in` and exactly two for `_between`); `_null` emits `IS NULL` when `value` is `true` (the grid default) and `IS NOT NULL` when `value` is `false`.

## Scope

The visual query builder targets multi-table `SELECT` queries with joins and persists designs as `type: query` [saved objects](/BifrostQL/concepts/saved-objects/) (`kind: bifrost.visual-query`) through `/_saved-objects/query` (stored on disk beside the vault in `bifrostui`). Reopening a saved query checks it against the live schema and opens drifted designs in a degraded mode: the stored definition is left as it was, and **Run**, **View SQL**, and **Save** stay disabled until you edit the broken references away; see [Saved queries](/BifrostQL/guides/workbench/saved-queries/).

Aggregates (`GROUP BY`/totals), computed expression columns, and action queries (`INSERT`/`UPDATE`/`DELETE`) are out of scope. For arbitrary SQL — including DML/DDL — use the raw [SQL editor](/BifrostQL/guides/workbench/sql-editor/), which shares the same in-process execution path. For server-side grouped totals and cross-tabs over GraphQL, use [aggregate queries](/BifrostQL/guides/aggregate-queries/) and [pivot queries](/BifrostQL/concepts/pivot/).

## Related

- [Desktop app](/BifrostQL/guides/desktop-app/) — installing and running `bifrostui`, including desktop-only bridge panes and `--enable-http-bridge`.
- [Data workbench overview](/BifrostQL/guides/workbench/) — how saved queries feed reports, charts, pivots, and dashboards.
- [Saved queries](/BifrostQL/guides/workbench/saved-queries/) — saving, reopening, renaming, deleting, and handling schema drift.
- [Saved objects](/BifrostQL/concepts/saved-objects/) — the `/_saved-objects` store and optimistic concurrency.
- [SQL editor](/BifrostQL/guides/workbench/sql-editor/) — arbitrary SQL, DML/DDL, and schema autocomplete on the same desktop bridge.
- [Pivot UI](/BifrostQL/guides/workbench/pivot-ui/) — drag-and-drop cross-tab designer over tables and saved queries.
- [Aggregate queries](/BifrostQL/guides/aggregate-queries/) — server-side `GROUP BY` over GraphQL.
