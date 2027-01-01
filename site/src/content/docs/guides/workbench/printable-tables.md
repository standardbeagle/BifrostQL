---
title: "Printable Table Reports"
description: "Build printable, grouped reports in the BifrostQL workbench with server-computed totals, page headers and footers, and CSV export."
---

The **Reports** pane in the [BifrostQL workbench](/BifrostQL/guides/workbench/) is for a grouped summary of live SQL data you want to print, and it can export the detail rows as CSV. It turns a table into a printable report with group bands (sections grouped by a column) and server-computed totals. Each report is stored as a [saved object](/BifrostQL/concepts/saved-objects/) (`type: report`) for your signed-in user, or for the connected database in the desktop app, so you can run it again later. If you only want to group rows interactively inside a table without headers, footers, or print output, use [grid grouping](/BifrostQL/guides/workbench/grouping/) instead.

## Create a report in the workbench

To follow along, connect the desktop app to the shop database ([Connect to the shop database](/BifrostQL/guides/desktop-app/#connect-to-the-shop-database)) after loading [shop.sql](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/quickstart/db/shop.sql) and [order-totals.sql](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/forms-reports/db/order-totals.sql), which adds a `total` column to `orders`. You can also use a table of your own: any table with a column to group by and a column or two to show works in the workbench editor, and a table that also has a status-like column and a numeric column lets you follow the filter and sum examples in the API section.

1. Open **Reports** in the workbench. Before you create any reports, the saved-reports list on the left shows `No saved reports yet.` and the main pane shows `Select a saved report to run it, or make one with New report.`
2. Click **New report**. Enter `Orders by region` in **Report name**, pick `Orders` for **Table**, and pick `Region` for **Group by** (or `No grouping` for a flat table).
3. Leave **Row counts** checked to add a `Count:` line to each subtotal and to the grand total (it's on by default). Under **Columns**, check **Status** and **Total**; binary columns aren't offered in the editor. Click **Save report** (or **Cancel** to discard your changes).
4. Review the result in the main pane. A new report from the editor automatically gets a page header with the report's name, run time, and page number. Below the header, BifrostQL splits the five orders into two bands, adds a subtotal row after each band, and puts the grand total at the bottom:
   - `Region: east` lists `shipped` (`64.50`) and `open` (`378.00`), followed by `Region: east, Subtotal Count: 2`.
   - `Region: west` lists `open` (`313.00`), `shipped` (`32.00`), and `open` (`64.50`), followed by `Region: west, Subtotal Count: 3`.
   - The grand total displays `Total Count: 5`.
5. Above the report, **Re-run** queries the database again, **Export CSV** downloads `Orders-by-region.csv` with `Status,Total` and the five detail rows only (without bands or subtotals; `Region` isn't in this file because it wasn't checked under **Columns**), and **Print** sends the report to your print dialog (see [Print layout and CSV export](#print-layout-and-csv-export)).

To change or rename a report later, select it in the saved-reports list and click **Edit report**. To remove a saved report, click **Delete report**; the workbench asks `Delete report?` with `Delete the saved report "<name>"? This cannot be undone.` before deleting it.

## Add filters, sums, and footers with the API

The next report filters `orders` down to its two shipped rows, adds a `Sum of Total` subtotal for each region, and puts a `96.50` grand total and a custom page footer at the bottom.

The workbench editor covers one group band, row counts, column selection, and the default page header. Write the report directly to `/_saved-objects` when you need:

- A row filter
- Numeric totals (`sum`, `avg`, `min`, or `max`)
- Additional group bands
- Custom column labels
- A custom page header or a page footer
- A `pageSize` setting
- A saved-query source

### Write the report

This command saves the report above under the ID `orders-by-region` against the desktop app's default loopback server (`http://localhost:5000`, where authentication is disabled), passing `"version": 0` for a new report:

```bash
curl -i -X PUT http://localhost:5000/_saved-objects/report/orders-by-region \
  -H "Content-Type: application/json" \
  -d '{
    "id": "orders-by-region",
    "type": "report",
    "name": "Shipped Orders by Region",
    "definition": {
      "source": {
        "kind": "table",
        "table": "orders",
        "filterType": "TableFilterordersInput",
        "filter": { "status": { "_eq": "shipped" } }
      },
      "columns": [
        { "column": "region", "label": "Region" },
        { "column": "status", "label": "Status" },
        { "column": "total", "label": "Total" }
      ],
      "groupBands": [
        {
          "column": "region",
          "sortDir": "asc",
          "totals": [
            { "column": "total", "op": "sum" },
            { "op": "count" }
          ]
        }
      ],
      "grandTotals": [
        { "column": "total", "op": "sum" },
        { "op": "count" }
      ],
      "pageHeader": {
        "title": "Shipped Orders by Region",
        "timestamp": true,
        "pageNumber": true
      },
      "pageFooter": {
        "title": "Internal report",
        "pageNumber": true
      },
      "pageSize": 500
    },
    "version": 0
  }'
```

A successful first write returns `200 OK` with `"version": 1`. The command is for bash; in PowerShell, save the JSON as `report.json` and send it with `curl.exe -i -X PUT http://localhost:5000/_saved-objects/report/orders-by-region -H "Content-Type: application/json" --data-binary "@report.json"`.

Reports created in the editor get a random ID, so this write creates a second report beside the one you just saved. Against a hosted server with sign-in enabled, add an `Authorization: Bearer $TOKEN` header with a token from [Authentication](/BifrostQL/guides/authentication/).

Here, `source.filter` uses the same filter syntax as a GraphQL query's `filter` argument ([Queries](/BifrostQL/guides/queries/)). Its paired `source.filterType` follows the pattern `TableFilter<table API name>Input`, so `orders` uses `TableFilterordersInput`. If you set `filter` without `filterType`, the **Reports** pane refuses to open the report.

Open **Reports** in the workbench and select **Shipped Orders by Region** in the saved-reports list. The main pane renders the page header, the two shipped rows, their regional subtotals, the grand total, and the page footer (this is a sketch of the text, not of the layout):

```text
Shipped Orders by Region   Jul 21, 2026, 12:34 PM   Page 1 of 1

Region   Status   Total
Region: east
east     shipped  64.50
Region: east, Subtotal Sum of Total: 64.50, Count: 1
Region: west
west     shipped  32.00
Region: west, Subtotal Sum of Total: 32.00, Count: 1

Internal report   Page 1 of 1   Total Sum of Total: 96.50, Count: 2
```

When you omit `label` on a column, the report uses the table column's display label (such as `Total` or `Region`) rather than the raw API name. A group whose value is `NULL` or empty is headed `(blank)`.

### Edit the report in the workbench afterwards

If you open an API-created report with **Edit report** and save it, the editor keeps every setting it has no controls for: its filter, numeric totals, custom column labels, additional group bands, page header and page footer, and `pageSize`. When changing the table or grouping would drop any of those settings, the editor asks first and names the settings it would drop.

### Update the report over HTTP

The `/_saved-objects` endpoint checks `version` on every `PUT` so two edits don't overwrite each other. Repeating the `curl` command above with `"version": 0` returns `409 Conflict` (the stored version in the message is the one stored at that moment):

`Saved object 'Report/orders-by-region' was modified concurrently: write carried version 0 but the stored version is 1. Reload and retry.`

To update an existing report, `GET /_saved-objects/report/orders-by-region`, take the `version` from the response, and `PUT` your changes back with that `version`. See [saved objects](/BifrostQL/concepts/saved-objects/) for full endpoint rules and storage backends.

### Use a saved query as the source

Instead of repeating a filter inline, a report can reference a [saved query](/BifrostQL/guides/workbench/saved-queries/) that reads one table, has no joins, and targets the same table as `source.table`. To find the ID of a saved query you created in the workbench, call `GET /_saved-objects/query`, which lists every saved query with its `id` and `name`. Replace the report's `source` block with this one, using your query's `id` instead of `"shipped-orders"`:

```json
{
  "source": {
    "kind": "saved-query",
    "id": "shipped-orders",
    "table": "orders"
  }
}
```

The report takes only the saved query's table and filter; `columns`, grouping, and `pageSize` stay the report's own. If the saved query defines a filter, that filter replaces any `source.filter` in the report; if the saved query has no filter, the report's own filter stays. If the saved query doesn't meet those conditions, or if it was deleted, the pane says why and shows no rows.

### Invalid stored reports

The `/_saved-objects` endpoint stores JSON without validating report fields, so a malformed definition can still be saved. When you select an invalid stored report in the saved-reports list, the **Reports** pane refuses to run it and shows the reason, such as `source.id must name the saved query.` To fix it, `GET /_saved-objects/report/<id>`, correct its `definition`, and `PUT` it back using the `version` flow in [Update the report over HTTP](#update-the-report-over-http).

## How totals and row limits work

The server computes totals with `<table>Aggregate` [aggregate queries](/BifrostQL/guides/aggregate-queries/): one grouped query per band for subtotals, and an ungrouped query for the grand total. Each subtotal covers every matching row in its group, and the grand total covers all rows that match the report's filter, including rows past the printed detail rows.

Two limits cap large reports:

- **Group-count ceiling per band**: Subtotals exist for the first [`max-query-rows`](/BifrostQL/reference/metadata-keys/) groups in each band (`10,000` by default). Any group past that limit still prints its detail rows (up to the detail row cap), while its subtotal line reads `Subtotal unavailable (server group limit reached)` and the grand total stays complete. Raising `max-query-rows` in the server's metadata moves the limit.
- **Detail row cap**: The **Reports** pane fetches detail rows in pages of `pageSize` up to **100,000 rows**. Once it hits that cap, paging stops and the report shows `Showing the first 100000 rows (row cap reached).` **Export CSV** stops at the same cap and shows `CSV export stopped at the first 100000 rows (row cap reached).`

## Print layout and CSV export

Clicking **Print** opens the print dialog, where you choose paper size or save as PDF. Printed pages repeat the column headings on every page and keep rows whole so no row splits over two pages. When `pageNumber` is enabled on `pageHeader` or `pageFooter`, the on-screen `Page 1 of 1` label is hidden in print and `Page N of M` appears in the page margin (top right for the page header, bottom right for the page footer) where the browser engine supports it.

Clicking **Export CSV** writes only the detail rows (leaving out band headers and subtotal lines), with columns headed by each column's `label` or display label. The filename uses `pageHeader.title` with spaces turned into hyphens (for example, `Shipped-Orders-by-Region.csv`), or `<table>.csv` when no page header title is set. The file starts with a UTF-8 byte order mark (BOM) and uses CRLF line endings; see [export](/BifrostQL/guides/workbench/export/) for CSV details.

## Report definition reference

A report saved object stores its configuration under `definition`. Table names, column names, and filter input types use the API's identifier names (letters, digits, and underscores).

| Field | Type | Required | Allowed values and default |
|---|---|---|---|
| `source.kind` | `string` | Yes | `"table"` or `"saved-query"` |
| `source.table` | `string` | Yes | API table name to query |
| `source.id` | `string` | When `source.kind` is `"saved-query"` | Non-empty saved-query ID |
| `source.filter` | `object` | No | Filter object matching `source.filterType` |
| `source.filterType` | `string` | When `source.filter` is set | `TableFilter<table API name>Input` (for example, `TableFilterordersInput`) |
| `columns` | `{ column, label? }[]` | Yes | API columns to show; `label` defaults to the column's display label |
| `groupBands` | `{ column, sortDir?, totals? }[]` | No | Band columns; `sortDir` is `"asc"` (default) or `"desc"`, `totals` lists band totals |
| `grandTotals` | `{ op, column? }[]` | No | Grand totals over all rows matching the filter |
| `pageHeader` | `{ title?, timestamp?, pageNumber? }` | No | `title` (`string`), `timestamp` (`boolean`), and `pageNumber` (`boolean`) |
| `pageFooter` | `{ title?, timestamp?, pageNumber? }` | No | Same fields as `pageHeader` |
| `pageSize` | `integer` | No | Rows per page request (`1` to `10000`, default `500`) |

Each entry in `groupBands[].totals` or `grandTotals` takes an `op` of `"count"`, `"sum"`, `"avg"`, `"min"`, or `"max"`. For `"count"`, `column` is optional; for the other four operations, `column` is required. `"sum"` and `"avg"` require a numeric column. The definition check accepts any valid column name, so a non-numeric column fails when the report runs, and the **Reports** pane shows the error instead of the rows.

## Related

- [Forms and subforms](/BifrostQL/guides/workbench/forms/) covers record-entry and master-detail forms in the workbench.
- [Saved queries](/BifrostQL/guides/workbench/saved-queries/) explains how to save and reuse table filters across reports.
- [Aggregate queries](/BifrostQL/guides/aggregate-queries/) documents the server-side `sum`, `avg`, `min`, `max`, and `count` queries behind report totals.
- [Export](/BifrostQL/guides/workbench/export/) covers CSV export options and file formatting in the workbench.
- [Grid grouping](/BifrostQL/guides/workbench/grouping/) covers interactive row grouping directly inside the data grid.
