---
title: "CSV and JSON Database Export in BifrostQL"
description: "Export tables, SQL results, reports, charts, and pivots to CSV or JSON in BifrostQL, with formula guards, row caps, and custom save hooks."
---

Suppose finance asks for a spreadsheet of open orders from your SQL database, or you need a JSON dump of a filtered table for a script. The BifrostQL workbench exports data grids, table sidebar downloads, and SQL query results (including the visual query builder) to CSV or JSON, reports and pivots to CSV, and charts to CSV or PNG. If you need a formatted print layout instead of a raw data file, use [tabular reports](/BifrostQL/guides/workbench/printable-tables/).

## Export a filtered table

To follow along with the same counts and cell values, run [busy-shop.sql](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/big-table/db/busy-shop.sql) in an empty SQL Server database and open it in the workbench. That script creates 1,200 customers and 5,000 orders. If you haven't connected a database yet, start with [Launch the workbench](/BifrostQL/guides/workbench/#launch-the-workbench).

1. Select **Orders** in the table sidebar to open the data grid.
2. Narrow the grid to open orders so the export only pulls matching rows. Open the **Status column actions** menu, choose **Filter**, pick **Contains**, and enter `open`. See [filtering the data grid](/BifrostQL/guides/workbench/filtering/) for ranges, date pickers, quick search, and combining filters.
3. Click the **Total** column label twice to sort descending. The pager at the bottom shows `1,500 rows` (for example, `Page 1 of 137 · 1,500 rows`; the page count follows your window height because rows per page defaults to Fit).
4. Open **Export** in the grid toolbar and choose **CSV**. The workbench pages through every matching row across all pages and saves `orders-export.csv`.

Open `orders-export.csv` and you'll see the header row followed by the highest open order:

```text
ID,Customer ID,Region,Status,Total,Ordered At,Note
321,321,east,open,997.50,2026-11-17,
```

Hiding a column with **Columns** only hides it on screen; hidden columns are still exported.

The CSV header uses the grid's column labels, and `Customer ID` writes the raw foreign key (`321`) even though the grid shows the customer's name. If you need resolved display names instead, export CSV from the [report runner](/BifrostQL/guides/workbench/printable-tables/). The trailing comma marks a `NULL` `Note`.

Choosing **JSON** from the same **Export** menu saves `orders-export.json` as a pretty-printed 2-space array. Unlike CSV, its keys use the database column names (`id`, `customer_id`), and decimals serialize as strings; order 321 includes `"total": "997.50"` and `"ordered_at": "2026-11-17"`.

Every export reads all of its rows before writing the file, so a failed request while paging leaves no partial file and shows an `Export failed: ...` notice with the error message. Fix the underlying error and run the export again.

## Where you can export

CSV quoting and the formula guard work the same across every workbench surface, while what goes into the file depends on the view.

| Surface | Trigger | Formats | Row limit | What gets exported |
| --- | --- | --- | --- | --- |
| Data grid | **Export** dropdown in the grid toolbar | CSV, JSON | 100,000 rows | The grid exports every filtered and sorted row across all pages, including long-text and hidden columns. It leaves out binary columns unless they're part of the primary key. |
| Table sidebar | **Actions for `<Table>`** button, then **Download CSV** or **Download JSON** | CSV, JSON | 100,000 rows | The sidebar exports the whole unfiltered table without opening the grid. A full download shows a notice such as `Orders exported (5,000 rows)`. |
| [SQL console](/BifrostQL/guides/workbench/sql-editor/) and visual query builder | **Export CSV** or **Export JSON** above the result grid | CSV, JSON | First 1,000 rows | Both share the same result grid and export the rows returned by the statement as `query-result-export.csv` or `query-result-export.json`. |
| [Report runner](/BifrostQL/guides/workbench/printable-tables/) | **Export CSV** beside **Print** | CSV | 100,000 rows | The one file holds all the report's rows, with the column labels as headers, and is named after the report (for example, `orders.csv`). |
| [Charts](/BifrostQL/guides/workbench/charts/) | **Export CSV** or **Export PNG** beside the chart | CSV, PNG | — | The CSV holds the plotted points shown in the chart instead of the underlying table rows, named after the chart (for example, `Orders-by-region.csv` and `Orders-by-region.png`). |
| [Pivots](/BifrostQL/guides/workbench/pivot-ui/) | **Export CSV** | CSV | — | The export writes the pivot table as shown, totals included, named after the pivot (for example, `Orders by region and status-export.csv`). |

The app has no setting to raise the SQL result cap. When a query such as `SELECT * FROM orders ORDER BY id` has more rows, the result header warns `Statement 1 · 1,000 rows: the first 1,000 only, the result has more. Add WHERE or LIMIT/TOP to narrow it`, so narrow the query or export from the data grid instead.

## Row caps and cancellation

Grid exports pull results in batches of 500 rows, and while an export is paging the toolbar button switches to **Cancel (`<fetched>`)**, such as `Cancel (26,000)`. Clicking **Cancel** stops the run, writes no partial file, and shows no error notice. Leaving the table cancels an in-flight export the same way.

When a table goes over the row limit, such as an `order_items` table with `100,500` rows, the grid and the sidebar handle it differently.

- **From the grid toolbar**, the workbench asks before downloading. The dialog is titled `Export the first rows only?` and reads `This export has 100,500 rows, over the 100,000 row limit. Only the first 100,000 rows will be exported.` with **Cancel** and **Export 100,000 rows** buttons. If you confirm, it writes the capped rows and shows the notice `Export truncated at 100,000 rows.`
- **From the table sidebar**, the download truncates without asking, so don't assume a sidebar download holds an entire large table. The workbench shows that same truncation notice alongside a summary such as `Order Items exported (truncated to 100,000 of 100,500 rows)`.

The `<Editor>` component doesn't expose a `rowCap` prop. If your embedded app needs a different ceiling or page size, call `exportAllRows` in the [programmatic API](#programmatic-api) directly.

## CSV and JSON formatting

CSV output follows RFC 4180 (the standard comma-separated values format): rows end with CRLF (`\r\n`), and any field containing a comma, double quote, carriage return, or newline is wrapped in double quotes with internal quotes doubled (`""`). Non-`Date` objects are JSON-encoded. Every CSV file the desktop app writes starts with a UTF-8 byte-order mark (BOM, `EF BB BF`) so Excel opens accented names cleanly, with no UI toggle to omit it; use `buildCsv` in the [programmatic API](#programmatic-api) when you need CSV without one.

Both formats keep `NULL` and empty strings distinct. In CSV, `NULL` writes as a bare empty field while an empty string writes as a pair of double quotes (`""`), so downstream tools can tell them apart in the raw bytes. In JSON, `NULL` becomes `null` and an empty string stays `""`.

`BigInt` values (JavaScript's arbitrary-precision integers) serialize as exact decimal strings in JSON so 64-bit primary keys survive JavaScript parsing without `Number` precision loss past `2^53`. In CSV, all digits of a `BigInt` or `Decimal` are written to the file, though CSV has no column types, so a spreadsheet may still round a long number when it opens it. Dates depend on the surface: UI exports write the date text returned by the server (on SQL Server in the walkthrough, the data grid writes `2026-01-01` while the SQL result grid includes a time part, `2026-01-01T00:00:00`), whereas JavaScript `Date` objects passed directly to `buildCsv` or `buildJson` format as UTC ISO 8601 (`YYYY-MM-DDTHH:mm:ss.sssZ`).

`buildJson` defaults to `'array'` (the pretty-printed array the UI writes) and accepts `'lines'` for NDJSON (newline-delimited JSON, one compact object per line separated by `\n`). The UI has no toggle for NDJSON, so use the [programmatic API](#programmatic-api) when you need it.

### Example output

Pass these three rows to `buildCsv(headers, rows)` and `buildJson(headers, rows)` to see how `BigInt`, quoting, `null`, empty strings, and `Date` objects come out:

```ts
const headers = ['id', 'name', 'note', 'amount', 'created'];
const rows = [
  [9007199254740993n, 'Acme, "West"', null, '-12.50', new Date('2026-07-14T12:34:56.000Z')],
  [2, 'Beta', '', -5, new Date('2026-07-15T08:00:00.000Z')],
  [3, '=SUM(A1)', '-5+cmd', 10, new Date('2026-07-16T09:30:00.000Z')],
];
```

`buildCsv` writes:

```text
id,name,note,amount,created
9007199254740993,"Acme, ""West""",,-12.50,2026-07-14T12:34:56.000Z
2,Beta,"",-5,2026-07-15T08:00:00.000Z
3,'=SUM(A1),'-5+cmd,10,2026-07-16T09:30:00.000Z
```

`buildJson` with its default `mode: 'array'` writes:

```json
[
  {
    "id": "9007199254740993",
    "name": "Acme, \"West\"",
    "note": null,
    "amount": "-12.50",
    "created": "2026-07-14T12:34:56.000Z"
  },
  {
    "id": 2,
    "name": "Beta",
    "note": "",
    "amount": -5,
    "created": "2026-07-15T08:00:00.000Z"
  },
  {
    "id": 3,
    "name": "=SUM(A1)",
    "note": "-5+cmd",
    "amount": 10,
    "created": "2026-07-16T09:30:00.000Z"
  }
]
```

## Formula-injection guard

Spreadsheets execute cells that start with certain characters as formulas, a bug class tracked as CWE-1236 (spreadsheet formula injection). In CSV output, only a string cell starting with `=`, `+`, `-`, `@`, tab (`\t`), or carriage return (`\r`) gets a leading apostrophe (`'`) so spreadsheets open it as plain text.

Typed JavaScript numbers stay as they are. Because BifrostQL returns `BigInt` and `Decimal` columns as decimal strings (see [Schema generation](/BifrostQL/concepts/schema-generation/)), strings holding only a complete decimal numeric literal (`-12.50`, `+12.50`, `-1.5e3`), `-Infinity`, or `NaN` are left alone. If a string starts with `+` or `-` and has any extra characters past the number (such as `+1+1` or `-5+cmd`), it still gets the prefix. A script that reads the CSV finds that apostrophe in the data; JSON has none.

| Input value | JS type | CSV output |
| --- | --- | --- |
| `=SUM(A1)` | `string` | `'=SUM(A1)` |
| `+1+1` | `string` | `'+1+1` |
| `-5+cmd` | `string` | `'-5+cmd` |
| `@cmd` | `string` | `'@cmd` |
| `\tcmd` | `string` | `'\tcmd` |
| `\rcmd` | `string` | `"'\rcmd"` |
| `-5` | `number` | `-5` |
| `-12.50` | `string` | `-12.50` |
| `+12.50` | `string` | `+12.50` |
| `-1.5e3` | `string` | `-1.5e3` |
| `-Infinity` | `string` | `-Infinity` |
| `NaN` | `string` | `NaN` |

## Where saved files go

In a web browser, exports download the file directly. In the desktop window, exports from every surface open your operating system's save dialog instead.

If you embed `<Editor>` in your own React app (see [embeddable data editor](/BifrostQL/guides/embedded-editor/)), pass a `saveFile` prop to handle downloads yourself. Every editor download goes through that prop, including binary downloads from the content viewer, which pass `encoding: 'base64'` with base64-encoded bytes in `content`. Check `encoding` and decode base64 payloads; otherwise your saver writes raw base64 text as the file.

In the example below, `/api/exports` and its `X-Export-Filename` header stand in for an endpoint you write on your own server:

```tsx
import { Editor } from '@standardbeagle/edit-db';

async function saveFile({
  filename,
  content,
  mime,
  encoding,
}: {
  filename: string;
  content: string;
  mime: string;
  encoding?: string;
}): Promise<void> {
  const body =
    encoding === 'base64'
      ? Uint8Array.from(atob(content), (ch) => ch.charCodeAt(0))
      : content;

  const res = await fetch('/api/exports', {
    method: 'POST',
    headers: {
      'Content-Type': mime,
      'X-Export-Filename': filename,
    },
    body,
  });
  if (!res.ok) {
    throw new Error(`Save failed (${res.status})`);
  }
}

export function Admin() {
  return <Editor uri="/graphql" saveFile={saveFile} />;
}
```

If your `saveFile` throws or rejects, the editor surfaces the error with an `Export failed: ...` notice.

## Programmatic API

The export helpers behind the workbench are exported directly from `@standardbeagle/edit-db`.

| Export | What it does |
| --- | --- |
| `buildCsv(headers, rows, options?)` | RFC 4180 CSV serializer; the workbench turns `options.bom` on for its own files, while in your own code it is off unless you pass `{ bom: true }`, which Excel needs. |
| `buildJson(headers, rows, options?)` | BigInt-safe JSON serializer; `options.mode` defaults to `'array'`, and `'lines'` switches to NDJSON. |
| `formatCsvCell(value)` | Single-cell CSV formatter with RFC 4180 quoting and the formula guard. |
| `exportAllRows(options)` | Paged runner taking `headers`, `format`, `fetchPage(offset, limit, signal)`, and optional `pageSize`, `rowCap`, `signal`, and `onProgress`, returning `{ content, rowCount, total, truncated }`. |
| `DEFAULT_ROW_CAP` | The `100_000`-row ceiling constant. |
| `UTF8_BOM` | The UTF-8 byte-order mark string. |
| `downloadTextFile` | Browser downloader that saves a string as a file. |
| `filenameFor` | Filename helper that formats `<base>-export.<ext>`. |
| `mimeFor` | MIME type helper for `'csv'` and `'json'`. |

In the example below, `fetchMyPage` is your own function that loads one slice and returns `{ rows, total }`, with each row as a positional array aligned to `headers`:

```ts
import {
  buildCsv,
  buildJson,
  exportAllRows,
  DEFAULT_ROW_CAP,
} from '@standardbeagle/edit-db';

const csvWithBom = buildCsv(['id', 'name'], [[1, 'Ada']], { bom: true });
const ndjson = buildJson(['id', 'name'], [[1, 'Ada'], [2, 'Grace']], { mode: 'lines' });

const result = await exportAllRows({
  headers: ['id', 'name'],
  format: 'json',
  pageSize: 500,
  rowCap: DEFAULT_ROW_CAP,
  fetchPage: async (offset, limit, signal) => {
    const page = await fetchMyPage(offset, limit, signal);
    return { rows: page.rows, total: page.total };
  },
});
```

## Related

- [Filtering the data grid](/BifrostQL/guides/workbench/filtering/): Column filters, quick search, and scoped views narrow the grid before you export.
- [Grid grouping](/BifrostQL/guides/workbench/grouping/): The grid groups rows on the server when you want counts and sums by category instead of raw rows.
- [Tabular reports](/BifrostQL/guides/workbench/printable-tables/): The report runner formats print layouts with resolved foreign-key labels and exports CSV.
- [SQL console](/BifrostQL/guides/workbench/sql-editor/): The SQL console runs ad-hoc queries and exports their results.
- [Schema generation](/BifrostQL/concepts/schema-generation/): This page explains why BifrostQL returns `BigInt` and `Decimal` columns as decimal strings.
- [Embeddable data editor](/BifrostQL/guides/embedded-editor/): This guide covers embedding `@standardbeagle/edit-db` and configuring `<Editor>` props.
- [Data workbench overview](/BifrostQL/guides/workbench/): The overview covers launching `bifrostui`, connecting a database, and the rest of the workbench panes.
