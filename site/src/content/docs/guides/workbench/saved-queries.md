---
title: "Saved Visual Queries and Schema Drift"
description: "Save a visual query in the BifrostQL desktop app, reopen and run it across sessions, and repair designs when tables or columns are dropped."
---

If you keep rebuilding the same multi-table joins and filters in the BifrostQL desktop app's visual query builder, save the design so you can reopen and run it in later sessions. When someone later drops a table or column that a saved query relies on, the visual query builder flags the missing pieces and leaves the stored definition untouched until you repair it. If you haven't used the canvas yet, start with [Visual query builder](/BifrostQL/concepts/visual-query-builder/).

## Save, reopen, and run

You need the BifrostQL desktop app (`bifrostui`), or `bifrostui --enable-http-bridge`, which lets you use the builder from a browser on your own machine. Keep `--enable-http-bridge` local because it runs SQL without a sign-in. Outside the desktop app or that bridge, the pane displays `The visual query builder is only available in the BifrostQL desktop app.`

To follow along with the same row counts, run [shop-two-years.sql](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/pivot/db/shop-two-years.sql) in an empty SQL Server database and [connect to it](/BifrostQL/guides/desktop-app/#connect-to-the-shop-database). That script creates 6 customers, 240 orders, and 480 order items across two years, or you can use your own tables and columns.

1. Open **Query builder** from the top bar. The **Saved queries** rail on the left belongs to the connected database, so queries saved against another database don't appear here. On a fresh database, the rail shows `No saved queries yet. Design one, then Save.` and **Save**, **Save as…**, **Rename**, and **Delete** stay disabled until you have a design on the canvas.
2. To query orders alongside customer names, click `+` on `orders` and `customers` to place both tables on the canvas. BifrostQL reads the foreign key and adds the `INNER JOIN` on `orders.customer_id = customers.id` in the **Joins** panel automatically.
3. Choose the output columns by ticking `id`, `region`, and `status` on the `orders` card and `name` on the `customers` card. Each ticked column appears as a column in the criteria grid with its name at the top, and **Table**, **Sort**, **Show**, **Criteria**, and **or** rows underneath (use **or** for alternatives). If you leave every column unticked, **View SQL** and **Run** stop with `Query must show at least one column.`
4. To filter down to western orders with the highest order ID first, set **Sort** under `id` to `Desc` and enter `west` in **Criteria** under `region`. Leave **Row limit** at its `server cap` placeholder unless you want a smaller cap.
5. Click **Save** to store the design for later sessions. The **Save query as** prompt opens with **Query name** prefilled as `Untitled query`.
6. Enter `West orders` and confirm. The toolbar shows `West orders` and the status `Saved "West orders".`
7. Optionally, click **View SQL** to inspect the parameterized `SELECT` statement before you run it:

   ```sql
   SELECT [t0].[id], [t0].[region], [t0].[status], [t1].[name]
   FROM [dbo].[orders] AS [t0]
   INNER JOIN [dbo].[customers] AS [t1] ON [t0].[customer_id] = [t1].[id]
   WHERE [t0].[region] = @p0
   ORDER BY [t0].[id] DESC
   OFFSET 0 ROWS FETCH NEXT 1001 ROWS ONLY
   ```

   The query asks for `1001` rows, one past the 1,000-row server cap, so the app knows whether more rows matched. When more than 1,000 rows match, the row count reads `1,000 rows (truncated)`.

8. Click **Run**. On the shop database, the result grid loads `96 rows` along with **Export CSV** and **Export JSON** buttons. **Visualize** turns on only for a query with one source table and no joins, so it stays disabled here.

### Save a copy and switch queries

To make a second query from the same joins, change the `region` criteria from `west` to `east`. A `•` dot appears beside `West orders` in the toolbar to flag unsaved edits, and the result pane warns `The design changed since this ran. Run it again to see its SQL and rows.`

Click **Save as…** to save that variation without overwriting `West orders`. The prompt defaults to `West orders copy`; change it to `East orders` and save. The **Saved queries** rail lists both queries in alphabetical order. Saved designs survive an app restart, so the rail and each query's tables, joins, and criteria come back the next time you connect.

Click `West orders` in the **Saved queries** rail to switch back. Opening a saved query restores its tables, columns, joins, and criteria, and clears any previous SQL preview or result rows.

If you click another saved query while the canvas has unsaved edits, BifrostQL opens a **Discard unsaved changes?** prompt saying `The design on the canvas has unsaved changes. Discard them and open "<name>"?` Pick **Cancel** to stay where you are or **Discard and open** to switch.

## Rename, delete, and handle conflicts

BifrostQL trims leading and trailing spaces from query names and compares them case-insensitively, so `west orders` and `West orders` count as the same name.

- **Overwriting a taken name:** If you name a new query or a copy with a name that is already taken, the app asks `Replace "<name>"?` and warns `A saved query named "<name>" already exists. Replace it with this one? Its current contents will be lost.` Confirming replaces the stored definition. An ordinary **Save** of the open query updates it without asking.
- **Renaming a query:** **Rename** changes the name while keeping the saved object's `id` the same, so reports, charts, and pivots that point at it by `id` (and dashboards linked through a tile's saved object) keep working. Each rename bumps the object's `version` and writes back the last saved definition under the new name, which leaves unsaved canvas edits unsaved until you click **Save**. If another saved query already has that name, the app returns `Another saved query is already named "<name>". Choose a different name.`
- **Deleting a query:** **Delete** asks **Delete saved query?** with `Delete the saved query "<name>"? This cannot be undone.` Once you confirm, the toolbar reports `Deleted "<name>". The design is still open, unsaved.` The design stays on the canvas so you don't lose what's in front of you, while any report, chart, pivot, or dashboard tile that still points to it tells you the query is missing.
- **Concurrent edits:** If another window of yours saved the query first, the builder displays `"<name>" was changed elsewhere. Reopen it before saving to avoid overwriting that change.` To keep your own edits before you reopen it, click **Save as…** under a new name first, then reopen the original query and compare the two. Every save sends the `version` you opened the query with (`0` for a new query), and the store returns `409 Conflict` when a newer version is already saved.

## Schema drift and repair

Whenever you open a saved query, the visual query builder checks every table and column in the restored state against the schema the app last read. That check covers placed tables, grid columns (shown, sorted, or filtered), join columns, and filter criteria.

> **Warning:** The `ALTER TABLE` command below permanently deletes the `region` column and its data, so run it only on a shop database made for this exercise.

Save `West orders` in that same database first, because saved queries belong to one database. Then drop the `region` column from `dbo.orders`:

```sql
ALTER TABLE dbo.orders DROP COLUMN region;
```

Next, click **Reload schema** in the SQL pane so BifrostQL sees the change: it refreshes every open pane and keeps unsaved drafts (disconnecting and connecting again works too). When you reopen `West orders`, the stored definition stays untouched and an alert banner lists each missing table (`table <schema.name>`) or column (`column <schema.name>.<column>`):

```text
This saved query no longer matches the database.
column dbo.orders.region is gone. The saved definition was left untouched — edit the design to repair it, then save.
```

**Save**, **Save as…**, **View SQL**, and **Run** stay disabled until every missing reference is gone. You can edit the canvas right away, and **Rename** and **Delete** keep working.

To repair a drifted query:

1. For a missing table (such as `table dbo.order_items is gone.`), click `×` on that table's card on the canvas. Removing the card also removes its columns and any joins that reference it.
2. For a missing column on a table that still exists, remove it everywhere it appears:
   - In the **Joins** panel, click `×` on any join that uses the missing column.
   - In the criteria grid, set **Sort** to `—`, clear every **Criteria** and **or** value under the missing column, and uncheck **Show** to drop the column from the design.
3. Once every missing reference is gone, the banner disappears. As long as at least one table stays on the canvas, **View SQL**, **Run**, **Save**, and **Save as…** turn back on, though you still need at least one checked column before **View SQL** or **Run** will execute.
4. Click **Run** to check the repaired query before you save it. On `West orders`, removing `region` leaves no region to filter on, so **Run** now returns all 240 orders (`240 rows`). Give it a name that fits: click **Rename** first, then **Save**, because **Rename** alone stores the old definition.

Any other saved query that used the dropped column, such as `East orders`, opens with the same drift banner until you repair it.

## Storage and ownership

Where saved queries live depends on whether you run the desktop app or a hosted BifrostQL server.

- **Desktop app (`bifrostui`):** The desktop host stores files under `~/.config/bifrost` by default, or in the same directory as the `--vault` file when you pass `--vault`. It writes each database's queries to `<baseDir>/saved-objects/<64-hex-hash>/query/<id>.json`, and it still reads older files left in `<baseDir>/saved-objects/anon/`.
- **Hosted server:** `/_saved-objects` scopes every read and write to an owner partition (a storage slice tied to one caller's `user_id` and tenant claim), so users see only their own saved objects.

## Stored definition reference

Saved visual queries share `type: query` in `/_saved-objects` with saved charts and saved pivots. The **Saved queries** rail filters entries by `definition.kind` so only visual-query definitions appear.

| `definition.kind` | Stored artifact | Shown in **Saved queries** rail |
| --- | --- | --- |
| `bifrost.visual-query` | Visual query builder design | Yes |
| `bifrost.chart` | Saved chart | No |
| `bifrost.pivot` | Saved pivot | No |

If stored entries fail to parse, the rail shows an alert saying `1 saved query could not be read and is not listed.` or `N saved queries could not be read and are not listed.` Opening an entry whose definition version this build doesn't support displays `"<name>" is not a saved visual query this version can open.`

The `definition` field stores a JSON object with `kind`, `version`, and `state`. The `version` inside `definition` is the format's version; the saved object's `version` is the one that counts saves. Inside `state`, the builder records placed tables, columns with their criteria rows, joins, an optional filter tree, and any row limit. Here is the stored definition for `West orders` as first saved, before the exercise:

```json
{
  "kind": "bifrost.visual-query",
  "version": 1,
  "state": {
    "tables": [
      { "table": "dbo.orders", "alias": null },
      { "table": "dbo.customers", "alias": null }
    ],
    "columns": [
      {
        "tableRef": "dbo.orders",
        "column": "id",
        "show": true,
        "sort": "desc",
        "sortOrder": 1,
        "alias": null,
        "criteria": []
      },
      {
        "tableRef": "dbo.orders",
        "column": "region",
        "show": true,
        "sort": "none",
        "sortOrder": null,
        "alias": null,
        "criteria": [{ "operator": "_eq", "value": "west" }]
      },
      {
        "tableRef": "dbo.orders",
        "column": "status",
        "show": true,
        "sort": "none",
        "sortOrder": null,
        "alias": null,
        "criteria": []
      },
      {
        "tableRef": "dbo.customers",
        "column": "name",
        "show": true,
        "sort": "none",
        "sortOrder": null,
        "alias": null,
        "criteria": []
      }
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
    "filter": null,
    "rowLimit": null
  }
}
```

## Related

- [Visual query builder](/BifrostQL/concepts/visual-query-builder/): Start here if you want the full canvas controls for tables, automatic joins, and the criteria grid.
- [Desktop app](/BifrostQL/guides/desktop-app/): Use this guide when you need to run `bifrostui` or configure its local options.
- [Saved objects](/BifrostQL/concepts/saved-objects/): Read how `/_saved-objects` stores definitions, tracks versions in [the object model](/BifrostQL/concepts/saved-objects/#the-object-model), and isolates users with [owner partitions and tenancy](/BifrostQL/concepts/saved-objects/#owner-partitions-and-tenancy).
- [Tabular reports](/BifrostQL/guides/workbench/printable-tables/): Reports can point at a saved query as their data source.
- [Pivot UI](/BifrostQL/guides/workbench/pivot-ui/): Pivots can point at a saved query to summarize rows interactively.
- [Dashboards](/BifrostQL/guides/workbench/dashboards/): Dashboard tiles can reference a saved query through a tile's saved object.
- [Data workbench overview](/BifrostQL/guides/workbench/): The overview links the rest of the desktop workbench tools.
