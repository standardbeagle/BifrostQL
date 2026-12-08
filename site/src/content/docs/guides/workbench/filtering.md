---
title: "Filtering the Data Grid"
description: "Filter the workbench data grid by column, quick search, or drill-down, and see every active filter as a removable chip above the grid."
---

The workbench data grid filters on the server: every filter becomes part of the
grid's `$filter` variable, so the row count and paging cover every matching row,
not just the page on screen. You can filter a grid in three ways, and each active
filter shows as a chip above the grid so you can see why rows are hidden.

## Ways to filter

| Filter | How you set it | Where it lives |
|---|---|---|
| **Column filter** | Open a column header's menu and pick **Filter**. Text columns offer contains, starts with, ends with, equals, not equals and is null; numbers and dates offer comparisons and between; foreign keys pick one parent row by its label. | The `cf` URL parameter |
| **Quick search** | Pick a column in the toolbar search box, type a term and press Enter. Text columns match by *contains*, number columns by *equals*. | The `filter` URL parameter |
| **Drill-down or link scope** | Follow a child-list badge (an author's posts), a drill column, or a foreign-key link to one row. | The route (`/posts/from/authors/8`, `/customers/8`) |

All three combine: a drill-down grid can carry its own column filters, and a quick
search adds to the column filters.

## Filter chips

Each active filter shows as a chip in the row above the grid, in the form
**column operator value**:

- The column is its display label (`Unit price`, not `unit_price`).
- The operator is in words (`contains`, `greater or equal`, `on or after`, `is`).
- The value is formatted the way the grid formats that column: money as
  `5,000.00`, dates as `May 11, 2026`, enum codes as their labels. A
  foreign-key value shows its row's label (`Customer is Ashgrove School`), and so
  does a drill-down scope.

What you can do with a chip:

- **×** removes that one filter. The rest stay.
- **Clicking the chip text** opens that column's filter editor next to the chip,
  the same editor as the header's **Filter** item. The quick-search chip puts
  focus back in the search box instead.
- **Clear all** removes every column filter and the quick search together. A
  drill-down or link scope is where the grid is, not a filter on it, so Clear all
  keeps it.
- **Removing a scope chip** opens the whole table (`/posts`) in place of the
  scoped grid. From a drill column, that replaces the drill stack with the table.

A printed grid keeps the chips, without their buttons, so the printout says
which filters it covers.

Chips follow the URL. Back and forward, a pasted link, or a filter set from the
header all update the chips. Removing a chip writes the URL the same way.

## Keyboard and screen readers

- The chip row is a list named **Active filters**.
- Each × button is named from the chip, for example *Remove filter: Unit price
  greater or equal 5,000.00*. Each chip's text is a button named *Edit filter:*
  followed by the same words.
- After you remove a chip, focus moves to the next chip's × button. If there is
  no next chip, focus moves into the grid, on its current cell.
- When the new rows arrive, a polite live region announces the count, for
  example *Filter removed. 42 rows.* (or *Filters cleared.* after Clear all).

## Related

- [Grid Grouping](/BifrostQL/guides/workbench/grouping/) groups the filtered rows
  on the server.
- [Export Everywhere](/BifrostQL/guides/workbench/export/) exports the full
  filtered result set.
