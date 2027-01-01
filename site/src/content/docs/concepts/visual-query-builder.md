---
title: "Visual SQL Query Builder in the BifrostQL Desktop App"
description: "Build multi-table SQL SELECT queries visually in bifrostui with automatic foreign-key joins, an Access-style criteria grid, and parameterized SQL."
---

When you need joined rows across related tables without writing `JOIN` clauses by hand, the BifrostQL desktop app (`bifrostui`) includes a visual SQL query builder. You pick tables, check columns, and fill in a Microsoft Access-style criteria grid, and the builder generates and runs a parameterized `SELECT` statement for your database engine.

The builder reads the database directly through `bifrostui`'s active connection and skips the GraphQL pipeline. Tenant filters, soft-delete filters, and column read guards of the API don't apply here, so every query runs under your local database connection's permissions. If a query needs to respect those rules, run it through [GraphQL queries](/BifrostQL/guides/queries/) instead.

The builder works only in `bifrostui`; in a hosted web deployment, the **Query builder** button still appears in the header, and opening it shows `The visual query builder is only available in the BifrostQL desktop app.` It handles `SELECT` queries with joins. For `GROUP BY` totals, computed columns, or `INSERT`/`UPDATE`/`DELETE`, use the [SQL editor](/BifrostQL/guides/workbench/sql-editor/). For server-side grouped totals or cross-tabs over GraphQL, use [aggregate queries](/BifrostQL/guides/aggregate-queries/) or [pivot queries](/BifrostQL/concepts/pivot/).

## Build a query

Suppose you're working with the sample shop database on SQL Server and want to answer one question: *Which orders are open in the west, or already shipped anywhere?* You'll join `orders` and `customers` so each matching order comes back with its customer's name.

1. Run [shop.sql](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/quickstart/db/shop.sql) in an empty SQL Server database named `shop`, start `bifrostui`, and connect to `shop` (see the [desktop app guide](/BifrostQL/guides/desktop-app/) for setup). Click **Query builder** in the top bar.

2. In the left **Tables** palette, click **+** (`Add Orders`) next to **Orders**, then click **+** (`Add Customers`) next to **Customers**. Because one foreign key connects those tables, the **Joins** panel adds an `INNER` join automatically: `Orders.customer_id = Customers.id`.

3. On the **Orders** card, check `id`, `region`, and `status`. On the **Customers** card, check `name`. If you try to run a query with no columns checked, the builder stops with `Query must show at least one column.`

4. In the bottom criteria grid, set **Sort** on `id` to **Desc**. In the **Criteria** row, leave the operator on `= equals`, type `west` under `region`, and type `open` under `status`. In the **or** row below it, type `shipped` under `status` so shipped orders match in any region. Leave **Row limit** blank (placeholder `server cap`); see [Row limits and timeouts](#row-limits-and-timeouts) for how the cap works.

5. Click **View SQL** to inspect the parameterized query before you run it. On SQL Server, the builder returns this `SELECT` statement (wrapped across lines here for readability):

   ```sql
   SELECT [t0].[id], [t0].[region], [t0].[status], [t1].[name]
   FROM [dbo].[orders] AS [t0]
   INNER JOIN [dbo].[customers] AS [t1] ON [t0].[customer_id] = [t1].[id]
   WHERE (([t0].[region] = @p0 AND [t0].[status] = @p1) OR [t0].[status] = @p2)
   ORDER BY [t0].[id] DESC OFFSET 0 ROWS FETCH NEXT 1001 ROWS ONLY
   ```

   Those three filter values bind as named parameters instead of going into the SQL text: `@p0` is `west`, `@p1` is `open`, and `@p2` is `shipped`.

   The `OFFSET 0 ROWS FETCH NEXT 1001 ROWS ONLY` clause comes from the default [row limit](#row-limits-and-timeouts): the cap is 1,000 rows, and the builder asks for one more to know whether there are more rows. On PostgreSQL, MySQL, and SQLite, the active dialect swaps identifier quoting (`"` or `` ` ``) and uses `LIMIT` pagination.

6. Click **Run** to execute the query into the result grid. On `shop.sql`, the grid reports `4 rows`:

   | `id` | `region` | `status` | `name` |
   | --- | --- | --- | --- |
   | 4 | west | open | Ada Park |
   | 3 | west | shipped | Chloe Webb |
   | 2 | east | shipped | Ben Ortiz |
   | 1 | west | open | Ada Park |

   Ben Ortiz's `east` order is in the result because the **or** row is its own filter group: it matches any `shipped` order regardless of region, while the first row requires both `west` and `open`.

   If you edit the design after running it, the result area warns `The design changed since this ran. Run it again to see its SQL and rows.`

7. Click **Save** (or **Save as…**). In the **Save query as** dialog, type `Open west orders` in **Query name** and save it to the **Saved queries** rail.

   Charts, pivots, dashboard tiles, and reports all take a saved query over one table with no joins; a query over several tables is for running, saving, and exporting here. On a single-table query, **Visualize** opens a chart directly; with two tables on the canvas, **Visualize** stays disabled and hovering shows `Charts require one source table and no joins`.

## How joins work

When you add a table to the canvas, the builder checks foreign keys in the loaded database schema in both directions, including composite (multi-column) foreign keys.

- **Single foreign key**: The builder adds an `INNER` join automatically and emits a multi-column `ON` clause when the foreign key is composite.
- **Multiple foreign keys**: When two or more foreign keys connect the same pair of tables, the builder lists each path instead of guessing. For example, if you add a `gifts` table whose `buyer_id` and `receiver_id` both reference `customers.id`, adding **Gifts** and **Customers** shows `Multiple join paths — pick one:` with `Gifts.buyer_id = Customers.id`, `Gifts.receiver_id = Customers.id`, and **Dismiss**.
- **Many-to-many bridges**: When no direct foreign key connects two tables, the builder looks for a junction table between them. If you run [growing-shop.sql](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/erd/db/growing-shop.sql) after `shop.sql` and add **Products** and **Tags**, the builder offers `via dbo.product_tags`; accepting that offer adds the junction table and wires both joins so the query runs.
- **Manual joins**: When no foreign key or bridge connects two tables, click **Add join** in the **Joins** panel to pick the join columns yourself.

In the **Joins** panel, each join's dropdown switches between **INNER** (matching rows only) and **LEFT** (every row of the join's left table, including unmatched rows), and clicking `×` removes the join.

A table is joined once something already in the query connects to it, whatever order the joins are listed in. If any table on the canvas has no join path tying it to the rest of the query, running it fails with `Table '<name>' is not connected to the query by any join.`

For self-joins, you can add the same table to the canvas more than once. The builder gives the second copy its own table alias (`orders_2`) so your columns, joins, and filters can tell the two cards apart.

## Criteria grid and filter operators

The bottom grid maps straight to the query's `WHERE` and `ORDER BY` clauses. Criteria in the same row combine with `AND` across columns, and each **or** row starts a separate `OR` group. You can pick an operator before or after typing a value, and your choice stays put when you type.

Sort direction and sort order drive `ORDER BY`. When you leave every sort unset on SQL Server, the dialect supplies `ORDER BY (SELECT NULL)` because SQL Server requires an `ORDER BY` clause for `OFFSET`/`FETCH`.

The builder supports a 10-operator subset of the [GraphQL filter operators](/BifrostQL/guides/queries/#filter-operators) and rejects any operator outside this list.

| Grid label | Operator | Meaning |
| --- | --- | --- |
| `= equals` | `_eq` | The column equals the value (the default). |
| `≠ not equal` | `_neq` | The column differs from the value. |
| `< less than` | `_lt` | The column is below the value. |
| `≤ at most` | `_lte` | The column is at or below the value. |
| `> greater than` | `_gt` | The column is above the value. |
| `≥ at least` | `_gte` | The column is at or above the value. |
| `contains` | `_contains` | The text contains the substring. |
| `is one of` | `_in` | You enter comma-separated choices. |
| `between` | `_between` | You enter two comma-separated endpoints. |
| `is null` | `_null` | The value box stays disabled and checks `IS NULL`; a raw JSON spec can send `false` for `IS NOT NULL`. |

## Row limits and timeouts

Leaving **Row limit** blank enforces a 1,000-row cap. The builder asks the database for 1,001 rows, returns at most 1,000, and displays `1,000 rows (truncated)` when more than 1,000 rows match.

- **Custom row limit**: Typing a positive whole number such as `2` emits that limit directly (for example, `FETCH NEXT 2 ROWS ONLY` on SQL Server). Values above `1000` are reduced to `1000`.
- **Invalid row limits**: Typing `0` or text that isn't a number is refused and keeps whatever was already in the box. A blank box stays blank, while changing `2` to `0` shows `Row limit must be a whole number of at least 1, or blank. Keeping 2.`
- **Raw JSON specs**: In a `VisualQuerySpec` payload, omitting `rowLimit` or sending `0` or a negative number uses the 1,000-row cap.

Each query runs with a 30-second SQL command timeout.

## SQL safety

The builder checks every table and column name against the loaded database schema and rejects any name missing from the model. The active dialect quotes every identifier, and filter values always bind as named parameters instead of going into the SQL text.

## Saved queries

Saved queries appear in the **Saved queries** rail beside the builder, where you can reopen, rename, or delete them. The toolbar displays the open query's name (or `Untitled query` for an unsaved design) and shows a dot with the tooltip `Unsaved changes` while you have unsaved edits.

You can also start a design from the data grid by choosing **Edit as query** in a table's `Actions for <Table>` menu. If an unsaved design is already open when you replace it, `bifrostui` asks `Discard unsaved changes?` and waits for **Discard and start**. Removing every table from the canvas detaches the open saved query.

Deleting a saved query opens a `Delete saved query?` confirmation. When you delete the query that is open, confirming it reports `Deleted "Open west orders". The design is still open, unsaved.` Your design stays on the canvas so you can save a copy if you deleted the wrong entry.

Under the hood, `bifrostui` stores each saved design as a `type: query` [saved object](/BifrostQL/concepts/saved-objects/) (`kind: bifrost.visual-query`) through `/_saved-objects/query`, kept in the app's own file on this computer.

## Schema drift

Reopening a saved query or reloading the schema checks every table and column against the live database. If a table or column has disappeared, the builder disables running and saving and displays `This saved query no longer matches the database.` followed by the missing reference, such as `column dbo.orders.region is gone. The saved definition was left untouched — edit the design to repair it, then save.`

While a saved query has missing references, **Save**, **Save as…**, **View SQL**, and **Run** stay disabled until you remove or repair the broken references, while **Rename** and **Delete** stay enabled. See [Saved queries](/BifrostQL/guides/workbench/saved-queries/) for the full repair workflow.

## Desktop bridge and `VisualQuerySpec`

You don't need this section to use the builder interactively; it's here if you're reading the JSON format or driving the builder from automated tests.

Inside `bifrostui`, the desktop window's own bridge handles schema discovery, SQL generation, and query execution directly through three handlers:

| Bridge kind | What it does |
| --- | --- |
| `get-builder-schema` | The host returns tables, columns, foreign-key relationships (including composite foreign keys), and many-to-many bridges from the loaded database schema. |
| `build-sql` | The host compiles a `VisualQuerySpec` into parameterized SQL for the read-only **View SQL** preview. |
| `build-and-exec` | The host builds and runs a `VisualQuerySpec` and returns the generated SQL, rows, and truncation status. |

`VisualQuerySpec` is the JSON contract between the desktop host and the UI, using plain strings for enum-like fields (`sort`, join `type`, filter `op`, and criterion `operator`). In a raw `VisualQuerySpec` payload, placing the same table twice without distinct aliases fails with `Table '<name>' is placed more than once; give each instance a distinct alias.` Reusing an alias fails with `Duplicate table alias '<alias>'.`

The shop walkthrough above sends this `VisualQuerySpec` payload:

```json
{
  "tables": [
    { "table": "dbo.orders", "alias": null },
    { "table": "dbo.customers", "alias": null }
  ],
  "columns": [
    { "table": "dbo.orders", "column": "id", "alias": null, "show": true, "sort": "desc", "sortOrder": 1 },
    { "table": "dbo.orders", "column": "region", "alias": null, "show": true, "sort": "none", "sortOrder": null },
    { "table": "dbo.orders", "column": "status", "alias": null, "show": true, "sort": "none", "sortOrder": null },
    { "table": "dbo.customers", "column": "name", "alias": null, "show": true, "sort": "none", "sortOrder": null }
  ],
  "joins": [
    {
      "leftTable": "dbo.orders",
      "leftColumns": ["customer_id"],
      "rightTable": "dbo.customers",
      "rightColumns": ["id"],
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
            "criterion": { "table": "dbo.orders", "column": "region", "operator": "_eq", "value": "west" }
          },
          {
            "op": "leaf",
            "criterion": { "table": "dbo.orders", "column": "status", "operator": "_eq", "value": "open" }
          }
        ]
      },
      {
        "op": "leaf",
        "criterion": { "table": "dbo.orders", "column": "status", "operator": "_eq", "value": "shipped" }
      }
    ]
  },
  "rowLimit": null
}
```

### Headless testing bridge

The desktop window's own bridge is enough for normal use; the HTTP bridge is only for headless automated testing. Starting `bifrostui` with `--enable-http-bridge` exposes the three handlers over loopback HTTP at `POST /_bridge/{kind}`. Every request must include both `X-Bifrost-Bridge: 1` and `Content-Type: application/json`. Because that endpoint runs SQL with no authentication, `--enable-http-bridge` can't be combined with `--expose`; passing both exits startup with code `2`.

## Related

- [Desktop app](/BifrostQL/guides/desktop-app/): Installing and running `bifrostui`, including desktop-only bridge panes and `--enable-http-bridge`.
- [Data workbench overview](/BifrostQL/guides/workbench/): How single-table saved queries feed charts, pivots, dashboards, and reports.
- [Saved queries](/BifrostQL/guides/workbench/saved-queries/): Saving, reopening, renaming, deleting, and repairing queries after schema drift.
- [Saved objects](/BifrostQL/concepts/saved-objects/): How the `/_saved-objects` store and optimistic concurrency work.
- [SQL editor](/BifrostQL/guides/workbench/sql-editor/): Arbitrary SQL, DML, and DDL with schema autocomplete on the same desktop bridge.
- [Pivot UI](/BifrostQL/guides/workbench/pivot-ui/): Drag-and-drop cross-tabs over tables and single-table saved queries.
- [Aggregate queries](/BifrostQL/guides/aggregate-queries/): Server-side `GROUP BY` totals over GraphQL.
