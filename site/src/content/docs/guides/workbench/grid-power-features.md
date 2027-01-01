---
title: "Grid Sort, Copy, Paging, and Go to Record"
description: "Sort the BifrostQL data grid on multiple columns, copy cells or rows as TSV, JSON, or SQL INSERT, page up to 1,000 rows, and jump to a row by key."
---

When you're hunting down a row in a big table, the BifrostQL Data Workbench (the desktop database viewer) and the embedded `@standardbeagle/edit-db` editor give you multi-column sorting, cell and row copy, pages up to 1,000 rows, and direct lookup by primary key. If you'd rather pull every matching row into a file at once, use [Export Everywhere](/BifrostQL/guides/workbench/export/) instead.

To run through the steps below on the sample shop database (1,200 customers and 5,000 orders), execute [busy-shop.sql](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/big-table/db/busy-shop.sql) in an empty SQL Server database and follow [Connect to the shop database](/BifrostQL/guides/desktop-app/#connect-to-the-shop-database).

## Try the grid on the shop database

Open the **Orders** table. It loads sorted by `id`, so order 1 sits at the top while you try the copy steps:

1. **Copy one cell.** Focus order 1's **Total** cell and press **Ctrl+C** (**Cmd+C** on macOS). The toolbar status line shows `Copied`, and your clipboard holds the raw number `47.50`.
2. **Copy a row as SQL.** Hover over order 1, select **Copy row**, and choose **Copy as SQL INSERT**. The toolbar announces `Copied row as SQL INSERT`, and your clipboard holds this statement:

   ```sql
   INSERT INTO [dbo].[orders] ([id], [customer_id], [region], [status], [total], [ordered_at], [note]) VALUES (1, 1, N'east', N'shipped', 47.50, N'2026-01-01', N'=SUM(A1)');
   ```

   To run it, take out `id` and its value, because the database assigns that key.
3. **Sort by Total.** Click the **Total** column label twice to put the highest totals at the top (a browser shows `?sort=total:desc` in the address bar).
4. **Load 1,000 rows and jump to page 3.** Open **Rows per page** in the pager and choose **1,000**. With the default row limit (`max-query-rows`, 10,000 rows per page unless the server sets another value), the pager updates to `Page 1 of 5 · 5,000 rows`. Type `3` in **Go to page** and press **Enter** to jump to page 3.
5. **Jump straight to order 4999.** Press **Ctrl+G** (**Cmd+G** on macOS), enter `4999`, and select **Go**. The grid opens `/orders/4999` with the banner `Orders row ID 4999`. Select **Show all Orders** to go back to the whole table.

## Sort from the column header

A plain click on a column label makes it the only sort key and cycles through ascending, descending, and unsorted. Hold **Shift** while clicking another column label to append it as the next sort key; each sorted header then shows a small rank badge (`1`, `2`, `3`...) for its position. You can run the same single- and multi-column sorts from the keyboard; see [Keyboard shortcuts](#keyboard-shortcuts).

For example, clicking **Region** and then **Shift+clicking** **Total** sets `?sort=region:asc,total:asc`. **Shift+clicking** **Total** again flips it in place to `?sort=region:asc,total:desc`, and a third **Shift+click** drops **Total**, leaving `?sort=region:asc` only.

The grid sends your active sort columns to the server in order, with the table's primary key as the final tie-break.

Your sort is written into the page address. The desktop window shows no address bar, so copying a link to open the same sorted view is for the browser. Each change to the table, sort, filters, or grouping adds one history entry, so switching from **Total** to **Region** and pressing **Back** once returns the grid to **Total**. If a table or record form holds unsaved edits, leaving it asks `Discard unsaved work?` first.

A few column types follow special sort rules:

- **Foreign-key columns** that display a related label sort by that label first, then by the stored key.
- **Binary, long text, and JSON columns** can't be sorted.

Each column header also opens a `<Column> column actions` menu. It shows the column's type and nullability (for example, `DECIMAL · required`) along with ascending sort, descending sort, clear sort when sorted, [Filter](/BifrostQL/guides/workbench/filtering/), hide, and reset column widths.

The sorted header carries the sort direction for screen readers.

## Copy a cell or a row

Copying a focused cell with **Ctrl+C** (**Cmd+C** on macOS) puts the raw database value on your clipboard. A foreign-key cell copies its stored key (`1` for a customer cell showing `Ada Park`), and a cell holding `=SUM(A1)` copies `=SUM(A1)` with no prefix. If you've highlighted text inside a cell yourself (such as `Ada`), the browser copies your selection instead.

To copy a whole row, hover over it to show its action toolbar (**Copy row**, **Edit row**, **Delete row**) and open **Copy row**. Choosing a format announces `Copied row as TSV`, `Copied row as JSON`, or `Copied row as SQL INSERT` in the toolbar:

- **Copy as TSV** writes tab-separated values with a header line of column labels (for `orders`, `ID`, `Customer ID`, `Region`, `Status`, `Total`, `Ordered At`, and `Note`) and one line with the row's values, ready to paste into a spreadsheet. Foreign-key columns write their stored key, and any value starting with `=`, `+`, `-`, `@`, a tab, or a carriage return gets a leading single quote (`'=SUM(A1)`) so spreadsheets don't run it as a formula.
- **Copy as JSON** writes one JSON object keyed by database column name with no formula prefix. Decimal values stay exact strings (such as `"total": "47.50"`) because JavaScript numbers would round long ones.
- **Copy as SQL INSERT** writes one `INSERT INTO ... VALUES (...)` statement quoted for the connected database engine, with no formula prefix; take out the key column and its value when the database assigns keys itself.

Before building the output, a row copy re-reads the row from the server by its primary key so hidden columns and current database values are included. On tables without a primary key, row copy can only use what the grid has loaded, so hidden columns may be missing.

Binary columns and deleted rows can't be copied:

- **Binary columns** (`binary`, `varbinary`, `image`, `blob` types, and `bytea`) are never copied. **Ctrl+C** (**Cmd+C** on macOS) on a binary cell copies nothing and shows `Binary values are not copied.` in the toolbar status line. On a row copy, binary columns are left out and the rest of the row copies normally.
- **Deleted rows** can't be re-read during a row copy. If someone removed the row after the grid loaded, the status line shows `The row no longer exists.` instead of copying.

When you embed `@standardbeagle/edit-db`, pass `sqlDialect` so SQL `INSERT` statements match your database engine (the desktop Data Workbench passes your connection's engine automatically):

```tsx
<Editor uri="/graphql" sqlDialect="postgres" />
```

See [SQL INSERT quoting by dialect](#sql-insert-quoting-by-dialect) for the supported values.

## Large pages and Go to page

By default, **Rows per page** is `Fit`, so each page holds as many rows as the window can show. The `of N` page count in the pager changes as you resize the window, while the total row count (`5,000 rows`) stays the same.

The menu offers `Fit`, `10`, `20`, `30`, `50`, `100`, `250`, `500`, and `1,000`. Type a page number in **Go to page** and press **Enter** to jump straight there. At 1,000 rows per page across the 5,000 orders (5 pages), entering an out-of-range page like `99` keeps you on the current page and shows `Enter a page from 1 to 5.` in the pager. Unlike the sort order, the current page number isn't stored in the URL.

The grid never gets more rows per page than the row limit (`max-query-rows`), `10,000` unless the server sets another value. When you embed the editor, set it in your server's [metadata](/BifrostQL/reference/configuration/).

When the row limit (`max-query-rows`) is below `1,000`, sizes above the row limit disappear from the menu and the row limit takes their place, so the pager never offers a page size the server won't fill. With a `300`-row limit on `orders`, for instance, the menu ends with `250` and `300 (server limit)`, and the pager shows `Server limit: 300 rows per page` alongside `Page 1 of 17 · 5,000 rows`.

## Go to record

**Go to record** is only offered on tables with a primary key. Open the **Go to record** dialog with **Ctrl+G** (**Cmd+G** on macOS) to jump straight to one row by its primary key without paging or filtering; the shortcut does nothing while another dialog is open. The dialog prompts `Open a row in <Table> by its <ID>.` and opens a single-row view, such as `/orders/4999` with the banner `Orders row ID 4999`. Selecting **Show all Orders** goes back to the whole table (`/orders`), clearing any active sort and starting at page 1.

On a table with a composite primary key (a key made of more than one column), the dialog shows one box per key column and uses all of them to find the row. Before sending a request, it checks every key box against its column type, and BigInt keys stay exact without rounding. On an integer key, entering `abc` or `1.5` stops you with `ID is a whole number.` in the dialog.

If an input is refused or no row matches, the dialog stays open and puts the cursor in the box that failed so you can fix it and try again. Looking up `99999` in `orders` shows `No Orders row has ID 99999.` right inside the dialog; with a two-part key the message names every column (`No <Table> row has <Column> <value>, <Column> <value>.`).

## Reference

### Keyboard shortcuts

| Action | Keyboard path |
| --- | --- |
| Cycle single-column sort | Arrow to a header cell, press **Enter** to focus its label, then press **Enter** to cycle. |
| Add or flip a secondary sort key | From that focused header label, press **Shift+Enter**. |
| Copy a focused cell | Press **Ctrl+C** (**Cmd+C** on macOS). |
| Open the **Copy row** menu | From a focused cell, press **End** to reach the actions cell, **Enter** to focus **Copy row**, **Enter** to open the menu, arrow keys to the format, then **Enter**. |
| Open **Go to record** | Press **Ctrl+G** (**Cmd+G** on macOS) on a table grid when no other dialog is open. |

### SQL INSERT quoting by dialect

| `sqlDialect` | Identifiers | Booleans |
| --- | --- | --- |
| `sqlserver` | `[col]` | `1`, `0` |
| `postgres` | `"col"` | `TRUE`, `FALSE` |
| `sqlite` | `"col"` | `1`, `0` |
| `mysql` | `` `col` `` | `1`, `0` |
| Omitted (default) | `"col"` | `1`, `0` |

For string literals, only `sqlserver` adds an `N` prefix (`N'text'`), and only `mysql` doubles backslashes. Every engine except SQLite puts the schema in front of the table name.

## Related

- [Data Workbench overview](/BifrostQL/guides/workbench/): launching the desktop app, connecting, and browsing tables.
- [Filtering the Grid](/BifrostQL/guides/workbench/filtering/): narrowing rows from column menus and search.
- [Grid Grouping](/BifrostQL/guides/workbench/grouping/): rolling rows into summary buckets.
- [Export Everywhere](/BifrostQL/guides/workbench/export/): downloading every matching row at once.
- [Embeddable Data Editor](/BifrostQL/guides/embedded-editor/): mounting `@standardbeagle/edit-db` in a React app.
