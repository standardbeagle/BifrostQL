---
title: "Filtering the Data Grid"
description: "Filter the BifrostQL workbench data grid by column, quick search, or scope, with server-side row counts, URL sync, and removable filter chips."
---

When a table holds thousands of orders, paging through the BifrostQL workbench data grid (the desktop app's table browser) takes too long. Filtering narrows the table on the server so row counts and paging cover every matching row, and each active filter shows up above the grid as a removable chip. If you'd rather see counts or totals by category instead of individual rows, use [Grid Grouping](/BifrostQL/guides/workbench/grouping/).

## Try it on the Orders table

Your own table works for these steps if it has a number column and a text column; to see the same numbers, run [busy-shop.sql](https://github.com/standardbeagle/BifrostQL/blob/main/site/videos/demos/big-table/db/busy-shop.sql) (a SQL Server script) in an empty SQL Server database first, then [connect to the shop database](/BifrostQL/guides/desktop-app/#connect-to-the-shop-database).

1. Open **Orders** in the workbench to see all 5,000 rows.
2. Filter for high-value orders. Open **Total column actions** in the column header. Pick **Filter**. Choose **Greater or equal**. Enter `500`.

   A chip reading `Total greater or equal 500.00` appears above the grid, and the address bar gains `cf=[["total","_gte","500"]]`. The footer updates to `2,524 rows` with a page count like `Page 1 of 230`, since **Rows per page** defaults to **Fit** and sizes pages to your window height.

3. Narrow those matches with quick search. In the toolbar search box (its column picker defaults to `ID` on `orders`), pick **Region**, type `we`, and press Enter or click **Filter**.

   A second chip reading `Region contains we` appears beside the first. Both filters apply on the server, dropping the grid to `632 rows` and adding `filter=["region","_contains","we","String!"]` to the URL.

4. Drop one filter without losing the other by clicking **×** on the `Total greater or equal 500.00` chip.

   Only the Region search stays active, and the grid updates to `1,250 rows`.

5. Click **Clear all** to bring back all `5,000 rows`.

If your filters don't match any rows, the grid is empty, the footer reads `0 rows`, and **Clear all** removes the filters.

Quick search matches text columns by contains and number columns by equals. If you pick a number column like **Total** and type `>100`, the search box rejects the input, keeps the current rows, and shows:

```text
Total takes a number; ">100" is not one. The rows shown are still from the last search. For greater than, less than or a range, use the Total column's filter.
```

Use the column header's **Filter** menu whenever you need inequalities or a range.

## Ways to filter

You can narrow a grid with column filters, quick search, or a view scope, and all three combine on the server. A **scope** pins the grid to one parent row or key, for instance when you open a customer's orders or follow a linked name to one record.

| Filter | How you set it | URL state |
| --- | --- | --- |
| **Column filter** | You open `<Column> column actions` in the header and pick **Filter**. | The `cf` query parameter |
| **Quick search** | You pick a column in the toolbar search box, type a term, and press Enter or click **Filter**. | The `filter` query parameter |
| **View scope** | You open a related list or follow a linked name to one row. | The route path (`/orders/from/customers/1`, `/customers/2`) |

You can stack filters across several columns at once. On `orders`, filtering **Status** by `open` produces `Status contains open` (`1,500 rows`). Without the **Status** filter, setting **Total** **Between** `100` and `200` and **Note** **Is not null** adds `Total between 100.00 and 200.00` and `Note is not null`; those two alone give `3 rows`.

### Foreign-key filters

When you filter a foreign-key column like **Customer ID**, you pick a parent row by its display label (a readable name instead of an internal key). Picking `Ada Park` adds `Customer ID is Ada Park` and shows her `5 rows`.

The parent-row list holds the first 100 rows, while its **Search…** box searches every parent row on the server. When the list is cut (as on the shop's 1,200 customers), it shows `Only the first 100 are listed. Search to find others.`

### Scoped views

Opening `/orders/from/customers/1` scopes the orders grid to customer 1, showing the scope chip `Customer ID is Ada Park` alongside a banner reading `Orders linked to Customers #1` and a `Show all Orders` button. Foreign-key cells show the linked row's name; clicking it opens that one record, which is the by-key route (like `/customers/2`). That view uses the same display-label format, showing `ID is Ben Ortiz` and `1 row`.

Column filters and quick search both work inside a scoped grid, display their chips beside the scope, and don't reach outside the parent row or key the view opened for.

## Working with filter chips

Every active filter appears as a chip in the bar above the grid so you can see why rows are hidden. Most chips read as the column's display label, the operator in plain words (`contains`, `greater or equal`, `on or after`, `between`, `is`), and the formatted value. Null checks like `Note is null` or `Note is not null` have no value. Values follow the grid's formatting: money formats as `500.00`, dates as `Dec 1, 2026`, enum codes as their labels, and foreign keys or scopes as the row's display label.

You can adjust or clear filters straight from the chip bar:

- Clicking a column filter chip's text opens its filter editor beside the chip, with the same operator picker and **Clear filter** action as the column menu.
- Clicking a chip's **×** button removes that single filter and leaves the rest in place; on a scope chip it leaves the scoped view and opens the full table (`/orders`) instead (the same as clicking `Show all Orders` in the banner).
- Clicking **Clear all** drops every column filter and quick search, while keeping any scope chip. Both a **Customer ID** filter and a scoped view on customer 1 show `Customer ID is Ada Park`, so the banner tells them apart: the filter goes with **Clear all**, and the scope stays.

When you print a grid, the printout keeps the filter chips without their **×** buttons so the page still shows which filters produced those rows.

## URLs and browser history

Every filter change writes straight to the address bar, so opening a pasted link brings back the exact filters and chips. Browser **Back** and **Forward** restore the grid's table, sort, filters, and grouping, with one history entry per change. If a table or record form holds unsaved edits, **Back** or **Forward** asks `Discard unsaved work?` only when it would leave those edits.

## Keyboard and screen readers

The chip bar is a list named **Active filters**, with each **×** button named `Remove filter:` plus the chip text (such as `Remove filter: Region contains we`) and each column filter's text button named `Edit filter:` with the same text. Removing a chip moves focus to the next chip's **×** button, or into the grid when there's no next chip. Once the server returns the updated rows, a polite live region (a status area screen readers announce once idle) reads the result, such as `Filter removed. 1,250 rows.` or `Filters cleared. 5,000 rows.`

## Column filter operators

Pick an operator from the column menu's **Filter** option; on True/False columns, **All** means no filter. Every date and date-time column across SQL Server, PostgreSQL, MySQL, and SQLite gets the calendar operators below along with a date picker.

| Column type | Available operators |
| --- | --- |
| **Text** | Equals, Not equals, Contains, Starts with, Ends with, Is null, Is not null |
| **Number** | Equals, Not equals, Greater than, Greater or equal, Less than, Less or equal, Between, Is null, Is not null |
| **Date and date-time** | On, Not on, After, On or after, Before, On or before, Between, Is null, Is not null |
| **True/False** | All, True, False, Is null, Is not null |
| **Foreign key** | Parent-row picker by display label |

## Related

- [Desktop App](/BifrostQL/guides/desktop-app/) covers installing the workbench and connecting it to your database.
- [Grid Grouping](/BifrostQL/guides/workbench/grouping/) groups your filtered rows on the server when you want counts or totals by category.
- [Export Everywhere](/BifrostQL/guides/workbench/export/) exports rows from your filtered grid.
