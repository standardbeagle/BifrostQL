---
title: "Saved Visual Queries and Schema Drift in BifrostQL"
description: "Save a visual query design in the BifrostQL workbench, reopen and run it later, and see a clear warning when a table or column it uses has been dropped."
---

A saved query stores a [visual query builder](/BifrostQL/concepts/visual-query-builder/) design in the [saved-object store](/BifrostQL/concepts/saved-objects/) (`/_saved-objects`) under `type: query` so you can reopen and run it across sessions.

The visual query builder requires the desktop bridge in the BifrostQL desktop app (`bifrostui`), or a local test host started with `bifrostui --enable-http-bridge`. In a plain browser without the bridge, the pane displays `"The visual query builder is only available in the BifrostQL desktop app."`

## Save, reopen, and run

1. Open **Query builder** from the top bar and design your query in the canvas, **Joins** panel, and criteria grid.
2. Click **Save** (or **Save as…** to create a new copy). When saving a new query, enter a name in the prompt. The toolbar displays the query name, adds a `•` dot whenever you have unsaved edits, and shows `Saved "<name>".` once stored.
3. Find the query in the **Saved queries** rail on the left, sorted alphabetically by name. A saved design survives an app restart.
4. Click a query in the **Saved queries** rail to reopen it. If the canvas has unsaved changes, BifrostQL asks `Discard unsaved changes and open "<name>"?` before replacing the design. Opening a saved query restores the designer state and clears any prior SQL preview or result grid.
5. Click **View SQL** to inspect the generated `SELECT` statement, or click **Run** to execute it through the designer bridge into the result grid.

Additional actions in the designer toolbar:

- **Rename** prompts for a new name and keeps the object `id` stable so reports, pivots, and dashboards that reference it stay wired. Renaming writes back the last saved definition without saving unsaved canvas edits.
- **Delete** asks for confirmation (`Delete the saved query "<name>"? This cannot be undone.`). After deletion, the design remains open on the canvas as an unsaved query so you do not lose the work in front of you.
- **Concurrent edits:** Each save sends the object's current `version` for optimistic concurrency. If the query was updated elsewhere, the store returns `409 Conflict` and the designer displays `"<name>" was changed elsewhere. Reopen it before saving to avoid overwriting that change.` See [The object model](/BifrostQL/concepts/saved-objects/#the-object-model).

### Stored definition format

Saved visual queries share `type: query` with saved charts (`kind: "bifrost.chart"`) and saved pivots (`kind: "bifrost.pivot"`). The **Saved queries** rail filters by `definition.kind` so only visual-query definitions (`kind: "bifrost.visual-query"`) appear in the list. If a stored entry fails to parse, the rail shows an alert stating how many entries could not be read, and opening an unsupported definition displays `"<name>" is not a saved visual query this version can open.`

The `definition` field stores a `SavedQueryDefinition` JSON object containing the designer state (tables, columns with criteria rows, joins, optional filter tree, and row limit):

```json
{
  "kind": "bifrost.visual-query",
  "version": 1,
  "state": {
    "tables": [
      { "table": "dbo.Orders", "alias": null },
      { "table": "dbo.Customers", "alias": null }
    ],
    "columns": [
      {
        "tableRef": "dbo.Orders",
        "column": "OrderId",
        "show": true,
        "sort": "none",
        "sortOrder": null,
        "alias": null,
        "criteria": []
      },
      {
        "tableRef": "dbo.Orders",
        "column": "Total",
        "show": true,
        "sort": "desc",
        "sortOrder": 1,
        "alias": null,
        "criteria": [
          { "operator": "_gt", "value": 100 }
        ]
      },
      {
        "tableRef": "dbo.Customers",
        "column": "Name",
        "show": true,
        "sort": "none",
        "sortOrder": null,
        "alias": null,
        "criteria": []
      }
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
    "filter": null,
    "rowLimit": null
  }
}
```

When you click **View SQL** or **Run**, the designer projects `state` into a `VisualQuerySpec` and sends it to the server-side builder, which validates every table and column against the loaded `IDbModel` and binds filter values as parameters.

## Schema drift and degraded mode

When you open a saved query, the designer checks every table and column referenced by the restored state (placed tables, selected or sorted columns, join keys, criteria cells, and any nested filter nodes) against live schema introspection. Drift is computed directly from the restored state rather than from a stored copy of table and column names; older definitions that contain a legacy `fingerprint` field have that field ignored on read and omitted on save.

If a referenced table or column has been dropped from the database, the query opens in degraded mode. The stored definition is left as it was, and an alert banner names every missing reference:

```text
This saved query no longer matches the database.
column dbo.Orders.Total is gone. The saved definition was left untouched — edit the design to repair it, then save.
```

While a design is in degraded mode, **Save**, **Save as…**, **View SQL**, and **Run** are disabled. **Rename** and **Delete** remain available.

To repair a drifted query:

1. For a missing table (`table <schema.name>`), click `×` on that table's card on the canvas. Removing the table also removes its columns and any joins that reference it.
2. For a missing column (`column <schema.name>.<column>`) on a table that still exists:
   - In the **Joins** panel, click `×` on any join that uses the missing column.
   - In the criteria grid, set **Sort** to `—`, clear all **Criteria** and **or** values for that column, and uncheck **Show** to remove the column from the design.
3. Once all missing references are removed, the drift banner disappears and **View SQL**, **Run**, **Save**, and **Save as…** re-enable.
4. Click **Run** to verify the repaired query, then click **Save** to persist the updated definition.

## Storage and ownership

- **Desktop app (`bifrostui`):** The host configures `FileSavedObjectStore` under `~/.config/bifrost` by default, or in the same directory as the `--vault` file when `--vault` is passed. Because the desktop host runs with `RequireAuth = false`, all local requests use the shared `anon` partition at `<baseDir>/saved-objects/anon/query/<id>.json`.
- **Hosted server:** `/_saved-objects` scopes every read and write to an owner partition derived from the caller's projected identity (`user_id` and tenant claim), so users see only their own saved objects. See [Owner partitions and tenancy](/BifrostQL/concepts/saved-objects/#owner-partitions-and-tenancy).

## Related

- [Visual query builder](/BifrostQL/concepts/visual-query-builder/) — designing multi-table `SELECT` queries, FK auto-joins, and criteria grids.
- [Desktop app](/BifrostQL/guides/desktop-app/) — running `bifrostui` and the `--enable-http-bridge` test flag.
- [Saved objects](/BifrostQL/concepts/saved-objects/) — the `/_saved-objects` store, storage backends, and optimistic concurrency.
- [Tabular reports](/BifrostQL/guides/workbench/printable-tables/) — a report takes a saved query as its source.
- [Pivot UI](/BifrostQL/guides/workbench/pivot-ui/) — single-table saved queries can feed a pivot.
- [Dashboards](/BifrostQL/guides/workbench/dashboards/) — table tiles can source a saved query.
- [Data workbench overview](/BifrostQL/guides/workbench/)
