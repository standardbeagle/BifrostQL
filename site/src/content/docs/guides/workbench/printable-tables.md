---
title: "Printable SQL Tabular Reports in BifrostQL"
description: "Define printable SQL tabular reports in BifrostQL with group bands, server-computed totals, print CSS, and programmatic CSV export."
---

The **report runner** produces printable tabular reports in the Access sense: a
source query, group bands with subtotals, grand totals, page headers and footers,
and a print stylesheet. Reports persist as [saved objects](/BifrostQL/concepts/saved-objects/)
(`type: report`).

The workbench **Reports** pane is a runner-only view: it lists saved reports,
runs the selected definition, and offers **Print** and **Export CSV** buttons.
Because the pane has no built-in report designer, create and update reports
through the `/_saved-objects` endpoint (or `saveReport` in client code).

## Report definition

A report's definition names a **source** (a
[saved query](/BifrostQL/guides/workbench/saved-queries/) or a table + filter),
the **columns** to show, optional **group bands** (`{ column, sortDir,
totals: [{ column, op }] }`), optional **grand totals**, and structured
**page header** and **page footer** objects (`{ title, timestamp, pageNumber }`).

| Field | Type | Required | Allowed values / Default |
|---|---|---|---|
| `source.kind` | `string` | Yes | `"table"` or `"saved-query"` |
| `source.table` | `string` | Yes | GraphQL table name (`/^[A-Za-z_][0-9A-Za-z_]*$/`) |
| `source.id` | `string` | When `kind` is `"saved-query"` | Non-empty saved-query ID |
| `source.filter` | `object` | No | GraphQL filter object matching `source.filterType` |
| `source.filterType` | `string` | When `source.filter` is set | Schema-derived GraphQL filter input type (for example `TableFilterordersInput`) |
| `columns` | `{ column, label? }[]` | Yes | `column` is a GraphQL field name; `label` defaults to `column` |
| `groupBands` | `{ column, sortDir?, totals? }[]` | No | `sortDir` is `"asc"` or `"desc"` (default `"asc"`); `totals` is a list of total specs |
| `grandTotals` | `{ op, column? }[]` | No | Whole-table totals rendered in the report footer |
| `pageHeader` | `{ title?, timestamp?, pageNumber? }` | No | Structured header fields (`title: string`, `timestamp: boolean`, `pageNumber: boolean`) |
| `pageFooter` | `{ title?, timestamp?, pageNumber? }` | No | Structured footer fields with the same shape as `pageHeader` |
| `pageSize` | `integer` | No | `1`–`10000` (default `500` rows per GraphQL page request) |

Each total entry in `groupBands[].totals` or `grandTotals` accepts an `op` of
`"count"`, `"sum"`, `"avg"`, `"min"`, or `"max"`. For `"count"`, `column` is
optional; for `"sum"`, `"avg"`, `"min"`, and `"max"`, `column` is required and
must name a numeric column.

`parseReportDefinition` validates every identifier against
`/^[_A-Za-z][_0-9A-Za-z]*$/` before building GraphQL text. An invalid definition
causes `runReport` and `buildReportCsv` to throw `Invalid report definition.`,
and `ReportsPane` ignores invalid stored reports.

### Example definition

```json
{
  "source": {
    "kind": "table",
    "table": "orders",
    "filterType": "TableFilterordersInput",
    "filter": { "status": { "_eq": "shipped" } }
  },
  "columns": [
    { "column": "region", "label": "Region" },
    { "column": "owner", "label": "Owner" },
    { "column": "amount", "label": "Amount" }
  ],
  "groupBands": [
    {
      "column": "region",
      "sortDir": "asc",
      "totals": [
        { "column": "amount", "op": "sum" },
        { "op": "count" }
      ]
    }
  ],
  "grandTotals": [
    { "column": "amount", "op": "sum" },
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
}
```

With three matching rows (`east/a/7`, `east/b/3`, `west/c/11`), `ReportRunner`
renders the band headers, detail rows, subtotal rows, and footer totals in this
structure:

```text
Shipped Orders by Region   Jul 21, 2026, 12:34 PM   Page 1 of 1   [Print] [Re-run] [Export CSV]

Region   Owner   Amount
Region: east
east     a       7
east     b       3
Region: east subtotal Sum of Amount: 10, Count: 2
Region: west
west     c       11
Region: west subtotal Sum of Amount: 11, Count: 1

Internal report   Page 1 of 1   Total Sum of Amount: 21, Count: 3
```

Group headings and totals use each column's `label` (or its name when it has
none). A group whose value is NULL or empty is headed `(blank)`. The run time
shows in the reader's locale; the `<time>` element keeps the ISO instant in
`dateTime`.

## Create and run a report

1. Persist the report as a `type: "report"` saved object with `version: 0` on
   create. Against the desktop host's default loopback server (`http://localhost:5000`,
   where authentication is disabled):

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
           { "column": "owner", "label": "Owner" },
           { "column": "amount", "label": "Amount" }
         ],
         "groupBands": [
           {
             "column": "region",
             "sortDir": "asc",
             "totals": [
               { "column": "amount", "op": "sum" },
               { "op": "count" }
             ]
           }
         ],
         "grandTotals": [
           { "column": "amount", "op": "sum" },
           { "op": "count" }
         ],
         "pageHeader": { "title": "Shipped Orders by Region", "timestamp": true },
         "pageFooter": { "title": "Internal report", "pageNumber": true },
         "pageSize": 500
       },
       "version": 0
     }'
   ```

   On hosted deployments with authentication enabled, include an
   `Authorization: Bearer $TOKEN` header. A successful write returns `200 OK`
   with `"version": 1`; subsequent updates must send the current version. See
   [saved objects](/BifrostQL/concepts/saved-objects/) for full endpoint rules.
2. In the workbench top bar, open **Reports** and select **Shipped Orders by
   Region** in the left navigation rail.
3. Verify the output: confirm the header title renders, each group shows its
   band header and subtotal row, and the footer displays the grand totals with
   no truncation notice.
4. Click **Print** in the report header to print or save as PDF through the
   host print dialog.

## Totals come from the server

The server computes every subtotal and grand total with a grouped
`<table>Aggregate` [aggregate query](/BifrostQL/guides/aggregate-queries/). For
bands within the server's group window, the totals equal what a `GROUP BY`
query over the same table and filter returns. Rows are sorted by the band
columns on the server, so each group prints as one unbroken band.

Two limits bound large reports:

- **Group-count limit per band:** Each band's `<table>Aggregate` query asks
  for one more group than the detail row cap (`limit: 100001` by default). The
  server clamps that to its
  [`max-query-rows`](/BifrostQL/reference/metadata-keys/) ceiling (10,000 by
  default). A group past the ceiling still renders its detail rows, and its
  subtotal line reads `subtotal unavailable (server group limit reached)`.
  Grand totals omit `groupBy` and summarize all matching rows in one result row.
- **Detail row cap:** `runReport` drains detail rows in chunks of `pageSize`
  (default `500`) up to `DEFAULT_ROW_CAP` (**100,000 rows**, overridable
  programmatically via `RunReportOptions.rowCap`). When the cap is reached,
  paging stops and the footer shows
  `Showing the first 100000 rows (row cap reached).`.

## Print and export

- **Print CSS** sets `@page { margin: 12mm; }`, repeats `<thead>` on every
  printed page (`display: table-header-group`), and applies
  `page-break-inside: avoid` (`break-inside: avoid`) to individual table rows
  (`.bifrost-report tbody tr`) and the report footer (`.bifrost-report footer`);
  multi-row band groups can still break across pages. When `pageNumber` is
  enabled on `pageHeader` or `pageFooter`, print CSS hides the on-screen
  `Page 1 of 1` text and prints `Page N of M` in the page box instead: top
  right for a header page number, bottom right for a footer one (an `@page`
  margin box, the only place `counter(pages)` has a value). A print engine without
  `@page` margin boxes prints no page number rather than a
  wrong one. Print
  through `window.print` — the report renders in whatever engine hosts the page:
  a desktop browser, or the platform-native webview the Photino desktop shell
  embeds (WebView2/Chromium on Windows, WebKitGTK on Linux, WKWebView/WebKit on
  macOS). Paper size, orientation, custom margins, and PDF output (Print to PDF)
  are controlled in that host's print dialog.
- **CSV export** — the runner's **Export CSV** button downloads the report's
  columns (headed by each column's `label`) as `<page header title>.csv`, or
  `<table>.csv` without a title. It pages through the result set via
  `exportAllRows` and formats RFC 4180 CSV — see
  [export](/BifrostQL/guides/workbench/export/). The button stops at
  `DEFAULT_ROW_CAP` (100,000 rows) and says so next to the button when it does.
  The exported helper `buildReportCsv(fetcher, definition, pageSize?)` does the
  same in code, with no row cap: it pages through every matching row.

## Related

- [Grid grouping](/BifrostQL/guides/workbench/grouping/) — the same server
  grouping in the grid.
- [Export](/BifrostQL/guides/workbench/export/) — the shared CSV utility
  `buildReportCsv` calls.
- [Forms and subforms](/BifrostQL/guides/workbench/forms/) — the data-entry side
  of the same saved query.
- [Aggregate queries](/BifrostQL/guides/aggregate-queries/) — the queries that
  compute subtotals and grand totals.
- [Saved objects](/BifrostQL/concepts/saved-objects/) — REST CRUD, optimistic
  concurrency, and storage backends for `type: report`.
- [Data workbench overview](/BifrostQL/guides/workbench/)
