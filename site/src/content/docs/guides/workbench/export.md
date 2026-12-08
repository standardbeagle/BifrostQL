---
title: "CSV and JSON Database Export in BifrostQL"
description: "Export full filtered SQL result sets to RFC 4180 CSV or BigInt-safe JSON with CWE-1236 formula guards, row-cap confirmation, and native save."
---

The data grid, the table sidebar, the [SQL console](/BifrostQL/guides/workbench/sql-editor/),
and the visual query builder all export CSV and JSON. The
[report runner](/BifrostQL/guides/workbench/printable-tables/) exports CSV beside
its **Print** button. The export surfaces use the shared export utilities from
`@standardbeagle/edit-db` (`buildCsv`, `buildJson`, and `exportAllRows`), so the
formatting and safety rules below apply across every surface.

## How to export

| Surface | Trigger | Formats | Scope |
| --- | --- | --- | --- |
| Data grid | **Export** dropdown in the grid toolbar | CSV, JSON | Full filtered and sorted result set across all pages (long-text columns included; non-PK binary columns excluded) |
| Table sidebar | Kebab menu on any table row -> **Download CSV** / **Download JSON** | CSV, JSON | Unfiltered table across all pages without opening the grid |
| SQL console & visual query builder | **Export CSV** / **Export JSON** buttons above the result grid | CSV, JSON | Materialized rows returned by the statement (subject to the bridge's `maxRows` limit, default 1,000) |
| Report runner | **Export CSV** beside **Print** | CSV | The report's columns, headed by their labels, across all pages up to the 100,000-row cap |

The UI export controls do not expose a UTF-8 BOM toggle or an NDJSON toggle:

- Grid, table-sidebar, and SQL result-grid CSV exports prepend the UTF-8 BOM (`EF BB BF`) automatically so Excel opens the file as UTF-8.
- UI JSON exports always emit a pretty-printed JSON array (`mode: 'array'`).
- To omit the BOM or emit newline-delimited JSON (`mode: 'lines'`), call the programmatic helpers from `@standardbeagle/edit-db`.

## Format and safety rules

- **Full result set across pages.** A grid export with an active column filter and sort pages through the fetcher in chunks of 500 rows (default `pageSize`) until all matching rows are collected. The exported row count matches the server's `total` for that filter, up to the row cap.
- **RFC 4180 CSV.** Rows are separated by CRLF (`\r\n`). Any field containing a comma, double quote, carriage return, or newline is wrapped in double quotes with internal quotes doubled (`""`). `NULL` (`null` or `undefined`) is written as a bare empty field, while an empty string (`""`) is written as a quoted empty pair (`""`) so the two stay distinguishable in the output bytes. `BigInt` values serialize as exact decimal strings, `Date` instances serialize as UTC ISO 8601 (`YYYY-MM-DDTHH:mm:ss.sssZ`), and non-`Date` objects are JSON-encoded.
- **BigInt-safe JSON.** `buildJson` supports two modes: `'array'` (default, a pretty-printed JSON array with 2-space indentation) and `'lines'` (NDJSON, one compact JSON object per line separated by `\n`). `BigInt` values serialize as exact decimal strings rather than JavaScript numbers so 64-bit primary keys round-trip without precision loss past 2^53. `Date` instances serialize as UTC ISO 8601 (`YYYY-MM-DDTHH:mm:ss.sssZ`), `NULL` becomes JSON `null`, and empty strings remain `""`.

### Example output

Given these three rows passed to `buildCsv(headers, rows)` and `buildJson(headers, rows)`:

```ts
const headers = ['id', 'name', 'note', 'amount', 'created'];
const rows = [
  [9007199254740993n, 'Acme, "West"', null, '-12.50', new Date('2026-07-14T12:34:56.000Z')],
  [2, 'Beta', '', -5, new Date('2026-07-15T08:00:00.000Z')],
  [3, '=SUM(A1)', '-5+cmd', 10, new Date('2026-07-16T09:30:00.000Z')],
];
```

CSV output (`null` is bare empty `,,`, empty string is `""`, formula strings get a leading `'`, and numeric literals stay unprefixed):

```text
id,name,note,amount,created
9007199254740993,"Acme, ""West""",,-12.50,2026-07-14T12:34:56.000Z
2,Beta,"",-5,2026-07-15T08:00:00.000Z
3,'=SUM(A1),'-5+cmd,10,2026-07-16T09:30:00.000Z
```

JSON output (default `mode: 'array'`):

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

### Formula-injection guard (CWE-1236)

In CSV output, any string cell starting with `=`, `+`, `-`, `@`, tab (`\t`), or carriage return (`\r`) gets a leading apostrophe (`'`) so spreadsheets open it as text instead of running it as a formula.

Numeric values arrive typed and are left unchanged. Because BifrostQL returns `BigInt` and `Decimal` columns as decimal strings (to avoid IEEE 754 rounding past 15–17 significant digits), a string holding only a complete decimal numeric literal (`-5`, `+12.50`, `-1.5e3`) is exempt too. Any characters after the numeric literal still trigger the prefix.

| Input value | JS type | CSV output | Rule applied |
| --- | --- | --- | --- |
| `=SUM(A1)` | `string` | `'=SUM(A1)` | Leading `=` prefixed |
| `+1+1` | `string` | `'+1+1` | Non-numeric tail prefixed |
| `-5+cmd` | `string` | `'-5+cmd` | Characters past numeric literal prefixed |
| `@cmd` | `string` | `'@cmd` | Leading `@` prefixed |
| `-5` | `number` | `-5` | Numeric value left unchanged |
| `-12.50` | `string` | `-12.50` | Complete numeric literal exempt |
| `+12.50` | `string` | `+12.50` | Complete numeric literal exempt |
| `-1.5e3` | `string` | `-1.5e3` | Complete scientific numeric literal exempt |

### Row cap and cancellation

The default row cap is `100,000` rows (`DEFAULT_ROW_CAP`) and the default paging batch size is `500` rows.

- **Grid toolbar export:** When the server's `total` exceeds `100,000`, the grid asks for confirmation before paging and warns that only the first `100,000` rows will be exported. Confirming exports the first `100,000` rows and displays a truncation toast (`Export truncated at 100,000 rows.`).
- **Table sidebar download:** Caps at `DEFAULT_ROW_CAP` (`100,000`) without a confirmation prompt and reports truncation in the completion toast.
- **Cancellation:** While a grid export is paging, the toolbar button switches to **Cancel (`<fetched>`)**. Clicking **Cancel** aborts the signal passed to `fetchPage`, stops the in-flight request, writes no partial file, and suppresses error toasts. Unmounting the grid aborts any in-flight export the same way.
- **Customizing the cap:** `<Editor>` does not expose a `rowCap` prop. Call `exportAllRows` directly with a custom `rowCap` (or `pageSize`) when you need a different limit.

## Programmatic API

Embedders can import the export helpers directly from `@standardbeagle/edit-db`:

- `buildCsv(headers, rows, options?)` — `options.bom` defaults to `false`; pass `{ bom: true }` to prepend `UTF8_BOM`.
- `buildJson(headers, rows, options?)` — `options.mode` is `'array'` (default) or `'lines'` (NDJSON).
- `formatCsvCell(value)` — formats one cell with RFC 4180 quoting and CWE-1236 protection.
- `exportAllRows(options)` — pages `fetchPage(offset, limit, signal)` until `total` or `rowCap` is reached, returning `{ content, rowCount, total, truncated }`.
- `DEFAULT_ROW_CAP` (`100_000`), `UTF8_BOM`, `downloadTextFile`, `filenameFor`, and `mimeFor`.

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
  json: { mode: 'lines' },
  pageSize: 500,
  rowCap: DEFAULT_ROW_CAP,
  fetchPage: async (offset, limit, signal) => {
    const page = await fetchMyPage(offset, limit, signal);
    return { rows: page.rows, total: page.total };
  },
});
```

## Delivery

In the browser, exports download a `Blob` through a transient `<a download>` element (`downloadTextFile`). On the desktop shell, the editor's exports (grid toolbar and the table sidebar's Download actions) route through the native `save-file` bridge: the OS save dialog picks the destination, a cancelled dialog writes nothing, and the shell displays `Saved <path>`. SQL console and visual query builder result grids download directly through the browser `Blob` path.

Hosts embedding `<Editor>` can supply their own saver with the `saveFile` prop:

```tsx
import { Editor } from '@standardbeagle/edit-db';

async function saveFile({
  filename,
  content,
  mime,
}: {
  filename: string;
  content: string;
  mime: string;
}): Promise<void> {
  const res = await fetch('/api/exports', {
    method: 'POST',
    headers: {
      'Content-Type': mime,
      'X-Export-Filename': filename,
    },
    body: content,
  });
  if (!res.ok) {
    throw new Error(`Save failed (${res.status})`);
  }
}

export function Admin() {
  return <Editor uri="/graphql" saveFile={saveFile} />;
}
```

Throwing or rejecting inside `saveFile` surfaces the error through the editor's toast notification.

## Related

- [Grid grouping](/BifrostQL/guides/workbench/grouping/) — grouping composes with export; the filter applies to both.
- [Tabular reports](/BifrostQL/guides/workbench/printable-tables/) — the report runner prints; it has no CSV export control.
- [Schema generation](/BifrostQL/concepts/schema-generation/) — why `BigInt` and `Decimal` columns are returned as decimal strings.
- [Embeddable data editor](/BifrostQL/guides/embedded-editor/) — embedding `@standardbeagle/edit-db` and configuring `<Editor>` props.
- [Data workbench overview](/BifrostQL/guides/workbench/)
