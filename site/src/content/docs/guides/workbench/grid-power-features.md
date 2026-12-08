---
title: "Grid Sort, Copy, Paging and Go to Record"
description: "Sort the BifrostQL data grid by one or several columns from the header, copy a cell or a row as TSV, JSON or an SQL INSERT, page up to 1,000 rows, jump to a page, and open a row by its primary key."
---

The data grid in the workbench (and in the embedded `@standardbeagle/edit-db`
editor) has four features for people who work through a lot of rows: header
sorting on one or more columns, copying, large pages with a page jump, and Go
to record. Every one of them works from the keyboard.

## Sort from the column header

- **Click a column's label** to sort by it. Each click moves the column one
  step: ascending, descending, then unsorted. A plain click makes that column
  the only sort key.
- **Shift+click** another label to add it as the next sort key. Each sorted
  header then shows its place in the sort as a small number (1, 2, 3...).
  Shift+click a sorted column again to flip its direction in place, and once
  more to drop it from the sort.
- From the keyboard, move to a header cell with the arrow keys, press **Enter**
  to reach its label button, then press **Enter** to cycle the sort or
  **Shift+Enter** to add the column as another key.
- The **chevron** beside each label opens the column menu (sort, filter, hide,
  reset widths), as the label did before.

The grid sends every key to the server in order, and the server adds one
`ORDER BY` key for each, with the primary key as a final tie-break. The
`sort` argument already takes a list:

```graphql
posts(sort: [status_asc, title_desc], limit: 50) { data { post_id status title } }
```

The sort is kept in the address as `?sort=status:asc,title:desc`, so a copied
link or **Back** restores it. Screen readers hear the direction of the
primary sort column (`aria-sort`); the other keys announce their number and
direction on their header button.

## Copy a cell or a row

- **Ctrl+C** (Cmd+C on macOS) on a focused cell copies the value stored in the
  database. A foreign-key cell copies the key, not the label it shows. If you
  have selected text yourself, the browser copies that instead.
- The row's **Copy row** button (it appears on the row's hover toolbar, and
  is the next **Tab** stop after a focused cell) copies the whole row as:
  - **TSV**: a header line of column labels and one line of values, ready to
    paste into a spreadsheet.
  - **JSON**: one object keyed by column name. BigInt and decimal values stay
    exact strings.
  - **SQL INSERT**: one `INSERT INTO ... VALUES (...)` statement, quoted for
    the connected engine: `[col]` and `N'text'` on SQL Server, `"col"` on
    PostgreSQL and SQLite, `` `col` `` on MySQL (with backslashes doubled).
    Booleans are written as `TRUE`/`FALSE` on PostgreSQL and `1`/`0` elsewhere.

A row copy reads the row again by its key, so long text the grid shows
truncated, and columns you have hidden, are copied whole and current. Binary
columns (blob, bytea, varbinary, image) are never copied. A cell copy of one
says so instead.

The grid reports each copy, for example "Copied" or "Copied row as SQL
INSERT", in a status line in its toolbar, and a screen reader announces it.

When you embed the editor, pass the engine so the INSERT matches it:

```tsx
<Editor uri="/graphql" sqlDialect="postgres" />
```

`sqlDialect` takes `sqlserver`, `postgres`, `mysql` or `sqlite`. Without it the
INSERT uses standard SQL quoting (double-quoted identifiers). The desktop app
passes the connection's engine for you.

## Large pages and Go to page

**Rows per page** offers Fit, 10, 20, 30, 50 and 100, then 250, 500 and 1,000.
The server never returns more rows than its row ceiling, `max-query-rows`
(10,000 unless the host sets it lower). When the ceiling is below 1,000, the
larger sizes are left out, the ceiling is offered in their place as, for
example, **300 (server limit)**, and the pager says "Server limit: 300 rows per
page". The page size is never larger than what the server will return, so
the page count stays true.

When there is more than one page, **Go to page** sits in the pager. Type a
page number and press **Enter** (or **Go**). A number outside the range is
refused in place with the valid range. The pager also shows the page, the
page count and the total number of matching rows.

## Go to record

Press **Ctrl+G** (Cmd+G) on a table grid, or use **Go to record** in the
toolbar, to open a row by its primary key. The dialog has one box for each key
column, so a composite key asks for every part. Each value is checked against
its column's type first: an integer key takes whole numbers only, and a BigInt
key keeps every digit.

- If the row exists, the grid opens it in the by-key view (`/<table>/<key>`),
  with **Show all** to return to the whole table.
- If no row has that key, the dialog says so, for example "No Post Tags row
  has Post Id 99999, Tag Id 1.", and stays open so you can correct it.

Go to record is offered on tables with a primary key. Ctrl+G does nothing while
another dialog is open.

## Related

- [Data Workbench overview](/BifrostQL/guides/workbench/)
- [Grid Grouping](/BifrostQL/guides/workbench/grouping/)
- [Export Everywhere](/BifrostQL/guides/workbench/export/), for every matching row rather than one
- [Embedded editor](/BifrostQL/guides/embedded-editor/)
