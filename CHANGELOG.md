# Changelog

All notable changes to BifrostQL after `3c42a60` (`[DART-xDCKBXmI5qsv] add app-builder extraction plan from Membership Manager build`).

The format loosely follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## Versions

Each section is headed by the git tag that shipped it and names its NuGet build. NuGet
packages are versioned `0.4.<CI run number>`, so a NuGet number does not match its tag: tag
`v0.4.28` is NuGet `0.4.740`. Every `BifrostQL.*` package is published at the same version on
each release, so keep them on one version in a host. When a tag's publish failed, its changes
first reached NuGet with the next tag, and the section is headed by that tag.

| Tag | Date | NuGet build |
|-----|------|-------------|
| v0.4.43 | 2026-12-06 | 0.4.919 |
| v0.4.42 | 2026-12-06 | 0.4.916 |
| v0.4.41 | 2026-12-06 | 0.4.912 |
| v0.4.40 | 2026-12-05 | 0.4.908 |
| v0.4.39 | 2026-12-05 | 0.4.904 |
| v0.4.38 | 2026-12-05 | not published (release tests failed) |
| v0.4.37 | 2026-12-05 | not published (release tests failed) |
| v0.4.36 | 2026-12-05 | not published (release tests failed) |
| v0.4.35 | 2026-12-05 | not published (release tests failed) |
| v0.4.34 | 2026-12-05 | 0.4.892 |
| v0.4.33 | 2026-11-30 | 0.4.867 |
| v0.4.32 | 2026-11-29 | 0.4.858 |
| v0.4.31 | 2026-11-22 | 0.4.837 |
| v0.4.30 | 2026-11-22 | 0.4.831 |
| v0.4.29 | 2026-11-22 | 0.4.819 |
| v0.4.28 | 2026-11-09 | 0.4.740 |
| v0.4.27 | 2026-11-02 | 0.4.731 |
| v0.4.26 | 2026-11-02 | 0.4.729 |
| v0.4.25 | 2026-11-01 | 0.4.727 (v0.4.24's publish failed) |
| v0.4.23 | 2026-10-19 | 0.4.711 |
| v0.4.22 | 2026-10-17 | 0.4.709 (v0.4.21's publish failed) |
| v0.4.20 | 2026-09-21 | 0.4.688 |
| v0.4.19 | 2026-09-17 | 0.4.685 (v0.4.18's publish failed) |
| v0.4.17 | 2026-09-02 | 0.4.597 |
| v0.4.16 | 2026-08-31 | 0.4.590 |
| v0.4.15 | 2026-08-24 | 0.4.583 |
| v0.4.14 | 2026-08-24 | 0.4.581 |
| v0.4.13 | 2026-07-07 | 0.4.494 |
| v0.4.12 | 2026-07-05 | 0.4.484 |

The npm packages `@bifrostql/react` and `@bifrostql/types` are released on their own; see
`packages/@bifrostql/react/CHANGELOG.md`. Version 0.4.0 of both shipped with v0.4.28.

To upgrade across several builds, read every section from your build up to the target and
apply each breaking or behaviour-change step on the way.

## Unreleased

On `main` after v0.4.43; not yet on NuGet.

### Added

- **Desktop UI: a light theme, and a System / Light / Dark switch in the header.** The app was dark only, even with the OS set to light. It now follows the OS by default, live, and the header's switch fixes it to Light or Dark; the choice persists across restarts and reloads. The theme is set before first paint, so neither theme flashes the other. Every surface follows it: the grid and its dialogs, the builder panes, charts, the SQL console's editor and syntax colours, and the ER diagram, whose PNG export now draws in the theme on screen (it was always white). Printed reports stay black on white. Both themes are checked for WCAG AA contrast by the axe guard.
- **Desktop UI: sort from the column header, on one column or several.** A click on a header's label sorts by it (ascending, descending, then off); Shift+click, or Shift+Enter, adds the column as the next sort key, and each sorted header shows its number. Every key reaches the server as its own `ORDER BY` key (`sort: [status_asc, title_desc]`); the grid used to send only the first. The sort is kept in the address (`?sort=status:asc,title:desc`). The column menu moved to the chevron beside the label. `aria-sort` is on the primary sort column only. See [Grid Sort, Copy & Paging](https://standardbeagle.github.io/BifrostQL/guides/workbench/grid-power-features/).
- **Desktop UI: copy a cell, or a row as TSV, JSON or an SQL INSERT.** Ctrl+C on a focused cell copies its stored value (an FK cell its key). The row toolbar's **Copy row** menu copies the row, read again by its key so long text and hidden columns come whole, as TSV, JSON, or one `INSERT` quoted for the connected engine (`[x]`/`N'..'` on SQL Server, `"x"` on PostgreSQL and SQLite, `` `x` `` on MySQL). Binary columns are never copied. "Copied" is shown and announced in the grid toolbar.
- **Desktop UI: 250, 500 and 1,000 rows per page, and Go to page.** Sizes above the server's row ceiling (`max-query-rows`) are not offered; the ceiling is, labelled as the server's limit, so a page never claims more rows than the server returns. The pager has a Go to page box once there is more than one page.
- **Desktop UI: Go to record by key (Ctrl+G).** A dialog with one box per primary-key column, composite keys included, opens the row in the by-key view, or says "No Post Tags row has Post Id 99999, Tag Id 1." when no row has it.
- **Desktop UI: a light theme, and a System / Light / Dark switch in the header.** The app was dark only, even with the OS set to light. It now follows the OS by default, live, and the switch fixes it to Light or Dark; the choice persists across restarts and reloads. The switch is in the editor header and on the welcome, Quick Start and connection screens, so the theme can be chosen before connecting. The theme is set before first paint, so neither theme flashes the other. Every surface follows it: the grid and its dialogs, the builder panes, charts, the SQL console's editor and syntax colours, and the ER diagram, whose PNG export now draws in the theme on screen (it was always white). Printed reports stay black on white. Both themes are checked for WCAG AA contrast by the axe guard.
- **Desktop UI: every active grid filter shows as a removable chip.** A row above the grid lists each filter as *column operator value*: header column filters, the quick search, and the scope of a drill-down or foreign-key link, so you can see why rows are hidden. The column is its display label, the value is formatted as the grid shows it, and a foreign key or drill scope names its row by label (`Customer is Ashgrove School`). A chip's × removes that filter alone, its text opens the column's filter editor, and **Clear all** (which replaces **Clear filters**) removes the column filters and quick search in one step, keeping a drill scope. The row is a list named *Active filters*; each × is named *Remove filter: …*; removing one moves focus to the next chip or into the grid and announces the new row count. Chips follow the `cf`/`filter` URL parameters. See the *Filtering the Data Grid* guide.
- **Desktop UI and edit-db: a login that cannot write a table is told before it types.** A `SELECT`-only login used to get Add, Edit and Delete on every table and learned otherwise only when Save failed. At model load the server now asks the engine which writes its login may make on each table: `HAS_PERMS_BY_NAME` on SQL Server, `has_any_column_privilege` and `has_table_privilege` on PostgreSQL, the account's grants in `information_schema` on MySQL, and a read-only open or `query_only` on SQLite. `_dbSchema.allowedActions` (and a row-scoped table's `_can`) drops each write the login lacks, for every caller. The grid shows *Read-only: your login can't change this table.* or *Limited: …*, and hides row Edit, Delete, selection, bulk edit and inline editing one write at a time; sort and copy stay. Add and the edit dialog's Save stay focusable but do nothing, and carry the reason as their accessible description. Many-to-many links follow the junction table's grants. If the probe fails, every write stays offered. This is presentation only: the database still refuses the write. See [Logins with limited grants](https://standardbeagle.github.io/BifrostQL/guides/desktop-app/#logins-with-limited-grants).

### Fixed

- **Desktop UI: text on blue and red buttons stays readable.** The SQL console's selected completion was near-white on `#3b82f6` (3.5:1, under WCAG AA's 4.5:1); it and the query builder's Run button now use the darker fill and the same white text as every other filled control. The data grid's "unsaved rows" count and the record dialog's near-limit character count were amber text that was too light to read on a light background (2.1:1 to 3.2:1); they are a darker amber there.
- **Desktop UI: the record dialog flags a value a column cannot take as it is typed.** Typing `12abc` into Add's Credit Limit showed nothing until Create, while the grid's inline edit refused it at once. A non-empty value is checked on every change; an empty required field still waits for blur or submit.
- **Desktop UI: dates read the same on every engine and surface.** The PostgreSQL grid showed `timestamp`/`timestamptz` columns as raw `2025-01-01T07:00:00` (Postgres sends them as GraphQL `String`, and only SQL Server and MySQL spellings counted as date-times), and reports, pivots and dashboards showed every timestamp raw. They read as the grid does (`Jan 1, 2025, 7:00 AM`). A SQL Server `timestamp` (rowversion) is no longer read as a date. The SQLite quick starts (Blog, Classroom, CRM, E-commerce, Org Model, Project Tracker) declare their timestamps `DATETIME`/`DATE` and their flags `BOOLEAN` instead of `TEXT`/`INTEGER`, so they read as dates and ticks like every other engine; a database created from an older quick start keeps its declared types.
- **Desktop UI: long text reads in the grid on MySQL and SQL Server, and NULL reads NULL.** MySQL TEXT/LONGTEXT and SQL Server `nvarchar(max)`/`ntext` columns were left out of the grid's page read, so every row, NULLs included, showed the same italic "content" badge. Large text is now read with the page and shown inline, truncated, with the expander; only large binary values (blob, bytea, `varbinary(max)`) are still fetched on demand. A page of large text costs its full payload, as PostgreSQL and SQLite `text` always did.
- **Desktop UI: filling a money or decimal field in one go replaces its value.** Autofill, dictation, assistive tools and Playwright's `fill()` focus a field, select its text and insert the new value at once. The field swapped its display text (`10.00`) for its edit text after that selection, so the insert appended: filling 575 over 10 saved 10,575.00. The swap now happens in the focus handler itself; a focus that is not a pointer press (Tab, a script, autofill, assistive input) selects the whole value, so what arrives next replaces it, and a click still leaves a caret. A focused field also reads `575.00`, not `575.0000`: trailing zeros are trimmed back to the places the grid shows.
- **A foreign key names its row by a column that identifies it, or by its key.** With no column called name/title/label, `_dbSchema.labelColumn` took a table's first text column, so the desktop UI's Order Lines showed each order as its status ("paid", "cancelled") in the grid, pickers, delete confirm and breadcrumbs, with nothing to tell the orders apart. The fallback now takes only a text column that identifies a row (a name like `full_name`, `email`, `sku` or `order_number`, a unique column, or any text column of a lookup table); otherwise the row is named by its key. The server-rendered form select (`ForeignKeyHandler.GetDisplayColumn`) makes the same choice instead of keeping its own list.
- **Desktop UI: saved queries, charts, pivots, reports, dashboards and forms keep one name each.** Saving a new one under a name already saved added a second entry with the same name. It now asks to replace the saved one (and writes over it), and renaming onto another's name is refused. Deleting a dashboard or a form now asks first, as the other panes already did.
- **Desktop UI: the query builder marks a result from an older design.** After a table was added or a criterion changed, the SQL preview and rows of the previous run stayed on screen as if current. They now dim under "The design changed since this ran" until the next run, and Visualize waits for it.
- **Desktop UI: fewer accessibility findings.** The editor's table toolbar is no longer a second banner landmark beside the app header, the provider, connection and quick start screens have an h1, and the ER diagram's React Flow attribution link is readable (it was #999 on translucent grey).
- **Desktop UI: Retry and Dismiss on a connect error keep keyboard focus.** Retry cleared the error while it ran, which removed the focused button: when the retry failed again, focus was on the page body. Retry now stays in place ("Retrying…") and says when the retry failed; Dismiss moves focus to the screen.
- **Desktop UI: the keyboard path to the data is short.** "Skip to table data" ("Skip to main content" on the other panes) is the first Tab stop instead of the 13th, and the table list is one Tab stop: arrow keys, Home and End move through it, and ArrowRight reaches a table's actions menu. Quick search to the first grid cell took 27 Tabs on the Blog quick start.
- **Desktop UI: the data grid is named for its table.** A screen reader announced an unnamed grid; it now reads "Customers, grid".
- **Desktop UI: an open dropdown list no longer leaves the page focusable behind it.** With a styled select open (the grid's Group by, filter operators, rows per page), the page behind was hidden from screen readers with `aria-hidden` but its buttons stayed in the Tab order (axe `aria-hidden-focus`, serious). The page is now `inert` while the list is open and comes back, with focus on the select, when it closes.
- **The editor's delete confirm says what the delete will do to linked rows.** It counted the rows in other tables that link to the row but said they might be deleted, unlinked or the delete refused. `_dbSchema` joins now carry `onDelete` (`CASCADE`, `SET NULL`, `SET DEFAULT`, `RESTRICT`, `NO ACTION`, one spelling on SQL Server, PostgreSQL, MySQL and SQLite; null for a link that is not a database key), and the confirm says "4 Orders will be deleted too" or that the database will refuse the delete. `DbForeignKey.OnDelete` and `TableLinkDto.OnDelete` carry it in the model.
- **The query builder's own refusals are the caller's error.** "Query must include at least one table." and the builder's other spec refusals came back from the desktop UI's `/_bridge/build-sql` and `build-and-exec` as HTTP 500, logged at Error and as console errors. They are now 400 and logged at Debug; a refusal wrapping a database fault stays 500.
- **A foreign-key refusal says which side it was on, in the editor's labels.** Deleting a customer that orders still reference answered the same sentence as an order naming a missing customer, with raw table names and broken grammar ("each orders record's customer_id must match an existing customers record"). A delete now reads "This Customers record is still referenced by Orders (Customer Id). Delete or reassign those Orders first." and a write "Customer Id must match an existing Customers record." on PostgreSQL, SQL Server and MySQL; a column's `label` metadata is used where set. `extensions.columns` is unchanged. `DatabaseConstraintViolation.RowStillReferenced` tells a host mapper the side. A unique refusal names its columns by label too ("A record with this Sale Price already exists.", was "sale_price").
- **The Add dialog validates like Edit and lists fields in column order.** Add showed the browser's own "Please fill out this field" bubble, one field at a time, and grouped fields by kind, so Price, Stock, Is Active and Category came before Name. Both dialogs now show each refused field's message under it and focus the first, and list fields in the table's column order (a long-text field spans the dialog's width).
- **Desktop UI on a phone-width window (375px).** The opened table list was a 240px column that left the grid 135px, with its toolbar running off the right edge. Below 768px it is now a drawer over the grid, and picking a table closes it. The quick-search box and the SQL console's history picker no longer run past the window either.
- **A self-referencing foreign key's header says "Parent" once.** A column already named for its parent, such as `parent_category_id`, was headed "Parent Parent Category Id" in the grid and the detail panel, and a header too long for its column painted over the next one. The role word is added only when the label lacks it, and a long header now ends in an ellipsis inside its own column.
- **Desktop UI: the connection error banner no longer covers the screen.** The banner floated over the top of the window, so on the welcome screen it covered the logo and the first words of the message under it. It now sits at the top of the screen and pushes the screen down, and stays on screen when you scroll.
- **Desktop UI: dashboard tiles no longer pile their controls on the title.** A tile's saved-chart picker, drag handle and Remove sat on top of its title ("Chart tiBuilt-in config"), the resize button covered Remove, a chart wider than its tile lost its right edge and x-axis, and a table cut off its last row. Title and controls now share a wrapping header row, and the content fills the rest of the tile and scrolls; a chart takes the tile's size. Chart legends and tooltips name a series "Sum of total" instead of its data key "sum:total".
- **Printing the data grid prints the grid.** Printing printed the screen: the table list, the toolbar, checkboxes and pager, in dark-theme colours, and only the rows that fitted the grid's scroll box. Now only the table's name and its rows print, ink on white, the header repeating on each sheet. Print covers the page on screen, and the printout opens with which rows it holds ("Printed rows 17–32 of 252, page 2 of 16, with the grid's sort and filters"). Any other desktop pane also prints ink on white instead of the dark palette.
- **Desktop UI: a printed report numbers its pages.** Every page of a printed report read "Page 0 of 0": the count came from an in-page element, where browsers have no page total. The page number now prints in the page margin (top right for a header page number, bottom right for a footer one) as "Page 2 of 5". The screen still shows "Page 1 of 1".
- **Desktop UI: report totals are named for a reader.** Report subtotals printed internal keys ("country: subtotal _count.count: 21"), the grand total the same, and a NULL group's heading was a bare "country:". They now read "Country: Brazil subtotal Count: 21, Sum of Credit Limit: 4,210.00" and "Total Count: 252", using the columns' labels, and a NULL or empty group is headed "(blank)".
- **Desktop UI: the report's Print, Re-run and Export CSV are buttons.** They rendered as plain text spread across the report header, and the run time was a raw ISO instant ("2026-12-07T23:05:15.904Z"). They are now the pane's buttons in one toolbar, and the time reads in your locale ("Dec 7, 2026, 11:05 PM").
- **Staged grid edits are asked about before the desktop UI drops them.** Inline cell edits staged in the grid (not yet saved with Save all) were lost without a word on Disconnect and About, and on a transport toggle, a profile switch or a drill into a table from a chart, the ERD or a dashboard, all of which restart the data editor. Each of those now asks first while edits are staged ("staged grid edits"); Cancel keeps them. The embedded editor reports them through its new `onUnsavedChange` prop.
- **Disconnect asks before it drops unsaved work.** In the desktop UI, Disconnect (and About, which also leaves the editor) threw away the SQL console's text, an unsaved query-builder design and an unsaved form design without a word. With unsaved work it now asks first, naming what would be lost; Cancel keeps you connected with the work intact. With nothing unsaved it is still one click.
- **A host started without a connection no longer logs a stack trace every few seconds.** The deferred-outbox release loop and the retention purge loop run on every host and logged "pass failed" at Error, with a `ConnectionNotConfiguredException` stack trace, on every pass until a database was chosen: the desktop UI's log was full of them before the user connected. Both now wait quietly (Debug) until a connection exists, like the CDC outbox dispatcher. Any other failure is still an Error.
- **Desktop UI: opening a table sends its read once.** The grid fits its page size to its height, but its first read went out at the 50-row default and the fitted size replaced it a frame later, so every table open (and every drill-down level) sent two reads and aborted the first. The grid now waits for its size before reading. The shell's startup also sent `/api/health` three times (the welcome footer, the startup-connection check and the health poll); callers that ask at the same moment now share one request.
- **Desktop UI: an unreachable saved server fails the connect fast, with the reason and a Retry.** Connecting to a vault server that was down "succeeded", opened an empty editor, and spun for about 16 seconds (the driver's connect retries) before a message that blamed the connection string. The connect now reaches the server first (5 seconds at most), answers with the reason ("the connection to 127.0.0.1:51999 was refused"), keeps the previous connection bound, and the banner offers Retry. The editor's schema error also offers Retry.
- **A read-only database login's write says permission denied.** A write the database refused for the login's privileges came back as the generic `DATABASE_ERROR`. It is now `PERMISSION_DENIED` with fixed text ("Permission denied: the database login this connection uses is not allowed to do this."), on PostgreSQL (`42501`), SQL Server (229, 230, 262), MySQL (1142, 1143, 1044) and SQLite (`SQLITE_READONLY`, `SQLITE_AUTH`). pgwire answers it `42501` and gRPC `PERMISSION_DENIED` (it was `INTERNAL`, which clients retry).
- **A foreign key on PostgreSQL, MySQL or SQLite shows the parent's label column again.** `_dbSchema.labelColumn` falls back to a table's first text column, but the type check knew only SQL Server's spellings. PostgreSQL's `character varying` and `character`, MySQL's `tinytext`/`mediumtext`/`longtext` and SQLite's declared `VARCHAR(100)` did not count, so a Postgres order showed its customer's `notes` instead of `full_name`. Every engine's text type names now come from one list, which label detection, enum tables, foreign-key text joins, chat and full-text column checks, model validation and connector schemas all read.
- **Desktop UI: a table with a relationship to a view that has no primary key opens.** The editor selected a literal `id` on the view ("Cannot query field 'id' on type 'sensor_reading_stats'"), which failed the whole grid. It now selects the relationship's own columns.
- **Desktop UI: a SQL console error is the caller's error, with its line.** `/_bridge/exec-sql` and `/_bridge/build-and-exec` answered a statement the database refused with HTTP 500 and logged it as a failure, and the console labelled every error "error at offset 0". It is now a 400, logged at Debug, carrying PostgreSQL's position or SQL Server's line, and the console shows "error at line L, column C". An unreachable database stays a 500.
- **Desktop UI: `/api/health` names the active database however it was connected.** `database` was filled only for the command-line connection, so a SQLite file or a vault server connected in the UI read `"database": null` beside `connected: true`. Only the name is sent, never the connection string.
- **A duplicate value or a broken relationship names its field.** With no `constraint-messages` entry, a unique refusal said "A conflicting record already exists." and a foreign-key refusal the generic sentence, so a form could not say which field to fix. A unique refusal now names its key's columns ("A record with this email already exists.") and a foreign-key refusal its relationship ("This change breaks the link between orders and customers: each orders record's customer_id must match an existing customers record."). Both carry `extensions.columns`, so `@bifrostql/react`'s `fieldErrors` puts them under the field. This works on PostgreSQL, SQL Server and MySQL, and for SQLite's unique violations (SQLite names no foreign key). A table or column the caller may not read is never named: the answer stays generic. SQL Server and MySQL unique refusals now also carry `extensions.constraint`. `DatabaseConstraintViolation.ColumnNames` carries the columns SQLite reports.
- **The desktop UI and the embedded editor work from the keyboard and with a screen reader (WCAG 2.2 AA).** An axe-core pass over every key screen now fails the E2E suite on any serious or critical violation, and it reports none. What changed for a user:
  - Every control has a name: the quick-search column picker and box, the filter operators and values, bulk edit, the content editor, and the icon-only buttons. A sidebar table link reads "Customers 3 columns, 1,250 rows, 1 foreign key", not its glyphs.
  - Resize handles (sidebar, detail panel, SQL editor, form builder, saved queries, and each grid column) are separators with their current size, and move with the arrow keys; Enter on a column handle fits the column to its content.
  - The grid is one Tab stop, following the ARIA data grid pattern: arrow keys move between cells, Home/End and Ctrl+Home/End jump to the row's or the grid's ends, Enter or F2 goes into a cell's links and buttons, and Escape comes back to the cell. It reports "row 52 of 1,251" across pages, marks the selected row, and announces its keys on each cell: Enter selects, E edits, Delete removes, and F2 edits the focused cell in place (or the row's first editable one). A "Skip to table data" link jumps past the toolbar and the table list.
  - Focus never drops to the top of the page: closing a dialog returns it to the row or button that opened it (or to the grid or the pane if it is gone), in the desktop panes' own confirm and prompt dialogs too, and connecting puts it in the editor.
  - The detail panel's related tables are tabs: arrow keys move between them, and the side-column button is always visible.
  - A refused save (a constraint, a duplicate key) and every load error are announced, and the full reason wraps instead of being cut off. The character counter announces only the last ten characters and the limit, not every keystroke.
  - Text on filled buttons and muted text reach 4.5:1 in the dark theme, each screen has one main landmark, the window title names the screen, table and pane, an open menu no longer hides the page from assistive tech, and animations stop under the OS "reduce motion" setting. At 375px or 200% zoom the table name is no longer cut to "Cust".
- **Embedded editor themes have two more tokens, `--ui-primary-fill` and `--ui-destructive-fill`.** They paint filled buttons, checkboxes and toggles under `--ui-*-foreground` text and default to `--ui-primary` / `--ui-destructive`, so an existing theme looks the same. Set a darker shade when your brand colour is too light for white text (see the embedded editor guide).
- **A text search on a Postgres timestamp, uuid or enum column works.** These columns are typed `String`, so the editor's quick search sent `_contains`, and Postgres refused the read ("operator does not exist: timestamp without time zone ~~ text"); the grid showed a generic database error. The pattern operators (`_contains`, `_starts_with`, `_ends_with`, their `_i` and `_n` forms, `_like`) now match such a column's text, the same text a read returns. The visual query builder's `_contains` matches the same way. Native text columns are compared as before (UI-009).
- **JSON export keys rows by column name.** Download JSON (grid and table list) keyed each row by its display label (`"Customer Id"`), and two columns sharing a label collapsed into one key; it now uses the column names a query returns. CSV keeps the labels as its header row (UI-020).
- **Visualize charts the rows the grid shows.** A grid narrowed by the header quick search sent only its column filters to the chart, which then counted the whole table; the chart now gets the quick search too (UI-018).
- **Grid rows: long text, row count.** A long or multi-line text cell opens in a multi-line box from its start (Shift+Enter adds a line, Enter saves) rather than a one-line input scrolled to its end. The footer shows the matching row count beside the page (UI-021, UI-023).
- **Group by offers sums of amounts, not keys.** The sum picker offered keys, identities and foreign keys ("Sum Id", "Sum Customer Id"); it now offers only the other numeric columns (UI-017).
- **A drilled grid says what it is limited to; an unknown table says so.** Opening a product's tags from its tag chip showed a Tags grid with nothing saying it held only that product's tags; it now reads "Tags linked to Products #3" with a Show all link. The row action buttons no longer jump to the top-left of the page when their row leaves the grid. `/no_such_table` shows "There is no table named …" with a link back, not a humanized "No Such Table" heading (UI-014, UI-022).
- **The quick search says what it searches and why it did not.** The box now reads "Search Name, then Enter" for the chosen column, which starts on the table's label column (else its first text column) instead of the numeric key. A term the column cannot take ("abc" in Id) says so under the box instead of leaving the old filter on screen, and Filter with an empty box clears the search (UI-012).
- **The delete confirmation counts the rows that link to the row.** "Delete 1 row?" said nothing while the database deleted an order's items (ON DELETE CASCADE) or unlinked a category's products (SET NULL). The confirm now lists, per linked table, how many rows point at the rows being deleted, and says the database's foreign keys decide whether they are deleted too, unlinked, or block the delete (UI-007).
- **Staged grid edits are checked when committed and are not lost on a table switch.** An inline cell edit is checked against its column before it is staged: `12,50abc` in a decimal or `3.7` in an integer column keeps the cell editor open with the server's own sentence ("price must be a number.") instead of staging a row that made Save all fail for every staged row. Switching to another table from the sidebar while edits are staged asks "Discard unsaved changes?" first (it dropped them silently), and closing the window warns. A nullable number or date cell offers "Set NULL" like nullable text, and clearing one stages NULL rather than an empty string the column refuses (UI-003, UI-004, UI-010).
- **Add leaves a column's DEFAULT to the database.** The record dialog's Add wrote `false` over a NOT NULL boolean declared `DEFAULT TRUE` (a Postgres customer added with only a name and email stored `is_active = false`), and marked every NOT NULL column required, a DEFAULT included, so `created_at` or `country` had to be invented by hand. A NOT NULL column the database fills (the server's `required: false`) is now optional on Add, shows "Database default" until edited (a boolean offers "(database default)" / Yes / No), and is left out of the insert while blank, so its DEFAULT applies on every engine. The Run form and its subforms follow the same rule, and a form generated by the form builder no longer marks such a column required (the builder schema carries `required`). Edits still require every NOT NULL column (UI-002, UI-008).
- **Typing over a money or decimal field replaces its value.** Tabbing into a `money` / `decimal` field in the record dialog or the Run form and typing appended to the stored value instead of replacing it: `600` over `575.00` saved `575.0001` on SQL Server, and a CRM invoice amount of `3,480.50` became `3480.56`. The field swaps its at-rest text for the stored value on focus, and that swap dropped the selection Tab had made; it now selects the whole value again (UI-001).
- **A form names a linked row by its label, and shows money as the grid does.** In the desktop UI's Run form, a foreign-key field held the bare key (an order's customer read "8") and a money field the stored text ("575.0000"). A single-column foreign key is now a dropdown named by the linked row's label column, the one the grid's foreign-key cell shows (a subform's rows show it too: an order line's product reads "Drip irrigation kit", not "9"), and a `money` or `decimal` field reads "575.00" until you click into it, when it shows the stored value to edit; only what you type is saved. The editor's record dialog shows money the same way.
- **The query builder and SQL console show money as the grid does.** Their result table listed a `money` or `decimal` column as the driver returned it ("575", "92.5") beside a grid that reads "575.00" and "92.50"; it now goes through the same number formatter. CSV and JSON exports keep the stored values.
- **The drill breadcrumb names a row by its label.** Drilling from a customer to its orders read "Sales Order from Customer #8"; it now reads "from Customer Ashgrove School" when the table has a label column, and keeps `#8` for a table labelled by its key.
- **Run form works on a database whose column names are not already GraphQL names.** The desktop UI's form builder saves database column names (`OrderId`), and the form runner looked fields up by GraphQL name (`orderId`), so on a PascalCase SQL Server schema Run form showed "This form has no fields that match the current schema." The runner now binds a saved form's fields, subform columns and widget hints to the schema's field names, whichever way they are written.
- **A foreign-key cell shows its row when the linked table is labelled by its own key.** With `dbo.SalesOrder { label: OrderId }`, an order line's order column was blank in the desktop UI's grid; it now shows the order's number, as it already did for a label column that is not the key.
- **The desktop UI's query and form builders are readable in its dark theme.** The query builder's table cards, the form builder's preview and control pickers, the result grid header and a few smaller surfaces painted white or near-white under the app's light text, so table and column names were close to invisible. They now use the app's dark palette like the rest of the desktop UI.
- **The desktop UI names a column by its `label` metadata.** `dbo.SalesOrder.OrderDate { label: Ordered }` now heads the editor grid's column, its filter picker, the edit form and the form builder's generated field "Ordered"; before, every one showed the humanized column name ("Order Date") and the label, which `_dbSchema` publishes to every caller, went unused. A column without a label keeps its humanized name. The query builder's bridge schema (`get-builder-schema`) carries each column's `label`, and `@bifrostql/react` exports `columnLabel(column)`, the rule every client surface uses.
- **Adding the RESP, pgwire or LDAP front door no longer unbinds the host's HTTP port.** Each adapter declares its listener in code, and Kestrel treats a code-declared listener as replacing the hosting URLs (`UseUrls`, `ASPNETCORE_URLS`, `--urls`), so a host that set its HTTP port that way (the `dotnet new bifrost` template with `--urls`) lost its GraphQL endpoint as soon as it called `AddBifrostResp`, `AddBifrostPgwire` or `AddBifrostLdap`. Kestrel logged "Overriding address(es)" and served only the protocol port. The hosting URLs now bind beside the protocol listeners, as they already did for gRPC. `Kestrel:Endpoints` configuration was never affected.
- **Stopping the host no longer waits out its shutdown timeout while a gRPC reflection stream is open.** Server reflection reads until the client completes the stream, and Kestrel waits for open HTTP/2 streams on stop, so an idle reflection client held every stop for the whole `HostOptions.ShutdownTimeout`. A stopping host now ends the stream between requests, after the response being written.
- **The desktop UI no longer keeps compound-key connection-string secrets in web storage.** The recent-connections list (localStorage) and the active session (sessionStorage) redact a connection string's `Password` and `Pwd` before saving, but matched key names exactly, so `SSL Password`, `CertificatePassword`, `SshPassword` and `SshPassPhrase` values were stored in clear text. Any key containing `password`, `passwd`, `passphrase`, `pwd`, `secret` or `token` is now redacted, and stored entries are rewritten on the next load. The server-side error scrubber now also masks `PassPhrase` values.
- **An S3 request path can no longer forge a server log line.** The S3 front door's error logging wrote the decoded request path, so `%0D%0A` in a path became a real line break in the log. The path is now logged in its escaped form (`/bucket/col/1%0D%0A...`).
- **Client text no longer reaches server logs raw.** A desktop UI vault-connect name, a native-bridge request id, a binary WebSocket `Origin` header, an LDAP critical-control OID and the pgwire, RESP and LDAP protocol-error and query-failure messages (which can quote the caller's bytes) were logged verbatim, so a CR/LF in them could end the log line and start a forged one. They now go through `BifrostQL.Server.Logging.LogText.Escape`, which writes control characters as `\uXXXX`, cuts text past 200 characters with a count of what was dropped, and logs null as `(null)`. Host and plugin code can use it for its own request-derived log values.
- **`bifrostui vault add <name> --vault <path>` works.** The `--vault` option was declared on the root command only, so it was accepted before `vault` (`bifrostui --vault <path> vault add ...`) and refused after it with "Unrecognized command or argument", the order the headless banner and error messages suggest. Every `vault` subcommand (`add`, `list`, `remove`, `export`) now accepts it in either position.
- **The desktop UI's About page no longer reports a false version mismatch, and Escape closes it.** The SPA took its version from a private `package.json` that was never bumped (0.1.0), so every build showed "Version mismatch" beside host 0.4.x. It now carries the host's `<Version>` from `BifrostQL.UI.csproj`, the project it ships inside, so a mismatch means a stale SPA again. Escape returns to the view About was opened from, as Back does.
- **The desktop UI's connection form gives one reason for a failed test.** Test Connection on a SQL Server, PostgreSQL or MySQL form could not test anything (the host checks a server login when Connect saves it to the vault), yet it answered "Connection failed. Check your settings and try again." under a banner saying "Use Connect to save credentials and validate this server." Test is now offered for SQLite only, and its result shows the host's own message: "Opened /data/app.db", or "No SQLite database file at /data/app.db. Check the path, or tick "Create new database at this path"." in place of the driver's "SQLite Error 14: 'unable to open database file'" (Connect gives the same reason). The database-list refresh button is named "Load databases from server" for screen readers instead of its ↻ glyph.
- **Quick Start no longer creates an empty "Full dataset" database.** Org Model and Membership Manager ship sample data only, yet the desktop UI offered "Full dataset" for them and the host ran the schema, skipped the missing seed and reported "Quickstart database created successfully" over empty tables. The picker now disables "Full dataset" for those templates (falling back to sample), and `/api/database/create-quickstart` refuses a size a template does not ship with "The org-model quickstart has no full dataset. Choose: sample." The welcome card counts the templates it offers ("Choose from 8 example databases") instead of naming five.
- **Quick Start shows which template is selected.** Hovering a card lit the same gradient strip as selecting it and the keyboard focus ring used the selection's accent, so the Blog card (under the pointer) and a focused card both looked chosen when nothing was. The selected card now carries a "✓ Selected" badge, hover and focus no longer imitate selection, and the disabled Launch button says "Choose a template above to launch it."
- **A Quick Start database is named by its template.** The desktop UI's header and recent-connections list read "QuickStart - ecommerce" and "QuickStart - sqlite-advanced" (the IoT Sensors template); they now read "E-commerce (Quick Start)" and "IoT Sensors (Quick Start)".
- **The desktop UI's editor start page has no "(Select)" bar.** Before a table was chosen the top bar read "(Select)" beside a disabled back button; it now stays empty until there is a table or history to go back to.
- **Record dialogs read "New row in Customers" and "Customers: Søren Perlman".** The desktop UI's add dialog used the plural table label as if it named one row ("New Customers") and the edit dialog put a space before its colon. The record-not-found message and the form runner's delete confirmations had the same plural wording and are fixed too.
- **Totals over money read like the money they add up.** The desktop UI's pivot cells and the editor grid's Group by totals showed a sum over a `money` or `decimal` column as "2,755.8" beside cells reading "575.00"; they now keep the column's two decimals ("2,755.80"). `@bifrostql/react` exports the rule as `formatMeasureForDisplay(value, column)`.
- **The desktop UI's header keeps Disconnect beside the logo, and its panes stop painting light boxes on the dark page.** The header is two rows: brand, connection, profile, transport, About and Disconnect on top, the nine pane buttons below; at 1440px Disconnect no longer wraps alone under the logo. The query builder's ambiguity and drift notices, its error box, the saved-query highlight and About's version warning used light-theme colours (`#fffbeb`, `#fef2f2`, `#eff6ff`, `#fef3c7`) and dark red text; they now take status tokens from the dark palette, and no component outside the ER diagram carries a colour literal.
- **Desktop UI: a pane keeps its state when you switch away and back.** Every pane you have opened stays mounted behind the active one, so the query builder's design, the SQL console's text and result, and an unsaved chart or report survive a trip to another pane. Saved-object lists (charts, pivots, dashboards, reports) re-list when their pane returns to the front.
- **Desktop UI: the Reports pane can make, edit and delete reports.** It could only run reports saved elsewhere. A printed report is black on white, without the app shell around it, and runs past one screen.
- **Desktop UI: a dashboard Table tile shows rows.** Every Table tile failed with "Cannot query field ... on type '<table>_paged'": it selected the columns outside `data { }`.
- **Desktop UI: the SQL console keeps a history** of the statements you ran (pick one to put it back in the editor), says when a result stopped at the row cap, closes the autocomplete list on Run, names the editor for screen readers, lets the result grid scroll from the keyboard, and highlights SQL in colours that meet 4.5:1 contrast. Long cell text is cut with an ellipsis and shown whole on hover.
- **Desktop UI: in-app dialogs replace the browser's `prompt` and `confirm`** for saving, renaming and deleting saved queries, and for exports capped at the row limit.
- **Desktop UI: charts say what an incomplete chart still needs** ("Choose a column for the Sum measure.") instead of leaving the previous chart on screen or saving with "Invalid chart definition.". Saved charts and saved pivots can be deleted. The pivot's too-many-columns error no longer repeats its advice.
- **Desktop UI: the ER diagram follows the dark theme.** Tables are no longer white cards on the dark canvas; a table with no primary key says so instead of "PK —"; many-to-many labels are no longer clipped by the nodes beside them.
- **Desktop UI: the query builder names tables and operators in words** ("Add Customers", "= equals" instead of "Add dbo.customers", "_eq"), keeps its canvas from collapsing under the criteria grid, and draws a readable PK badge.
- **Desktop UI: the run form's navigation says what it does.** The buttons read First, Previous, Next, Last, Refresh and Close instead of emoji glyphs; the position reads "Record 3 of 60" or "Record with key 62"; the form builder behind the runner is hidden from screen readers and the tab order; subform grids name their actions column.
- **Desktop UI: the data grid's pane button says "Data"**, not "GraphQL" (there is no GraphQL console). Chart, pivot and dashboard toolbars use the same controls and font as the rest of the app.

## 0.4.43 — 2026-12-06 (read-only column refusal, binary idempotency, reload and shutdown fixes)

Tag `v0.4.43` · NuGet `0.4.919` · npm `@bifrostql/react`, `@bifrostql/types` and `@standardbeagle/edit-db` `0.4.919`.

### Breaking

- **A GraphQL write naming a read-only column says it is read-only.** A column `policy-write-deny` denies to every caller (no `policy-write-deny-roles`) is left out of the table's insert, update and upsert input types, and so is a computed column, and an identity column on insert. A write naming one failed GraphQL validation as an unknown field: `Argument 'update' has invalid value. In field 'reorderPt': Unknown field.` (`ARGUMENTS_OF_CORRECT_TYPE`), or `Variable '$row' is invalid. Unrecognized input fields 'reorderPt' for type 'Update_tblStock'.` (`INVALID_VALUE`) when the row came in a variable. It read like a typo. The error is now `Column 'reorderPt' on 'tblStock' is read-only.` with `extensions.code` `COLUMN_READ_ONLY` and `extensions.columns` `["reorderPt"]`, on `insert`, `update`, `upsert`, `<table>_batch`, `delta`, `save`, `sync` and `updateWhere`, inline or in variables. Computed columns and identity columns on insert (`Column 'id' on 'movement' is read-only.`) get the same answer, and so does a key column in `updateWhere`'s `set`, which never moves a row. The unconditionally write-denied column also leaves the `save`, `sync` and `updateWhere` input types (`<table>_save`, `<table>_sync_insert`, `<table>_set`), as it already left the insert and update ones; a write naming it there answered `ACCESS_DENIED` ("The mutation writes a field that is not permitted by authorization policy.") and now answers `COLUMN_READ_ONLY` like every other form. The LLM chat `plan_*` tools word the same refusal for a generated column as `Column 'id' on 'posts' is read-only. The database generates its value.` (it was `Column 'id' cannot be written; it is generated by the database.`). It replaces the validation error at that argument or variable; nothing that was refused is now accepted, and nothing is written. The column must be one the caller may read: a column `policy-read-deny` hides from the caller, a `visibility: hidden` column, a `blind-index` column, a column of a table the caller cannot read, and a name that does not exist all keep GraphQL's unknown-field error, word for word, so the new text does not reveal hidden columns. A column denied only to some roles (`policy-write-deny-roles`, `write-requires`) stays in the input types and is refused by the policy as before (`ACCESS_DENIED`). Only the GraphQL front door changes; gRPC, pgwire, OData and RESP writes are unchanged. **Migration:** a client that matched `Unknown field` / `Unrecognized input fields`, the codes `ARGUMENTS_OF_CORRECT_TYPE` / `INVALID_VALUE`, or `ACCESS_DENIED` on `save` / `sync` / `updateWhere`, to detect such a write checks `extensions.code` `COLUMN_READ_ONLY` instead. A client that introspects `<table>_save`, `<table>_sync_insert` or `<table>_set` no longer finds an unconditionally write-denied column there.

### Added

- **gRPC and MCP writes can carry an operation id.** A gRPC `Insert`/`Update`/`Delete` reads it from `idempotency-key` request metadata, and `bifrost_insert`/`bifrost_update`/`bifrost_delete` take an optional `operation_id` argument. A retry with the same id returns the recorded result and writes nothing, through the same record and refusals GraphQL's `_operationId` uses, so a table declaring `operation-id: required` can now be written over both. Adapter authors set `MutationIntent.OperationId`; the conformance kit adds `AdapterSupportsUnrecordableWrite`, `AdapterAdmitsAnonymousWrites` and two facts (a retry replays without writing again; a blank id is an invalid value). RESP, S3 and batch intents have no slot for an id; the [mutations guide](/BifrostQL/guides/mutations/#operation-ids-on-other-front-doors) lists each front door.

### Fixed

- **A SQL Server model load no longer deadlocks with a running migration.** The schema read was chosen as the deadlock victim (error 1205) whenever it overlapped a `CREATE TABLE` or `DROP TABLE` in the same database: the catalog views read system-table rows under shared locks, which the DDL takes in the opposite order. The read now takes no shared locks on the catalog (`WITH (NOLOCK)` on every catalog view), so it holds nothing the DDL waits for. A table another session is creating or dropping in an open transaction can be seen half-made; the reader leaves out a table with no columns and columns with no table, as it already did for DDL between its statements. A catalog scan that loses its page to the DDL (error 601) is run again, up to three attempts in all. Issue #80.
- **A SQL Server model load no longer times out while migrations churn the catalog.** Each create or drop leaves the system tables' statistics stale, so every schema read recompiled its statements and refreshed those statistics synchronously; reads overlapping a create-and-drop loop ran past the 30 s command timeout. The schema read's statements now keep their plan (`OPTION (KEEPFIXED PLAN)`).
- **Stopping the host no longer waits out its shutdown timeout while a pgwire, RESP, LDAP or binary WebSocket client is connected.** Kestrel asks every connection to close on stop; those four front doors ignored the request, so one connected client (a pooled driver stays connected) held every stop for the whole `HostOptions.ShutdownTimeout`, and the client was then reset. Each now finishes the request it is answering and closes: pgwire sends `FATAL 57P01` (admin_shutdown), LDAP a Notice of Disconnection with `unavailable`, the binary WebSocket a `1001` (going away) close, and RESP closes the socket.
- **A schema reload requested before a schema reset no longer runs after it.** A reload that was waiting when `BifrostSetupOptions.ResetSchema` (the desktop UI's connection switch) landed (queued behind a running reload, inside `MinInterval`, or not yet scheduled on a busy thread pool) started afterwards, read the new connection's schema and published a model although no request had loaded one yet. The schema-reload-channel listener's catch-up reload for the listen the reset dropped was one such reload. Such a reload now reports `Superseded` (`409 superseded` on `POST /_schema-reload`) and reads nothing; a reload requested after the reset runs as before. Issue #90.
- **A binary-transport write retried with its `Idempotency-Key` no longer runs twice (#89).** `/bifrost-ws` messages carry no HTTP headers, so the key `@bifrostql/binary-client` users and the desktop UI's binary transport set never reached the server: a retried write inserted a second row, and a table requiring an operation id could not be written over binary at all. The id now travels in the frame (`BifrostMessage` field 15, `operation_id`) and reaches the same code path as the HTTP header, so a retry replays the recorded result and every `OPERATION_ID_*` refusal reads as it does over HTTP. `@bifrostql/binary-client`'s `query()`/`mutate()` take `{ signal, operationId, operationName, headers }` as their third argument (an `AbortSignal` still works), map `Idempotency-Key` onto the frame, ignore `Content-Type` and `Accept`, and refuse any other header with a `TypeError` instead of dropping it. `BinaryTransportParityGuardTests` fails when the HTTP endpoint starts reading a request header the binary frame neither carries nor lists as per-connection.
- **The binary transport honours `operationName`.** The frame had no slot for it, so a document holding several operations failed over binary while it ran over HTTP. It is now field 16, `operation_name`.
- **`UseBifrostGraphQL` / `UseBifrostFrontend` mounts read `Idempotency-Key` and return error codes and paths.** The mount ignored the header, so a retried write ran twice, and its errors carried only the message: no `extensions.code` (`ACCESS_DENIED`, `OPERATION_ID_*`) and no `path`. It now reads the header as `/graphql` does (sent twice: HTTP 400) and writes `extensions.code` and `path`; binary result payloads carry them too.
- **A value a column cannot hold is the caller's error on gRPC, RESP and MCP, not an internal fault.** An `INVALID_VALUE` refusal (text into a number column, a malformed date, a blank or over-long operation id) answered gRPC `INTERNAL`, RESP `-ERR internal error` and MCP `execution_error`, which tell a client to retry a request that can never succeed. It is now gRPC `INVALID_ARGUMENT` (`A value in the request is not valid.`), RESP `-ERR a value in the command is not valid for its column` and MCP `invalid_value`, each with fixed text.
- **Every documented and scripted JS build builds its workspace dependencies first.** Workspace packages read each other's built `dist/`, and several commands ran a package without building what it imports: the Windows installer script, `dev-ui.sh` (left `@bifrostql/binary-client` unbuilt), the root `dev:lib`/`dev:frontend` scripts, the video capture script, the React package and npm publish workflows (built `@bifrostql/types` by name), and the README, steering-doc and site commands for edit-db, host-edit-db, react, codegen and the HostedSpa sample. On a clean checkout they failed; on a warm one they used stale `dist/`. Each now uses a topological filter (`pnpm --sort --filter "<pkg>^..." build`, or `"<pkg>..."` to include the package) or `scripts/build-ui-spa.sh`. The HostedSpa README used `npm`; it uses pnpm. A new Repo Hygiene workflow runs `scripts/check-workspace-build-order.mjs`, which fails on any written-down pnpm command that runs a workspace package before its `workspace:` dependency closure is built.
- **A commit can no longer silently flip a file's line endings.** The tree holds 228 CRLF and about 2,800 LF text files side by side, and `.gitattributes`' `* text=false` (a value git does not recognise) normalized nothing, so an editor that rewrote a CRLF file as LF turned an 11-line fix into a 411-line diff. The policy is now explicit: git converts nothing (`* !text`, same behaviour) and each file keeps its endings. `scripts/check-line-endings.mjs`, run per commit by the Repo Hygiene workflow (and locally with no arguments or `--staged`), fails when a modified file goes LF to CRLF, CRLF to LF, or either to mixed. A deliberate conversion carries a `Line-endings: <reason>` commit trailer.
- **`@bifrostql/types` exports `Status` as a runtime `enum` again.** The package's `src/generated` is committed output of `@bifrostql/codegen`, and nothing regenerated it when the emitter switched from `export const enum` to `export enum` (a `const enum` is erased at compile time, so `export { Status }` breaks consumers that transpile files in isolation). The committed files are regenerated, prettier no longer reformats them (`.prettierignore`), and a codegen test fails when they differ from what the emitter produces from `fixtures/sample.proto`.
- **The forms sample serves the current forms stylesheet and enhancement script.** `examples/forms-sample/wwwroot` holds copies of `src/BifrostQL.Server/wwwroot/bifrost-forms.css` and `bifrost-forms-enhance.js`; the server's copies gained autocomplete styles and per-field validation messages and the sample's did not. The copies are refreshed, and `scripts/check-copied-files.sh` (Repo Hygiene workflow) fails when a copy differs from its source. The same job fails on any lockfile other than the root `pnpm-lock.yaml` (`scripts/check-lockfiles.sh`).
- **The HostedSpa sample's committed bundle matches its sources again, and CI fails when it doesn't.** `samples/HostedSpa/wwwroot` is committed build output that inlines `@bifrostql/react` and `@bifrostql/app-shell`. The rule was to rebuild it after changing `spa/src`, so react changes (the grid's filter variables among them) never reached it. It is rebuilt. The Repo Hygiene workflow now builds every workspace package, runs Prettier and ESLint in every package that has them (Prettier ran only in the React Package workflow, on react's paths), and fails when the build leaves the tree changed. `scripts/check-repo-hygiene.sh [--full]` runs the same checks locally.
- **Toolbars wrap instead of cutting controls off.** The toolbar above the editor grid was one row that never wrapped, so on a 1280 px window with Visualize, Export, the Stacked/Grid toggle and both Group selects showing, its right-hand controls ran past the edge and were clipped (the Group select read "Grou"). The grid toolbar and its pagination footer now wrap onto a second line, the action group staying right-aligned. The desktop UI's header (connection, profile, transport, the nine editor-pane buttons, About and Disconnect) had the same fixed single row and now wraps and grows to fit too. Separately, the desktop UI sized its window shell `100vw` x `100vh`; under a CSS `zoom` on the page (an embedding host or a screen recorder scaling the UI) viewport units are measured on the unzoomed window and then zoomed, so at zoom 1.5 the whole editor was half again wider and taller than the window and its right edge and pagination footer were cut off. The shell is now sized to the page (`100%`), as are the welcome and connection screens. Browser zoom (Ctrl +) was never affected.
- **A bearer-only host serves requests.** With auth on, `AddBifrostQL` registered the OIDC login whether or not `JwtSettings` named a client, and ASP.NET validates that scheme's options on every request. So a host configured with only `JwtSettings:Bearer` (no `ClientId`) answered every request, a valid bearer token included, with 500 (`Value cannot be null. (Parameter 'ClientId')`). The OIDC login is now registered only when `JwtSettings:ClientId` is set. Without it, an anonymous browser navigation gets 401 instead of a login redirect, and `JwtSettings:SignOutOfProvider: true` stops startup, since there is no provider to sign out of.

- **The drill breadcrumb pairs each level with its own row (#91).** Opening a customer from an order's FK cell labelled the crumb "from Order Hdr #1151", and the collapsed order level showed "#1151", although 1151 is the customer's key. A drill that opens one row now reads "Customer #1151"; a child list reads "from Customer #1151"; a collapsed level shows its selected row only when the level below is scoped to it. A composite key names every column, `#(Order 7, Line 2)`, instead of the route text.
- **A legacy `tbl` table reads the same on every screen.** `tblOrderHdr` showed as "Order Hdr" in the editor but as "Tbl Order Hdr" or `dbo.tblOrderHdr` in the desktop UI's ER diagram, query builder palette and canvas, form builder (table picker, form title, field and subform labels), chart and pivot table pickers and dashboard count labels. Every surface now uses one humanizer, `humanizeName` / `humanizeTableName` from `@bifrostql/react`, which drops the schema and a `tbl`/`TBL_` prefix; the form builder adds the schema only when two tables would read the same. A source scan (`examples/edit-db/src/lib/display-names-hygiene.test.ts`) fails on a second copy in any of the three client packages.
- **Money and decimals read the same on every screen; exports stay raw.** After the grid learned to show a `money` value of `5000.0000` as `5,000.00`, the form subform grid, grouped-grid group keys and sums, the `BifrostTable` component, the desktop UI's pivot cells, chart axes and tooltips, report cells, band headers and totals, and dashboard count and table tiles still printed the stored text. All of them now go through one formatter, `formatNumberForDisplay` / `formatCellForDisplay` from `@bifrostql/react`, which formats decimal text exactly (no rounding through a double). CSV exports keep the raw value, and the inline cell editor keeps decimal input with more than 15 significant digits as text. A source scan fails on an `Intl.NumberFormat` built anywhere else in the three client packages.
- **A collapsed panel gives its space back.** Two more layouts kept a hidden neighbour's track. Closing the editor's sidebar in a narrow window and then widening it left the sidebar unreachable: its grid column stayed `0px` at every width, and the toggle that reopens it is hidden on wide screens. The column is now `0px` only below the `md` breakpoint. Collapsing the detail panel under the grid hid its body but kept the split height, so the grid stayed short above an empty band; the region now shrinks to the panel's header and the resize handle hides until it is expanded again.
- **"Unsaved changes" means a value changed, not that a field was touched.** Three more places counted a touch: `@bifrostql/react`'s table editing marked a row dirty (and raised the leave-page prompt) as soon as a cell editor opened; the form runner treated a field typed back to its loaded value as an edit, so a refetch never re-seeded it and Save could write the old values over another client's change; and the query builder asked to discard an untouched design that the Visualize action had just seeded.
- **The address bar wins over remembered state.** Switching the API profile, the transport or a pane remounted the desktop editor on the first URL the window opened with, not the table the user had navigated to, and wrote that stale route back to the address bar; a later connection to another database now opens on the start page instead of the previous database's table. A shared grid link that sets only a page or a column filter no longer picks up the reader's own remembered sort and filters in `@bifrostql/react`'s table state: a URL that carries any table state describes the whole view.
- **Every data view can re-read data changed elsewhere.** After the grid's **Refresh rows** button, the other views still showed their first read until reopened: the form runner gains **Refresh record** (unsaved edits are kept), the row edit dialog reads the row again each time it opens instead of seeding from a 5-minute cache, and the desktop UI's chart, pivot, dashboard and report gain **Refresh** / **Re-run** buttons.
- **Form builder forms follow `bifrostui --vault`.** The form builder saved forms to the desktop window's browser `localStorage`, outside the vault folder the operator chose and invisible to every other window and to the form runner's saved-object list; only a one-time import ever copied them to the server. Forms are now saved objects (`type: form`) like saved queries, charts and dashboards. Forms an older build left in `localStorage` are imported on connect, including those saved after the first import ran.
- **A selected row stays with its own table.** Clicking an order's customer cell selected the order row and then opened the customer table, whose detail panel looked up the customer with the order's key and showed "No results". The selection now records its table, so another table opens with no row selected.

## 0.4.42 — 2026-12-06 (desktop UI fixes)

Tag `v0.4.42` · NuGet `0.4.916` · npm `@bifrostql/react`, `@bifrostql/types` and `@standardbeagle/edit-db` `0.4.916`.

### Fixed

- **Closing the desktop UI's table sidebar no longer blanks the grid.** On a narrow window (below 768 px, where the sidebar toggle shows), closing the sidebar set the table list to `display: none`, which took it out of the layout grid; the data panel then moved into the sidebar's zero-width column and disappeared. The closed sidebar now keeps its empty column.
- **The desktop editor no longer asks to discard a form whose edits were put back.** Closing the edit dialog prompted "Discard unsaved changes?" whenever any field had been touched, even after it was typed back to the loaded value. It now prompts only while a value differs from the record.
- **The desktop UI opens on the table a URL names.** The shell seeded the editor's route with `/` whatever the address bar held, so a deep link to `/<table>` (or a reload, after the editor had written its route to the address bar) landed on the start page of the restored session. The editor now starts on the address bar's path and query, so `/<table>?cf=…` opens that grid with its filters.
- **`bifrostui "<connection>"` opens on that database.** The server bound the command-line connection, but a fresh window opened on the welcome screen with no way to reach it: the shell entered the editor only from a connect it made itself or a restored tab session. `GET /api/health` now reports `startupConnection` (true while the bound database is still the command-line one, false after any later connect) and that database's `database` name, never the connection string. A window with no session of its own opens the editor on it, with the database name in the header; after Disconnect that tab stays on the welcome screen, also across a reload.
- **Legacy table names and money columns read like the rest of the editor.** A `tbl` prefix (`tblStock`, `tbl_order_hdr`) is dropped from table labels, so the table list, grid titles and detail tabs say "Stock" instead of "Tbl Stock"; column labels are unchanged. `money` and `decimal` columns with no `display-format` render grouped and without the database's scale padding: `5000.0000` reads `5,000.00`, a non-zero digit past the cent is kept (`1.2345`), and the stored value is the hover text. `display-format: raw` shows the stored text as before.
- **A table that vanishes because its policy lists no actions now says why.** A policy key without `policy-actions` (for example `policy-write-deny` alone) leaves the table's action allow-list empty, so every non-admin caller is denied every action and the table drops out of their schema; in the desktop UI it simply left the table list. That is the documented rule and it is unchanged. The model load now logs a warning per such table naming the keys set and the fix (`<schema>.<table> { policy-actions: read,create,update,delete }`). A table whose only policy is `:root { policy-default: deny }` is deliberate and gets no warning.
- **The editor grid has a Refresh control.** Nothing pushes changes made outside the editor (another window, another client, a script), and the editor keeps rows fresh for five minutes, so such a change stayed off the grid until the page was reloaded, even after navigating away and back. The grid toolbar now has a Refresh button (`Refresh rows`) that re-reads the rows in place, with the same reach as a write: joined labels and lookups refresh too, and staged cell edits are kept. Writes made in the editor itself already refreshed the grid (edit dialog, inline cell saves).

## 0.4.41 — 2026-12-06 (existence sort, ordered npm publishing)

Tag `v0.4.41` · NuGet `0.4.912` · npm `@bifrostql/react`, `@bifrostql/types` and `@standardbeagle/edit-db` `0.4.912`.

### Added

- **Sort by whether a related row exists: `<relationship>__exists_asc` / `_desc`.** Every table with a to-many relationship (a child's foreign key, or a polymorphic child) gets these sort enum members. The value is 1 when the row has at least one related row the caller can read, else 0, rendered as a correlated `CASE WHEN EXISTS (...)` scoped by the child table's read filters (tenant, `auto-filter`, soft delete, policy row scope) and, for a polymorphic link, its discriminator. With a policy row scope on the child (`person_id = {person_id}`), `sort: [clients__name_asc, pins__exists_desc, name_asc]` lists projects by client with the caller's own pinned projects first within each client. The child's key and type columns pass the column read guards like any sort column. An own column or a to-one member of the same name keeps it. See the queries guide, "Sorting by whether a related row exists".

### Changed

- **npm publishing is ordered: `@bifrostql/types` and `@bifrostql/react` first, then `@standardbeagle/edit-db`.** edit-db is moving onto `@bifrostql/react` as its data layer (issue #88), so its package must name a react version that is already on the registry. A tag's CI run now dispatches only `bifrostql-npm-publish.yml`; that workflow's last step dispatches `npm-publish.yml` (edit-db) with the same `0.4.<run>` version. `npm-publish.yml` waits (30 polls, 10 s apart) for `@bifrostql/react@<version>` on the registry before it publishes, so a manual dispatch is safe too; it stamps react's version as well as edit-db's, packs with `pnpm pack` (which rewrites `workspace:*` to that version), refuses the tarball if its `package.json` still holds a `workspace:` range, and publishes the tarball with `npm publish` (trusted publishing and provenance unchanged). A failed react publish now publishes no edit-db for that version.
- **Desktop UI ids come from `@bifrostql/react`'s `randomUuid`.** New saved queries, forms, charts, pivots, dashboards, dashboard tiles and native-bridge correlation ids used `crypto.randomUUID`, falling back to a `<kind>-<Date.now()>` id (or a `Math.random` composite for bridge requests) where it is missing. It is missing on a plain-HTTP LAN origin (`bifrostui --expose`), which is not a secure context, and two saves in one millisecond got the same id there. Every id is now a v4 UUID on every origin. `lib/saved-object-id.ts` (`newSavedObjectId`) is gone; the frontend depends on `@bifrostql/react` directly.

## 0.4.40 — 2026-12-05 (react at par with edit-db, typed gRPC, binary error codes)

Tag `v0.4.40` · NuGet `0.4.908` · npm `@bifrostql/react`, `@bifrostql/types` and `@standardbeagle/edit-db` `0.4.908`.

### Breaking

- **gRPC on PostgreSQL: integer, boolean, floating-point, date/time and `bytea` columns are typed proto fields, not `string`.** The proto mapper knew SQL Server's type names only, so every PostgreSQL column outside them fell into "anything else is a string": an `integer` arrived as `"1"`, and a filter literal of the column's own type was refused (`{"hospital_id":{"_eq":1}}` answered `INVALID_ARGUMENT` "Operator '_eq' on 'hospital_id' requires a string."). Each column now takes the proto type that holds it: `smallint` / `int2` and `integer` / `int4` `string` → `int32`; `bigint` / `int8` `string` → `int64`; `boolean` `string` → `bool`; `real` / `float4` `string` → `float`; `double precision` / `float8` `string` → `double`; `timestamp` and `timestamp with time zone` `string` → `google.protobuf.Timestamp` (`date` was already one; a `timestamp` without a zone is carried as the UTC instant of its wall-clock value, a `timestamptz` as its instant); `bytea` `string` carrying base64 text (since 0.4.39) → `bytes` carrying the bytes. `numeric`, `money`, `uuid`, `text`, `varchar`, `json`/`jsonb`, `time`, `interval`, enums and arrays stay `string`. Filters follow the field type: an integer column takes a number literal (`{"id":{"_eq":1}}`), a boolean `true`/`false`, and the quoted form (`"1"`) is now refused. Writes take the typed values too. A Timestamp holds 0001-01-01 to 9999-12-31 only, so a row holding PostgreSQL `infinity`, `-infinity` or a BC date can no longer be read over gRPC. SQLite columns declared `INTEGER`, `INT`, `SMALLINT`, `TINYINT`, `INT2`/`INT4`/`INT8`, `BOOLEAN` or `DOUBLE PRECISION` share these names; their entry follows. **Migration:** the field-number manifest pins each field's proto type, so a contract built from a checked-in manifest that pinned the old `string` fails at startup with `GrpcSchemaException` ("field 'patientsRow.id' is mapped to proto type 'int32' but the manifest pins it to 'string' at number 1. … Reserve number 1 and allocate a new number for the changed column."). For each field it names: move the number to the message's `reserved` list, delete the field's entry from `fields`, run `Reconcile` again (the column gets a new number), commit the manifest, then regenerate clients from the new `.proto`. With the default empty manifest (none checked in) the server reconciles on start; regenerate clients. Clients built from the old `.proto` read the renumbered fields as unknown until regenerated, and must send number literals in filters.
- **gRPC on SQLite: `BOOLEAN` is proto `bool`, every integer name `int64`, and `DOUBLE` / `DOUBLE PRECISION` `double`.** The proto mapper read SQL Server's names, so a SQLite `BOOLEAN` arrived as the string `"1"`/`"0"`, an `INTEGER` column (the rowid alias every SQLite table keys on) and a `DOUBLE` / `DOUBLE PRECISION` column as decimal text, and a filter literal of the column's own type was refused (`{"active":{"_eq":true}}` answered `INVALID_ARGUMENT` "requires a string"). `INT`, `SMALLINT` and `TINYINT` were `int32`, but SQLite stores every integer as 64 bits whatever the declared name, so a value past 2^31 failed List and Get with `INTERNAL`. Old → new: `BOOLEAN` `string` → `bool`; `INTEGER`, `INT2`/`INT4` `string` → `int64`; `INT`, `SMALLINT`, `TINYINT` `int32` → `int64`; `INT8` `string` → `int64` (`BIGINT` was already `int64`); `DOUBLE`, `DOUBLE PRECISION`, `FLOAT8` `string` → `double` (`REAL` and `FLOAT` were already `double`; `REAL` since 0.4.39). `TEXT`, `NUMERIC`/`DECIMAL`, `BLOB`, `DATETIME` and the rest are unchanged. A MySQL `DOUBLE` column, which shares the name, also changes `string` → `double`. Filters follow the field type: a boolean takes `true`/`false` and an integer a number literal; the quoted forms are now refused. **Migration:** as for PostgreSQL above: a checked-in field-number manifest that pinned the old type fails at startup with `GrpcSchemaException` naming the field; move its number to the message's `reserved` list, delete the field's entry, run `Reconcile` again, commit the manifest and regenerate clients. With the default empty manifest the server reconciles on start; regenerate clients.
- **Binary WebSocket: GraphQL errors carry their code in a field of their own, and an operation-id refusal's text is the GraphQL message.** The envelope's `errors` (field 6) are plain strings, so the binary wire had no `extensions.code`: a client could not tell an access denial from a fault, and an operation-id refusal was rewritten to lead with its code (`OPERATION_ID_REQUIRED: this write requires an operation id.`). A new repeated string field, `error_codes` (field 14), now carries each error's code index for index with `errors`, the same code the HTTP endpoint puts in `extensions.code` for the same request and identity (`""` for an error with none; the field is absent when no error has a code). A partial result's payload errors carry `extensions.code` too. Since the code has its own field, the operation-id text is now the same message HTTP returns. `@bifrostql/binary-client` decodes the field as `BifrostMessage.errorCodes` and resolves `query()`/`mutate()` with `errorCodes` aligned with `errors`; the desktop UI's binary transport rejects with each code on `extensions.code`, as over HTTP. Old clients ignore field 14. **Migration:** a binary client that matched `OPERATION_ID_*:` at the start of an error string reads `errorCodes[i]` (or field 14) instead. Error-frame `error_code` (field 13) is unchanged.

### Packages

- **npm `@bifrostql/react` (with `@bifrostql/types`) is no longer experimental: it is a full data layer for `@standardbeagle/edit-db`**, and makes breaking changes: `rowKey` no longer defaults to `'id'` (it comes from the schema), `createCrudHelpers` needs `primaryKeys`, previous rows stay on screen while a page loads, export pages up to 100,000 rows, error text changed, and a write refreshes every data query in its provider's scope. Additions: a pluggable `transport` (binary WebSocket), `useBifrostClient`, `randomUuid`, `useDbSchema`, `useBifrostDelta`, drill / by-id / rows-by-key builders, per-type filter operators, server grouping and a pluggable URL codec. The package's CHANGELOG lists each breaking change with its call-site update.

## 0.4.39 — 2026-12-05 (scenario-suite fixes, X-10, typed wire forms)

Tag `v0.4.39` · NuGet `0.4.904` · npm `@bifrostql/react`, `@bifrostql/types` and `@standardbeagle/edit-db` `0.4.904`. Tags `v0.4.35` to `v0.4.38` failed their release tests on CI (test-side races and MySQL connection exhaustion, fixed here) and published nothing; their changes are here.

### Breaking

- **PostgreSQL `bytea` reads as base64, like every other engine's binary column.** It read as PostgreSQL's `\x` hex text (`"\\x00ff"`) on GraphQL, the binary WebSocket, OData, MCP and RESP, because the dialect projected it through a text cast. It now reads as base64 (`"AP8="`), the form SQL Server, MySQL and SQLite binary columns read as and the form writes already take. gRPC, whose generated schema maps `bytea` to a proto `string` field, carries the same base64 in that field (the field type does not change, so no `.proto` regeneration is needed). pgwire still answers PostgreSQL's own `\x` text under the `bytea` OID. A RESP or S3 key on a `bytea` column now carries the base64 too, so an empty `bytea` key, whose base64 is empty, has no S3 object key, as an empty binary key on the other engines has none. **Migration:** a GraphQL, OData, MCP, RESP, binary-WebSocket or gRPC client that decoded the `\x` hex must decode base64 instead (`Convert.FromBase64String`, `atob`, `base64.b64decode`). A client that wrote the `\x` text it read back keeps working: a write still accepts a `\x` hex literal.
- **gRPC: a SQLite `REAL` column is proto `double`, not `float`.** SQLite stores `REAL` as an 8-byte double, and the contract carried it as a 4-byte `float`, so a value past ±3.4E38 came back as ±Infinity, one below 1.2E-38 as 0, and every other value lost digits. The contract now types it `double`; a `real` on SQL Server or PostgreSQL (`real`, `float4`) stays `float`. Upgrade: the field-number manifest pins each field's type, so a contract built from a checked-in manifest fails with "Reserve number N and allocate a new number." for each SQLite `REAL` column. Move that number to the message's `reserved` list, delete the field's entry, regenerate (the column gets a new number), commit the manifest and regenerate clients. A manifest kept by the server (none checked in) does this on the next start, and clients built from the old `.proto` read the field as unknown until regenerated. The type comes from the model's type mapper on each `VisibleTable` (`GrpcSchemaVisibility.ProjectAll` sets it); a host that builds a `VisibleTable` without `TypeMapper` keeps `float`.
- **SQLite: a `DATETIME` / `TIMESTAMP` value is stored with its fraction trimmed, and a typed date/time compares as an instant.** SQLite has no date/time storage: the column holds the text its writer sent and compares that text. A GraphQL write of the seven-digit form reads return (`0001-01-01T00:00:00.0000000`) did not equal the trimmed form an OData literal, a RESP key or a gRPC key carries (`0001-01-01T00:00:00`), so those lookups missed the row; a gRPC `Timestamp` key or a host's `DateTime` filter was bound in Microsoft.Data.Sqlite's spelling (`2024-03-10 02:30:00.1`), so equality missed rows stored with a `T` and a range ordered by spelling, not by instant. A write now stores the fraction without trailing zeros (`0001-01-01T00:00:00`, `2024-03-10T02:30:00.1`), and a text comparison trims both sides, so the padded and trimmed forms find the same row. A typed `DateTime` compares both sides as canonical text (separator `T`, fraction trimmed, a date alone at midnight), so any spelling of the instant matches; that comparison cannot use an index on the column. The separator in text is still the client's: `2024-03-10 02:30:00` and `2024-03-10T02:30:00` stay two RESP keys for two rows. Text with a zone, a date alone and other text are stored as sent. Migration: a row written after the upgrade reads back trimmed (`0001-01-01T00:00:00`, not `…00.0000000`); a client that compared the read text with the padded form should compare instants. Existing rows are unchanged and match either form.
- **A boolean column reads as `true`/`false` on OData, MCP, RESP and every other intent door, on every engine.** A column GraphQL types `Boolean` but that the driver returns as a number (SQLite `BOOLEAN`, MySQL `BIT(1)`) came back as `0`/`1` on OData, MCP, RESP, LDAP and feeds, and on a linked table's flattened columns, while GraphQL said `true`/`false`. These doors now emit `0` as `false` and `1` as `true`, a JSON boolean, which is the RESP form too (`GET`/`HGET` values are JSON literals). The columns are the ones GraphQL types `Boolean`, so every door agrees with the schema (on MySQL, `TINYINT(1)`/`BOOL` and `BIT(1)`); a number other than 0 or 1 in such a column stays the number it is. gRPC carries a SQLite `BOOLEAN` as proto `string` (unchanged type), and its text changes from `1`/`0` to `True`/`False`, as a PostgreSQL `boolean` already reads. Migration: a client that tested `== 1` or parsed the number should read a boolean; a gRPC client of a SQLite `BOOLEAN` field should compare with `True`.
- **MySQL: only `TINYINT(1)`/`BOOL` and `BIT(1)` are booleans; every other `TINYINT` is an integer, and `BIT(n>1)` an integer.** Every `TINYINT` (signed or unsigned, any width) and every `BIT` was typed GraphQL `Boolean`, so a value other than 0/1 failed to read (`INVALID_OPERATION`), was refused on write and in filters, and the binary WebSocket read faulted. The type is now decided from the column's display width, the way MySQL connectors decide it. Old form → new form: a `TINYINT` column is `Short` (a `TINYINT UNSIGNED` column `Byte`) and reads as a JSON number, not `true`/`false`; its filter input is `FilterTypeShortInput`/`FilterTypeByteInput`; OData advertises `Edm.Int16`/`Edm.Byte`, not `Edm.Boolean`. A `BIT(n)` column with n of 2 to 63 is `BigInt` (a decimal string), `BIT(64)` is `Decimal`. `TINYINT(1)`, `BOOL`/`BOOLEAN` and `BIT(1)` stay `Boolean`, and a `BIT(1)` value (which the driver reads as an unsigned integer) now serializes as `true`/`false` on GraphQL instead of failing. Migration: a client that sent or read `true`/`false` for a non-`(1)` `TINYINT` sends and reads the integer; a column meant as a flag can be declared `TINYINT(1)` (or `BOOL`) to keep `Boolean`.
- **MySQL: `SMALLINT UNSIGNED`, `MEDIUMINT UNSIGNED` and `INT UNSIGNED` take the next wider integer type.** `SMALLINT UNSIGNED` was `Short` and `INT UNSIGNED` was `Int`, so 65535 and 4294967295 overflowed on read (`OVERFLOW`) and were refused on write and in filters. The schema reader now reads the `UNSIGNED` attribute from `information_schema.columns.column_type`. Old form → new form: `SMALLINT UNSIGNED` and `MEDIUMINT UNSIGNED` are `Int` (OData `Edm.Int32`); `INT UNSIGNED` is `BigInt` (OData `Edm.Int64`), which GraphQL writes as a decimal string, not a JSON number. Server-side range validation now applies each type's own range (a signed `INT` refuses 4294967295 before the database does; `INT UNSIGNED` refuses -1). Migration: a client reading an `INT UNSIGNED` column parses the string (`BigInt` accepts a number or a string on input), and typed clients regenerate against the new scalar and filter input names (`FilterTypeBigIntInput`, `FilterTypeIntInput`).
- **MySQL `BIGINT UNSIGNED`: OData and RESP reach values above `long.MaxValue`.** OData advertised the column as `Edm.Int64`, so a `$filter` literal such as `k eq 18446744073709551615` was refused with 400 ("not an integer"), and RESP parsed a key segment as a long, so `GET big:18446744073709551615` answered "value is not valid for key segment" and SCAN's own keys for those rows did not read back. OData now advertises a column whose range passes `Int64` as `Edm.Decimal`, the EDM type that holds the whole unsigned range, and RESP binds such a segment as an unsigned 64-bit integer for a column the schema reader marked `UNSIGNED`. GraphQL keeps `BigInt`, which already carried the full range as a decimal string. Old form → new form (OData `$metadata`): `Edm.Int64` → `Edm.Decimal` for `BIGINT UNSIGNED` properties. Migration: an OData client generated from `$metadata` regenerates; values read the same.
- **gRPC on MySQL: column types follow the MySQL type, so List and Get no longer fail `Internal`.** The proto mapper read SQL Server's names only: a MySQL `TIMESTAMP` was `bytes` (SQL Server's rowversion), so encoding its `DateTime` faulted, and `INT UNSIGNED` / `BIGINT UNSIGNED` overflowed `int32` / `int64`. The mapper now asks the model's dialect whether `timestamp` is a rowversion, and reads MySQL's refined names. Old form → new form (proto field types, MySQL only): `TIMESTAMP` `bytes` → `google.protobuf.Timestamp`; `INT UNSIGNED` `int32` → `int64`; `BIGINT UNSIGNED` `int64` → `uint64`; `TINYINT(1)`/`BOOL` `int32` → `bool`; `BIT(2..63)` `bool` → `int64`, `BIT(64)` `bool` → `uint64`. `VisibleTable` gains an optional `TypeMapper`, which `SchemaReadVisibility.Project` and `GrpcSchemaVisibility.ProjectAll` fill in; `GrpcProtoTypeMapper.Map` takes it as an optional second argument. Migration: with the default empty manifest, clients regenerate from reflection. A checked-in `GrpcWireOptions.Manifest` that recorded the old type for such a column now fails startup with `GrpcSchemaException`; follow the documented path for an incompatible type change: move the old number to `reserved`, delete the field entry, rerun `Reconcile` to allocate a new number, commit the regenerated manifest, and regenerate clients.

### Security

- **MCP `bifrost_query` cursors are signed and bound to the caller.** A `nextCursor` was unsigned base64 JSON, so anyone holding one (a shared transcript or agent log) could replay it and anyone could forge one. It is now HMAC-SHA256 signed over the whole query and its issue time, and bound to the caller's identity and the endpoint it was issued on, like the gRPC, OData, RESP and LDAP continuation tokens. Another caller's cursor, a cursor carried to another endpoint, an edited cursor and one older than an hour are each refused with the invalid-cursor prompt, and no read runs. The key is per server process: cursors issued before an upgrade or a restart, or on another instance, are refused, and the agent starts the query again without `page.cursor`.
- **A deferred `undo` by a caller who may not write every table in the change set is refused whole, and no longer blocks the owner's undo.** Any caller in the same tenant could call `undo` on a colleague's change set. For a table they had no grant on, the inverse was refused per row (`ACCESS_DENIED`), but the undo still claimed the set, settled its held events (suppressed or compensated) and ended it in the final `partial` state, so the owner's own undo was then refused with "The deferred change set is not available for undo." Before anything runs, `undo` (and `rejectDeferredChangeSet`, which replays the same inverses) now puts each inverse to the table-level refusals a normal write meets: `policy-actions` grants, column write rules and `writable-values`, the tenant claim, and the claims `policy-write-scope` reads. If any table refuses, the undo answers `"The caller may not undo this deferred change set."` with `extensions.code` `ACCESS_DENIED`, naming no table. It runs no inverse, takes no claim, settles no held event and leaves the set's state as it was. Behaviour change: such an undo used to return `{ undoneRows, conflictRows }` with `ACCESS_DENIED` conflicts and end `partial`; it is now an error, and the set stays undoable by a caller with the grants. Row-level scopes are not checked up front: a row outside the caller's `policy-row-scope`, `auto-filter` or `policy-write-scope` is still reported per row (`CONFLICT`, or `ACCESS_DENIED` for the write scope) and still ends the set `partial`. See [Reversal rules and concurrency](/BifrostQL/guides/deferred-effects/#reversal-rules-and-concurrency).

### Added

- **A relationship filter can be one branch of an `or`.** `projects(filter: { or: [{ name: { _contains: "acme" } }, { clients: { name: { _contains: "acme" } } }] })` finds a project by its own name or its client's name; it was refused with "OR over relationship (nested-table) filters is not supported." Under an `or`, each relationship branch now renders as `<fk> IN (SELECT <parent key> FROM <parent> WHERE …)` instead of an `INNER JOIN`, on SQL Server, PostgreSQL, MySQL and SQLite; under `and` it is still the join. The parent table's own row scope (tenant, soft-delete, `policy-row-scope`) applies inside that sub-query as it does in the join, so a parent row the caller cannot read never satisfies the branch. `or` and `and` nest freely around it, and a branch may follow more than one link. One-to-many links stay outside the filter input, a composite-key link is still refused, and `updateWhere` and pivots still accept only the table's own columns. See [Queries](/BifrostQL/guides/queries/#filtering-through-relationships).
- **`@bifrostql/react`: table search through a to-one link.** A `searchFields` entry `link.column` (`searchFields={['name', 'code', 'clients.name']}` on `BifrostTable` or `useBifrostTable`) matches the parent's column and is sent as `{ clients: { name: { _contains: term } } }` inside the search's `or`; it used to go out as the flat key `"clients.name"`, which the server refused. The table reads its links from `_dbSchema` and throws at render for a path through a to-many or composite-key link or a name that is not a link, and before any request for a path through two links. Needs a server with the relationship-under-`or` support above. See [React hooks](/BifrostQL/guides/react-hooks/#search-including-a-related-table).

### Fixed

- **A schema reset that lands while a reload publishes no longer leaves a LISTEN open on the old database.** With a `schema-reload-channel`, the listener could handle a publish after a reset had already retired its model (the desktop UI switching connection in that instant), and start a listen, holding a connection to the database the user had left until the next load. The listener now acts only on a publish whose model is still served; a newer publish that overtook an older one is handled the same way.
- **A pgwire value the database cannot read as its column's type no longer ends a Npgsql session.** A statement whose value the backing database refused as its column's type (a malformed uuid or date, a number out of range: the `INVALID_VALUE` condition) answered `XX000 internal_error`. The server kept the session, but Npgsql breaks its connection on class `XX`, so every later command failed with "Connection is not open". It now answers `22000 data_exception` with the fixed message "a value could not be read as its column's type.", which does not echo the value, and the next statement runs on the same connection.

- **A pgwire `Bind` value its declared type cannot read answers `22P02` or `22003`, not `08P01`.** A text parameter such as `not-a-number` for an `int8`, or a number past the type's range, was refused with `08P01 protocol_violation` though the server kept the session. Npgsql breaks its connection on `08P01`, and the code told any client its frame was malformed when only the value was. It now answers what PostgreSQL answers: `22P02 invalid_text_representation`, or `22003 numeric_value_out_of_range` for a number out of range, with the same message. Malformed frames (a format-code count that fits no parameter list, an invalid `Describe` target) still answer `08P01`.

- **A pgwire statement the database times out no longer ends a Npgsql session.** A statement the backing database cancelled at its time limit (PostgreSQL `statement_timeout`, a driver command timeout) answered `XX000 internal_error`. The server kept the session, but Npgsql breaks its connection on class `XX`, so every later command failed with "Connection is not open". It now answers `57014 query_canceled` with PostgreSQL's own message "canceling statement due to statement timeout", and the next statement runs on the same connection.

- **A pgwire per-session cap refusal no longer ends a Npgsql session.** A `Parse`, `Bind`, `Describe` or `Execute` over `MaxPreparedStatements`, `MaxPortals`, `MaxSessionStatementBytes` or `MaxSessionPortalBytes` answered `53400 configuration_limit_exceeded`. The server kept the session, but Npgsql breaks its connection on any class-`53` code, so the refused statement cost the client its session and every later command failed with "Connection is not open". These refusals now answer `54000 program_limit_exceeded` with the same messages, and the next statement runs on the same connection. The caps bind exactly as before. A client that matched `53400` should match `54000` and tell the cap apart from the row ceiling by the message.

- **A MariaDB `CHECK` refusal answers `CHECK_VIOLATION`, not `DATABASE_ERROR`.** MariaDB reports a broken check as its own error 4025 (``CONSTRAINT `name` failed for …``, SQLSTATE `23000`), never MySQL's 3819, so the classifier left it unclassified. It now answers `CHECK_VIOLATION` with the constraint's name in `extensions.constraint`, so `constraint-messages` can word it, a host `IDatabaseErrorMapper` sees it as a check, and a deferred undo counts it as a refused row.
- **`enum-values` on a numeric column compares numbers.** The check compared the value's text with the listed text, so on a `DECIMAL` column listing `1` a client sending `1.0` was refused although the column stores the same number, and a list entry `1.50` refused `1.5`. On a column whose GraphQL field is `Int`, `Short`, `Byte`, `BigInt`, `Float` or `Decimal`, a value now matches a listed entry of the same numeric value. A text column still compares the text exactly (`"1.0"` is not a listed `"1"`), and an encrypted column, stored as text, too. `@bifrostql/react`'s `validateRow` applies the same rule, so client and server agree.
- **`constraint-messages` no longer words another table's constraint of the same name.** A constraint name is unique only per table on PostgreSQL and per schema on SQL Server, and the sentence was found by name alone, so a check or foreign key on one table answered with the sentence (and `extensions.columns`) another table listed for its own constraint of that name. The lookup now takes the table the database reports: the constraint must be listed on that table, or, for a foreign key, on either table of a key of that name the reported table is part of, so a key's sentence listed on its parent still words both the child's write and the parent's delete. Where the database names no table (MySQL, MariaDB, SQLite), a foreign key matches when the model knows its name on one key, and no sentence is used when several keys share it; a check keeps matching by name. SQL Server refusals now carry the table its message names: `DatabaseConstraintViolation.TableSchema`/`TableName` for a check and for a delete of a referenced row, and the new `ReferencedTableSchema`/`ReferencedTableName` for a write naming a missing parent.
- **A pgwire statement the backing database refuses no longer ends the client's session.** pgwire answered every database-side failure of a statement with `XX000 internal_error`. Npgsql treats class `XX` as connection-fatal and breaks the connection on it, though the server keeps the session open, so one failing statement (for example, a read of a column dropped in the database before the schema reload) cost a Npgsql client its session, and every later command failed with "Connection is not open". Such a statement now answers `HV000 fdw_error` with the fixed message "the database could not run the statement.", and the session runs the next statement. Genuine internal faults still answer `XX000`.

- **Two hosts draining one CDC outbox on SQL Server no longer deadlock.** The statement that stamps a pass's claim (`claimed_by`, `claimed_until`) on the rows it locked carried no `READPAST`. When SQL Server scanned the outbox for it, the statement waited on a row another host's claim had locked while holding its own rows' locks. The other host did the same, and SQL Server killed one pass as the deadlock victim, logged as "CDC outbox dispatcher drain pass failed" at Error. That pass's rows waited out the backoff. The claim statement now skips rows another transaction holds (`UPDLOCK, READPAST, ROWLOCK`, the hint the lock read already used). It still claims every row its own pass locked. Postgres and MySQL never wait on a row the claim does not name, so they were not affected. No schema change.
- **An MCP tool call that a schema reload overtook answers `schema_reloaded`, not `execution_error`.** The core's retryable stale-model refusal fell to the generic `execution_error`, whose text tells the agent that retrying the identical call is unlikely to help (the opposite is true), and it was logged at Error. The tool error now reads `schema_reloaded: The schema was reloaded while this request ran; send the request again.` and the refusal is logged at Debug. Nothing ran, so the identical call succeeds when sent again.

- **A gRPC read that a schema reload overtook answers `UNAVAILABLE`, not `INTERNAL`.** The core's retryable stale-model refusal reached `GrpcStatusMapper` without a mapping and was answered `INTERNAL`, which client retry policies do not retry. `List` and `Get` now answer `UNAVAILABLE` with "The schema was reloaded while this request ran; send the request again." Nothing ran, so the same call succeeds when sent again. `ABORTED` stays reserved for write conflicts.

- **An LDAP search that a schema reload overtook answers `busy` (51), not `operationsError`.** The core's retryable stale-model refusal fell to the search executor's catch-all, which answered `operationsError` and logged the refusal at Error as a server fault. It now answers `busy` with the diagnostic "The schema was reloaded while this request ran; send the request again." and logs at Debug. Nothing ran, so sending the search again succeeds. `unavailable` (52) was not chosen because it says a subsystem is offline.

- **A pgwire statement that a schema reload overtook answers SQLSTATE `40001`, not `XX000`.** The core's retryable stale-model refusal reached pgwire's error funnel without a mapping, so the client saw `XX000 internal_error`, which reads as a server fault and which drivers do not retry. It now answers `40001` (serialization_failure) with "The schema was reloaded while this request ran; send the request again." Nothing ran and the session stays usable. Npgsql and most ORMs already treat `40001` as transient. `57P01` was not chosen because it tells a driver the connection is ending.

- **A RESP read that a schema reload overtook answers `-TRYAGAIN`, not `-ERR internal error`.** An `MGET` across two tables reads each table against the model fetched when the command started. When a reload landed between the two reads, the core refused the second read with the retryable "The schema was reloaded while this request ran; send the request again." (code `SCHEMA_RELOADED`), but RESP's error funnel had no case for it and answered it as a server fault, `-ERR internal error`, so a client could not tell it from a crash, nor that sending the command again succeeds. RESP now answers `-TRYAGAIN` with the fixed reload text.

- **RESP `GET`, `MGET` and `HGETALL` serve a table with a `policy-read-deny` column instead of refusing every key with `-NOPERM`.** The row read named every column of the table, including the denied one. Under the default `deny-mode: refuse`, the policy refused the whole read, so no row of such a table could be read over RESP, while pgwire's `SELECT *` served the same rows. The read now selects the columns the caller may read, the same projection pgwire's `*` and the catalog use. The denied column is left out of the JSON and the hash, as the RESP guide says. A `GET` JSON object now carries only the columns the read returned: a column the caller may not read is absent, not `null`.

- **OData: a `$filter` date/time literal with no offset is no longer judged in the host's time zone.** The literal check read `'9999-12-31T23:59:59.9999999'` as host-local time. It overflowed on conversion to UTC, so on a host west of UTC a storable value was refused with 400. Year 0001's first instant failed the same way on a host east of UTC. A literal with no offset is now read as UTC for the check, and the bound value is unchanged.
- **SQL Server `date` and `uniqueidentifier`, and MySQL `date`, `year` and `char(36)` columns, read again through GraphQL.** These columns surface as GraphQL `String`, but the driver hands back a `DateTime` or `Guid`. GraphQL's String scalar refuses those, so every row failed with "Error trying to resolve field". A non-string value on a `String` column field is now written as invariant text: `yyyy-MM-dd` for a `date` column, ISO 8601 for other date/times, and lower-case `D` form for a uuid.
- **Server validation no longer refuses date/time values the column can store at the ends of its range.** SQL Server `smalldatetime` refused any time on 2079-06-06 after midnight. MySQL `DATETIME` refused the last second of 9999-12-31, and MySQL `TIMESTAMP` refused its first day (1970-01-01) and last day (2038-01-19). The windows now end where the engine's do. For `TIMESTAMP`, which is read in the session time zone, the window is widened by the furthest zones and the engine judges the edge.
- **PostgreSQL: a NULL in a column read as text now reads as `null`, not `""`.** Columns the Postgres dialect projects through a text cast (`uuid`, `bytea`, enums, `xml`, `citext`, arrays, `point`, dates and timestamps, …) used `format('%s', x)`, which turns NULL into an empty string. A NULL value came back as `""` on GraphQL, pgwire, gRPC and every other door, so a client could not tell an unset value from an empty one. The projection now keeps NULL.
- **A table whose every column the database fills no longer breaks the whole GraphQL schema.** A SQLite table with only an `INTEGER PRIMARY KEY` (a rowid alias), or a table with only an identity key and computed columns, emitted `input Insert_<t> {}`; GraphQL has no empty input object, so the schema failed to build and no table on the endpoint could be queried. Such a table now offers no `insert` form (and no `insert` in its `_batch`/`delta`); its `update`, `upsert` and `delete` forms are unchanged, and a table left with no form at all gets no mutation field.
- **A valid PostgreSQL bulk `_batch` that binary COPY cannot stage no longer drops to the per-row path because of an enum or date column.** The chunked staging load bound every value without a cast, and PostgreSQL refuses a text parameter for an enum or `date` column, so the batch logged "Bulk batch staging failed" and ran row by row. Each placeholder is now cast to its column's type, as the per-row insert's is.
- **A model its metadata validation refuses answers a configuration error, not "Database connection failed."** Every request to an endpoint whose metadata fails validation (a key on the wrong engine, a rule naming a missing column) now answers "The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem.", and the validator's text is logged at Error with the exception. Faults while the schema loads that are not validation failures still answer "Database connection failed."
- **A bulk-sized `_batch` on a PostgreSQL table with a `date` column stays on the fast path.** A `date` arrives as a GraphQL String, and binary COPY refused text for a date column, so every such batch at or above `bulk-batch-threshold` logged "Bulk batch staging failed" and ran row by row (the chunked fallback's text parameters are refused too). The staging stream now converts the canonical `yyyy-MM-dd` form, as it already did a canonical uuid; any other form still falls back, and the per-row path decides whether PostgreSQL accepts it.
- **PostgreSQL enum columns can be written and filtered.** A column of a `CREATE TYPE … AS ENUM` type is reported as `USER-DEFINED`, and Npgsql binds a label as `text`, which PostgreSQL will not assign to or compare with an enum. An insert, an update, a `_batch` below `bulk-batch-threshold` and a `filter` on such a column all failed with `DATABASE_ERROR`. A bulk-sized `_batch` wrote, but only after its staging failed (binary COPY had no type for the enum column) and it fell back to the per-row path with a warning. The parameter is now cast to the column's own type (read from `udt_schema`/`udt_name`), binary COPY writes the label to the enum type, and a label the type lacks answers `INVALID_VALUE`.
- **`<table>Pivot` over a date column works on PostgreSQL, and its labels no longer depend on the host's culture.** The cross-tab bound each pivot value in its wire form, so a PostgreSQL `date` (read as a date, sent as its ISO string) failed with `DATABASE_ERROR` ("operator does not exist: date = text"); each value is now bound as the driver read it. Each label, the key of every row's `cells`, was the value's `ToString()`: a `date` column, which the SQL Server and MySQL drivers return as a date-time, came out as `3/3/2026 12:00:00 AM` on an en-US host and `03.03.2026 00:00:00` on a de-DE one, and a decimal took the culture's separator. A `date` column's label is now `yyyy-MM-dd`, any other date-time is ISO 8601 (`2026-03-03T10:15:00.0000000`), and numbers use `.`.
- **Inserting into a PostgreSQL table with a composite primary key no longer fails with `DATABASE_ERROR`.** The insert read its identity with `SELECT lastval()`, which throws "lastval is not yet defined in this session" on a pooled connection that has advanced no sequence, and returns another table's sequence value on one that has. An insert or `_batch` into such a table failed whenever the pool handed out the first kind. The insert now returns no identity for a composite or absent key; the written key columns name the row.
- **An OData read that straddles a schema reload answers 503 `SchemaReloaded`, not 500 `InternalError`.** The intent executor refuses such a read with the retryable "The schema was reloaded while this request ran; send the request again.", but the OData endpoint's catch-all turned it into the generic `InternalError` envelope and logged it at Error, so a client could not tell it to retry. The refusal now carries the error code `QueryIntentExecutor.StaleModelCode` (`SCHEMA_RELOADED`), and OData answers it with status 503, code `SchemaReloaded`, the retry text and `Retry-After: 1`.
- **A MySQL `ENUM` label the column does not list answers `INVALID_VALUE`.** MySQL refuses it with error 1265 under SQLSTATE `01000`, which answered the sanitized `DATABASE_ERROR`, unlike the same refusal on PostgreSQL. A `_batch` at or above `bulk-batch-threshold` whose set-based statement such a value refuses (an `INVALID_VALUE` on any engine) now runs again on the per-row path, as a constraint refusal does, so the error names the action in `extensions.actionIndex`.
- **A gRPC write refused by `policy-self-deny` or `policy-write-scope` answers `PERMISSION_DENIED` with the refusal's text.** It answered `UNIMPLEMENTED` ("Method is unimplemented.") for a method the caller had just used. It now answers `PERMISSION_DENIED` with "The caller may not change these fields on their own row." or "The write is outside the caller's write scope.", the text GraphQL returns, and the refusal pgwire (`42501`) and RESP (`-NOPERM`) give. Other authorization denials are unchanged: `NOT_FOUND` on a `Get`, `UNIMPLEMENTED` elsewhere, so a missing tenant claim or a policy write deny still answers like a table the caller cannot see, the same on reads and writes.
- **OData answers a `$filter` or `$orderby` on a masked column, and a key path, with `400`.** A predicate on a column the caller may select but not filter on (`deny-mode: null`, or an encrypted column) answered `404 "The requested entity set was not found."` for a set the caller had just read. It now answers `400 BadRequest` with "A $filter or $orderby term uses a property this identity may not filter or sort on.", naming no column. A key predicate (`/odata/Orders(1)`) or navigation path answered `501`; single-entity key reads stay unsupported, and these paths now answer `400 BadRequest` with "Only entity-set collection reads are supported; address one entity with $filter, e.g. Orders?$filter=id eq 1.", checked before the set is resolved so a set that does not exist answers the same. The OData endpoint no longer returns `501`.
- **PostgreSQL: `xml`, geometric (`point`, `line`, `lseg`, `box`, `path`, `polygon`, `circle`), `macaddr8`, `bit varying`, `tsvector` and `tsquery` columns can be written.** These columns surface as GraphQL `String`, and Npgsql binds a string as `text`, which PostgreSQL will not assign to them: every insert or update that set one failed with `DATABASE_ERROR` ("column is of type xml but expression is of type text"). The parameter is now cast to the column's type, as `date`, `uuid` and enum columns already were. `bit(n)` is left as it was: its catalog name carries no length, and a cast to `bit` would be `bit(1)`.
- **PostgreSQL: a year-0001 (or year-9999) date or timestamp value binds as itself, not as `-infinity` (`infinity`).** Npgsql sends `DateTime.MinValue`, `DateOnly.MinValue` and `DateTimeOffset.MinValue` as PostgreSQL's `-infinity`, and the MaxValues as `infinity`, unless the process sets `Npgsql.DisableDateTimeInfinityConversions`. A front door that decodes a typed value hit it: gRPC Get of a `0001-01-01` date key answered `NOT_FOUND`, and an adapter write of `DateTime.MinValue` stored `-infinity`. Those values now bind as the text PostgreSQL reads as the year-0001 or year-9999 value.
- **A NaN or infinity in a float column no longer breaks every JSON door.** JSON has no number for them, and System.Text.Json refused to write one, so a PostgreSQL or SQLite row holding one answered an empty body on GraphQL and an internal error on OData, MCP, RESP and the binary WebSocket. Every JSON door now writes them as the strings `"NaN"`, `"Infinity"` and `"-Infinity"`, and a write accepts the same strings for a float column: the GraphQL `Float` input takes them as a variable or a literal, and a write through any other door binds the double they name. The OData spellings `INF`/`-INF` are not used: one spelling serves every door.
- **A filter or key lookup on a binary column finds its row.** Binary columns read as base64, but a filter or key compared the column with the base64 text, so on every engine GraphQL `_eq`/`_in`, OData `eq`, RESP `GET`/`MGET` and gRPC Get on a binary key found nothing. A base64 value compared with a binary column (`=`, `<>`, ranges, `_in`, `_between`) now binds the bytes it names, as a write does. A value that is not base64 (a PostgreSQL `\x` literal) still reaches the engine as text.
- **A GraphQL float literal in a filter is bound with its own digits.** The query builder read every float literal as a double, so `_eq: 99999999999999.9999` on a `DECIMAL(18,4)` key bound 100000000000000. MySQL compares a DECIMAL column with it exactly and found nothing; SQL Server and PostgreSQL compare through a double, so they also matched the key's neighbours (99999999999999.9998). A literal that a decimal holds exactly is now bound as that decimal; a binary floating-point column (`float`, `real`, `double`) binds the same double as before. Variables were not affected.
- **MySQL `FLOAT` columns read back the single they store, on every door.** MySQL's text protocol prints a `FLOAT` with six significant digits, so 1.17549435E-38 read back as 1.17549E-38 through GraphQL, the binary WebSocket, OData, MCP, RESP, pgwire and gRPC alike. The read path now projects a `FLOAT` column as `x * 1e0`, a DOUBLE holding the stored single exactly (and its sign, so a stored -0 reads as -0), so each door returns the stored value (written with the digits a double needs, for example `1.1754943508222875E-38`).
- **MySQL: a negative zero written to a `FLOAT` or `DOUBLE` column is stored as -0.** It was stored as +0. The cause is the driver, not the SQL: MySqlConnector writes a `-0.0` parameter as the text `-0`, which MySQL reads as the integer 0 (a driver-only repro, `MySqlTypeRoundtripTests.Driver_BindsNegativeZeroAsPositiveZero_AndTheTextMinusZeroE0AsNegativeZero`, binds `-0.0` with no BifrostQL code and reads back `0`). The MySQL dialect now binds a negative zero as the text `-0e0`, which MySQL converts to -0.
- **SQL Server: a `datetime` or `smalldatetime` value with more than three fraction digits can be written and filtered.** Reads return seven fraction digits (`2024-11-03T01:30:00.0030000`), but SQL Server converts text to `datetime` or `smalldatetime` only with three or fewer, so writing back a value a read returned, or filtering on it with `_eq`, `_in` or a range, failed with `DATABASE_ERROR`. The value now goes through `datetime2(7)` and is converted to the column's type on the server, which rounds it the way the column stores it: `datetime` to 1/300 s (`.000`, `.003`, `.007`), `smalldatetime` to the minute (below 30 s rounds down, 30 s and above up). A filter value rounds the same way, so it matches the row a write of that value stored.
- **SQL Server: `_eq` and `_in` on a `real` column find the row.** A filter value was bound as `float(53)`, and SQL Server compares a `real` column with it after widening the column, so a value the column stores as the nearest single (`1.1754944E-38`) never equalled it and the filter found nothing. The parameter is now cast to `real`, as the column stores it.

### Docs

- **The pgwire guide states what Npgsql needs.** It listed Npgsql prepared statements among the clients that work as they are. pgwire is text-format only, and Npgsql asks for binary results and sends typed parameters in binary, both refused with `0A000`. The guide now has an [Npgsql section](/BifrostQL/guides/pgwire/#npgsql-net) with the three settings (`EnableTypeLoading(false)`, `AllResultTypesAreUnknown = true`, `NpgsqlDbType.Unknown` parameters) and a snippet to copy.
- **The RESP guide says what a write that names the tenant column does.** `SET`, `HSET` and `MSET` may name a table's `tenant-filter` column: it is overwritten with the caller's tenant, not refused, exactly as a GraphQL `update` or `insert` that supplies it, so the row never moves tenant. `HSET` still counts the field in its reply. The guide now says so.
- **A resumed deferred undo no longer reports a false conflict on a row it already reversed.** To skip a reversed row, the resume compared the stored values with the delta's before image as text: `Convert.ToString` of the value against the JSON value. Those differ for a datetime, a decimal's scale, a uuid or binary data, so the resume replayed the inverse against the bumped concurrency token and reported `CONFLICT`, leaving the change set `partial`. The resume now serializes the stored value the way the before image was written and compares that.
- **SQL Server: writing NULL to a binary column works.** A NULL value binds as an untyped parameter, which SqlClient sends as `nvarchar`, and SQL Server refuses an implicit `nvarchar` to `binary` conversion even for NULL. Inserting or updating a `binary`, `varbinary` or `image` column to NULL failed with `DATABASE_ERROR`. The dialect now converts the parameter to `varbinary(max)` for those columns.
- **SQL Server: deferrable tables accept writes.** The deferred change-set store read the new change set's id with `SCOPE_IDENTITY()` in a second command, outside the insert's batch, where SQL Server returns NULL. Every write to a `deferrable: enabled` table failed with "Deferred change-set store did not return its generated identity." The insert and the identity read now run in one batch, as the regular insert path already did.
- **gRPC: List and Get work on a table with a binary column.** The read path hands a binary value over as base64 text, and the gRPC codec cast it to `byte[]`, so every List and Get on such a table failed with `Internal`. The codec now writes the bytes the text names.
- **A binary column written through GraphQL stores the bytes its base64 names.** Binary columns read as base64, and validation already measured them that way, but writes bound the base64 text itself. SQL Server refused it (no implicit nvarchar to varbinary), MySQL refused `BINARY(n)` values as too long, and PostgreSQL silently stored the text's ASCII as the `bytea` value. Every write path now decodes a base64 string bound for a `binary`, `varbinary`, `image`, `bytea` or MySQL blob column. A string that is not base64, such as a PostgreSQL `\x` hex literal, still reaches the engine as before.
- **OData: a `$filter` date/time literal with no offset is no longer judged in the host's time zone.** The literal check read `'9999-12-31T23:59:59.9999999'` as host-local time. It overflowed on conversion to UTC, so on a host west of UTC a storable value was refused with 400. Year 0001's first instant failed the same way on a host east of UTC. A literal with no offset is now read as UTC for the check, and the bound value is unchanged.
- **SQL Server `date` and `uniqueidentifier`, and MySQL `date`, `year` and `char(36)` columns, read again through GraphQL.** These columns surface as GraphQL `String`, but the driver hands back a `DateTime` or `Guid`. GraphQL's String scalar refuses those, so every row failed with "Error trying to resolve field". A non-string value on a `String` column field is now written as invariant text: `yyyy-MM-dd` for a `date` column, ISO 8601 for other date/times, and lower-case `D` form for a uuid.
- **Server validation no longer refuses date/time values the column can store at the ends of its range.** SQL Server `smalldatetime` refused any time on 2079-06-06 after midnight. MySQL `DATETIME` refused the last second of 9999-12-31, and MySQL `TIMESTAMP` refused its first day (1970-01-01) and last day (2038-01-19). The windows now end where the engine's do. For `TIMESTAMP`, which is read in the session time zone, the window is widened by the furthest zones and the engine judges the edge.
- **PostgreSQL: a NULL in a column read as text now reads as `null`, not `""`.** Columns the Postgres dialect projects through a text cast (`uuid`, `bytea`, enums, `xml`, `citext`, arrays, `point`, dates and timestamps, …) used `format('%s', x)`, which turns NULL into an empty string. A NULL value came back as `""` on GraphQL, pgwire, gRPC and every other door, so a client could not tell an unset value from an empty one. The projection now keeps NULL.
- **A table whose every column the database fills no longer breaks the whole GraphQL schema.** A SQLite table with only an `INTEGER PRIMARY KEY` (a rowid alias), or a table with only an identity key and computed columns, emitted `input Insert_<t> {}`; GraphQL has no empty input object, so the schema failed to build and no table on the endpoint could be queried. Such a table now offers no `insert` form (and no `insert` in its `_batch`/`delta`); its `update`, `upsert` and `delete` forms are unchanged, and a table left with no form at all gets no mutation field.

## 0.4.34 — 2026-12-05 (bug-hunt fixes, schema reload, outbox claims)

Tag `v0.4.34` · NuGet `0.4.892`

### Breaking

- **An empty array claim in an `auto-filter` matches no rows instead of failing with `ACCESS_DENIED`.** A caller scoped to no values (an empty `tenant_ids`, a manager of nobody) now reads an empty list, and an `UPDATE` or `DELETE` reaches no row; an `INSERT` is still refused as outside the scope. The generated SQL uses `1 = 0`, which every dialect accepts. A missing or null claim still fails closed with `ACCESS_DENIED`. Migration: a client that treated `ACCESS_DENIED` as "this user has no scope" should check for an empty result instead, and an identity source that padded empty arrays with a placeholder value can stop.
- **The synchronous `IBifrostAuthContextFactory.CreateUserContext` refuses an authenticated caller whenever a model names `user-context-function`, or might: an endpoint that reads metadata from a file or database source counts as naming one until its model has loaded.** It cannot call the function without blocking. A host whose metadata comes only from configuration and names no function is unaffected. Every BifrostQL gate already awaits `CreateUserContextAsync`; a host adapter or factory decorator that calls the sync method should await `CreateUserContextAsync` instead.
- **A `CHECK` violation answers `CHECK_VIOLATION`, not `DATABASE_ERROR`.** A write a `CHECK` constraint refuses now answers `extensions.code: CHECK_VIOLATION` with the message "The change does not satisfy a rule the database checks." and the constraint's name in `extensions.constraint`, like the unique, foreign-key and exclusion kinds. It is recognized on every dialect: PostgreSQL SQLSTATE `23514`, MySQL error 3819, SQL Server error 547 with the engine's `CHECK constraint` wording, SQLite extended code 275. A client that matched `DATABASE_ERROR` to catch a check should match `CHECK_VIOLATION`. An `IDatabaseErrorMapper` that returns null for a check now keeps `CHECK_VIOLATION`, and on SQL Server, MySQL and SQLite a mapper now sees a check too (with the constraint's name, no table).
- **A write of a value outside a column's `enum-values` is refused.** GraphQL insert, update, upsert, `_batch`, `save` and `sync`, and `IMutationIntentExecutor` (so every protocol adapter), answer `<field> must be one of: a, b.` with `extensions.code: BIFROST_EXECUTION_ERROR`, joined with `"; "` to any other refusal, instead of storing the value. Before, only server-rendered forms and `@bifrostql/react` checked the list `_dbSchema` publishes as `enumValues`. The comparison is case-sensitive on the value's text; `null` on a nullable column is allowed. A table or column with `server-validation: off` is not checked. A model whose stored data or clients use values missing from the list must add them to `enum-values` first.
- **A foreign-key violation answers `FOREIGN_KEY_VIOLATION` on SQL Server, MySQL and SQLite, not `DATABASE_ERROR`.** Only PostgreSQL (SQLSTATE `23503`) was recognized. A write that a foreign key refuses, either way (the row names a parent that does not exist, or the delete removes a row still referenced), now answers `extensions.code: FOREIGN_KEY_VIOLATION` with the message "The change refers to a record that does not exist, or removes one that is still referenced." on every dialect: MySQL errors 1451 and 1452 (and their old forms 1216 and 1217), SQL Server error 547 with the engine's `FOREIGN KEY` / `REFERENCE constraint` wording, SQLite extended code 787. MySQL and SQL Server also put the constraint's name in `extensions.constraint`; SQLite names none. A client that matched `DATABASE_ERROR` to catch a foreign key should match `FOREIGN_KEY_VIOLATION`. A deferred undo needs this to tell a refused row from a server fault on those dialects.
- **Model load refuses `enum-labels` that do not pair with `enum-values`.** Labels map to values by position. `enum-labels` without `enum-values` on the same rule, or with more or fewer labels than values, used to be dropped from `_dbSchema` silently; it now fails model load naming the object (`dbo.widgets.status [enum-labels]: 'enum-labels' has 2 label(s) for 3 value(s) …`). Fix: give one label per value in the same order, or remove `enum-labels`.

### Added

- **Reload the schema without restarting the host.** After a migration, `POST /_schema-reload` (mounted by `UseBifrostSchemaReload()`, and by the BifrostQL host unless `BifrostQL:SchemaReload:Enabled` is `false`), `IBifrostSchemaReloader.ReloadAsync()` in host code, or `NOTIFY` on a PostgreSQL channel named by `:root { schema-reload-channel: bifrost_schema }` reads the schema again and builds the model, metadata, profiles in use, GraphQL schema and `_dbSchema` answer off to the side. They are swapped in only when every step succeeds: running requests finish on the old model, and every front door, open pgwire, RESP, LDAP, binary WebSocket and MCP sessions included, uses the new one from its next request. A failed reload (a SQL Server deadlock against running DDL included) keeps the old model, logs a server fault and answers `503 {"status":"failed"}`; success answers `200` with the new model's `schemaHash`. The HTTP trigger needs a JSON `POST` from a caller holding the model's `policy-admin-role` (401 anonymous, 403 otherwise; a model with no admin role admits nobody). Requests coalesce to one running reload plus one queued, at most one start per `BifrostSchemaReloadOptions.MinInterval` (2 s). The channel listener reloads once each time its `LISTEN` is in place, the first time included, and reconnects with backoff; model load refuses `schema-reload-channel` on SQL Server, MySQL and SQLite. The gRPC contract stays fixed until a restart. See [Reloading the schema](/BifrostQL/concepts/schema-generation/#reloading-the-schema).
- **Postmark email sink, set by configuration.** A `Cdc:Postmark` section (`ServerToken`, `From`, optional `AggregatePrefix` default `email.`, optional `MessageStream`) sends every outbox row whose `aggregate` starts with the prefix through Postmark's `/email/withTemplate`: the template alias is the rest of the aggregate, and `To`, `TemplateModel`, `Cc`, `Bcc`, `ReplyTo`, `Tag` and `MessageStream` come from the payload. Other rows still go to the webhook or NATS sink, if one is configured. A section with no `ServerToken` or `From` fails host startup. Postmark refusals that no retry can fix (422 with error code 300, 402, 403, 406, 1101, 1109, 1122 or 1123) dead-letter the row at once; 401, other 422 codes, 429, 5xx and network faults retry with the dispatcher's backoff. See [Postmark email sink](/BifrostQL/guides/cdc-events/#postmark-email-sink).
- **`EventDeliveryResult.PermanentFailure`.** A custom `IEventSink` can return it to dead-letter a row on the first attempt, without using up the attempt budget or backing off the dispatcher.
- **`@bifrostql/react` validates writes from `_dbSchema` before sending.** `validateRow(rules, row, mode)` checks a row against the rules the server publishes per column (`required`, `minLength`, `maxLength`, `min`, `max`, `step`, `pattern`, `patternMessage`, `precision`, `scale`, `enumValues`, `inputType`, and the column type) and returns each refusal per field, worded as the server's write validation words it. `useBifrostMutation`, `useBifrostDiff` and `useBifrostBatch` take a `validate` option and reject a bad row unsent with a `BifrostValidationError` shaped like the server's refusal (same message, same `extensions.code`) plus `fieldErrors`. `useBifrostTable` / `BifrostTable` check edited cells by default (`validateSchema: false` turns it off). `required` follows the server: an update need not repeat untouched required fields.
- **`BifrostTable` groups, selects, menus and searches a related table.** New props: `groupBy={{ field, renderGroup }}` (a group row whenever the value changes), `selectable` (a checkbox column; `renderToolbar` receives `selectedRows`), `rowActionsMenu` (row actions in one dropdown), `defaultExpanded` (child rows open on load), and `searchFields` / `searchVia={{ table, fields, key }}`, also on `useBifrostTable`. `searchVia` reads the matching child rows' keys and filters with `or: [<own fields>, { <rowKey>: { _in: keys } }]`, so the search and paging stay on the server; keys are de-duplicated, an empty `_in` is never sent, a child read past `limit` (default 1000) or the server's row ceiling sets `search.truncated`, and a composite `rowKey` needs `parentKey`. Breaking for hand-built themes: `TableTheme` gains six required keys (`groupRow`, `selectCell`, `actionMenu`, `actionMenuItem`, `searchInput`, `searchNotice`).
- **`policy-write-scope` scopes inserts, updates and deletes by row, through membership tables if needed.** Terms are joined with `|`, and a row is in scope when any term holds. Each term is `column = {key}` or `column in schema.table(member_col: filter_col = {key}[, flag_col])`, for example `person_id = {person_id} | project_id in public.project_people(project_id: person_id = {person_id}, manages)`. The check is SQL in the write's transaction, so membership rows written earlier in the same `_batch`, `save` or server operation count. That is something `auto-filter` cannot do, because it needs the value in a claim. An insert is checked after the statement, in its transaction, against the row as stored, so a key the database fills and a membership row an `AFTER INSERT` trigger writes both count. A delete checks the stored row, and an update both the stored row and the row it leaves, so a row cannot be moved out of scope. A row outside the scope answers `ACCESS_DENIED` and the whole write rolls back, trigger rows included, with no event. An update or delete of a key that matches no row stays a zero-row no-op, and a stale concurrency token still answers `CONFLICT`. Reads are untouched, but `_can { update delete }` on the table reports the scope per row, from the same predicate over the stored row evaluated in the read's own SQL: `false` on a row an update or delete would be refused, and `false` rather than an error when the caller's key is missing. `policy-write-scope-exempt: <grants>` and the model admin role bypass it. A missing key refuses the write, and an empty array key matches nothing. Every write path is covered: generated writes, upsert, `_batch`, `delta`, `save`/`sync`, server operations, and `IMutationIntentExecutor` (pgwire, OData, gRPC). A filtered set-update is refused on such a table, its batches take the per-row path, and its batch inserts are written one by one. A malformed term, or a table or column the model lacks, fails model load. See [Scope writes through a membership table](/BifrostQL/guides/authorization/#scope-writes-through-a-membership-table).
- **`JwtSettings:Mapper: google | microsoft365` registers that OIDC claim mapper for `JwtSettings:Authority`.** A host can sign people in with Google or Microsoft 365 from configuration alone; before, only `AddBifrostOidcClaimMappers` in C# filled the issuer-to-mapper table, so a config-only host never normalized provider claims into the shared identity shape. An unknown value, or a `Mapper` with no `Authority`, stops startup with a message naming the key and the accepted values. Mappers from code and from configuration compose into one issuer table; an issuer registered twice stops startup. `OidcClaimMapperBuilder.AddNamed` registers a built-in mapper by the same name.
- **A column's `label` reaches every caller in `_dbSchema`.** Non-admin callers got only `display-format` and `display-format-preview` in column `metadata`, so generated lists, forms and export headers showed them raw column names. Column `metadata` now also carries the `label` pair. A table's `label` stays admin-only, because it names the label column and that column may be hidden from the caller; read `labelColumn`, which already falls back to a column the caller can see.
- **`:root { user-context-function: public.sign_in_context }` loads the caller's user context from a SQL table function.** BifrostQL calls it with `(user_id, email)` each time it builds an identity, on every front door (GraphQL and the other HTTP mounts, binary WebSocket, gRPC, MCP, pgwire, RESP, LDAP). Each column of its one row becomes a user-context key, `tenant_id` included, so the tenant, the person id and array claims for `auto-filter` can come from the database; a `roles` or `permissions` column is unioned with the token's, so policy grants, transition brackets and bypass roles see it. No row refuses the caller (403 on HTTP, a refused login on the wire adapters); a failing call is logged as a server fault and refuses the caller, never falling back to the token's claims. A column named after an identity key (`user_id`, `id`, `sub`, `email`, …) refuses every caller, so the database cannot rewrite the subject. The email is passed only when the provider has not marked it unverified (`email_verified`). The call runs in its own short transaction that commits only for an admitted caller, so a first-sign-in binding persists only when the sign-in is accepted. Nothing is cached: it runs once per request, message or connection login, like the grant resolver. PostgreSQL and SQL Server only; model load refuses the key on SQLite and MySQL. See [Loading the user context from a SQL function](/BifrostQL/guides/authentication/#loading-the-user-context-from-a-sql-function-user-context-function).
- **`:root { db-error-passthrough: P0001 }` shows a trigger's own sentence.** A write that fails with a database error whose code the model lists answers `extensions.code: VALIDATION_FAILED` with the message the SQL wrote, word for word, and `extensions.constraint` from PostgreSQL's `RAISE ... USING CONSTRAINT`. An entry is a SQLSTATE (PostgreSQL `P0001`, MySQL `45000` for `SIGNAL`) or a dialect error number (SQL Server's `THROW` number such as `51000`, MySQL `1644`, SQLite `1811` for a trigger's `RAISE(ABORT, …)`), matched exactly. Unlisted codes keep the sanitized answer. It applies to every GraphQL field (generated writes, `_batch`, `save`/`sync`, server operations); other front doors keep the sanitized answer. `BifrostExecutionError.FromListedDatabaseError` is the classifier. See [Passing a trigger's message through](/BifrostQL/guides/mutations/#passing-a-triggers-message-through).
- **`JwtSettings:Bearer` accepts bearer tokens on a configuration-only host.** A `Bearer` section (`Authority` or, for tests and development only, `SigningKey` with `Issuer`; `Audience`; optional `Issuer` and `Mapper`) makes `AddBifrostQL` register JWT bearer validation and a bearer-or-cookie selector, so a request with `Authorization: Bearer` is authenticated by its token and any other by the login cookie. Before, only the cookie and OIDC schemes came from `JwtSettings`, and a valid token got `401` unless the host wrote its own `AddJwtBearer` and policy scheme. Tokens go through the same identity mapping as the OIDC login (a mapper for their issuer, else the local claim shape; an issuer no registered mapper matches is refused with `403`), and a bearer request is never issued a session cookie. A section that cannot validate tokens safely stops startup with a message naming the key, even with auth off; a `SigningKey` logs a startup warning. `BifrostQL.Host` skips its own bearer wiring when the section is present. Do not also call `AddJwtBearer()` for the default scheme. See [JWT bearer tokens](/BifrostQL/guides/authentication/#from-configuration-jwtsettingsbearer).
- **A sign-out route for the configuration-only OIDC login.** With auth on and `JwtSettings` present, `UseBifrostQL` and `UseBifrostEndpoints` map `POST {JwtSettings:SignOutPath}` (default `/auth/logout`) ahead of the login gate. A `POST` with `Content-Type: application/json` ends the login cookie and answers `204`; with `JwtSettings:SignOutOfProvider: true` it answers `200` with `{"redirect": "<end-session URL>"}` for the page to navigate to, and the provider returns the browser to `/` (a provider with no `end_session_endpoint`, such as Google, gets `204` and a logged warning). Any other method answers `405`, and any other content type `415` with nothing signed out (the CSRF guard local auth's `POST` endpoints use). Before, only local auth could sign out. When local auth's `LogoutPath` is the same path, local auth keeps it; that collision with `SignOutOfProvider: true` stops startup. An invalid `SignOutPath` or `SignOutOfProvider` stops startup. A host route at the sign-out path mounted after `UseBifrostQL` is no longer reached; move it or set `SignOutPath`. See [Signing out](/BifrostQL/guides/authentication/#3-signing-out).
- **`rowsToCsv`, `triggerDownload` and `neutralizeFormula` are exported from `@bifrostql/react`.** An app building its own export (an export-all button, a report) can write CSV with the table's quoting and formula neutralisation and save it the same way, instead of copying them.
- **Row actions can be hidden or disabled per row.** `RowAction` takes `visible: (row) => boolean`, which leaves the action off rows it does not apply to, and `disabled: (row) => string | false`, which shows it greyed out with the returned reason as its `title` and accessible description (`aria-disabled`, still focusable; a click does nothing and the menu stays open). Both apply to inline actions and to `rowActionsMenu`, on top of `permission`.
- **The table's search term is kept in the URL.** With `urlSync` on (the default), `useBifrostTable` writes the debounced search term to `<prefix>_search` and seeds the term from it on mount, so a reload or a shared link reopens the same search, on the page the URL names; `BifrostTable`'s search input shows it. `UrlTableState` has a `search` field: `writeToUrl` leaves the URL's term alone when `search` is not given and removes it for `''`. A term longer than 500 characters in the URL is ignored.
- **Export every row of a table's current query, with truncation reported.** `useBifrostTable` returns `serverQuery` (`{ filter, sort, fields }`, the query its rows come from, including `searchVia`'s `_in` branch, minus paging), and `BifrostTable`'s `renderToolbar` receives it as `query` along with `exportAll()`. `export.exportCsv(true)` (and `exportExcel`, `exportJson`, `copyToClipboard`, `downloadFile` with `allPages`) now reads every matching row in one request instead of writing the loaded page with a console warning, and `export.fetchAll()` hands those rows to your own export. The read asks for one row past `export.maxRows` (default 10000): when that row comes back, or the server's row ceiling cut the read short, the export holds the first `maxRows` rows and resolves `{ rows, truncated: true }`.
- **Table columns can read through a relation.** `BifrostTable` and `useBifrostTable` accept dotted selection paths in `fields`, `columns[].field`, `groupBy.field` and `renderCell`: `client.name` or `_can.update` is selected as `client { name }` / `_can { update }`, and cells, group rows and exports read the nested value. Every segment must be a GraphQL name, so a path cannot add text to the document. A nested column is read-only and is not offered as a sort: the server sorts by the table's own columns only, so sorting is limited to those until it sorts through relations.
- **`_icontains`, `_istarts_with` and `_iends_with` match text ignoring case on every database.** `_contains` and its family compile to `LIKE`, whose case rule is the engine's: PostgreSQL's is case-sensitive on `text`, so `{ name: { _contains: "smith" } }` missed "Smith" there. The new operators sit on every `String` column's filter input and escape `%`, `_` and `\` like `_contains`. PostgreSQL runs them as `ILIKE`; SQL Server, MySQL and SQLite as `LOWER(column) LIKE LOWER(pattern)`, which ignores case even on a case-sensitive collation (SQLite's `LOWER()` folds ASCII only). `ISqlDialect.CaseInsensitiveLike` is the per-dialect seam. The `@bifrostql/react` filter allow-list and `@bifrostql/types` `FieldFilter` accept them. See [Filter operators](/BifrostQL/guides/queries/#filter-operators).
- **Sort by a to-one relationship's column: `projects(sort: [clients__name_asc, name_asc])`.** Each table's sort enum gains `<relationship>__<column>_asc` / `_desc` for the columns of every single-link parent (the columns the parent's own sort enum lists), so a list can be ordered by its client's name and then its own. The value is read by a correlated sub-query ANDed with the parent table's own read filters (tenant filter, `auto-filter`, soft delete, policy row scope), so a parent the caller cannot see sorts as `NULL`; a masked, read-denied or encrypted parent column is refused as a sort input with `ACCESS_DENIED`, like an own one. The primary key stays the tie-breaker. An own column whose name equals a generated member keeps the name; polymorphic links get no members; `<table>History` refuses them. See [Sorting by a related row's column](/BifrostQL/guides/queries/#sorting-by-a-related-rows-column).
- **`auto-filter` alternatives: `person_id:visible_person_ids | project_id:managed_project_ids`.** `|` separates alternatives that are ORed; comma-separated mappings inside one alternative are still ANDed, so `a:x,b:y | c:z` is `(a AND b) OR c`. Every read path applies the OR (queries, nested collections, `_agg`, `<table>Aggregate`, pivots, history, MCP and the other front doors). Writes need one alternative that holds: an insert must satisfy every mapping of one alternative; an update that sets a mapped column is refused when no alternative admits the new values, and otherwise reaches the row only if it stays inside some alternative; a delete uses the read predicate. A missing or null claim in any alternative refuses the request with `ACCESS_DENIED` rather than dropping that alternative; an empty array claim makes its alternative `1 = 0`. A value without `|` behaves as before. An empty alternative fails model load. See [Alternatives](/BifrostQL/guides/modules/#alternatives-).
- **A `_batch` refusal names the action that caused it.** An error raised while one action of a `<table>_batch` runs carries `extensions.actionIndex`, that action's 0-based position in the `actions` list as sent: database refusals (`CONFLICT`, `FOREIGN_KEY_VIOLATION`, `CHECK_VIOLATION`, `EXCLUSION_VIOLATION`, `INVALID_VALUE`, a `db-error-passthrough` `VALIDATION_FAILED`, a host `IDatabaseErrorMapper`'s own code), transformer refusals such as `ACCESS_DENIED`, `INVALID_BATCH_ACTION`, and a duplicate key refused by `batch-duplicate-policy`. The index ignores earlier duplicates collapsing and carries no row data. On PostgreSQL, consecutive inserts that share one `INSERT … RETURNING` run under a savepoint, and a refusal retries them one at a time to name the row (one extra statement before and one after each shared insert). A set-based (`bulk-batch-threshold`) batch the database refuses on a constraint wrote nothing and is run again on the per-row path to name the action. `save`, `sync` and the non-GraphQL front doors carry no index; it is on `BifrostExecutionError.ActionIndex` server-side. `@bifrostql/react`'s `useBifrostBatch` reports it as `BatchError.failed.index`, mapped to the caller's operation index.
- **`constraint-messages` words a constraint refusal and ties it to fields.** A table lists `constraint_name[column, ...] = Sentence.` entries separated by `|` (`public.clients { constraint-messages: projects_client_fk = This client still has projects. | clients_email_unique[email] = Another client already uses this email. }`). A write refused by a listed unique, foreign-key, check or exclusion constraint answers with the sentence, keeps `extensions.code` and `extensions.constraint`, and adds `extensions.columns` with the GraphQL field names. A registered `IDatabaseErrorMapper` still wins. Model load refuses a malformed entry, an unknown column and a constraint listed twice. GraphQL only: other front doors keep their own refusal text. `BifrostExecutionError.Columns` carries the fields server-side. `@bifrostql/react`: `BifrostGraphQLError.fieldErrors` lists each named field in the `BifrostValidationError.fieldErrors` shape. See [Mutations](/BifrostQL/guides/mutations/#wording-a-constraint-refusal).
- **`:root { policy-extra-grants: … }` adds grants to the `_policyGrants` catalogue.** A grant checked only in SQL (row-level security, a view) or in server code is named by no policy key, so a profile editor listing `_policyGrants` could not offer it. List it at the root (`policy-extra-grants: reports.export, billing.refund`); the names join the catalogue de-duplicated and sorted. The key grants and gates nothing. Model load refuses a list naming no grant, the rule `policy-row-scope-exempt` and `policy-write-scope-exempt` follow. See [Authorization](/BifrostQL/guides/authorization/#ask-first).
- **`@bifrostql/react` sorts a table by a to-one link's column.** A `sortable` column `client.name` is sent as the server's `client__name_asc` sort member, and offered only when the table's sort enum has it. See [React hooks](/BifrostQL/guides/react-hooks/).

### Changed

- **Outbox rows whose `aggregate` names no table are delivered.** A row written straight into the outbox by SQL, a trigger or a scheduled job (for example `email.invitation`) is an application event: its CloudEvents `subject` is the outbox row id, and each such row is its own ordering key. Before, the dispatcher failed these rows as an unknown aggregate and dead-lettered them after 5 attempts.
- **A `pattern` failure on a column with `title` but no `pattern-message` answers with the title.** The server said `<field> is invalid.` while `_dbSchema` published the title as `patternMessage`, so a client and the server worded the same refusal differently. Both now come from one derivation, as the `title` key has always documented.
- **`defaultExpanded` and Expand All read a page's child rows in one request.** `BifrostTable` sent one `childQuery` read per parent row. It now sends one read per page (`childFilterField: { _in: [page keys] }`, or an OR of key equalities for a composite key) and splits the answer by key; `expansion.fetchChildDataForRows(rows)` does the same for a custom table. Every child read now asks for one row past `childQuery.limit` (default 1000) instead of relying on the server's row ceiling silently: a batch that gets the extra row reads each parent on its own, and a single parent with more children than the limit shows its first `limit` with `truncated: true` on `getChildData(rowId)` (`BifrostTable` says so under the rows). The `childFilterField` columns are always selected now, so the answer can be matched to its parent.
- **`useBifrostTable`'s export actions return a promise.** `exportCsv`, `exportExcel`, `exportJson` and `downloadFile` returned `void`; with `allPages` they read from the server first, so each now resolves to `{ rows, truncated }` (as does `copyToClipboard`, which resolved to `void`). A caller that ignores the result is unaffected; one with `no-floating-promises` linting should `void` or await the call.

### Fixed

- **A nested collection paged with an offset near `int.MaxValue` returns an empty page and the real total.** The per-parent window's bounds (`offset + 1`, `offset + limit`) were summed as 32-bit integers, so `posts_children(offset: 2147483647)` wrapped the lower bound negative: every parent's `total` read `0`, on every engine. The bounds are now summed as 64-bit integers.
- **A nested paged collection comes back in its sort order on MySQL.** Each parent's page is numbered by `ROW_NUMBER()` in the requested sort, but the windowed statement has no ORDER BY of its own, and MySQL returns the rows re-sorted by the parent alone (it evaluates the `COUNT(*) OVER (PARTITION BY parent)` window last). `customers { orders(sort: [amount_asc]) }` returned the right rows with the right `total`, in an order the sort never asked for; many-to-many collections did the same. Each parent's rows are now put in row-number order when they are read, on every engine.
- **`_agg(operation: Count)` over a row with no related rows is `0`, not `null`.** The aggregate statement joins with INNER JOIN, so a parent with nothing to count has no group row, and its count read `null` on every engine; MCP declared aggregate includes did the same. `Sum`, `Avg`, `Min` and `Max` of no rows stay `null`.
- **A `save` or `sync` child gets its parent's key in the columns of the link it is nested under, every column of it.** The child's key column was found by the parent's table, not the link: under `users { follows_by_followee: [...] }` a new follow got the user's key in `follower_id`, the column of the other link to `users`. And only one column was wired: a child of a composite link (`commit_parents` under `commits`, keyed `(repo_id, child_sha)`) got the parent's insert result in its first column and nothing in the others, so the insert failed with a database error or, on a tenant-scoped table, was refused as "A referenced row is not available.". Each column of the link is now copied from its parent column, from the parent row as submitted or, when the parent's own links resolve during the write, from that row once they have.

- **A migration and `NOTIFY` that land before the `schema-reload-channel` listener's first `LISTEN` are no longer lost.** The listener starts once the model has loaded and published, then connects and runs `LISTEN`. Only a reconnect reloaded to catch up; the first `LISTEN` did not, on the assumption that the gap was milliseconds. Under load it is seconds, and a `NOTIFY` in it reached nobody, so the host served the stale model until the next trigger. Every `LISTEN`, the first included, now reloads once, through the reloader and its coalescer like any other request, so it cannot storm. A host with a reload channel therefore reads the schema twice at startup.
- **Deferrable tables accept writes on SQL Server.** The change-set store inserted its `change_sets` row and read the generated id back with `SELECT SCOPE_IDENTITY()` in a second command. A parameterized INSERT runs inside `sp_executesql`, a scope of its own, so that read returned NULL and every insert, update or delete on a `deferrable` table failed with "Deferred change-set store did not return its generated identity." The INSERT and the identity read now run in one command, as every other insert path does. PostgreSQL (which uses `RETURNING`), MySQL and SQLite were not affected.

- **A refreshed bearer token no longer invalidates the caller's page tokens and cursors.** The bearer path copies every raw token claim into the user context, including `exp`, `iat`, `nbf` and `jti`, and the identity fingerprint that continuation tokens are bound to hashed them too. So one caller presenting a second access token (after a refresh, or a client that mints one per call) had its gRPC `page_token` (`INVALID_ARGUMENT`, "The page token provided is not valid.") and OData `$skiptoken`/`@odata.nextLink` refused as another caller's, and its feed ETags missed. The fingerprint now leaves those four per-token claims out. Every claim that says who the caller is (subject, roles, tenant, raw claims a row scope reads) still binds, so another principal's token is still refused.

- **A host with a fast clock no longer takes another host's live CDC outbox claim.** The outbox claim (`claimed_until`) was stamped and checked with each host's own UTC clock. A host whose clock ran ahead read other hosts' live claims as lapsed and delivered their rows again. A host whose clock ran behind left lapsed claims stranded. Claims are now stamped and compared with the database server's clock inside the claim statement (`SYSUTCDATETIME()` on SQL Server, `CURRENT_TIMESTAMP` on Postgres, `UTC_TIMESTAMP(6)` on MySQL), so hosts no longer need agreeing clocks. No schema change. Custom `ISqlDialect` implementations gain `UtcNowSql` and `UtcNowPlusSecondsSql`, whose defaults are SQL-standard `CURRENT_TIMESTAMP` arithmetic.

- **Several hosts can drain one CDC outbox without delivering an event twice or out of order.** Every host that registers BifrostQL runs the outbox dispatcher, and the dispatcher took no claim on the rows it read. Two hosts sharing one database both delivered the same events, and could deliver a key's later event before its earlier one. The outbox now takes two optional columns, `claimed_by` and `claimed_until`. With them, each pass locks the rows it is about to deliver, skipping rows another host is claiming at that moment (`FOR UPDATE SKIP LOCKED` on Postgres and MySQL 8, `UPDLOCK, READPAST, ROWLOCK` on SQL Server), and stamps them with a two-minute claim. A row another host holds also holds back the later events of its key. A pass renews a row's claim just before delivering it, so the rows of a host that stops are retried by another host once its claims lapse. Claims use the database server's clock, so host clocks need not agree.

  **Upgrade step for scaled-out deployments.** You create the outbox table, so add the two columns yourself (SQL Server `ALTER TABLE dbo.__outbox ADD claimed_by NVARCHAR(64) NULL, claimed_until DATETIME2 NULL;`, Postgres `ALTER TABLE public.__outbox ADD COLUMN claimed_by TEXT NULL, ADD COLUMN claimed_until TIMESTAMPTZ NULL;`, MySQL `ALTER TABLE __outbox ADD COLUMN claimed_by VARCHAR(64) NULL, ADD COLUMN claimed_until DATETIME(6) NULL;`). A single-host deployment needs no change. Without the columns the dispatcher keeps working as before and logs a warning once on SQL Server, Postgres and MySQL. Model load refuses an outbox that has only one of the two columns.

- **A held CDC event is no longer overtaken by a later event for the same row.** The outbox dispatcher read only dispatchable rows, so while a deferred change set held its event (`hold-events`), a later event for the same `aggregate` and primary key, from a change set already released or from a table that does not hold, was delivered first. On release the held event then arrived after it, out of `id` order. A held event now holds back its key's later events, the same way a failed delivery does, and other keys keep flowing. Release delivers the key's events in `id` order. An undone change set's discarded events block nothing.
- **A per-row `_agg` over a to-one link counts each row's parent once.** `employees { data { _agg(value: { companies: { column: revenue } } operation: Sum) } }` read each employee's company once per employee on the page who shares it: two employees of one company each got twice its revenue (and a `Count` of 2). The aggregate now reads each key once.

- **A group key named twice groups once.** `ordersAggregate(groupBy: [region, region])` and `ordersPivot(rowKeys: [region, region], …)` projected the column twice under one name, so the field failed with a database error on every engine. The repeat is now dropped (first wins), as for a sort that names a column twice.

- **A relationship in a host filter is scoped on every hop, not only on a direct read.** A filter transformer may scope a table through a relationship (`team_members` visible only through a visible `orgs` row). On a direct read the traversed table's own filters apply inside that relationship, but on three other paths they did not: a many-to-many junction, an `_agg` hop, and the parent read by a to-one sort (`clients__name_asc`). A row visible only through a parent the caller cannot see (a soft-deleted org) was listed, counted and sorted by on those paths. They now scope the traversal the same way.

- **A sort that names one column twice orders by its first token, on every engine.** `sort: [name_desc, name_asc]` (or `[id_desc, id_asc]`) failed on SQL Server with a database error ("A column has been specified more than once in the order by list") and ran on SQLite, PostgreSQL and MySQL. The later token for a column is now dropped, so the query orders by `name_desc` everywhere. A repeat could only break ties the first token already broke.

- **One stuck CDC key no longer stalls every other key once its backlog fills a batch.** The outbox dispatcher reads 100 rows per pass and holds back a key whose head row failed, so that key's later rows wait. When the stuck key had 100 or more pending rows, every pass read only those rows and no other key was reached until the stuck key's rows dead-lettered one at a time (about half a minute each at the default five attempts). That broke the documented promise that a transient failure blocks only its own key. When a key fails and the batch was full, the pass now reads the next batch, still skipping that key's rows, up to 1,000 rows per pass. A stuck key with more than 1,000 queued rows still delays the keys behind them.

- **A `save` whose root update or delete matches no row no longer raises a write event.** A `save` states each node's verb, so an update or delete whose key matches nothing (a missing row, or one a tenant or policy filter scopes away) is not an error. The resolver still told every `IMutationObserver` (workflow `on-mutation` triggers, engine metrics) that the root was written, with the caller's submitted data and no affected-row count. Observers now hear a `save` root only when it changed a row, with its verb and `AffectedRows`, the way `sync`, the single-row mutations and batches already did. This also applies to a `save` that records an operation id.
- **A pgwire JOIN reads the table it names, not a same-named table in another schema.** The translator matched the JOIN target to the FROM table's foreign keys by bare table name. With `dbo.users` and `archive.users` both present and `orders` linked only to `archive.users`, `SELECT … FROM orders o JOIN dbo.users u ON o.user_id = u.id` was accepted: the join-edge visibility check looked at `dbo.users`' columns, but the query read `archive.users`. The match now compares schema and name, so that JOIN is refused with `0A000 no schema relationship connects …`, like any unrelated table.

- **A feed keeps serving when a row holds a character XML cannot carry.** A title, body or link value with a control character (such as U+0001 or NUL) or a lone surrogate made the XML writer throw, so the whole feed answered 500 for every reader until the row changed. Anyone who could write a row could take the feed down. Each such character is now written as U+FFFD, and the rest of the feed is served.

- **Withdrawing `grpc-write: enabled` by schema reload closes the gRPC write methods.** Insert/Update/Delete are mapped at startup for tables that opt in. After a reload that removed the opt-in or the table, those methods kept writing until a restart. Each write now re-reads the opt-in from the live table first and answers `UNIMPLEMENTED` ("Method is unimplemented.") when it is gone, the same answer as a method that was never mapped. Writes then run on the live table, as reads already did.

- **gRPC and MCP writes reach a table whose name another schema shares.** The gRPC write methods and the MCP `bifrost_insert`/`bifrost_update`/`bifrost_delete` tools resolved the table, then handed the mutation executor its bare name. With `sales.orders` and `hr.orders` both present, the executor finds `orders` ambiguous, so gRPC answered `INTERNAL` and MCP `execution_error` even when the caller named the table in full. Both now pass the schema-qualified name, through the new public `MutationIntent.TableNameOf(IDbTable)`.

- **S3 signature checks accept object keys that need percent-encoding.** The verifier built the canonical URI from the request path's already-escaped form and escaped it again, so a key with a space, a non-ASCII character or `{`, `|` and similar characters (`a b.txt` became `a%2520b.txt`) always failed with `SignatureDoesNotMatch`, for header-signed and presigned requests alike. The decoded path is now encoded once, as AWS clients sign it.
- **An alias that takes a column name the engine reads is refused, not answered with another row's data.** A link is correlated by result-set column name: the parent's foreign-key column under its own name, and the child's `src_id`. A client alias with one of those names displaced the engine's column. `orders { customer_id: id customers { id } }` handed each order the customer whose id equals the order's id, and `customers { orders { data { src_id: id } } }` returned the customer's id as the order's. Such an alias (also one naming a key column an `_agg` or a provider computed column reads) now fails that field with "The alias '<name>' names a column the query reads to resolve a relationship or aggregate. Choose another alias." Other root fields are not affected.

- **A negative `offset` reads as no offset on every engine and surface.** It reached SQL as given: SQL Server refused `OFFSET -3 ROWS` with a database error, SQLite, PostgreSQL and MySQL dropped it, and a nested paged collection shrank its window by it (`posts(limit: 10, offset: -3)` returned 7 rows). It now reads as `0` everywhere, as `_table`'s `offset` already did.

- **A many-to-many collection respects the junction table's read filters.** The collection walks source → junction → target, and only the target's filters (tenant, soft-delete, auto-filter, policy row scope) were applied; the junction was joined bare. A soft-deleted membership row still linked its target: with `team_members { soft-delete: deleted_at }`, `teams { people { … } }` listed people whose membership was revoked, and counted them in `total`. The junction's combined filter is now applied in the bridge join, so a junction row the caller cannot see links nothing.

- **A two-hop `_agg` path joins its second hop on the right column.** An intermediate hop carried the first link's key column name forward instead of the second link's, applied to the wrong table. `customers { _agg(value: { orders: { products: { column: price } } }, operation: Sum) }` joined products on `orders.id` instead of `orders.product_id`, so it summed whatever products shared an order's id. A path through a to-one link first (`orders → customers → regions`) failed with a database error. Every hop now joins on the next link's own column.

- **Declarative MCP tools are checked again when the schema changes.** Host start refuses a model that breaks a tool in the `AddBifrostMcpTools` document, but a schema reload swapped such a model in. After that, `tools/list` failed for every tool with a bare "An error occurred.", and calls to the broken tool faulted. A reload now runs the startup checks on the new model before the swap. A model startup would have refused fails the reload, which is logged as a server error, and the previous model keeps serving. A model loaded after a schema reset (`ResetSchema`) is not reloaded, so nothing refuses it. In that case a tool the model breaks is left out of `tools/list`, logged at Warning, and answers "Tool '<name>' is unavailable: …" when called. The other tools keep serving.

- **`POST /_schema-reload` refuses an unacceptable credential with 403, like every other mount.** A credential the deployment cannot project (a token from an OIDC issuer with no claim mapper, a principal with no subject) got `401 Authentication is required.`, which tells the client to sign in again with the same credential. The GraphQL, frontend, binary, chat and workflow mounts answer `403 The caller identity is not accepted by this deployment.`, and the reload trigger now does too. An anonymous caller still gets 401.

- **The `schema-reload-channel` listener releases what it stops and lets reloads finish at shutdown.** Each listen's cancellation token source was cancelled but never disposed when a reload renamed the channel, a reset dropped the listen, or the host stopped, so a long-running desktop session leaked one per change. Each listen now disposes its source when its loop ends. `StopAsync` also returned while a reload started by a `NOTIFY` (or a reconnect) was still running, so the host could dispose services that reload was using. It now waits for those reloads to finish, for no longer than the host's shutdown token allows.

- **A schema reset closes the `schema-reload-channel` listen at once.** After `ResetSchema` (the desktop UI's connection switch), nothing is published for the endpoint until the next request loads a model. Until then, or for good if no request came, the listener kept its `LISTEN` connection open to the database the user had left. `PathCache` now raises `WasReset` for each path it clears, and the listener drops that endpoint's listen when it fires. The next load starts a fresh listen, which catches up once like every `LISTEN`.

- **A schema reset that overtakes a reload is reported as superseded, not as a server fault.** When `BifrostSetupOptions.ResetSchema` (the desktop UI's connection switch) landed while a reload ran, the reload correctly discarded its model, but it was logged as an Error-level server fault and reported as "The schema reload failed; the previous schema is still being served". That was untrue, because the reset had retired the previous schema. `SchemaReloadResult` now carries `Superseded = true` with the message "The schema was reset while the reload ran; the reloaded schema was discarded and the next request loads the schema again.", logged at Information (Debug for a notification-triggered reload). `POST /_schema-reload` answers `409 {"status":"superseded", …}`.

- **A protocol-adapter read that straddles a schema reload no longer runs under the old rules.** An adapter builds its query against the model `IQueryIntentExecutor.GetModelAsync` returns, then calls `ExecuteAsync`, which resolved the endpoint again. If a reload swapped models between the two calls, the read ran its old table, with that table's tenant, policy and soft-delete metadata, under the new model. A request served after a tightening reload (a new `tenant-filter`, say) still returned every tenant's rows. `ExecuteAsync` now refuses a query whose table is not the current model's table with a retryable error, `QueryIntentExecutor.StaleModelMessage` ("The schema was reloaded while this request ran; send the request again."), logged at Debug. Mutation intents name their table and resolve it with the model in one step, so they were not affected.

- **`@bifrostql/react`: `groupBy` through a to-many relation is refused.** A `BifrostTable` or `useBifrostTable` `groupBy` field such as `contacts.name` reads a list per row, and each list was a new value, so every row was put in a group of its own. It now throws an error naming the field; group by a column or a path through to-one relations.
- **`@bifrostql/react`: `useBifrostTable`'s `groupBy` groups by a dotted field (`client.name`).** `computeGroups` read the field as a flat key, so every row fell into one `undefined` group, while `BifrostTable`'s own `groupBy` read through the related object. Both now read the same way.
- **`@bifrostql/react`: client-side filtering applies `_nstarts_with`, `_nends_with`, `_nbetween`, `_like` and `_nlike`, and refuses an operator it cannot evaluate.** With `clientSideFilter` on, these operators fell through the operator switch and matched every row. They now filter as the server does (`_like` reads `%` and `_` as wildcards and a backslash as the escape, case-sensitive, as on PostgreSQL), and any other operator throws instead of matching everything. `@bifrostql/types` `FieldFilter` declares the five operators the server's string and range filter inputs already accept.
- **`@bifrostql/react`: client-side `_contains`, `_ncontains`, `_starts_with` and `_ends_with` are case-sensitive, like the server.** With `clientSideFilter` on (and for computed columns), these operators folded case, so `_contains: 'alice'` kept `Alice` where the server's `LIKE` (case-sensitive on PostgreSQL, and documented case-sensitive in `@bifrostql/types`) would not. Use `_icontains` / `_istarts_with` / `_iends_with` to ignore case.
- **`@bifrostql/react`: client-side sorting orders a dotted column (`client.name`).** With `clientSideSort` on, the table sends no sort to the server and sorts the fetched rows itself, but it read the sort field as a flat key (`row['client.name']`), which a nested row never has, so a sort on a to-one link's column left the rows in arrival order (in the table and in export-all). It now reads through the related object, as the cell does.
- **`@bifrostql/react`: client-side filtering applies `_icontains`, `_istarts_with` and `_iends_with`.** With `clientSideFilter` on, `useBifrostTable` filters fetched rows itself and does not send its column filters to the server, but its operator switch had no case for the three case-insensitive operators, so a filter such as `{ name: { _icontains: 'smi' } }` kept every row (and export-all exported them). They now match ignoring case, as the server does.
- **A schema reload that changes only metadata reports a new `schemaHash`.** The fingerprint a reload reports covered tables, columns and model-level metadata, but not table or column metadata. A reload that picked up a policy or tenant-filter change from an `IMetadataSource` answered `"changed": false` with the old hash, and two hosts serving different policies reported the same fingerprint, so a deployment could not use it to check that every instance had the change. The fingerprint now covers metadata at every level. A reload with nothing changed still reports the same hash.

- **gRPC reads follow a schema reload's policy, tenant and soft-delete metadata.** Each gRPC method was bound to the table object of the model loaded when `MapBifrostGrpcAsync` ran, and Get, List and Stream checked visibility, chose columns and ran the read pipeline on that object. A schema reload that tightened metadata from an `IMetadataSource` (a column denied with `policy-read-deny`, a table closed to a role, a new `tenant-filter`) took effect on GraphQL and every other front door, but gRPC kept answering under the startup rules until a restart: a denied column still came back in every row. The gRPC contract (methods and message fields) is still fixed until a restart, but each read now runs on the endpoint's live table with the same schema and name. A table the reload removed answers like a method that does not exist, and a dropped column is left out of each row.

- **The `schema-reload-channel` listener follows a switch to another database.** The listener kept a running `LISTEN` whenever a newly loaded model named the same channel, without checking which database it was listening on. After the desktop UI switched connections (which resets the schema cache), the next load from the new database named the same channel, so the listener stayed connected to the old database. A `NOTIFY` on the new database never reloaded anything, and a connection to the old one stayed open. The listener now restarts on the new database when the channel name matches but the database does not. A reload of the same database keeps the running listen. `PostgresNotificationListener` instances are equal when their connection strings match.

- **A SQL Server model load that deadlocks with concurrent DDL fails with an error that says so.** The SQL Server schema reader queried the `INFORMATION_SCHEMA` views, whose per-object metadata functions (`COL_NAME`, `COLUMNPROPERTY`, `OBJECT_ID`) take a schema-stability lock on each table while the read already holds a shared lock on its catalog row. A `CREATE` or `DROP TABLE` takes the same two locks in the opposite order, so a model load that overlapped a migration could be chosen as a deadlock victim (SQL Server error 1205) and failed with the driver's bare "Rerun the transaction". The reader now reads the `sys.*` catalog views joined by id, with no per-object metadata function, and returns the same schema. That makes the deadlock rarer but does not remove it, because the catalog views still take both locks. The read is not retried. A deadlocked read now fails the load with an `InvalidOperationException` naming the schema read and the concurrent DDL, with the driver's exception inside. The host logs it and loads again on the next request.

- **An LDAP or RESP session that was told it authenticated stays open past the pre-auth deadline.** The LDAP bind `Success` and the RESP `+OK` (to `AUTH` and to `HELLO … AUTH`) were written before the pre-auth deadline was retired, which happened only when the connection loop came round again. If `AuthenticationTimeout` ran out in that gap, the deadline still fired, and every later reply write on the session (bounded by that deadline) failed, so the server closed a session it had just accepted. The deadline now follows the bind or AUTH outcome before the response is written.
- **A model load no longer fails when another session creates or drops tables while it reads the schema.** The schema reader runs its catalog queries one after another, so a table created between the columns query and the tables query failed the load with `KeyNotFoundException`, and a table dropped in between left its columns without a table. A host starting while a migration runs hit it. PostgreSQL now reads every catalog query in one read-only `REPEATABLE READ` snapshot. MySQL and SQL Server catalogs give no snapshot across statements, so their readers leave out a table whose columns the read did not see and the columns of a table it did not list; the next model load picks the table up. On SQL Server a column whose table is being created or dropped mid-read is left out too, where it used to fail the load converting a NULL identity flag.
- **`policy-self-deny` no longer blocks rows whose self column is `NULL`, and refuses the caller's own row with `ACCESS_DENIED`.** The update carried `self_column <> @user_id`, which is never true for `NULL`, so a person who had never signed in (`auth_subject` NULL) could not be edited: the update matched no row, and on a `concurrency-token` table it answered `CONFLICT`. It now carries `(self_column IS NULL OR self_column <> @user_id)` on every database. An update that writes a self-deny column on the caller's own row answered with a silent zero-row result, or a misleading `CONFLICT` on a token table. It is now refused with `ACCESS_DENIED` and `The caller may not change these fields on their own row.` A row another tenant owns, or a key that matches nothing, keeps its zero-row answer. `_can.update` is computed from the same SQL, so it agrees with the write. See [Rules the admin cannot bypass](/BifrostQL/guides/authorization/#rules-the-admin-cannot-bypass).
- **`policy-self-deny` can no longer be sidestepped by moving a row onto the caller.** The rule judged only the stored row, and the self column (`user_id` by default) was an ordinary writable column. So a caller could set a denied field on a row that belonged to nobody and bind the row to themselves in the same update (`owner_id: <me>, permission_profile_id: 9`), or give their own row away, change the field, and take the row back. An update that writes the self column to the caller's own user id is now refused with `ACCESS_DENIED` and `The caller may not change these fields on their own row.` Writing it to anyone else's id, or to `NULL`, still works, and a self column that is the primary key never could be written. See [Rules the admin cannot bypass](/BifrostQL/guides/authorization/#rules-the-admin-cannot-bypass).
- **`policy-self-deny` now covers inserts, so a caller can no longer delete their own row and insert it again with new protected values.** The rule judged updates only. Any caller allowed to create rows could delete their own row (no rule stopped that) and insert it again with the protected field set (`id: <me>, permission_profile_id: <admin>`), or insert a new row bound to themselves. Each inserted row is now read back by its key in the write's transaction. If its self column holds the caller's user id, the insert is refused with `ACCESS_DENIED` and `The caller may not change these fields on their own row.` That happens when the insert wrote a self-deny column, or left one to a non-NULL default. It doesn't matter who filled the self column: the client, a `populate: created-by` audit column, a default or a trigger. This applies to the single insert, `_batch`, `save`, the insert half of an upsert, and the intent executor the adapters write through. Inserts into such a table now take one statement per row. An insert whose key can't be read back is refused. A row for someone else, or the caller's own row with no protected value, inserts as before. A caller who deletes their own row and then undoes the delete is now refused too, when the row carried a protected value. See [Rules the admin cannot bypass](/BifrostQL/guides/authorization/#rules-the-admin-cannot-bypass).
- **The `microsoft365` claim mapper reads the tenant from a bearer token.** `JwtSettings:Bearer` validates tokens with ASP.NET's default inbound claim mapping, which renames an Entra token's `tid` claim to `http://schemas.microsoft.com/identity/claims/tenantid`. The mapper looked only for `tid`, so a token mapped by `Bearer:Mapper: microsoft365` (or `JwtSettings:Mapper` on a host whose OIDC login maps claims the same way) projected no `tenant_id`, and a tenant-filtered table refused every bearer caller. The mapper now reads its tenant claim type under both names.
- **The OIDC claim mapper runs on BifrostQL's own OIDC login, and an unverified email stays out of the identity.** The mapper is picked by the id_token's `iss` claim, but ASP.NET's OpenIdConnect handler deletes `iss` by default, so on the login `AddBifrostQL` registers from `JwtSettings` neither `JwtSettings:Mapper` nor `AddBifrostOidcClaimMappers` ran: the principal was read through the local claim shape (provider `unknown`, no tenant or group mapping). That handler now keeps `iss`. A host that registers its own `AddOpenIdConnect` handler must call `options.ClaimActions.Remove("iss")` for a mapper to run on it. Once the mapper ran, the login gate re-issued the cookie without the raw `email_verified` claim, so an address the provider marked unverified reached the `user-context-function`. A mapped identity now has no email when the provider sends `email_verified` other than `true`, so the address is absent from the user context, `GET /auth/session` and grant resolvers too.
- **A `user-context-function` can no longer replace the claim a deployment configured as its `user-audit-key`.** The function's result was refused only for the default identity keys (`user_id`, `id`, `sub` and the rest). A model with `user-audit-key: oid` stamps every created-by/updated-by column and history actor from the caller's `oid` claim, and a function returning an `oid` column silently replaced it, so the database decided who authored every write. A function column named after the model's `user-audit-key` now refuses the caller, before the function's transaction commits, whenever the caller's identity already carries a value under that key. When the identity carries none, the function may still supply it (the documented `person_id` pattern). The user id key is not configurable (`user_id` is always reserved). See [Loading the user context from a SQL function](/BifrostQL/guides/authentication/#loading-the-user-context-from-a-sql-function-user-context-function).
- **`BifrostTable` shows the child rows `childQuery` reads.** An expanded row fetched its children and then rendered only `renderExpandedRow(row)`, which never saw them, so the read was wasted. `renderExpandedRow` now receives them as a second argument, `(row, { data, loading, error })`, and without a renderer a `childQuery` table lists the child rows in a nested table of `childQuery.fields`. Renderers that take one argument keep working.
- **Expanded rows' child rows refresh.** `useBifrostTable` cached each expanded row's children for the life of the table, so a refetch, a filter change or a write never reached them. Child reads are now query-cache entries under the usual bifrost keys: a write that invalidates the child table (`invalidateQueries: ['orders']`) re-reads them, and so does every refetch of the parent rows. Re-expanding a row whose read failed tries it again. `clearChildCache` still forgets a row's read.
- **A table's selection is cleared when its filters or search change.** `useBifrostTable` kept checked rows after a column filter, the controlled `filter` or the search term changed, so `renderToolbar`'s `selectedRows` could hand a bulk action rows the user could no longer see. The selection now clears whenever the set of rows the query matches changes; paging and sorting still keep it, and `selection.clearSelection()` is unchanged.
- **Table exports neutralise spreadsheet formulas.** A CSV, Excel (TSV) or clipboard export wrote cell text such as `=HYPERLINK(...)` or `@SUM(...)` as is, so opening the file in a spreadsheet ran it (CSV injection). A cell that starts with `=`, `+`, `-`, `@`, a tab or a carriage return now gets a leading `'`, per the OWASP guidance, headers included. Plain numbers such as `-5` are left alone.
- **MCP `bifrost_search` and LDAP substring filters ignore case on PostgreSQL.** Both promise a case-insensitive match but pushed a case-sensitive `LIKE` to the database, so on PostgreSQL `bifrost_search` for "acme" missed "Acme Corp", and an LDAP `(cn=*smith*)` hid "Smith" before the case-insensitive evaluator saw it. Both now push `_icontains` / `_istarts_with` / `_iends_with`. OData `contains()` stays case-sensitive, as the OData spec defines it, and pgwire `LIKE` keeps PostgreSQL's case-sensitive meaning (`ILIKE` is still refused as unsupported).
- **Undoing an insert deletes a row that has NULL columns.** The inverse delete matched the row on every captured column, and `col = NULL` matches nothing, so any imported row with a NULL column was reported in `conflictRows` and kept. It now matches the primary key and the captured concurrency token only, the drift check `deferrable` already requires. A direct SQL write that leaves the token unchanged is no longer seen as drift by an insert's undo; see [Reversal rules and concurrency](/BifrostQL/guides/deferred-effects/#reversal-rules-and-concurrency). Undoing an update already matched by key and token, and undoing a delete re-inserts the captured row; both write NULLs back, now pinned with NULL columns on SQLite and PostgreSQL.
- **A deferred undo goes on past a row the database refuses, and reports why.** An undo replays one inverse per row, each in its own transaction, and only `CONFLICT` counted as a conflict. Any other refusal (a client that now has projects, a `CHECK`, a trigger's listed refusal, a policy denial) threw midway, after earlier rows had committed, and the change set stayed `undoing`: every resume stopped on the same row again. A row refused with `CONFLICT`, `FOREIGN_KEY_VIOLATION`, `CHECK_VIOLATION`, `EXCLUSION_VIOLATION`, `VALIDATION_FAILED`, `ACCESS_DENIED` or `INVALID_VALUE` now counts in `conflictRows`, the undo goes on to the next row, and the set ends `partial`. A fault that is not about the row (`CONNECTION_FAILED`, `STATEMENT_TIMEOUT`, `DATABASE_ERROR`, any other error) still stops the undo and leaves the set `undoing`, to resume once the claim's 5-minute lease lapses; rows already undone are skipped. `DeferredUndoResult` (GraphQL `undo` and `rejectDeferredChangeSet`) gains `conflicts: [DeferredUndoConflict!]!`, one `{ table key reason }` per row left in place, with `reason` the refusal's code. See [Conflicts and refusals](/BifrostQL/guides/deferred-effects/#conflicts-and-refusals).
- **Undoing an insert no longer cascades away rows written since.** An undone insert is a delete, and the database cascaded it through `ON DELETE CASCADE` (or `SET NULL`) children added after the write: undoing a project import deleted the time entries tracked against it, and the concurrency token could not see it because the project itself never changed. The undo of an insert is now refused while any row of a table with a foreign key to it still references it, reported as a `FOREIGN_KEY_VIOLATION` conflict. Rows the same change set inserted do not block it, since they are undone first. Only foreign keys in the model count, not name-based relationships. See [Conflicts and refusals](/BifrostQL/guides/deferred-effects/#conflicts-and-refusals).
- **An update that sends only some columns of a composite foreign key is checked, not refused.** The tenant foreign-key check refused an update such as `time_entries(update: { id: 10, task_id: 2 })` on a `(project_id, task_id) → project_tasks` link, because the reference it writes mixes a sent value with a stored one. It now reads the row's stored link columns in the write's transaction under the update lock, fills in the missing ones and checks the merged reference against the caller's tenant. A stored `NULL` member references nothing and passes. A target row that is missing or belongs to another tenant is not read for the check, so the update answers as it does for any missing row. An update with no full primary key (`updateWhere`) must still send every column of the link.
- **A self-referencing foreign key on SQL Server answers `FOREIGN_KEY_VIOLATION`, not `DATABASE_ERROR`.** SQL Server words error 547 for a key that points at its own table (a `manager_id` referencing the same table's `id`) as `FOREIGN KEY SAME TABLE constraint` on an insert or update that names a missing row, which the classifier did not recognize. Such a write now answers `FOREIGN_KEY_VIOLATION` with the constraint's name, so `constraint-messages` can word it and a deferred undo counts it as a refused row. The delete side (`SAME TABLE REFERENCE constraint`) was already recognized.
- **Blank text no longer slips past `enum-values`.** A write of `""` or a whitespace-only string to a column with `enum-values` was stored: the rule that a blank value skips the declared rules (right for `pattern` and the lengths, as an empty HTML input) skipped the list too, though the column keeps the blank text and it is not a listed value. It is now refused with `<field> must be one of: a, b.`, on the server and in `@bifrostql/react`'s pre-send check. `null` on a nullable column still passes; blank text still skips length, range, pattern and input type.
- **A trigger refusal in a set-based `_batch` names its action.** A batch at or above `bulk-batch-threshold` (default 50) runs as set-based statements, which cannot say which row failed; a constraint refusal there is rerun on the per-row path so `extensions.actionIndex` names the action, but a trigger's refusal listed in `db-error-passthrough` was not, so it answered `VALIDATION_FAILED` with no `actionIndex`. It is now rerun the same way. Nothing is written before the rerun: the set-based statements' own transaction rolled back.
- **Empty binary-WS chunks count against the per-connection reassembly cap.** The 128 MiB cap across one `/bifrost-ws` connection counted chunk payload bytes only. A chunk the server holds while its transfer is incomplete costs memory even when it is empty, so a client could open transfers of empty chunks and grow the server's held state without ever reaching the cap. Each held chunk now also counts 64 bytes of bookkeeping (`ChunkReceiver.FragmentOverheadBytes`), released when the transfer assembles or is dropped; the reassembled payload stays charged until the request ends, as before.
- **pgwire session byte caps count what a session holds.** `MaxSessionStatementBytes` counted a named statement's SQL text only, and `MaxSessionPortalBytes` bound parameters and pinned SQL. A statement's parse tree (kept for reuse), its parameter type list, and the catalog rows a portal keeps for a `pg_catalog` / `information_schema` query were not counted, so one session could hold far more than either cap: a 3000-item `IN` list or 20000 parameter type OIDs cost a few bytes each. Both caps now count a conservative estimate of the text, parse tree, type OIDs and catalog rows. A Parse, Bind, Describe or Execute that would pass a cap is refused with SQLSTATE `53400`, so a session close to a cap may be refused sooner than before. The translated plan behind an open portal is still not counted.
- **A pgwire catalog query with a `$1` placeholder answers Describe and Execute alike.** The catalog responder (for `pg_catalog` / `information_schema` queries) takes no bound values. Describe consulted it anyway and described a catalog result, while Execute with a bound value skipped it and failed. A Bind with no value was served from the catalog and silently matched nothing. A catalog statement with placeholders now never goes to the catalog responder, so Describe, Execute and an unbound Execute all give the same error.
- **S3 `max-keys=0` returns an empty, untruncated page.** On a non-empty bucket the listing answered `IsTruncated=true` with a `NextContinuationToken` at the position the request started from, so a client that follows the token asked for the same empty page forever. It now answers as AWS does: no keys, `KeyCount` 0, `IsTruncated=false`, no token.
- **The chat request-body cap accepts a legal max-length message from any JSON encoder.** `MaxMessageLength` counts UTF-16 characters, and an encoder may write each one as a six-byte `\uXXXX` escape (System.Text.Json's default encoder does this for all non-ASCII text). The body cap was 4 bytes per character + 1 KiB, so a legal message in, say, Chinese from a .NET client was refused with 413. The cap is now 6 × `MaxMessageLength` + 1 KiB, the worst legal encoding.
- **RESP MGET and EXISTS agree with GET.** A multi-key read fetched every key's row in one query, then matched rows back to keys by comparing invariant strings. Where the database equates values those strings do not (a case-insensitive collation such as SQL Server's default or SQLite `COLLATE NOCASE`, a `uniqueidentifier` key in upper case, a datetime key in another format), GET found the row and MGET answered nil, and EXISTS undercounted. A key the batch could not match while the batch returned rows is now read on its own through GET's path, so the database decides. Integer and decimal keys match exactly and are unaffected.
- **LDAP filters on text attributes ignore case on every database.** The exact evaluator compares text with caseIgnoreMatch, and it is documented as the authority. The SQL pushdown sent text equality and ordering as plain `=` / `>=` / `<=`, which SQLite and PostgreSQL compare case-sensitively, so `(uid=ALICE)` found no `alice` and `(cn>=bob)` missed `Bob`. Text equality and `~=` now push a case-insensitive prefix match (the evaluator keeps only exact matches), and negated text equality and text ordering are evaluated without pushdown. `(objectClass~=…)` matched nothing; it is now equality, as the evaluator already treated it. Text equality no longer uses a plain index on the column.
- **MCP `bifrost_query` cursors name the table schema-qualified.** A cursor carried the bare table name, so with `sales.orders` and `hr.orders` both present, a query on `hr.orders` handed back a cursor naming the ambiguous `orders`, and following it failed as an invalid cursor. The cursor now carries the qualified name, and a `table` argument passed with it is compared by identity, so any accepted spelling of the same table continues. Cursors issued before this change for a table in a non-default schema are refused once; start the query again.
- **MCP `detail=full` and `bifrost_row_context` return the columns the caller may read.** Both selected every column of the table, so a caller allowed to read a table but denied one column got `access_denied` for the whole call. They now select the caller's readable columns; a denied column is never returned. `bifrost_row_context` also leaves out a parent or child table the caller cannot read, rather than failing or naming it.
- **A generated gRPC client can address a row whose key is `0` or `""`.** `Get`, `Update` and `Delete` key fields were declared without `optional`. Under proto3 implicit presence a generated client never writes a field's default value, so a key of `0` or `""` never reached the server, which answered `INVALID_ARGUMENT` (`Required primary-key field is missing.`). Key fields are now declared `optional` (explicit presence). The wire encoding is unchanged and existing clients keep working, but regenerated code changes shape (for example `has_id()` / `HasId` accessors), so regenerate clients from the new `.proto` or reflection.
- **RESP keys on datetime columns round-trip through SCAN, and SCAN pages them once each.** SCAN wrote each key part with the invariant `ToString()`. On SQL Server a `datetime2` key became `events:01/02/2024 03:04:05`: the `:` split it into extra segments, so `GET` refused the key SCAN had just emitted. The cursor also dropped the fraction of a second, so `SCAN … COUNT 1` over keys `.1`, `.2` and `.3` within one second resumed at the whole second and returned the first key forever. On PostgreSQL the key came out as ISO text (`2024-01-02T03:04:05.1`), with the same `:` problem. Datetime key parts now have a canonical form with no `:` and full precision (`events:20240102T030405.1`; `datetimeoffset` / `timestamptz` as the UTC instant with `Z`). SCAN emits it in keys and cursors, and `GET`, `MGET`, `EXISTS`, `HGET` and `HGETALL` read it back as the typed value. A datetime segment in any other spelling still reaches the database as text. Uuid and decimal keys already round-tripped, and are now covered by the same tests on SQL Server and PostgreSQL. `MGET` and `EXISTS` read a uuid or datetime key that misses the batch one by one, like `GET`.
- **pgwire `MaxSessionPortalBytes` counts the translated plan an open portal keeps.** Once a portal was described or executed, it kept its translated query (the query tree with every `IN (…)` value, the result columns and a copy of the user context) until `Sync` or `Close('P')`, and no budget saw it. Bind charged the statement the portal pinned, so an `IN` list with thousands of values was held twice and counted once. The plan is now charged when it is built. A `Describe` or `Execute` whose plan would cross the budget answers `53400` before any row is sent, and closing the portal refunds it.
- **RESP keys on a SQLite `DATETIME` primary key name one row each.** SQLite keeps a datetime as the text the writer chose. The canonical key form parsed that text and re-rendered it, so rows spelled differently but naming the same moment (`2024-01-02 03:04:05` from Microsoft.Data.Sqlite and `2024-01-02T03:04:05` from an ISO writer) got the same key. SCAN emitted it twice, and GET bound a typed value that matched only Microsoft.Data.Sqlite's spelling. A datetime the database returns as text now keeps its own spelling in the key, in ISO 8601 basic form: `-` and `:` removed, a space written as `_` (`logs:20240102_030405.1`, `logs:20240102T030405.100Z`). Every read command binds the extended text that segment stands for (`2024-01-02 03:04:05.1`). SQLite compares it with the stored text, and SQL Server, PostgreSQL and MySQL convert it at the column's precision. SCAN pages each row once, and every key it emits reads that row back with GET, HGET, MGET and EXISTS.

### Packages

- **npm `@bifrostql/types` and `@bifrostql/react` 0.4.2** (published 2026-12-01, signed with provenance): the client fixes and dependency updates on `main` since 0.4.1. `@bifrostql/react` 0.4.2 depends on `@bifrostql/types` 0.4.2. npm packages now publish through npm trusted publishing instead of a stored token.

## 0.4.33 — 2026-11-30 (set-based operation deltas and batch fixes)

Tag `v0.4.33` · NuGet `0.4.867` · npm `@bifrostql/react` and `@bifrostql/types` unchanged at `0.4.1` · npm `@standardbeagle/edit-db` `0.4.867` (published 2026-12-01, after the npm publish moved to trusted publishing)

### Breaking

- **A `_batch` action must name exactly one verb.** An action with none of `insert`, `update`, `delete` or `upsert` (`{}`), or with two of them, now refuses the whole batch before anything runs, with code `INVALID_BATCH_ACTION` and `Batch action <i> must contain exactly one of insert, update, delete or upsert, but contains <n>.` It used to be skipped silently, so the rest of the batch ran and the total was the only sign. Send one verb per action.

### Fixed

- **A batch that deleted, re-inserted and then updated one key lost the row.** Under the default `batch-duplicate-policy: last-wins`, `[delete k, insert k, update k]` collapsed the update into the delete and ran it after the insert, so the new row was deleted. An insert that names the full key now ends that key's collapse chain, and the three actions run in order. `reject` still refuses the batch.

### Added

- **`DeltaAsync` writes large deltas set-based, inside the operation.** On SQL Server, PostgreSQL and MySQL, a `BifrostOperationContext.DeltaAsync` of at least `bulk-batch-threshold` rows (default 50) on a table the fast-path rules allow is staged into a temp table and written as one statement per run of same-verb rows, on the operation's own transaction, where updates and deletes used to be one statement per row. A later throw in the operation still rolls everything back. A staging failure rolls back to a savepoint and writes the delta per row instead. The bulk executors gained `IBulkBatchExecutor.TryExecuteInTransactionAsync` for this; a third-party executor that does not implement it keeps the per-row path. GraphQL batches with an `_operationId` still run per row. See [Inside a server operation](/BifrostQL/reference/bulk-batch-performance/#inside-a-server-operation).
- **`MutationBatchIntent.ModuleArguments`.** A batch intent can now pass module arguments (for example `SoftDeleteModuleApi.HardDeleteKey`) that apply to every delete in the batch, as `_hardDelete` does on GraphQL `_batch`. Before, a batch intent's delete on a soft-delete table was always soft.

### Docs

- Batch mutations: the one-verb rule, the size cap's count, which actions write nothing without an error, `_hardDelete` on `_batch`, the duplicate-key refusal messages, what the batch intent does not support, and the set-based path inside operations. An invalid `batch-duplicate-policy` fails model load (the reference said it failed the batch).

## 0.4.32 — 2026-11-29 (.NET 11 and doc-verified fixes)

Tag `v0.4.32` · NuGet `0.4.858` · npm `@bifrostql/react` and `@bifrostql/types` unchanged at `0.4.1` · npm `@standardbeagle/edit-db` not published (expired token); its changes ship in `0.4.867`

### Added

- **.NET 11 is a target.** Every BifrostQL package now ships a `net11.0` build alongside `net9.0` and `net10.0`. Building BifrostQL from source needs the .NET 11 SDK, which `global.json` now pins. .NET 11 changed how a `double` converts to `decimal`, so on that runtime a `Decimal` field read from a floating-point cell (a SQLite REAL, or a SUM over one) came out as `19.989999999999998436805981328` instead of `19.99`. Every such conversion now rounds to 15 significant digits on every target, as it did before .NET 11.

### Added — consumer reference and skills

- **Generated reference pages, checked in CI.** Four site pages are regenerated from the code, and a `Category=ReferenceDocs` test fails when one drifts: [GraphQL API Contract](/BifrostQL/reference/graphql-api/) (per-table fields, filter operators, generated names, limits, every `extensions.code`), [Sample Generated Schema](/BifrostQL/reference/graphql-sample-schema/) (full SDL of a two-table database), [Metadata Key Reference](/BifrostQL/reference/metadata-keys/) (every key model load accepts, with its scopes) and [Host Options Reference](/BifrostQL/reference/host-options/) (every registration method and options class, with the defaults a new instance carries).
- **Claude Code plugin for consumers.** `/plugin marketplace add standardbeagle/BifrostQL`, then `/plugin install bifrostql@bifrostql`, adds the `bifrostql-client-contract`, `bifrostql-host-setup` and `bifrostql-verify-feature` skills. They cite the site pages, and a test checks every link.
- **XML documentation ships in the `BifrostQL.Abstractions`, `BifrostQL.Core`, `BifrostQL.Server` and `BifrostQL.Mcp` packages,** so IntelliSense shows the summaries the reference pages carry.
- **`BifrostExecutionError.DatabaseErrorCode`** (`"DATABASE_ERROR"`) is a public constant, like the other error codes.

### Docs

- Updated `guides/authentication.md`, `guides/compliance-controls.md`, `guides/desktop-app.md`, `guides/deferred-effects.md`, `guides/change-history.md`, `guides/profiles.md`, `guides/prometheus.md`, `guides/modules.md`, `guides/org-model.md`, `guides/authorization.md`, `case-studies/multi-tenant-saas.md`, `case-studies/two-tier-admin.md` and `case-studies/wpf-lob-admin.md` for the changes above, and regenerated `reference/host-options.md`.
- The `dotnet run` commands for `src/BifrostQL.Host` and `samples/HostedSpa` now pass `--framework net10.0`, which a multi-target project needs. The chat example's run command now passes `--no-launch-profile` so `ASPNETCORE_ENVIRONMENT=ChatDemo` takes effect, and the chat and MCP examples pass the SQLite database by absolute path so the host opens the database the commands created.
- The metadata-keys reference now states blank-value and precedence rules for `approval`, `policy-row-scope-exempt`, `history-table` with a plugin writer, `max-query-rows`, `hold-events`, `retain`, `ttl`, `batch-duplicate-policy` and `schema-excluded`, and lists the accepted `min-length` / `max-length` spellings.
- The WordPress guide and app-schema detection page no longer document the Action Scheduler `visibility: hidden` workaround or the warning against hiding signature tables; the retention, deferred-effects, Prometheus, `_dbSchema`, configuration and MCP declarative-tool pages describe the new load-time checks.
- The `reference/configuration` page's seven code blocks without a language now declare `text`, and the document-shape block on `reference/mcp-declarative-tools` is `jsonc` because it carries a comment.
- The pgwire BI smoke-test guide warns, above the sample, that it listens on every interface (`IPAddress.Any`) with passwords printed on the page, and says to return `BindAddress` to loopback after the test.
- The `reference/mcp-declarative-tools` and `guides/mcp-tool-authoring` pages describe aggregate includes as returned in `data` (they said the values were not populated), and `binary-transport` drops the `--endpoint` codegen flag.
- Corrected the chart, dashboard, ER diagram, pivot, report, form builder and `useBifrostTable` guides to describe the behaviour above.
- **Every site page was reviewed against the source and 95 were revised.** Each page was scored on accuracy, completeness, examples, API depth, SEO and AI-writing tells, then rewritten with only claims checked in `src/`: wrong defaults, error codes, option names and broken examples were corrected, titles and descriptions rewritten, and code fences tagged with a highlighted language. The RESP host-options summaries name every write command (`SET`/`MSET`/`HSET`/`DEL`) and say the auth-attempt limit is counted per peer IP, so reconnecting does not reset it.
- **The `join` metadata key is documented as having no effect.** Model load accepts it, but no relationship is built from it; the Metadata Key Reference, GraphQL API Contract and chat docs said otherwise, and the `chat-conversation-fk` validation error advised declaring one. Declare a foreign key, rely on name matching, or use `many-to-many` / `polymorphic-*`.
- **Encrypted columns need a text column type.** The field-encryption guide said ciphertext round-trips through `VARBINARY`, `BYTEA` and `BLOB`; the GraphQL write path stores the envelope as base64 text.
- **A [Request Profiles](/BifrostQL/guides/profiles/) guide** covers selecting a profile, the `BifrostQL:Profiles` settings, which modules a profile can switch, metadata overlays and the profile error messages. The Configuration Reference adds `MaxQueryDepth`, `MaxQueryComplexity` and `Profiles`, and says how the provider is detected when `Provider` is unset.
- **`storage` and `file` examples with more than one setting are wrapped in backticks.** Unquoted, the `;` between settings ended the metadata property, so the File Storage guide's own examples failed model load with `provider` or `maxSize` reported as unknown keys. The Configuration Reference's claim that a value cannot contain `;` is corrected.
- **The Queries guide said an omitted `limit` used a configured page size;** it is a fixed 100 rows, capped by `max-query-rows`. **The Mutations guide said `<table>_batch` returns the number of operations;** it returns the total rows affected.

- **The Configuration Reference named keys at scopes model load refuses.** `auto-join` and `default-limit` are model-only. The `update` column row named a key that does not exist and is removed. Keys model load accepts but nothing reads (`auto-join`, `foreign-joins`, `default-limit`, `de-pluralize`, `delete-type`, `readonly`, `audit-table`, `file-storage`, `max-size`, `accept`, `content-type-column`, `file-name-column`) are now marked as having no effect, and the `file` value's settings are documented.

### Security

- **Local storage refuses `..` in a stored file key when minting a file URL.** `LocalStorageProvider.GetPresignedUrlAsync` returned a `local://` reference for a row-persisted key containing a `..` segment, which could cancel the bucket's path prefix and name another tenant's file. It now refuses such a key with `INVALID_STORAGE_KEY`, like the provider's upload, download, delete and folder paths.
- **`<table>History` applies the tracked table's read action.** A caller whose `policy-actions` on the tracked table excludes `read` was served its trail (before/after images) because only the history target table's policy was checked. The trail is now refused with `ACCESS_DENIED` and "Access denied by authorization policy.". Column-only policies (`read-requires`, `policy-read-deny`) with no `policy-actions` now deny the trail as they already deny the table; add `policy-actions: read` to keep serving it.
- **`change_set_deltas` is no longer readable through the API.** The deferred-effects delta store held every change set's captured rows with no tenant or policy scope, so any caller could read other tenants' pending deltas via GraphQL or an adapter. Every API read of the store is now refused with `ACCESS_DENIED` when the model has a deferrable table; `change_sets` stays readable and the engine's own reads are unaffected.
- **Rate-limited MFA attempts are audited.** A 429 from any `/auth/mfa/*` endpoint now records an `mfa-failed` audit event with reason `rate-limited`, the subject (when known) and the source IP. Previously these refusals left no audit record (PCI DSS 10.2.1.4 gap).
- **`/auth/mfa/enroll` is rate-limited.** Each enrollment start writes a fresh pending secret and is now counted by `MaxMfaAttemptsPerSource` and `MaxMfaAttemptsPerAccount`, like the code-checking endpoints. An enrollment start now spends one attempt from the same per-account window.
- **Desktop UI: `POST /api/databases` and `GET /api/databases/peer-users` refuse non-loopback callers.** Under `bifrostui --expose` a LAN peer could make the server probe database servers with caller-supplied connection details and learn the OS user name. Both routes now answer 403 to any caller that is not on loopback, as `/api/sqlite/*` already did.
- **Expression computed columns are guarded by every column their tree reads.** The read guard and the column mask looked only at a computed column's declared `Dependencies`, so an expression over a refused or masked column that was not declared there evaluated over the denied value. The inputs are now the declared dependencies plus every column in the expression tree.
- **`auto-filter` scopes writes.** `auto-filter` filtered reads only, so a caller could update, delete or insert rows outside its claims by primary key; in the org-model that made `tenants` writable across membership. The new `AutoFilterMutationTransformer` (auto-registered, priority 1, lifted by `auto-filter-bypass-role`) adds the read predicate to `UPDATE`/`DELETE`, requires each mapped column of an `INSERT` to be inside the claim (a scalar claim fills an omitted column; an array claim must be matched by a supplied value), and refuses an `UPDATE` that sets a mapped column outside it, with `ACCESS_DENIED` and "The write is outside the caller's auto-filter scope.". Creating a `tenants` row through generated CRUD in the org-model is now refused for non-bypass callers.
- `_dbSchema` no longer lists a polymorphic link whose discriminator column the caller may not read; the link named that column as `polymorphicTypeColumn`.
- An `approval:` key with an empty value now fails model load. It used to load as no approval gate, applying the table's writes ungated.
- Approving or rejecting another tenant's pending change whose requester column is null now answers the same not-found error as a missing id. Before, it answered "missing its requester identity", which confirmed that the row exists.
- `/_app-metadata` always serves `workflows: []`. Workflow definitions name tables and step logic the caller may not read, and nothing filters them per caller.
- **A misspelled key in a `BifrostQL:Profiles` entry stops startup.** The binder read only `modules` and `requireRole` and ignored everything else, so `requireRol: admin` left the profile selectable by anyone. Profiles accept `modules`, `requireRole`, `label` and `metadata`, and any other key throws at `BindProfiles`.
- **A typo in a `storage` or `file` value fails model load.** The values were parsed only on the first upload, and the `file` parser ignored unknown settings, so `maxsise` silently kept the larger bucket cap.
- **`IPolicyGateAccessor.GetAsync(userContext, ct)` builds the gate from a context the endpoint already projected,** so the pre-flight gate and the write answer for one identity and the grant resolver runs once per request.
- **`IPolicyGateAccessor.GetAsync(userContext, ct)` answers for the identity the context holds at each call.** The build was keyed on the dictionary reference, so an endpoint that stripped a role or permission from its context and asked again got the gate built from the earlier, more privileged contents. The identity (user id, roles, permissions) is now read when you call, and a changed identity gets a new gate.
- **SQL Server pivot values are always bound parameters.** The native T-SQL `PIVOT` path, which wrote each label into its `IN` list as an escaped identifier, is removed; SQL Server runs the same parameterized `CASE WHEN` cross-tab as every other dialect, so a pivot value never appears in SQL text.
- **Saved-object owner partitions and plan-confirmation identities are keyed by the model's `tenant-context-key`,** not a fixed `tenant_id`. With `tenant-context-key: org_id`, two organisations whose identity providers issue the same subject shared one saved-object partition and could confirm each other's chat plans.
- **Plan confirmations compose the caller's tenant and user injectively.** A tenant or user value containing `|` could produce the same identity key as a different caller.
- **A multi-valued tenant claim is refused** with 401 on `/_saved-objects` and 403 on the chat confirmation route, instead of an unhandled 500.
- **RESP checks a frame's shape and size before authentication.** An unauthenticated peer could make the server decode and buffer up to `MaxFrameLength` (1 MiB) per connection, nested aggregates included. Until AUTH succeeds a frame must be a flat array of at most seven bulk strings within the new `RespWireOptions.MaxPreAuthFrameLength` (default 4 KiB); anything else gets `ERR Protocol error: unauthenticated command frame refused.` and the connection closes. Authenticated sessions, and doors with `RequireAuthentication` off, keep the regular caps.

### Breaking

- **.NET 8 is no longer a target.** .NET 8 reached end of life on November 10, 2026. Every BifrostQL package (`BifrostQL.Abstractions`, `BifrostQL.Core`, `BifrostQL.Server`, `BifrostQL.Mcp`, `BifrostQL.Aws`, the four dialect packages) now targets `net9.0` and `net10.0` only. A host still on .NET 8 stays on the previous package version; move it to .NET 10 (LTS) to take this one.
- **Protocol adapters run under the default profile.** Intents from pgwire, RESP, LDAP, gRPC, OData, S3 and MCP stamp no profile and used to run every named application-band module (priority 200 and up). `IQueryIntentExecutor` and `IMutationIntentExecutor` now apply the system default profile to an unstamped intent, as GraphQL does for a request that names no profile: security and data-integrity modules run, named application modules are off. `IQueryTransformerService.ForProfile` is new (default interface method returning the service itself).
- **The Prometheus scrape service identity runs `IGrantResolver`.** The scrape projected its service identity without a service provider, so a registered grant resolver never ran for it. Each row-scoped metric's projection now runs the resolver in its own DI scope on every scrape, and its grants join the identity's permissions as on every other front door. `PrometheusScrapeScopeResolver` takes an optional `IServiceProvider`.
- **`raw-sql` now fails model load on a value that is not a switch token.** A typo such as `raw-sql: enabeld` used to load with `_rawQuery` silently off. On tokens (`enabled`, `true`, `on`, ...) and off tokens (`disabled`, `false`, `off`, ...) behave as before. Breaking for a config that carries any other value.
- **`schema-excluded` now takes effect.** Every table in a schema listed in `:root { schema-excluded: ... }` leaves the API, as if it carried `visibility: hidden`. The key used to be accepted and ignored, so a model that set it publishes fewer tables after upgrading.
- **Tables the WordPress and Drupal detectors mark hidden now leave the GraphQL schema.** The four WordPress Action Scheduler tables and Drupal's cache, semaphore, queue, sessions and watchdog tables used to stay published because detection ran after the visible/hidden split. To keep one published, set your own `visibility` on it (for example `visibility: visible`); a key you set always wins over a detector's. Breaking for clients that query those tables.
- **`metric-count: <column>` now fails model load.** It used to load, then fail every Prometheus scrape because a per-column count is not supported. Use `metric-count: enabled` (`COUNT(*)`).
- **`hold-events: until-approved` now requires `approver-role`.** Without one, every approve and reject was refused, so held events could never be released. Model load now fails instead.
- **`hold-events` now requires the outbox's `change_set_id` and `state` columns at model load.** A table holding its events used to load against an outbox without them and fail every held write.
- **`retain` now requires `soft-delete-hard-role` at model load.** The purge is a hard delete, which a table with no hard-delete role refuses, so such a table loaded and never purged anything.
- **`retain` and `ttl` on a table with no primary key now fail model load.** The purge deletes rows by key, so the table used to load and then fail every sweep.
- **A retention anchor of type `timestamp` now fails model load on SQL Server.** There it is `rowversion`, a binary row counter, so the purge never matched a row. MySQL and SQLite `timestamp` columns are unaffected.
- **`batch-duplicate-policy` is now checked at model load.** A value other than `last-wins` or `reject` used to load and then fail the first batch with a repeated key.
- **A declarative MCP tool parameter with an unknown `type` now fails the document load.** Types other than `id`, `string`, `int`, `integer`, `number`, `bool`, `boolean` and `enum` used to load, skip the call-time type check and be advertised as strings.
- **Removed `BifrostQL.Core.QueryModel.VisualQuery.FkAutoJoin` and `BifrostQL.Core.Logging.BifrostLoggerExtensions`.** Nothing in BifrostQL called either: the desktop designer computes FK auto-joins client-side, and none of the 13 `[LoggerMessage]` methods (event IDs 1000-4001) was ever logged. Both were public, and nothing public replaces them; host code that called them should log through its own `ILogger` or an `IQueryObserver`.
- A declarative workflow's `audit` step writes as the engine, keeping the caller's tenant and identity claims. Its `audit_log` insert no longer needs the caller to hold `create`.
- **`search-language` is checked at model load.** A value that is not an unquoted identifier, optionally schema-qualified (`english`, `pg_catalog.simple`), now fails model load with a `ModelConfigValidationException`. Before, such a value failed each PostgreSQL `_search` query. Whether the named configuration exists is still not checked.
- **`bifrostql-codegen` no longer accepts `--endpoint` or `--header`.** `--endpoint` queried a `{ _proto }` field the server has never exposed, so it failed on every run after connecting. Both flags now exit 2 with a message naming the replacement: generate the `.proto` with `ProtoSchemaGenerator.GenerateProto(model)` and pass `--proto-file`.
- **`@standardbeagle/edit-db`:** `react` and `react-dom` are now peer dependencies instead of dependencies, so your app supplies the single React copy.
- **Model load now parses every `storage` and `file` value.** A config that loaded before can be refused if it carries an unknown `storage` setting (which used to fail only on upload) or an unknown `file` setting (which used to be ignored). A bare marker such as `file: json` still loads.
- **`generic-table` must be an on/off switch.** A value such as `maybe` used to load and leave `_table` off; it now fails model load.
- **Binary WebSocket messages no longer see the upgrade request's session or host features.** Each message's `HttpContext` carries the endpoint, a copy of the route values, the TLS handshake, headers, principal and a shallow copy of `Items`, all taken when the connection opens; `ISession` and features a host middleware installed are not copied. The objects stored in `Items` are shared, not cloned.
- **Host `AsyncLocal` state does not reach binary WebSocket messages.** Request tasks start without the connection's execution context, so OpenTelemetry Baggage, tenant or impersonation `AsyncLocal`s and logging scopes set by host middleware are absent; the current `Activity` and cultures are carried over. Put per-connection state in `HttpContext.Items` at upgrade instead.
- **`ISqlDialect.BuildNativePivot` is removed and `PivotSqlGenerator.GenerateCaseWhenPivot` is renamed `GeneratePivot`;** `GenerateEmptyPivot` is no longer public. Dialect authors call `PivotSqlGenerator.GeneratePivot`.
- **Saved objects stored under a renamed `tenant-context-key` get new owner tokens,** so objects saved before this change no longer appear for those callers. Deployments on the default `tenant_id` key keep their tokens.
- **Every front door refuses to start when the GraphQL endpoint it serves is ambiguous or unknown.** Saved objects, blobs, app metadata, binary WebSocket, chat, S3, OData, feeds, Prometheus, pgwire, RESP, LDAP and MCP over HTTP throw `InvalidOperationException` at startup when their endpoint option is unset on a host with several endpoints, or names no registered endpoint; before, the mount started and every request failed. `UseBifrostFrontend` / `UseBifrostGraphQL` at a path that is not a registered endpoint is refused the same way on a multi-endpoint host (one endpoint still serves any frontend path). The stdio MCP adapter names its endpoint with the new `McpAuthOptions.Endpoint`, which `AddBifrostMcpHttp` refuses (it takes its `endpoint` argument). Saved objects take the new `BifrostSavedObjectsOptions.GraphQlEndpoint`; `UseBifrostBinary()` needs `graphqlPath` on a multi-endpoint host; Prometheus's `Endpoint` defaults to `/graphql`, so a host whose endpoint lives elsewhere must set it.
- **`IChatConnector.ExecuteAsync` takes a `string? endpoint` before `authContext`,** `ChatToolSet.CreateExecutor` takes `(endpoint, authContext)`, and the built-in connectors drop their `endpoint` constructor parameter. The endpoint comes from `BifrostChatOptions.GraphQlEndpoint`.
- **`BifrostBlobMiddleware` no longer takes an `ILogger` constructor argument;** its read and model-load failures log through `BifrostErrorSink`, so a host sees them with the logger it attaches there (`BifrostErrorSink.Attach`), not through `ILogger<BifrostBlobMiddleware>`.
- **RESP clients whose `AUTH` / `HELLO … AUTH` frame exceeds 4 KiB must raise `MaxPreAuthFrameLength`,** and a RESP listener refuses to start unless `MaxPreAuthFrameLength` is between 512 and `MaxFrameLength`.
- **`BifrostExecutionError.ConnectionFailed`, `SchemaError` and `QueryError` report their code in `extensions.code`.** They used to put `CONNECTION_FAILED`, `SCHEMA_ERROR` or `QUERY_ERROR` under `extensions.errorCode`, a key no other error used, and the wire conversion never read it, so a client saw `BIFROST_EXECUTION_ERROR` and the gRPC, S3 and blob mappers missed the code. The factories now set `ErrorCode` (new constants `ConnectionFailedCode`, `SchemaErrorCode`, `QueryErrorCode`) and no longer add an `errorCode` entry to `Extensions`; host code that read `Extensions["errorCode"]` reads `ErrorCode` instead.

### Fixed

- **Retention purge now starts when a reload adds `retain` or `ttl`.** If the first model the host loaded declared no retention, the purge loop stopped for good, so retention added later by a schema or metadata reload never ran until the host restarted. The loop now idles without touching the database and picks up the new policy on its next pass.
- **`AddBifrostLocalAuth` works beside `AddBifrostQL`'s OIDC login.** With `JwtSettings` and `DisableAuth: false`, both registrations added the `Cookies` scheme and the host failed with "Scheme already exists: Cookies", so local auth was usable only under `DisableAuth: true`. The scheme is now registered once in either call order; local auth configures its cookie options on the shared scheme.
- **Mutation transformer filters may use `IN`.** `MutationTransformResult.AdditionalFilter` accepted only equality and inequality; an `IN` (from `TableFilterFactory.In`) is now rendered, which the array-claim `auto-filter` write scope needs.
- **A `BifrostLoggingConfiguration` registered before `AddBifrostQL` is no longer discarded.** `AddBifrostQL` used to replace it with one built from `BifrostQL:Logging` plus defaults. It now starts from your registration, and only the keys present in `BifrostQL:Logging` override it. `AddBifrostLogging(o => ...)` called after `AddBifrostQL` still applies its callback.
- **Mutation observer and state-transition observer failures are logged.** An observer that threw was swallowed with no log entry, because `AddBifrostQL` built both collections without a logger. Each failure now logs at Error with the observer's type and the exception.
- **The CDC outbox dispatcher no longer logs a model-load failure as a drain failure on every pass.** On any host, CDC or not, a model that would not load (for example, no database provider registered) logged "CDC outbox dispatcher drain pass failed" at Error every 5 seconds. The dispatcher now logs "could not load the endpoint's model" once per run of failures and retries quietly until a load succeeds.
- **`BindStandardConfig` reports a missing `BifrostQL` section by name.** The check could never fire, so a config without the section failed later with an unrelated message. It now throws `ArgumentOutOfRangeException` "Config is missing BifrostQL entry".
- **A `plan` chat connector on a table whose primary-key column is hidden is refused when the model loads.** Such a model used to load, and then every chat request failed with a 500 when the connector built its tools. Unhide the key column or remove the plan opt-in.
- **`UseBifrostBinary` refuses a `chunkThreshold` or `ackWindow` of zero or less at startup.** Before, the mount accepted the value and every WebSocket connection then failed. Startup now throws `ArgumentOutOfRangeException` naming the parameter.
- **Server validation providers receive the write's cancellation token.** `IServerValidationProvider.ValidateAsync` was always called with `CancellationToken.None`, so a lookup kept running after the client aborted the request.
- **Hiding a WordPress or Drupal signature table no longer turns app-schema detection off.** Detection now reads hidden tables too, so `visibility: hidden` on `wp_options` keeps the synthetic foreign keys, labels and `_meta` on the other tables.
- **WordPress serialized-PHP columns now carry their detector metadata.** `meta_value` on the meta tables and `wp_options.option_value` get `type: php_serialized` and `format: php`, visible to admin callers in `_dbSchema`. The detector computed this metadata but nothing applied it.
- **`"modules": []` in a profile now means no named modules.** The configuration binder read an empty array as null, which turns every module on.
- **`display-format-preview` is now an accepted column key and reaches non-admin callers.** The edit-db client reads it for foreign-key previews, but model load refused it as unknown and `_dbSchema` stripped it for non-admin callers.
- **The `AggregateOperations` enum no longer offers `None`.** It is not an operation, and `_agg(operation: None)` returned nothing useful.
- **`dbJoinSchema.metadata` can now be selected.** It was declared non-null but never filled, so selecting it failed the whole `_dbSchema` query. It is always an empty list.
- **`_dbSchema.singleJoins` no longer lists a foreign key to a lookup-table enum.** The GraphQL type has no navigation field for it, because the column is the enum.
- **The CDC outbox dispatcher no longer stops for good when the first model has no `outbox-table`.** It checks again every poll interval, so an outbox added by a schema reload drains without a restart.
- **Outbox rows a `subscription-*` key routes away now count toward a full batch.** A backlog of excluded rows drains back to back instead of 100 rows every 5 seconds.
- **A deferred change set leaves `held` on expiry or approval even when the outbox has no `state` column.** Before, it stayed held forever, and approving it answered `false`.
- **Rejecting an approval with a blank reason answers a client-safe error (`A rejection reason is required.`)** instead of an internal `ArgumentException`. The change stays pending.
- **The background retention loop logs each pass's outcome**: `Retention purge pass finished: … tables swept, … rows purged, … tables skipped, … rows failed, … sweeps failed.` It logs at Information, or at Warning when rows or sweeps failed. Before, the outcome was discarded.
- **`WorkflowScheduler.TickAsync` honours `intervalSeconds`.** A workflow runs on its first tick and then only once its interval has passed since its last run. `runOnTick` workflows still run on every tick. Breaking for hosts that relied on an interval workflow running on every tick: set `runOnTick: true` to keep that.
- **A workflow step whose executor throws `ArgumentException` ends the run as `step_failed`** instead of throwing out of `IWorkflowRunner.RunAsync`. Only `OperationCanceledException` propagates.
- **`audit_log { policy-actions: read }` no longer blocks the engine's own audit rows.** The state-transition audit row and a workflow `audit` step pass an action the allow-list omits, while client inserts are still refused. Before, the shipped org-model recipe silently dropped every state-transition audit row.
- **`AppMetadataLoader` loads the overlay's `workflows` array**, so workflows in the app-metadata file reach the cached `AppMetadataModel`. A composite source merges workflows by name, and the higher-priority source wins. A custom `IAppMetadataSource` can implement `LoadWorkflowsAsync`, which defaults to none.
- **A `sync` notifies mutation observers with the root's real verb and affected-row count.** An updated root is an `Update`, and a root the diff left unchanged raises no event. Before, every sync was notified as an `Insert` with no row count, including a no-op one.
- **A `sync` deeper than its depth bound (3) is refused with `Sync tree exceeds the maximum depth of 3.`** before anything is written. Before, the deeper nodes were dropped and the sync answered success. Breaking for clients that sent deeper trees and relied on the truncation.
- **`grid.defaultFilters` survives per-caller overlay filtering.** `/_app-metadata` tested each default filter expression as if the whole string were a column name, so a free-form filter such as `status = active` was dropped for every caller. An entry is now kept when its first identifier is a column the caller can read and no word in it names a column the caller cannot read.
- **`_between` / `_nbetween` refuse more than two bounds.** A list of three or more values used to run as a range over the first two and silently ignore the rest. It now fails with the same `requires exactly two values (lower and upper bound); got N.` error a one-value list already returned.
- **`uploadedAt` and `expiresAt` on `_fileUpload` / `_fileDownload` can be selected.** The schema typed them `String` while the server held a date, so selecting either returned `null` and an `INVALID_OPERATION` error. They are now `DateTime` (UTC, ISO 8601), as are `uploadedAt` on `FileMetadata`. A client that generated types from the old schema sees the type change from `String` to `DateTime`.
- **File storage refusals tell the client why.** An upload over `maxsize`, an upload with no `contentType` or a disallowed one, and a stored file key that leaves the bucket used to answer only `Error trying to resolve field '_fileUpload'.` with code `INVALID_OPERATION`. They now return their message with a stable `extensions.code`: `FILE_TOO_LARGE`, `CONTENT_TYPE_REQUIRED`, `CONTENT_TYPE_NOT_ALLOWED` or `INVALID_STORAGE_KEY` (constants on `BifrostQL.Core.Storage.FileStorageErrors`). Code that calls `FileStorageService.UploadFileAsync` or a storage provider directly and catches `InvalidOperationException` for these cases must catch `BifrostExecutionError` instead. The S3 front door answers these the same as before.
- **PostgreSQL `_search` can use its GIN index.** With `search-language` set, the configuration was sent as a bound parameter (`@p0::regconfig`), which PostgreSQL never matches to an index built on `to_tsvector('english', ...)`, so every search scanned the whole table. The configuration is now written into the query as the constant `'english'::regconfig`, and an index whose configuration and columns match `search` is used.
- **The visual query builder now reports a truncated result.** The builder's SQL asked for exactly 1,000 rows, the same number the executor stops at, so the executor never saw a row past the cap and `truncated` was always false. With no row limit, or one above 1,000, the builder now asks for 1,001 rows and the run shows `(truncated)` when the table holds more than it returned. A row limit at or below 1,000 returns exactly that many rows and is not reported as truncated. The generated SQL for an uncapped query now reads `LIMIT 1001` (or the dialect's equivalent).
- **The visual query builder has a row-limit control.** The saved query format carried `rowLimit`, but the designer had no way to set it, so every run asked for the server cap. A **Row limit** box in the toolbar sets it; clearing it returns to the server cap.
- **pgwire advertises the right types for PostgreSQL-backed columns.** A PostgreSQL database reports column types in their long form (`character varying`, `timestamp without time zone`, `timestamp with time zone`), and pgwire's type map knew only the short forms, so those columns were advertised as `text` (OID 25). They now map to `varchar`, `timestamp` and `timestamptz`. `json`, `jsonb`, `bytea`, `time` and SQL Server's `datetimeoffset` also get their own types instead of `text`, and those types appear in the emulated `pg_type`. A UTC timestamp value is now sent with a `+00` zone, matching PostgreSQL's own `timestamptz` text.
- **S3 can address tables with underscores in their names.** `_` is not legal in an S3 bucket name, and lowercasing was the only change applied to a table name, so a table such as `order_items` could not be reached over S3 at all. Its bucket is now `order-items` (each `_` becomes `-`). A table already named `order-items` keeps that bucket, and an `order_items` table next to it stays unreachable, so no existing bucket now points to a different table. Two tables that give the same bucket name make the bucket ambiguous and the request fails, as case-only collisions already did.
- **The server-side HTML builders address composite-key rows by their full key, and encode their URLs.** `BifrostFormBuilder`, `ListViewBuilder` and `DetailViewBuilder` built row URLs from the first key column only, so on a composite-key table the edit, delete and form-action URLs pointed at whichever row shared that first value. The form action was also not URL-encoded, so a table name with a space or a key value with `/` or `?` broke the route. Row URLs now carry one path segment per key column in declared order (`/edit/order_lines/A-1/2`), with the table name and each key value percent-encoded. Single-column keys with plain values produce the same URLs as before. A row missing a key value gets no row links. Breaking for composite-key tables: route handlers must now accept one segment per key column.
- **Declared MCP read tools return their aggregate include values.** An `include` with `aggregate` advertised `<as>_count`, `<as>_sum`, `<as>_avg`, `<as>_min` and `<as>_max` as required fields in the tool's output schema, but `data` never carried them: the aggregate statement ran and its result was dropped. `data` now carries each measure, computed over the related rows the include's `filter` and the caller's tenant, soft-delete and policy scope allow; a root row with no such related rows gets `null`, as on GraphQL `_agg`. Any `IQueryIntentExecutor` caller that sets `GqlObjectQuery.AggregateColumns` now gets the values in each row under the aggregate's name.
- **A declared MCP read tool reads each collection include once.** Every `fields` include was also joined into the root query, so its related table was read twice per call and the first result thrown away. The root query now carries only the aggregate includes.
- **A declared MCP write tool writes the schema-qualified table it declares.** `mutation.table` (`archive.orders`) was cut to its bare name before reaching the write pipeline, so a table name present in two schemas was refused as ambiguous, and the key arity used to split a `v1|v2` id came from whichever same-named table the model listed first.
- **Query designer criteria grid:** an operator picked in an empty criteria cell is now kept when you type the value, instead of falling back to equals.
- **`useBifrostTable` row keys:** a `rowKey` you pass is now always selected, so rows keep their identity even when no displayed column names a key column.
- **Dashboard count cards** now show the server's count instead of 0, and show the tile's `label` under the number.
- **Charts** now request 101 groups and show the "Too many categories" error when a chart has more than 100, instead of silently drawing the first 100.
- **ER diagram:** polymorphic relationships are drawn with a `polymorphic: <column> = <value>` label, edge labels render, the schema cluster filter groups by each table's real schema, and Export PNG includes the table boxes as well as the lines.
- **Reports:** a report with no filter or no grand totals no longer sends invalid GraphQL, and band subtotals are no longer blank past the first 100 groups. A group past the server's row ceiling is marked "subtotal unavailable (server group limit reached)".
- **Reports** gained an **Export CSV** button in the runner, capped at 100,000 rows with a notice when the cap is hit.
- **Pivot pane:** a pivot cut off at the server's row limit now shows a notice saying more rows exist, and a pivot over a saved query can be saved without picking a table.
- **Form builder:** **Run form** now applies the host's `/_app-metadata` field hints (`widget`, `readOnly`, `visible`) to the running form.
- **edit-db grid:** the "Group by" placeholder now shows while the grid is ungrouped.
- **`@bifrostql/react`:** the table hooks no longer crash under React Native, where `window` exists without `addEventListener`.
- **The org-model and membership-manager sample seeds carry metadata rules you can paste as they are.** Their header comments separated properties with `,` and named tables without a schema, so a pasted rule set nothing: `tenant-filter` swallowed the rest of the line as its value and `auto-filter` (and in membership-manager every `policy-*` key) was never applied. The rules now use `;` and `*.<table>` selectors, and a test loads each header through the metadata loader.
- **Connection strings with a `Port=` key are detected as MySQL.** The documented MySQL shape `Server=localhost;Port=3306;Database=mydb;User=root;Password=xxx` was detected as SQL Server unless it also used `Uid=`, `Pwd=` or `SslMode=`, and then failed in the SQL Server driver. SQL Server strings (`Server=host,1433`, `Data Source=`, `Initial Catalog=`, `Trusted_Connection=`) are detected as before.
- **Saved workbench forms keep their subforms.** Reopening a saved form after a reload lost its Related records section, because loading dropped the `subforms` list. Subforms and their grid/stacked mode now survive a reload; a malformed subform entry is dropped and the rest of the form still loads.
- **RESP answers the RESP3 Null on a `HELLO 3` session for `GET`, `MGET` and `SET`.** A `GET`/`MGET` miss and a `SET` that changed no row answered the RESP2 null bulk `$-1` even after the client negotiated RESP3; they now answer `_`, as `HGET` already did. RESP2 sessions still get `$-1`.
- **`auto-filter` claim values are converted to the filtered column's type,** as `tenant-filter` claims already were. A string `"42"` claim (raw principal claims arrive as strings) was bound as text against an integer column, which PostgreSQL refuses; it now binds as the column's type, each element of an array claim separately. A value that cannot be converted is refused with `ACCESS_DENIED` and "Tenant context value is invalid for the target column." instead of reaching the database.
- **PostgreSQL unique indexes follow the same column-privilege rule as keys.** A login that does not own the schema saw a unique index even when it could not see every column in it, so a granted column of a multi-column unique index was reported as unique; the index is now listed only when the login can see all of its key columns. Index columns are read in key order, and `INCLUDE` columns are no longer reported as part of the key.
- **`_dbSchema` no longer advertises a column marked `visibility: hidden`.** A table whose readable columns were all hidden was listed with empty `columns`, and `labelColumn` could name a hidden column, which is not a field of the generated GraphQL type. Such a table is now left out, like a table with no readable column, and `labelColumn` falls back to the first listed column.
- **An `upsert` with `_primaryKey` now inserts under the `_primaryKey` values.** `_primaryKey` already chose the row for the existence check and the update, but when no row existed the insert used the key columns of the input object, or a generated identity value, so the new row landed under a different key than the one asked for. Composite keys are handled column by column in declared key order.
- **Query observers now receive `QueryPhase.BeforeExecute`.** The phase was declared but never raised. It now fires on GraphQL table reads and protocol-adapter reads after the SQL is built and immediately before it runs, with `Sql` set. With `LogSql` on, the query logger writes its Debug `Query executing` entry with the statement.
- **Profile `metadata` and `label` set in configuration are applied.** `BindProfiles` dropped them, so a profile whose overlay was in `appsettings.json` served the base schema. Code-registered profiles (`AddProfile`) were not affected.
- **`:root { storage: ... }` is accepted.** The File Storage guide's model-wide default bucket was refused at load as an unknown model key. A file column on a table with no `storage` of its own now stores in it; the model bucket does not make other columns file columns.
- **`generic-table: true` (or `on`, `yes`, ...) works.** The schema published `_table` for any on switch, but the resolver treated only `enabled` as on, so the field refused every table. Both now read the switch through one parse.
- **`bifrost schema` and `export` point at `config-validate` only when metadata validation fails;** other build failures, such as a provider with no registered factory, no longer get that hint.
- **Binary WebSocket transport: concurrent requests on one connection no longer race on the shared upgrade `HttpContext`.** On a mount with no auth middleware the first read of `User` installed a feature concurrently, which could fail a request with "Malformed or unprocessable frame" and close the connection. Each message now gets its own `HttpContext`, a copy of the upgrade request taken when the connection opens; that copy is what `IHttpContextAccessor`, auth-context factories and hooks see. `Items` written during one message no longer carry over to the next.
- **Model-load metadata validation throws the new `ModelConfigValidationException`,** which derives from `InvalidOperationException`, so existing catches still work.
- **An `enum:` value column that does not exist is caught at model load** with the other config errors, and `bifrost schema` and `export` point at `config-validate` for it, instead of failing later in the schema build.
- **A binary WebSocket message releases its DI scope before the response is sent,** while `IHttpContextAccessor` still answers the message, so scoped services (database connections, unit-of-work handles) no longer stay alive while a slow client acknowledges the frame.
- **Chat tools (explore, media, plan) work on hosts with several GraphQL endpoints;** they asked for an unnamed endpoint and failed on every call.
- **A model that fails to load on `/_saved-objects` answers 503 with fixed text** instead of an unhandled 500; the driver detail goes to the log only.
- **`bifrost config-validate` reports a missing provider package or another load failure outside the file as `Validation failed: …`** (exit 1), not as an error in the config file. Only metadata validation failures are listed as config issues.
- **Server faults hidden from the wire are logged through the one error seam,** the new `BifrostErrorSink.ServerFault`, at Error with the exception attached and constant detail: a model that fails to load behind `/_saved-objects` or the blob mount, a blob read that fails, and a history writer that is not registered. The unregistered history writer logged only at Debug before. Refusals the client caused stay at Debug.
- **The engine's multi-endpoint error no longer points at `UseBifrostBinary`,** which cannot reach it; it says the path is not a registered endpoint and asks for the path of the endpoint to serve.
- **`/auth/session` answers an enrollment-only session with `200 {"status":"mfa-enrollment-required"}`** instead of 401, so a client reloaded mid-enrollment resumes the second-factor step rather than sending the user back to the password. No identity field is returned; no session and an expired one still answer 401.

## 0.4.31 — 2026-11-22 (async auth and filter operators)

Tag `v0.4.31` · NuGet `0.4.837` · npm `@bifrostql/react` and `@bifrostql/types` unchanged at `0.4.1`

### Security — async auth and identity projection

- **An `IPolicyGateAccessor` resolved from the root service provider (captured by a singleton) throws** instead of serving one caller's gate to every caller, in MS DI and in containers that cache a root-resolved scoped service, such as Autofac.
- **A grant resolver that throws any exception after the request is cancelled (for example `SqlException`) refuses the caller** instead of degrading to empty permissions; it surfaces as `OperationCanceledException`, so MCP handles it as a cancellation rather than an unhandled driver exception.

### Breaking — async auth and identity projection

- **No thread blocks on the grant resolver or the policy gate's model load.** `IPolicyGate` is no longer injectable: inject `IPolicyGateAccessor` and `await GetAsync(ct)`; the model loads only for requests that use the gate, so health checks and static routes never trigger a schema load. `HttpContext.GetBifrostUserContext()` is now `GetBifrostUserContextAsync()`. While an `IGrantResolver` is registered, the synchronous `IBifrostAuthContextFactory.CreateUserContext` refuses an authenticated principal instead of blocking; await `CreateUserContextAsync` instead, as every shipped transport does.
- **`MapBifrostGrpc()` is replaced by `await app.MapBifrostGrpcAsync()`,** which awaits the model load before mapping instead of blocking a thread at startup. A host that mapped inside a synchronous `Configure` callback moves to minimal hosting.
- **`PrometheusScrapeScopeResolver.ResolveScope` is now `ResolveScopeAsync`** and awaits the host auth factory's async projection.
- **An explicit `--config` path that names no file is refused** (`Config file not found: <path>`) by `serve`, `doctor`, `watch`, `schema`, `export`, `test` and `config-generate`; it used to be ignored silently.

### Fixed — async auth and identity projection

- **`bifrost config-validate` refuses every config file `serve` refuses** (for example `"Path": 5`, a non-boolean `DisableAuth`, a non-string connection string); both read through one function.
- **A host auth factory returning keys that differ only in case no longer fails the whole Prometheus scrape;** the affected row-scoped metrics are excluded and the detail is logged.
- **A host `IBifrostAuthContextFactory` decorator or a third-party protocol adapter can run the grant resolver:** await the new `IBifrostAuthContextFactory.CreateUserContextAsync`, which every shipped gate awaits.
- **A host auth factory that throws for the Prometheus service identity excludes only the row-scoped metrics** instead of faulting the whole scrape.
- **gRPC retries the contract build after a failed model load** instead of rethrowing the first fault for the life of the process.
- **Concurrent `IPolicyGateAccessor.GetAsync` calls in one request share one build,** and one caller's cancellation no longer faults the others.
- **`bifrost serve --connection-string … --config f.json` refuses the same wrong-shaped config files `config-validate` refuses.**
- **A host auth factory's internal timeout no longer faults the whole Prometheus scrape;** only the row-scoped metric is excluded.
- **A grant-resolver projection cut short by the caller's cancellation is refused** instead of served with empty permissions.
- **`bifrost doctor` refuses every config file `serve` and `config-validate` refuse,** checks `connectionStrings` even when `--connection-string` is given, and reports a file with no `connectionStrings.bifrost` with serve's message. It used to report "All checks passed" for a file serve then refused.
- **`bifrost watch`, `schema`, `export`, `test` and `config-generate` read `--config`.** They accepted the flag and ignored it; they now take `connectionStrings.bifrost` from the file when `--connection-string` is absent and refuse a file serve refuses.
- **`bifrost schema` and `export` build the model with the config file's metadata rules** through serve's own model build, so `schema --config` prints the schema `serve` would serve; a rule the database cannot satisfy is refused with exit 1 and the validator's message, pointing to `bifrost config-validate`. `bifrost config-generate` reads the database without the file's rules, so it bootstraps a fresh database and still detects tables the file hides.

### Fixed — filters

- **A column filter takes several operators at once.** `date: { _gte: "2026-11-16", _lte: "2026-11-22" }` failed with "unknown single-link relationship 'date'" wherever it appeared: at the top of a filter, beside another column, inside `or`, or inside a relationship sub-filter. Each operator is now its own predicate on the column, and they AND together.

## 0.4.30 — 2026-11-22 (link keys and operation-id reads)

Tag `v0.4.30` · NuGet `0.4.831` · npm `@bifrostql/react` and `@bifrostql/types` unchanged at `0.4.1`

### Fixed — link keys and operation-id reads

- **Links over a `uuid` key resolve on PostgreSQL.** A to-one link read null, and to-many and many-to-many links read empty with `total: 0`, over every key PostgreSQL reads as text: `uuid`, date and timestamp types, `bytea`, `money`, `inet` and enums. Row aggregates over such a key did not reach their rows either. A link's key is now read the way its parent row reads it.
- **A link over a composite key resolves when the query selects none of its key columns.** Every row failed with "join column not found."
- **A request repeating an operation id that another request is writing reads the record once.** It read it before and after waiting on the first request. A write now claims its id before it reads, so a new write reads nothing. A repeat of an already-committed id costs a refused claim plus one read, and on PostgreSQL the refused claim logs a unique-violation error.

### Security — fifth review pass

- **`bifrostui` on its loopback bind refuses requests whose Host header is not `localhost`, `127.0.0.1` or `[::1]`.** The desktop host had no Host filtering, so a DNS-rebinding page became same-origin and could reach `/api/sqlite/connect`, `/api/vault/*`, `/graphql` (auth disabled) and `/_bridge`. `--expose` keeps accepting any host.
- **Every `/_bridge` POST has its Content-Type checked and its body parsed, including chunked requests with no Content-Length.** Both checks were gated on `Content-Length > 0`, so a chunked POST skipped them and ran the handler with an empty payload.
- **pgwire `MaxSessionPortalBytes` also counts Bind parameter bytes and the SQL text each portal pins.** Bind values and the statements portals kept alive after a re-Parse were never charged, so `Bind p1..p200` with 1 MiB values and no Sync held hundreds of MiB per session. Close('P') and Sync refund them.
- **`type: url` columns in the generated detail view are links only for absolute http/https URLs.** HTML encoding left `javascript:` and `data:` schemes intact, so a stored value could run script when clicked. Other values render as plain text.
- **`SecretScrubber` masks single-quoted and doubled-quote-escaped `Password`/`Pwd`/`User Id`/`Uid` values.** `Password='ab;cd'` used to leak `cd'`.
- **A history row's `entity_id` stores key values as their column type.** A write addressed by `_primaryKey: ["5"]` recorded `{"id":"5"}` while the insert recorded `{"id":5}`, so a right-to-erasure purge by the typed key left the string-keyed rows, and their before-images, behind. Rows already written with string keys are not migrated.
- **A frontend that forwards client context can no longer set the model's `user-audit-key` and author a write.** The tenant key was identity-owned; the configured actor key was not, so a caller whose identity lacked it could name any author.
- **Wire context can no longer set `tenant_id` when `tenant-context-key` names another key, or suppress the state-transition audit row with a key that differs only in case (`User`).** The case twin made the audit observer's copy throw; the error was swallowed, so the transition committed unaudited.
- **CLI commands never print a provider's connection-string parse error.** A password containing an unquoted `;` was quoted back (`Keyword not supported: 'cd'`) by `config-validate`, `test`, `doctor` and `watch` (every poll). An unhandled CLI exception that is or wraps an `ArgumentException` or `DbException` is reported by type only; others print their message. Postgres/MySQL failures in `schema`, `export` and `config-generate` no longer crash.
- **A raw-claim tenant (`tenant-context-key` fed by a raw principal claim) is read as its single value everywhere.** Deferred change sets, pending changes, approvals and outbox rows recorded it as `"System.String[]"`, which merged every tenant: one org's review queue listed another's change sets, undo crossed tenants, and `pending_changes` reads returned other tenants' rows. A multi-valued tenant claim is refused, including by operations that touch no tenant table. Rows already stamped `"System.String[]"` match no caller and their approvals are refused; re-stamp them from `requester_context` or reject them.
- **`transition-not-by` compares actors as values.** A numeric actor claim (`42.0` against a stored `42`) or a non-invariant culture made the author look like a different actor, so the author could approve their own row. JSON-number actors that are not integers are refused.
- **`transition-not-by` no longer lets an author self-approve when the actor is a large number written in exponent form** (`1E+17` against `100000000000000000`).
- **A host `IBifrostAuthContextFactory` context is normalised to case-insensitive keys at every identity seam, so reads and writes agree; keys that differ only in case are refused.** Reads scoped by `Org_Id` while writes answered "Tenant context required", and on MCP twin keys crashed session setup instead of refusing.
- **`transition-not-by` compares exponent-form actors as doubles,** so a non-round large double (`1.2345678901234568E+17`) no longer lets its author self-approve.

### Breaking — fifth review pass

- **OData `$top` caps the total rows across all pages, not the page size.** `$top=10` returned 10 rows plus a nextLink that re-sent `$top`, so a client following nextLink walked the whole entity set. The end of the walk now travels in the signed `$skiptoken` (version `odatact2`); tokens minted before this change are refused with a 400. `ODataContinuationToken.Decode` returns `ODataPagePosition`.
- **Root fields bind to their own parsed node, and only the executing operation is parsed.** An unaliased field could pick up an aliased sibling's node (`{ a: users(filter:…) {…} users {…} }` returned only `a`'s rows), and with several operations in one document another operation's node could answer. `IBifrostFieldContext` adds `Operation`; `new SqlVisitor()` throws on a multi-operation document.
- **`_table` is bounded by `max-query-rows` as well as `generic-table-max-rows`, and `limit: 0` returns no rows.** It used to return up to `generic-table-max-rows` whatever the ceiling, and `limit: 0` meant the maximum.
- **A `key-ref` whose id ends in `v` and a whole number of 2 or more (for example `config:piiv2`) is refused at model load and by `EnvelopeKeyManager`.** Version N of `config:pii` is stored at `config:piivN`, so the two key-refs silently shared a data key. A deployment already using such a key-ref must re-encrypt under a new name.
- **Malformed `prefix-groups` entries, and prefixes that match no table, fail model load.** They were skipped silently.
- **`soft-delete-by` records the `user-audit-key` actor, the same value audit and history record.** It read a hardcoded `user_id` claim, so with `user-audit-key: email` the three disagreed. A host relying on the old claim adds `:root { user-audit-key: user_id }`; without it, model load fails (see below). `SoftDeleteMutationTransformer.UserIdContextKey` is removed.
- **State transitions and workflow triggers identify the row by its full key and the table by `schema.name`.** Transitions carried only the first key column, so composite-key rows were indistinguishable, and triggers matched the bare table name, so a workflow for `employee` fired for every schema. Triggers accept `schema.name`; a bare name matches only when it is unique. Trigger inputs replace `entityId` with `entityKey`, `entity` and `table` are schema-qualified, and the transition `audit_log` row's `entity_id` is the key as JSON. `StateTransitionInfo` carries the resolved table and `EntityKey`.
- **Model load fails when `soft-delete-by` or `populate: created-by`/`updated-by`/`deleted-by` is declared without a model-level `user-audit-key`.** Those columns were silently never stamped. The legacy `audit-user-key` was accepted but never read; it is now refused (see below). The shipped Host `appsettings.json` used it and is fixed.
- **`<table>Pivot` returns at most `max-query-rows - 1` rows; the last row fetched is the truncation check, as on every other capped surface.** It fetched one row past the ceiling, and a ceiling of `int.MaxValue` overflowed into a negative FETCH/LIMIT.
- **Model load refuses the retired `audit-user-key` and names its replacement, `user-audit-key`.** It was accepted and never read, so a model setting only it recorded a null actor in audit columns, history and state transitions.
- **`bifrost config-validate` parses with the server's metadata loader and, given `--connection-string`, runs model-load validation.** Its own parser disagreed with the runtime (comma selectors, `;` inside backticks, duplicate keys, malformed segments, `:auth`) and never ran model-load checks. The connection string is now optional. `ConfigValidator`, `ConfigValidationIssue` and `ConfigIssueSeverity` are removed with no public replacement; use `new MetadataLoader(rules)` and `DbModelLoader.LoadAsync`.
- **A write whose `user-audit-key` claim holds more than one value is refused.** Raw principal claims such as `sub` are copied as string arrays, so the actor bound an array or recorded `"System.String[]"`. Use `user_id`; the docs used `sub` and are corrected.
- **A metadata rule whose selector starts with `:` and is not `:root` (for example `:auth`) is refused at model load.** Such rules matched nothing and were dropped silently, typos included. The shipped Host `appsettings.json` loses its inert `:auth { enable-auth: false; }` rules.
- **`MetadataValidator.ValidateTableMetadata`, `ValidateColumnMetadata` and `ValidateDatabaseMetadata` are removed.** Nothing called them but their tests, and they had drifted from the load-time gate. Nothing public replaces them; `ModelConfigValidator` runs at model load.
- **A raw `tenant_id` token claim no longer supplies the tenant when the identity has none.** It filled the key the OIDC mapper had chosen not to project. Project the tenant through an `IOidcClaimMapper`, or name the claim with `tenant-context-key`.
- **`bifrost config-validate` reports a malformed connection string with constant text instead of naming the rejected keyword.**
- **`MetadataLoader(IConfiguration, string)` and `FileMetadataSource(IConfigurationSection, string)` are removed.** Use `new MetadataLoader(MetadataLoader.ReadMetadataRules(section))` or `new FileMetadataSource(MetadataLoader.ReadMetadataRules(section))`.

### Fixed — fifth review pass

- **A many-to-many field renamed to avoid a column (`roles` → `roles_2`) can be queried.** Its join was named after the target table, so reading it failed with "Unable to find queryField".
- **`<table>Pivot` honours `max-query-rows`, ordered by the row keys, and reports a cut with `truncated: true`.** It returned one row per group with no ceiling, so `rowKeys: [id]` read the whole table.
- **Pivot columns are aliased by position.** On PostgreSQL a label over 63 bytes was truncated as an identifier and its cells came back null; two labels sharing a 63-byte prefix failed the query. A missing pivot column now throws instead of reading as null.
- **`/_blob` answers 500 and logs at Error on a database fault.** Every `BifrostExecutionError`, outages included, answered an unlogged 404. Only access-denied and not-found still answer 404.
- **`/_blob` parses Range bounds and integer keys culture-invariantly.** `bytes=+0-` is ignored as malformed and `bytes=-0` answers 416, matching S3.
- **A pgwire numeric literal written with non-ASCII digits is refused with 42601.** It reached an unhandled `FormatException` and answered XX000 with a logged stack trace.
- **Name-based links inside a table prefix group resolve within the child table's schema first.** With `sales.app_*` and `archive.app_*`, `archive.app_order.customer_id` could link to `sales.app_customer`.
- **The junction in `many-to-many: Target:Junction` resolves in the source table's schema first and accepts `schema.table`.** It took the first table with that name in any schema; an ambiguous bare name now fails model load and lists the candidates.
- **Undoing a deferred change set replays its inverses newest first.** A TreeSync or batch that inserted a parent and then its children was undone parent first, hit a foreign-key violation, and stayed in `undoing` forever.
- **`policy-write-deny` (or `write-requires`) on the `tenant-filter` column no longer makes the table unwritable.** The policy check judged the tenant column the server had just stamped; it now runs first and judges only the columns the client wrote. A client that sends the tenant column itself is still refused.
- **Workflow `on-mutation` triggers receive the model.** No production call site set it on the observer context.
- **`limit: 0` returns an empty page with its total on SQL Server.** The root, link, flat-collection, grouped-aggregate and host read paths emitted `FETCH NEXT 0 ROWS ONLY`, which SQL Server rejects (error 10744). A zero window is now a `WHERE 1=0` statement on every dialect.
- **A fragment spread at the operation root (`query { ...F }`) resolves like the same fields written inline.** It threw while parsing and failed every root field in the document.
- **`_table(limit: null)` is treated as an omitted limit.** Only `limit: 0` returns an empty page.
- **SQL Server pivots on an empty label or one longer than 128 characters use the portable CASE WHEN path.** The native PIVOT named each label as an identifier and failed (errors 1038, 103).
- **History `entity_id`, outbox payload keys and the CloudEvents `subject` use one canonical form per key column type.** The first history key fix converted every unmodelled type through `string`, which rolled back writes on `datetimeoffset`/`time` keys and dropped fractional seconds from `DateTime` keys; the outbox recorded `_primaryKey` text as sent (`"05"`, `"5.0"`). Trail rows written before this release keep their old `entity_id` spelling and are not migrated, so an erasure by the canonical key does not reach them; purge those by their recorded spelling.
- **A workflow whose bare trigger table name exists in more than one schema is skipped with a warning.** The ambiguity threw inside the trigger loop and stopped the other workflows matching the same write.
- **A response key selected more than once (written twice, or inline plus a fragment spread, at the root or nested) returns the union of the selections.** The later occurrence's fields were dropped or failed with "Unable to find queryField".
- **A nested paged collection with `limit: 0`, or an offset past a parent's rows, reports that parent's real `total` with empty `data`.** It reported `total: 0`.
- **A SQL Server pivot whose labels differ only by trailing spaces uses the portable CASE WHEN path.** The native PIVOT failed with error 8156.
- **`bifrost config-generate` output with created-by/updated-by/deleted-by populators loads.** It now emits `:root { user-audit-key: id }` and asks you to confirm the claim.
- **The shipped Host config stamps actor columns from the `id` the identity mapper writes.** It named `username`, which no mapper writes, so every actor was NULL.
- **The ambiguous workflow trigger-table warning is logged once per workflow per model, not on every write.**
- **`pnpm test:js` builds the tested packages' workspace dependencies first,** so a stale `dist` no longer produces false failures.
- **`bifrost config-validate` reports malformed config JSON, non-string rules and a bad connection string as errors, and says when the model was not validated.** They crashed the tool with a stack trace. The connection string is never echoed.
- **Computed-column providers no longer run for the extra rows a nested paged collection fetches only to keep its total.**
- **SQL Server pivot labels equal only under accent, kana or width folding use the CASE WHEN form** instead of failing with error 8156 under an accent-insensitive collation.
- **Docs: `tenant-context-key` names the user-context key the tenant filter reads.** It does not rename the mapped `tenant_id`; a missing or multi-valued claim is refused. Under `DisableAuth` an unauthenticated write stamps NULL actors; no placeholder identity is assigned.
- **A host-supplied `JsonElement` under `user-audit-key` is refused when it is an array or object and stamped as its value when it is a scalar.** Every `JsonElement` reached the driver as a struct it could not bind.
- **The state-transition audit row records the tenant from the model's `tenant-context-key`.** It read a hard-coded `tenant_id`.
- **SQL Server pivots with non-ASCII labels no longer fail with error 8156 under invariant globalization.** Culture-aware folding is unavailable there, so a label set that may collide under some collation uses the CASE WHEN form.
- **`config-validate` and `doctor` name a wrong-shaped config file (non-object root or section, non-string metadata entry)** instead of calling it invalid JSON; `doctor` crashed on it.
- **`IGrantResolver` receives the identity's `TenantId` again.** An earlier fix in this pass made it always null.
- **The deferred review queue fails fast on a blank `tenant-context-key`** instead of scoping by `tenant_id`, matching the tenant filter.
- **Claim types that differ only in case no longer suppress the state-transition audit row or workflow triggers.** The HTTP user context is case-insensitive and merges such claims.
- **A scalar or object-shaped `BifrostQL:Metadata` fails startup and `config-validate`.** It was dropped silently, taking any tenant-filter rule with it. The Host, file metadata source and `config-validate` share one reader.
- **`doctor` and `serve` report a malformed or wrong-shaped config file** (including a non-object `connectionStrings` or non-string `bifrost` value) instead of crashing.
- **`<t>History` on a tenant-filtered table works when `tenant-context-key` is fed by a raw claim.** The trail bound the claim's array as the filter value and failed with a database error; a multi-valued claim is refused as access denied.
- **A tenant claim whose case differs from `tenant-context-key` resolves the same on every surface.** User-context copies dropped the case-insensitive comparer, so GraphQL reads refused what mutations accepted. Every copy goes through `UserContexts.Copy`.
- **`bifrost config-validate`, `doctor` and `serve` accept config files with comments and trailing commas, as the server does.**
- **Docs: `IGrantResolver` receives only the identity tenant (`tenant_id`), not the `tenant-context-key` value;** grants resolve before any endpoint's model is known.
- **The CLI (`serve`, `doctor`, `config-validate`) reads config keys case-insensitively, as the server does,** and refuses leaf keys that differ only in case. `"connectionstrings"` was reported missing and `"bifrostql"` was half-read.
- **`IGrantResolver` receives the principal's raw claims in `AppIdentity.Claims`,** so a per-tenant resolver can read a raw `org_id` claim on every transport.
- **`bifrost serve`, `doctor` and `config-validate` refuse a non-string connection string, `BifrostQL:Path` or `:Playground` in a config file, including colon-keyed properties such as `"ConnectionStrings:bifrost": 42`.** `"Path": 5` served the endpoint at `5`.
- **A host `IBifrostAuthContextFactory` that returns null gets the constant MCP authentication refusal,** and the affected Prometheus metric is excluded instead of the scrape faulting.
- **Docs: `AppIdentity.Claims` handed to `IGrantResolver` is the raw principal,** which can differ from the value the tenant filter scopes by; the guide names that value.

## 0.4.29 — 2026-11-22 (operation ids, set-based writes)

Tag `v0.4.29` · NuGet `0.4.819` · npm `@bifrostql/react` and `@bifrostql/types` `0.4.1`

### Security — silent fallbacks

- **An encrypted column on a table whose name exists in two schemas is masked again.** `CryptoReadProjector` looked the table up again by bare name. In a model with, say, `dbo.users` and `audit.users`, that lookup threw, and a catch-all returned the stored value unprojected: ciphertext, or legacy plaintext, went to callers who should have seen it redacted. `CryptoReadProjector.Project` now takes the resolved `IDbTable` instead of a table name.
- **A corrupt saved-object file fails the read instead of reading as absent.** `FileSavedObjectStore` treated a file it could not parse as missing. List and get hid it, and a version-0 create overwrote it with no conflict and no trace. Get, list and put now throw `InvalidDataException`, as `DbSavedObjectStore` already did for a corrupt row. `SavedObjectJson.TryDeserializeStored` is replaced by `DeserializeStored`.
- **An encrypted value that cannot be decrypted is still redacted, and now logged.** `CryptoReadProjector` redacted a value whose data key was not loaded or whose ciphertext failed to decrypt with no trace, so a missing key or corrupted column looked like an access rule. It now logs a warning through `BifrostErrorSink` once per column per read, naming the column and the reason (never the value). `BifrostErrorSink.Handled(site, detail, exception)` is the new seam for any failure handled by degrading.
- **A table or column hidden because its read policy failed to evaluate is now logged.** `SchemaReadVisibility` hid it fail-closed with a bare `catch`, so a policy that slipped past model validation made the table vanish from the schema with no explanation, even for an admin. It still hides it, and logs a warning naming the table (or column) through `BifrostErrorSink`.

### Breaking — silent fallbacks

- **The `JSON` scalar rejects text that is not valid JSON, in both directions.** A string variable or inline literal for a `JSON` argument must parse as JSON, or the request fails with a validation error; it used to be stored as-is. A stored value that does not parse now fails its field instead of being returned as a plain string, which a client could not tell apart from a real JSON string value. To store a JSON string, send it encoded (`"\"hello\""`).
- **`DbAuthConfig`, `DbAuthMode` and `DbAuthConnectionWrapper` are removed.** Nothing constructed them and no config key reached them, so the impersonation, per-user and session-context modes never ran. The wrapper also swallowed a failed `REVERT`, which would have handed a pooled connection back still impersonating the last user. No public replacement exists; per-request identity reaches SQL through the filter and mutation transformers.
- **`PhpSerializer` is removed.** Nothing called it: `EnablePhpSerialization` only marks PHP-serialized columns (`type: php_serialized`), and values were never decoded server-side. Its `Deserialize` also returned malformed input unchanged. `docs/WordPressSchemaBundle.md` claimed automatic decoding and now says to decode on the client, as the WordPress guide already did.

### Fixed — silent fallbacks

- **S3 `ListObjectsV2` logs a key it leaves out because its stored file pointer does not parse.** The object vanished from listings silently. `FileMetadata.FromJson` also catches only `JsonException` now, so a non-parse fault is no longer read as "no file".
- **A file upload whose row write fails, and whose orphan cleanup then fails too, logs the object left in storage.** `FileUploadResolver` swallowed the cleanup error. The caller still sees the original write error.
- **Tree sync logs each rerun after SQL Server picks it as a deadlock victim.** The retry was silent, so frequent deadlocks never showed up.

### Fixed — benchmark harness

- **`--bulk-paths` and `--transport` report a failing scenario and keep going.** Before, one throw (for example the MySQL floor without `AllowLoadLocalInfile`) aborted the rest of that provider's scenarios. Now a failed scenario prints a `FAILED` row, writes the error to stderr, and makes the process exit 1. The bulk harness also fails a bulk row that did not stream its staging load, adds `AllowLoadLocalInfile=true` to the MySQL connection string itself, and logs a failed drop of its throwaway database instead of swallowing it.

### Breaking — bulk staging visibility

- **`BulkBatchResult` gains a `StagingLoad` (`BulkStagingLoad`) member, and `StagedBulkBatchExecutorBase.LoadStagingAsync` is abstract and returns `Task<BulkStagingLoad>`.** A custom `IBulkBatchExecutor` reports whether it streamed its staging load, or why it did not. A subclass of the staged base streams through `LoadStreamingOrChunkedAsync`, passing a delegate that returns null on success or the reason the chunked load must run.

### Fixed — bulk staging visibility

- **A bulk batch that falls back from the streaming staging load now logs why.** Before, the MySQL and PostgreSQL streaming loads swallowed every failure and fell back silently, and a staging failure reran the batch on the per-row path silently. Now each case logs a warning under `BifrostQL.BulkBatch` (a successful stream logs at debug). The silence had hidden that the shared MySQL test container ran with `local_infile` off, so no test ever exercised MySQL streaming.
- **The MySQL test environment streams.** `docker-compose.test.yml` starts MySQL with `--local-infile=1`. CI sets `local_infile=1` at runtime. Both `BIFROST_TEST_MYSQL` strings (CI and `local-databases.runsettings`) carry `AllowLoadLocalInfile=true`. A new integration test fails on MySQL or PostgreSQL when the staging load does not stream. Recreate a running `bifrost-mysql` container to pick this up: `docker compose -f docker-compose.test.yml up -d mysql`.

### Security — write-path fixes

- An update or delete runs the mutation transformer chain before the pipeline answers by the request's shape. A caller the chain refuses used to get the shape's answer instead: `NO_UPDATE_COLUMNS` or `PARTIAL_PRIMARY_KEY` for a key-only or partial-key update, and a no-op `0` for an update with no key column (a keyless view) or a delete naming no column, which read as a write that ran. The chain's refusal is now the answer on the single-row, `_batch` and bulk paths; a write the chain passes is answered by its shape as before. An upsert that writes nothing (empty, or key-only on an existing row) and a batch upsert with a partial key run the update chain first too.
- An operation-id retry from a caller the policy now refuses gets the live `ACCESS_DENIED`, never `OPERATION_ID_REUSED`. The replay checked the recorded fingerprint before authorization, so a refused caller could tell which of its own ids held a record for another write.

### Breaking — write-path fixes

- The root table's `batch-max-size` (default 100) now bounds the writes of a `save` or `sync`, as it bounds a batch's actions. A larger tree is refused whole, before anything is written. Raise `batch-max-size` on the root table if your clients send larger trees.

### Added — write-path fixes

- `MutationTransformContext.Operation` names the server operation (`IBifrostOperation`) whose write this is, on every write a `BifrostOperationContext` makes, and is null on a generated write, including a sibling mutation field of the same request. Only the engine sets it, so a transformer can hold a rule for clients that an operation is exempt from (a column only an operation may set).
- `MutationTransformContext.MutationState` is the per-write bag both hook phases of that write receive as `MutationObserverContext.MutationState`, so a transformer that locked and loaded the row (`LoadRowForUpdateAsync`) hands it to the after-write hook instead of the hook reading it again. It is fresh per write: per field, per `_batch` action, per tree-sync node. `BifrostOperationContext.InsertAsync`, `UpdateAsync` and `DeleteAsync` take an optional `state` whose entries start that write's bag.
- `QueryTransformContext.Filter` is the node's own filter as the request gave it (`filter` merged with `_primaryKey`; null when it gave none), before any transformer adds to it, on top-level and nested nodes. A filter transformer can now refuse a read that pins one record outside the caller's scope (throw with its own code) instead of only narrowing it to an empty answer. The blind-index equality rewrite no longer edits the request's tree in place, so a transformer sees the column the client named; a history-trail read ANDs its entity pin after the transformer pass, so `Filter` there is the client's alone.
- `populate: host` column metadata marks a column the host's own mutation transformer stamps. A `NOT NULL` column so marked is optional in its table's insert input, so the schema keeps its constraint instead of going nullable to suit the generator; the audit module leaves it alone, the config validator accepts it, and an insert that reaches the database without a value fails on the constraint. `MetadataKeys.AutoPopulate.IsServerStamped` is the one rule both the schema generator and the validator read.
- `BifrostOperationContext.QueryAllAsync(table, where, columns, sort)` reads every row `QueryAsync` would (same caller, scope, guards, decryption, and the operation's transaction) with no row window, as one statement, so every row comes from one snapshot. `QueryAsync` and every client-reachable read keep `max-query-rows`.
- `:root { mutation-forms: … }` narrows every table's generated mutation surface to the listed write forms (`insert`, `update`, `upsert`, `delete`, `sync`, `save`, `delta`, `_primaryKey`, `batch`). An unlisted form's argument and input types leave the schema and `<table>_batch` exists only when `batch` is listed, so a client request naming one fails validation and writes nothing. Server writes (operations, `IMutationIntentExecutor`) are unaffected; without the key every form stays.
- `BifrostOperationContext.DeltaAsync(table, BifrostDelta)` writes many rows (`Inserted`, `Updated`, `Deleted`, the `delta` argument's shape) through the batch pipeline inside the operation's transaction, with no `BEGIN`/`COMMIT` of its own, and returns the rows affected. The transformer chain runs per row with the write's connection, a refusal of any row refuses the call, and `batch-max-size` / `bulk-batch-threshold` do not apply (they bound a client's request).
- `IInTransactionSetMutationHook`: an in-transaction hook called once per write with every written row's verb, data, key and `MutationState` (`MutationSetContext`, `MutationSetRow`), instead of once per row: one row for a single-row write, every changed row of a `<table>_batch`, a `delta` or a `DeltaAsync`. Per-row hooks keep their per-row calls, each before the next row's statement.
- On PostgreSQL the batch pipeline's per-row loop writes a run of adjacent inserts as one `INSERT … RETURNING` when no per-row in-transaction hook applies to the table, so a table whose hooks are all set-aware keeps its insert runs in one statement. Inserts that satisfy a self-referencing foreign key only together (`[insert child, insert parent]`) now pass on that loop too.
- `save` and `sync` write level by level: on PostgreSQL the new nodes of one table at one depth are one `INSERT … RETURNING`, keys mapped back to their own children, unless a per-row in-transaction hook applies to the table. Set-aware hooks are called once per level.

### Added — database errors

- A statement the database ends at its own time limit (PostgreSQL `statement_timeout`, SQLSTATE `57014`, or a driver command timeout) rolls its transaction back, and the GraphQL HTTP middleware throws `BifrostStatementTimeoutException` to the host with nothing written, in place of a `DATABASE_ERROR` under HTTP 200. That holds whether BifrostQL, a transformer or a hook issued the statement. A host middleware ahead of BifrostQL answers it with its own status (a 503, say); a request cancelled by its own token never raises it. Every other front door answers with the new code `STATEMENT_TIMEOUT` (`BifrostExecutionError.StatementTimeoutCode`). gRPC answers it `DEADLINE_EXCEEDED` with fixed text.
- A host answers a constraint violation with its own code and sentence: register an `IDatabaseErrorMapper` with `AddBifrostDatabaseErrorMapper<T>()`. The mapper gets the kind (unique, foreign key, check, exclusion, from the SQLSTATE), the constraint's name and the table, on every GraphQL mutation field (a generated write, a `_batch`, a tree write, a server operation). The error it returns replaces BifrostQL's answer, and a null keeps it. `BifrostExecutionError.ConstraintViolation` carries the violation server-side.

### Breaking — operation ids

- **The operation-id store gains a `field_name` column, and its unique key becomes `(tenant, caller, operation_id, field_name)`.** A record now belongs to one mutation field, keyed by the field's response name (its alias, else its name). One `Idempotency-Key` header can therefore cover a request of several mutation fields, and each field records and replays on its own; before, the second field answered `OPERATION_ID_REUSED` and wrote nothing. A retry must keep the fields' aliases. Model load refuses a store without the column or the key. To migrate, add `field_name` (text, not null; on MySQL `VARCHAR(128)` keeps the key under InnoDB's 3072 bytes), backfill existing rows with the field each one recorded (the table's field name, or `<table>_batch` for a batch), and widen the key.

### Added — operation ids

- `operation-id: none` opts a table out of operation ids, as no value does, so a later metadata rule can take a table out of a wildcard one: `public.* { operation-id: required }` then `public.operation_ids { visibility: hidden; operation-id: none }`. A hidden table accepts only `none`.
- `:root { operation-id: optional | required }` records every mutation server operation (`IBifrostOperation`) under the request's `Idempotency-Key`, in the operation's own transaction. A retry with the same arguments answers the recorded result (an object result included) and runs nothing; other arguments answer `OPERATION_ID_REUSED`; a run that throws records nothing. Under `required` an operation without a key is refused with `OPERATION_ID_REQUIRED` before it runs. Writes a recorded run makes reach an `operation-id: required` table.
- `@bifrostql/react`: `useBifrostMutation` sends an `Idempotency-Key` on every call and repeats it on the same instance's next call after an unanswered one (failed fetch or non-2xx status), so a lost response is not applied twice.

### Breaking — fourth review pass (LDAP, RESP)

- **RESP write intents name the table schema-qualified** (`dbo.users`, was `users`), so a write lands on the table the key resolved to when two schemas share a name. Custom `IMutationIntentExecutor` implementations that match on the bare name must resolve the qualified one through `IDbModel.TryGetTableFromClientName`.
- **RESP write errors no longer name the table or the stored column**: `-ERR unknown column '<name>'`, `-ERR column '<name>': ...`, `-ERR cannot set primary-key column '<name>'` echo only the name the client sent.
- **LDAP refuses a connection over `MaxConnections` with `busy` (51)**, was `unavailableCriticalExtension` (12), which reports an unsupported critical control.
- **The LDAP decoder refuses an undefined search `scope` or `derefAliases`** (`protocolError`). Out-of-range values were cast silently, so `2^32` read as `baseObject`.

### Security — fourth review pass (LDAP, RESP)

- LDAP and RESP writes are bounded. A peer that stops reading parked the response write forever, holding its admission slot: 100 such sockets filled the cap. Pre-auth writes now end with the pre-auth deadline, and every write after authentication ends at the new `WriteTimeout` (default 1 minute) on `LdapWireOptions` and `RespWireOptions`. The connection closes and its slot is released.
- Pre-auth replies no longer echo large client strings. RESP's unknown-command reply caps the echoed name and arguments at 128 characters and replaces CR/LF so an argument cannot forge a second reply; LDAP's unsupported extended operation answers a fixed text instead of the request OID.
- LDAP `member` / `memberOf` reads run under the model's row ceiling with a total ORDER BY. A membership leg cut by the ceiling ends the search with `adminLimitExceeded` instead of serving a short value list.
- LDAP StartTLS sessions send close_notify and dispose the `SslStream` when the session ends. The stream was never disposed, so the peer saw a truncated TLS stream.
- LDAP bind passwords are wiped from every buffer they pass through: the message body after decode, the array that body outgrew, the connection read buffer, and the decoded copy on every bind path, including a listener with bind authentication disabled.
- LDAP: a malformed stored password hash fails the bind as invalid credentials, on the same decoy verification path as an unknown user, and logs a warning. It used to throw out of the bind.
- RESP: peers with no known address share one rate-limit bucket instead of each getting a fresh one.

### Fixed — fourth review pass (LDAP, RESP)

- RESP `MGET` groups keys by the resolved table, not its name, so `MGET` across two same-named tables in different schemas reads each table its own keys.
- RESP read lookups filter by read visibility before checking ambiguity: a name shared by two schemas resolves to the only readable one, and answers `unknown table` when neither is readable.
- LDAP `sizeLimitExceeded` is reported with a cap+1 sentinel: a search returning exactly the size limit is complete, and only an entry past it marks the result partial.

### Breaking — third review pass

- **S3 errors are mapped by condition code, not exception type.** Only a missing or unreadable address (`NOT_FOUND`, `ACCESS_DENIED`) answers `404`; a write conflict (`CONFLICT`, `EXCLUSION_VIOLATION`) answers `409 OperationAborted`; anything else (pool exhaustion, a disposed service, a database fault) answers `500 InternalError` and is logged at Error. Before, every `InvalidOperationException` and `BifrostExecutionError` became `404` and was logged at Debug. `DeleteObject` no longer answers `204` when the row is visible but nothing was deleted: a zero-row write is `404`, a conflict `409`, a fault `500`. `FileObjectSeam` tags its own not-found conditions with the new `BifrostExecutionError.NotFoundCode` (`NOT_FOUND`) instead of throwing `InvalidOperationException`.
- **S3 SigV4 requires every `x-amz-*` request header to be signed.** A request carrying an unsigned `x-amz-*` header (including `x-amz-content-sha256`, `x-amz-copy-source`, `x-amz-meta-*`) is refused with `403 AccessDenied`. Clients that sign with the AWS SDKs or rclone already do this.
- **S3 continuation tokens expire** after `S3Options.ContinuationTokenTtl` (default 15 min). The token format changed (`s3ct2`), so tokens issued before the upgrade are refused once.
- **Stored-procedure config is removed.** BifrostQL never loaded or executed stored procedures; the keys were accepted and did nothing. `sp-include`, `sp-exclude` and `stored-procedure-role` are now unknown `:root` keys, so a model that still sets one fails at load: delete them. `IDbModel.StoredProcedures`, `DbStoredProcedure` and the unused `MultiDbConfig` / `DatabaseFieldConfig` / `CrossDbJoinConfig` types are removed, and the `DbModel.FromTables` overloads lose their stored-procedure parameter. Nothing public replaces them; multi-database hosting stays on `BifrostMultiDbOptions`.
- **`Decimal` is sent as a decimal string** (`"19.99"`), not a JSON number, so values past a double's 15–17 digits keep every digit. Input still accepts a number or a string. Clients that read `Decimal` fields as numbers must parse the string. On `<table>Aggregate`, `_sum`/`_avg`/`_min`/`_max` over a decimal column are typed `Decimal` instead of `Float`. The proto schema maps `decimal` to `string`, so `@bifrostql/codegen` emits `string` for it.
- **Per-row `_agg` returns `AggregateNumber`, not `Float`,** written by the same rule as `<table>Aggregate`: `count` is a JSON integer, and `sum`/`avg`/`min`/`max` over a decimal or bigint column is an exact decimal string (`"1029.98"`); other numeric columns stay JSON numbers. Typed `Float`, a bigint SUM past 2^53 or a NUMERIC(38,10) SUM reached the client rounded. Clients that read `_agg` over a decimal or bigint column as a number must parse the string. On `<table>Aggregate`, a bigint column's `_sum`/`_avg`/`_min`/`_max` field is now `Decimal` instead of `Float`, for the same reason.
- **`@bifrostql/codegen` maps proto `bytes` to a base64 `string`** (was `Uint8Array`), matching what the server writes into JSON.
- **Binary transport:** a client that stops acking a chunked response loses only that response, not the connection. `ChunkSender.DefaultAckTimeout` is now 60 s (was 30 s) and is the default for `UseBifrostBinary(ackTimeout:)`, the `BifrostBinaryMiddleware` constructors and `ChunkSender`. When it expires the server drops the stalled response with a `CHUNK_ACK_TIMEOUT` Error frame and keeps the connection open (it used to close it). To wait as long as the consumer takes, pass `ChunkSender.NoAckTimeout`.
- **EAV `_meta` is capped per parent, and the cut is reported on a sibling `_metaTruncated: Boolean` field.** `_meta` returns at most `max-query-rows - 1` attributes per parent, windowed in SQL, the first in key order; before, it returned every attribute row however many there were. `_metaTruncated` is true for a parent that has more. `_meta` reserves no key: the earlier unreleased build marked a cut with `"__truncated": true` inside `_meta` and refused an attribute keyed `__truncated`, which failed the whole page. Clients that looked for that key select `_metaTruncated` instead.
- **S3 `ListObjectsV2` seeks in key order in SQL, and `S3Options.MaxListMaterialize` is renamed `MaxInMemoryListKeys`.** Each page orders by the object key computed in SQL (binary collation, so UTF-8 order on every engine) and reads `max-keys + 1` rows after the resume position, instead of loading up to 10,000 rows and sorting them in memory. The SQL key matches the server's key byte for byte for every key type the engine can render exactly; rows without a file are filtered in the same query. A bucket whose keys sort in SQL lists completely at any size, and a full walk hands each row to the server about once. On SQLite in memory, page 1000, a full walk of 1000/5000/9999 rows went from 16/773/2678 ms to 10/80/183 ms. Without an index on the key expression the database computes it for every row on each seek; the S3 guide gives the index statements for PostgreSQL, MySQL and SQL Server (on PostgreSQL 16 the index took a 9999-row walk from 163 ms to 117 ms). **Float-key buckets still sort in .NET, bounded by `MaxInMemoryListKeys`**: SQL Server `float`/`real`, SQLite columns with REAL affinity, MySQL `FLOAT`, and decimals with a declared scale above 28 have no exact text in SQL, so the server picks the strategy from the key type when it loads the model: each page reads the bucket's keys (file rows only), formats them in C#, and sorts them, as every bucket did before. Such a bucket with more than `MaxInMemoryListKeys` file rows (default 10,000, narrowed by `max-query-rows`) is refused with `InvalidArgument`, never listed short. Rename `MaxListMaterialize` to `MaxInMemoryListKeys` in your `S3Options` setup; it no longer bounds buckets whose keys sort in SQL, and a value below 1 now fails at construction. A page with a delimiter runs at most 32 seeks and may come back short, even empty, with `IsTruncated=true`. Float keys need PostgreSQL 12+ and MySQL 8.0.14+; no other version floor.
- **`TreeSyncStateLoader.LoadAsync` takes an open `DbConnection`** instead of an `IDbConnFactory`; tree-sync now loads its diff inside the write transaction.
- **The AppMetadata, Blob and SavedObjects mounts inherit the endpoint's `DisableAuth`** through `MountAuthRequirement`. An anonymous endpoint now serves them anonymously unless `RequireAuth = true`; with no identifiable endpoint they fail closed.
- **Local auth keeps server-side sessions.** Cookies issued before the upgrade carry no session id, so every user signs in again once. Sessions end after 15 idle minutes by default (8 h absolute is unchanged). A role, tenant or household change ends the user's sessions instead of updating them.
- **`AddBifrostLocalAuth` needs DDL and write rights** for its `_bifrost_auth_*` tables, created at host start. Missing rights fail the start, not the first login. Register your own `ILocalAuthStateStore` to keep them elsewhere.
- **Local password hashes use PBKDF2-HMAC-SHA512 at 210,000 iterations** (2.1× the work per login). Existing hashes upgrade at the next sign-in.
- **`LocalAuthOptions.PasswordHashIterations` below 210,000 fails at startup** (was below 100,000). `MinPasswordHashIterations` now equals the OWASP figure, so configuration can no longer weaken the default. Tests that need cheap hashing pass an `IPasswordHasher<string>` to the `LocalUserStore` constructor.
- **Local auth requires a TOTP second factor by default** (`LocalAuthOptions.RequireMfa = true`; PCI DSS 8.4.2 / 8.5.1, HIPAA 164.312(d)). `AddBifrostLocalAuth` now fails at startup unless you either set `MfaKeyRef` (e.g. `"config:mfa"`) and register an `IRootKeyProvider` plus a durable `IDataEncryptionKeyStore` to seal the secrets, or opt out with `RequireMfa = false` (or require it only for some roles with `RequireMfaForRoles`). With MFA on, `POST /auth/login` returns `200` `{"status":"mfa-required","challenge":...}` with no cookie for an enrolled user, who finishes at `POST /auth/mfa/verify` with a code or recovery code; a user not yet enrolled gets `200` `{"status":"mfa-enrollment-required"}` and a session that reaches only `/auth/mfa/enroll`, `/auth/mfa/enroll/confirm` and logout (the binary WebSocket closes and a `/_chat` stream ends on it). Login clients must handle the `200` bodies. `POST /auth/password` for an enrolled user also needs `code` or `recoveryCode`. New endpoints: `/auth/mfa/enroll`, `/enroll/confirm`, `/verify`, `/disable`, `/recovery-codes`, and `{AdminPath}/reset-mfa`. Sessions record `amr` (`pwd`, `otp`, `recovery`) as claims. `ILocalAuthStateStore` gains MFA and challenge methods, so a custom store must implement them; two new tables, `_bifrost_auth_mfa` and `_bifrost_auth_mfa_challenges`, and two new `_bifrost_auth_sessions` columns (`amr`, `mfa_pending`) are created at host start. A development database whose sessions table predates them must drop `_bifrost_auth_sessions` once.
- **OData refuses Basic credentials on plain HTTP** with 403 ("Basic credentials are accepted only over HTTPS.") before reading them. Set `ODataOptions.AllowCleartextBasicAuth` to opt out (off by default; a startup warning when on). `X-Forwarded-Proto` counts only when the host configures ForwardedHeaders.
- **A read-denied table answers like a missing one** on RESP (`-ERR unknown table`, was `-NOPERM`), pgwire (42601 `relation "<name>" does not exist.`, was 42501), LDAP (`noSuchObject`, and subtree searches skip denied families; was `insufficientAccessRights`) and gRPC (UNIMPLEMENTED "Method is unimplemented.", was INVALID_ARGUMENT / PERMISSION_DENIED). OData, MCP, S3 and feeds already matched and are now pinned. GraphQL and the binary transport still differ: the schema is not filtered per identity.
- **SQL Server `timestamp` / `rowversion` columns are row versions, not date-times.** They are exposed as base64 binary, left out of insert input, and usable as a `concurrency-token`. Postgres, MySQL and SQLite `timestamp` keep their date-time meaning.
- **Field-encryption key APIs are async.** `IDataEncryptionKeyStore` has only `LoadAsync`/`StoreAsync`, so custom key stores must implement them. `EnvelopeKeyManager` key methods are `*Async` (`GetDataKeyAsync`, `RotateAsync`, …), `CryptoReadProjector` is built with `CreateAsync`, and `TableReadChain.For` is `ForAsync`. A key version minted by another process is picked up within about a second.
- **`RowScopeCompiler.Compile` takes an `ITypeMapper`**, so row-scope comparisons convert context values by the column's dialect type.
- **`AddBifrostMcpTools(Stream)` is replaced by `AddBifrostMcpTools(Func<CancellationToken, Task<Stream>> openStream, string description = "stream")`.** The removed overload copied the whole stream synchronously inside the source's constructor, at registration. The factory runs once, when the document loads at host start, and the loader disposes the stream it returns. `StreamDeclarativeToolDocumentSource` takes the same factory. Migrate `AddBifrostMcpTools(stream)` to `AddBifrostMcpTools(_ => Task.FromResult(stream))`, or better, open the stream inside the factory.
- **Declarative MCP tool documents load at host start, with async I/O.** `AddBifrostMcpTools` no longer reads the document; a missing or malformed one fails `StartAsync` instead of the registration call. `IDeclarativeToolDocumentSource.OpenRead()` is now `OpenReadAsync(CancellationToken)`, `DeclarativeToolDocumentLoader.Load()` is `LoadAsync(CancellationToken)`, and `DeclarativeToolDocument` is no longer a DI service: resolve `DeclarativeToolDocumentProvider` and await `GetAsync`.
- **A `DbSavedObjectStore` table name must be `_bifrost_saved_objects` or start with `_bifrost_saved_objects_`.** Any other configured name (including `_bifrost_saved_objectsx`) throws `ArgumentException` at construction. Rename a custom table, for example `_bifrost_saved_objects_tenant_a`.
- The SQL Server metadata tables (`_bifrost_config`, `_bifrost_app_metadata`) are hidden from every served model, except `_rawQuery`, which runs caller SQL and is opt-in (`raw-sql: enabled`) and role-gated (`raw-sql-role`). They sat in the served database, so a client could read or rewrite the tenant, soft-delete and policy metadata of the API it was calling. `DatabaseMetadataSource` and `DatabaseAppMetadataSource` now refuse a configured table name outside those families (breaking for custom names: rename the table to the family name or the family name plus `_`, e.g. `_bifrost_config_staging`). A family is the exact name or the name followed by `_`, so a user table such as `_bifrost_configuration` stays served.

- **gRPC: the gRPC routes answer only on `GrpcWireOptions.Port`, and that port serves only gRPC.** A gRPC call on any other listener, and any non-gRPC path (`/graphql`, OData, S3, …) on the gRPC port, gets HTTP 404. Hosts that reached gRPC through their main HTTPS port must point clients at the gRPC port.
- **gRPC status changes:** an authorization denial on `List`/`Stream`/writes is UNIMPLEMENTED "Method is unimplemented." (was PERMISSION_DENIED), so it answers like a table the caller cannot see; a write conflict (unique-key collision) is ABORTED (was INTERNAL); an `Update` with no non-key column is INVALID_ARGUMENT (was INTERNAL); protobuf framing that does not parse is INVALID_ARGUMENT (was INTERNAL with an Error log).
- **pgwire: portals close at `Sync` and on a simple query,** the end of the implicit transaction as in PostgreSQL. A row-limited `Execute` resumes only inside the same `Sync` batch; a later `Execute` of the portal answers 26000. Named prepared statements still live for the session.
- **pgwire: `SELECT *` omits read-denied columns,** and naming one answers 42703 `column "<name>" does not exist`, like a missing column (was 42501).
- **`ILocalAuthStateStore` has three new members** a custom store must implement: `RebindSessionCredentialStampAsync`, `ClearExpiredLockoutAsync` and `ClearFailuresUnlessLockedAsync`. The two clears are conditional: each deletes the lockout row only while it is still the one the caller checked, and says whether it did.
- **`LocalUserStore.VerifyCredentialsAsync` no longer rehashes.** The login endpoint (`POST /auth/login`) upgrades the hash after its lockout check. Nothing public replaces the old side effect: a host that verified credentials directly and relied on the upgrade signs users in through the endpoint.
- **`LocalAuthOptions.PasswordHistoryCount` counts the passwords before the current one.** N=4 refused the current password and only three before it; it now refuses the current one and the four before it (PCI DSS 8.3.7), so the history keeps N+1 hashes.
- **`LocalAuthOptions.SessionLifetime` and `LockoutDuration` above 3650 days (`LocalAuthOptions.MaxDuration`) fail at startup.** A larger value overflowed `DateTimeOffset` at the first sign-in or lock.

### Security — third review pass

- S3 listings project only the key and file columns the caller may read (via `SchemaReadVisibility`). A read-denied file column used to make the whole bucket fail while `ListBuckets` still showed it; now its objects are left out and the readable file columns list. A bucket whose key column or every file column is read-denied is hidden from `ListBuckets` and answers `NoSuchBucket`.
- S3 SigV4: an unsigned `x-amz-copy-source` could be added to a captured signed `PutObject` and replayed as a `CopyObject`. Every `x-amz-*` header must now be signed (see Breaking).
- S3 continuation tokens carry their issue time inside the MAC and expire (see Breaking).
- OData Basic refunds the attempt slot of a login whose password verifies, on both the per-source and per-account window. The caps now count only failures, so Power BI or Excel paging past 100 requests a minute is no longer refused with `429`, and a third party can no longer fill a user's account window from that user's own traffic. `ProtocolAuthAttemptLimiter` gains an atomic refund that only credits the window the slot was taken in.
- gRPC: the gRPC routes used to answer on every Kestrel listener that spoke HTTP/2, bypassing the gRPC port's loopback bind, TLS requirement and connection cap, and the gRPC port ran the whole host pipeline. Both directions are now refused by the accepting socket's local port, never the `Host` header. Registering the adapter also no longer unbinds the host's own URLs (`UseUrls`, `ASPNETCORE_URLS`): Kestrel drops them once a listener is declared in code, so they are now carried onto the server alongside the gRPC listener.
- gRPC: an anonymous call to an unregistered method answered UNIMPLEMENTED while one to a real table answered UNAUTHENTICATED, listing the tables to a caller with no credential. Unregistered methods now authenticate first.
- pgwire: new `WriteTimeout` (default 60 s) bounds every post-auth write. A client that sent a query and never read the result held its connection slot forever.
- pgwire: new `MaxSessionStatementBytes` (8 MiB of SQL) and `MaxSessionPortalBytes` (32 MiB of suspended rows) cap per-session memory by bytes. The count caps alone left the bytes loose: 200 statements of up to 1 MiB of SQL each, and a full cached result on every portal. Over a budget, 53400 and the session survives.
- pgwire: a length field of 0x7FFFFFFF in a SASL response (pre-auth) or a Bind value overflowed its bounds check and let `ArgumentOutOfRangeException` escape the connection handler. Both now answer 08P01.
- pgwire: an `SSLRequest` after TLS is up is refused with 08P01 instead of starting TLS inside TLS.
- pgwire: SCRAM validates the GS2 header (`n,,` or `y,,`, no authzid) and requires `c=` to echo it; a mismatch is 08P01 even with a valid proof.

- Credential rate limits are reserved atomically. The shared per-source and per-account limiter (pgwire, RESP, LDAP, OData Basic, local login) read and incremented each window as two steps, so concurrent attempts overshot the cap; 32 simultaneous guesses against an account cap of 2 were all admitted.
- Local auth: password history orders by insertion, not by timestamp, so the last-four reuse check holds when changes share a clock tick.
- GraphQL variables refuse a JSON number token longer than 1,024 characters (`ExactNumericScalars.MaxNumberTextLength`) with 400 "The request body could not be parsed." before parsing it, and a `BigInt` value longer than that is refused as invalid. `ExactNumberInputsJsonConverter` handed an all-digit token of any length to `BigInteger.Parse`, whose cost grows faster than the digit count, so the parse was bounded only by the request body size.
- The saved-object table is never a GraphQL table. `_bifrost_saved_objects` (and any configured `_bifrost_saved_objects_*` name) was exposed as a GraphQL table when the store shared the served database, so every owner's saved objects were readable through it. It is now hidden from every served model, like the `_bifrost_auth_*` tables. The exception is `_rawQuery`, which runs caller SQL and is opt-in (`raw-sql: enabled`) and role-gated (`raw-sql-role`): a caller allowed to use it can still `SELECT` these tables.
- LDAP: new `MaxMembershipValuesPerSearch` (default 10,000) caps member/memberOf values across one search; over it the search ends with `adminLimitExceeded` instead of cutting values.
- Local auth: logout, password change, disable, delete and admin action (`POST /auth/admin/revoke-sessions`) revoke sessions server-side; `MaxConcurrentSessions` caps them.
- Local auth: an account locks after 10 consecutive failed logins for 30 minutes (`LockoutThreshold`, `LockoutDuration`; null waits for `/auth/admin/unlock`). This is separate from the rate limiter.
- Local auth: `/auth/password` enforces at least 12 characters with a letter and a digit, refuses the current password and the 4 before it, and supports opt-in `MaxPasswordAge`.
- Local auth: sign-in, logout, lockout, password and session events go to an audit trail (`IAuthAuditSink`, log category `BifrostQL.Audit.Authentication`) with no secrets.
- Blob and chat-media size caps are measured in the database (`DATALENGTH` / `LENGTH`) before the value is read.
- New guide: [Compliance controls](/BifrostQL/guides/compliance-controls/) maps HIPAA, SOX and PCI DSS requirements to shipped controls and names each gap.
- Local auth: a session ended by logout, an administrator, a password or privilege change, or expiry stops an open binary WebSocket (`/bifrost-ws`) at its next message, closing it with PolicyViolation, and stops a `/_chat` stream before its next tool call with a `session-ended` error. Both kept running on the identity checked when they opened. All three surfaces run the one check, `LocalAuthEndpoint.RevalidateSessionAsync`.
- Local auth: the login rehash replaces only the hash it just verified (`AND password_hash = @verifiedHash`), runs after the lockout check, and keeps the user's other sessions. A rehash racing a password change could overwrite the new password, and a locked account's password was still upgraded.
- Local auth: an unknown login and a stored hash below the configured iteration count spend the same PBKDF2 work as a current hash, so response time no longer tells an unknown account or a legacy hash apart.
- Local auth: a lapsed lock is cleared only while it is still the lapsed one, and `AccountUnlocked` is audited only when a row was actually deleted. A correct password or password change no longer clears a lock taken a moment after its own lockout check.
- Local auth: rate-limited login and password-change refusals (429) are audited as failed attempts with reason `rate-limited`, without the login name typed.
- Binary WebSocket transport (`/bifrost-ws`): every frame the server sends now has a write deadline (`UseBifrostBinary(writeTimeout:)`, default 30 s). A peer that stops reading is aborted and its connection slot freed, where before it held the slot for ever. A client that floods `ChunkAck`s, or `ChunkNack`s a sequence past the last chunk, is closed with `ProtocolError` instead of blocking the reader or growing server state. A reassembled upload stays charged against the 128 MiB per-connection reassembly cap until its request ends, so 16 concurrent 64 MiB uploads can no longer hold about 1 GiB. A refused first upload chunk no longer takes one of the 16 pending-upload slots. The read deadline now sends the `PolicyViolation` close frame before dropping the peer (it used to abort the socket first), and the read, write, close-handshake and ack deadlines run on the registered `TimeProvider` (the upload-reassembly and retransmit-buffer expiry still use the system tick count).

### Fixed — third review pass

- S3 `PutObject` bodies between Kestrel's 30 MB default and `S3Options.MaxBodyBytes` (64 MiB) failed with `500`. The endpoint now raises the request's `IHttpMaxRequestBodySizeFeature` to `MaxBodyBytes`.
- S3 `max-keys` and `X-Amz-Expires`, and OData integer `$filter` literals, parse with an explicit `NumberStyles` and the invariant culture, so the thread culture cannot change what is accepted.
- Two concurrent resumes of the same deferred undo no longer both run: one claims the change set under a lease and the other gets `CONFLICT`.
- Tenant, row-scope and writable-values comparisons convert context values by the dialect's column type, so Postgres `int4` or SQL Server `money` bind as numbers instead of strings.
- The MCP bearer token exchange is awaited and honours the tool call's cancellation; `CreateServerOptions` accepts an async `userContextProviderAsync`.
- Field-encryption keys load once at the start of a request on the async path, so a DB- or KMS-backed key store no longer blocks request threads. The wire adapters' pipe stream no longer offers blocking sync reads and writes.
- gRPC insert reports the real `AffectedRows` (0 when a trigger drops the row), and write events fire only when rows land.
- Numbers inside native JSON columns (Postgres json/jsonb, MySQL json) keep their exact text on read and write.
- Per-row `_agg` over a decimal column answers a value no decimal holds (SQLite text such as `'N/A'` in a DECIMAL column, or a SUM/AVG past decimal's range) with an `AggregateNumber` serialization error that names no cell data, as `<table>Aggregate` refuses the same values. It threw a raw `FormatException` carrying the cell text, or an `OverflowException`.
- A `Decimal` output field (a column read, or `<table>Aggregate`'s `_sum`, `_max` and the rest) whose cell no decimal holds is refused with a serialization error that names no cell data, through the conversion `_agg` uses. Before, text such as SQLite's `'N/A'` in a DECIMAL column answered `Unable to convert 'N/A' value of type 'String' to the scalar type 'Decimal'`, carrying the cell, and a double past decimal's range (SQLite `1e300`) threw a raw `OverflowException`.
- A number in a `JSON` column variable with more digits than a decimal or double holds (`0.1234567890123456789012345678901234567891`) is stored as sent. GraphQL.SystemTextJson's variable reader parsed it to a decimal, rounding it to 28–29 digits; `AddBifrostQL` now registers `ExactNumberInputsJsonConverter`, which keeps such a number as its own JSON token. `Float` and `Decimal` variables still accept it and round it as before. A host that builds its own `GraphQLSerializer` adds the converter to keep the fix.
- Tree-sync reads the existing rows under an update lock inside its write transaction, so a concurrent writer can no longer change the diff between load and write.
- Binary transport: Error frames carry a machine-readable `error_code` (protobuf field 13); the client requeues concurrency refusals by code. A stream no longer times out while its consumer still holds received chunks. Requests over 4 MiB are sent as chunks the server reassembles (up to 64 MiB); larger ones are refused before sending.
- edit-db: grouping reports truncation under any `max-query-rows`, including ceilings below 1001, and names the real group count.
- edit-db: a Boolean key, filter or field value other than true/false/0/1 is refused with a clear error instead of being read by truthiness.
- edit-db: a composite foreign key's header filter selects one parent row and filters on every FK column; the `cf` URL parameter adds a `_fk_tuple` form and still reads old links.
- edit-db and `@bifrostql/react`: grouping, sort, aggregates and number/percent formats read `Decimal` strings exactly.
- Local auth: a login, password-change or administration request whose body is not JSON (another content type, or an undecodable charset) answers 415 instead of 500.
- Local auth: the administration endpoints refuse a `userId` longer than 128 characters with 400 before acting; it could not fit the audit column, so the action ran and the audit write failed after it.
- Local auth: the email claim is the login column's stored value, not the caller's spelling of it under a case-insensitive collation.
- SQL Server: a tree sync's child read takes `WITH (UPDLOCK, HOLDLOCK)` instead of `WITH (UPDLOCK)`. The update lock covered only the children it read, and a concurrent child INSERT's foreign-key check takes a shared lock on the parent, which an update lock does not block, so a new child could land between the sync's diff and its commit. The key-range lock now holds it until the sync commits. The lock covers the range the read's plan scanned: an index seek on the foreign key locks that parent's key range, and a scan (no such index, or a small table) locks the whole child table, so every child insert on that table waits for the sync. PostgreSQL and MySQL are unchanged. A sync chosen as a deadlock victim (SQL Server 1205, PostgreSQL 40P01, MySQL 40001) reruns its whole transaction, up to three runs, then fails with the last deadlock.

### Changed — third review pass

- EAV `_meta` reads a whole page's attributes in one query per 500 parents instead of one per row (1000 rows: 752 → 172 ms on SQL Server, 1099 → 132 ms on Postgres). New public seam `IBatchComputedColumnProvider`.
- Nested collections two or more levels deep restrict to the parent page's rows instead of every child of the root page (about 8–13× faster on a 3-level fixture).
- Parsed table policy and computed-column config are memoized per table and invalidated on any metadata write (about 48 µs → 0.5 µs per lookup).
- `DbTable`, `ColumnDto` and `DbModel` copy a plain dictionary handed to `Metadata` in an initializer instead of wrapping it, so a later write through the caller's reference no longer reaches the object (it used to, without invalidating the memo above). Write through `.Metadata` instead.
- GraphQL gains a root field `_maxQueryRows: Int!`, the model's row ceiling (`max-query-rows`, default 10000). edit-db grouping reads it with the schema and sizes its window from it (`min(1000, ceiling - 1)` groups, plus one sentinel group) instead of sending a second aliased GROUP BY shifted by `offset: 1` to infer the ceiling, so a grouped read is one statement again.
- edit-db: nullable text fields have an explicit "Set NULL" control in the form and grid cell, so clearing a field saves `''`.

### Breaking — second review pass

- **`BigInt` is sent as a decimal string.** The scalar now writes every value as a string; input still accepts a number or a string. A JSON number past 2^53 rounds in every browser's `JSON.parse`, so a bigint key shown or sent back could name a different row. Clients that read `BigInt` fields as numbers must accept strings. `Decimal` now follows the same rule (third review pass). `@bifrostql/codegen` maps 64-bit proto integers to `string` to match.
- **SQL Server `numeric`, `money` and `smallmoney` map to `Decimal`** (were `String`). Clients sending string literals for these columns must send numbers.
- **`UseBifrostHttp3` binds `127.0.0.1` by default.** Set `BifrostHttp3Options.ListenAddress` (Host key `BifrostQL:Http3:ListenAddress`) to widen it.
- **NATS CDC publishes through JetStream** and waits for the ack. It needs a stream bound to `bifrostql.>`; without one the publish fails as transient.
- **Validation patterns** run on the linear-time regex engine, fully anchored, compiled once. Patterns with lookaround or backreferences are rejected as invalid.
- **Removed options:** LDAP `MaxOutstandingOperations` (it was never enforced); the unused logging options `EnableConsole`, `EnableFile`, `MinimumLevel`, `FilePath`.
- **Implementers:** `IWorkflowDataExecutor` gains `TransitionAsync` and cancellation tokens; `IWorkflowRunner.RunAsync` takes an optional token. `BifrostEngine`'s constructor drops its transformer and observer parameters, and `BifrostRequest.RequestServices` is required.
- **`_rawQuery` past `raw-sql-max-rows` fails** instead of returning a cut list. The field is a bare list with no place for a truncation flag.
- **`max-query-rows` below 2 is rejected at model load.** A ceiling of 1 made OData and gRPC `List` return empty pages with no continuation.
- **Refused instead of answered wrong:** relationship filters, `_agg` paths and many-to-many collections over a composite key (they joined on one column pair); `_agg` below a nested link; a query intent with two single links to the same table (the second overwrote the first); tables whose generated GraphQL names collide (`orders_aggregate` next to `orders`).
- **`DbSavedObjectStore`** creates `NVARCHAR(128)`/`VARCHAR(128)` key columns so it works on SQL Server and MySQL; ids over 128 characters are refused. Existing tables are not migrated. Saved objects are capped at 1000 per owner (507) and 512 KiB per PUT (413).
- **Continuation tokens** (gRPC, OData, S3, RESP, LDAP, feeds) issued before this release are invalid once: the identity fingerprint they bind changed.
- **`@bifrostql/react`** (experimental): the query cache key includes the endpoint; `buildGraphqlQuery` returns `{ query, variables }` and sends filters as a typed `$filter` variable; diff refuses a key change; `useBifrostSubscription` is marked unsupported.

### Security — second review pass

- **`_rawQuery` is read-only.** It runs in a transaction that is always rolled back: read-only on PostgreSQL and MySQL, `query_only` on SQLite. SQL Server also parses the text and accepts one batch with one `SELECT` and no `INTO`. The lexer follows each engine's quoting (`$tag$`, MySQL backslash escapes).
- **Four-eyes approval** compares one identity (the policy subject) on both sides; `user-audit-key` no longer changes who counts as the requester.
- **Deferred `undo`** is scoped to the caller's tenant; another tenant's change set answers not found. The approval queue shows a change only to its requester and the table's approvers.
- **Local login** is throttled per source IP and per account before the password is checked. Sessions end 8 hours after login, and role, tenant and deletion changes apply within a minute. Weak hashes are upgraded on login.
- **pgwire** cleartext password auth and **OData** Basic auth are rate-limited per source and per account (OData: `MaxBasicAuthAttemptsPerSource` / `MaxBasicAuthAttemptsPerAccount` 100, `BasicAuthAttemptWindow` 1 min, 429 over the cap). Every limiter stores account keys hashed.
- **`bifrost serve`** no longer sends any-origin CORS headers and accepts only loopback Host names.
- **`BifrostQL:DevIdentity`** refuses to start outside Development and ChatDemo.
- **gRPC** Get, List and Stream return only columns the caller may read. RESP and pgwire shape errors on a read-denied table answer exactly like the denial. `_dbSchema` hides a many-to-many bridge that names a hidden column. `@skip`/`@include` are honoured, so an excluded field is neither projected nor policy-checked.
- **`/_app-metadata`** with `RequireAuth` refuses a principal that projects to an empty identity, like `/_blob` and `/_saved-objects`. `/_blob` checks `MaxBlobBytes` before decoding base64; chat media is capped at `MaxMediaBytes` (16 MiB, 413).
- **Binary WebSocket:** grants resolve per message; the reassembly cap counts received bytes; a corrupt client chunk is not acked. Endpoint and connection faults return the same constant text as HTTP.
- **Prometheus** no longer shares scrape-cache entries between identities that differ only in a list claim. The `EngineMetrics` scrape marker can't be forged.
- **Desktop UI:** WordPress discovery errors no longer echo `wp config list` output, including `DB_PASSWORD`.
- Declared frame lengths (pgwire, LDAP, RESP) no longer pre-allocate before the bytes arrive; pgwire refuses `$N` above 32767.

### Fixed — second review pass

- **Writes:** post-commit observers and workflows fire only when a row changed, on single, batch and filtered updates. A client abort during a batch rolls back and surfaces as cancellation. In-transaction hooks and workflow runs get the request token; a workflow is cancelled on client disconnect.
- **Workflow `transition`** writes only the key and the state column, and only while the row still holds `from`; a concurrent change fails with `conflict`. Tables with computed or blind-index columns no longer fail every transition.
- **Encrypted columns:** declared validation rules run on the plaintext; the re-encryption sweep no longer overwrites a value written after it read the row.
- **Deferred changes:** timestamps read as UTC on every host time zone; the review queue works without tenants. A blank `tenant-context-key` fails fast in the outbox and deferred hooks.
- **Retention** skips and counts poison rows (`RowsFailed`, `SweepsFailed`) and drains its backlog in one pass (up to 10,000 rows). **TreeSync** honours client aborts.
- **Reads:** one link or `_agg` under two aliases returns each alias's own data; nested collections page with a primary-key tie-break; `_table` filters support `_eq: null`, share the table fields' operators and casts, and page by key.
- **SQL Server:** PIVOT over `bit` and other non-text columns; tables whose names need quoting (`report.v2`) load identity and computed flags. **SQLite:** schema PRAGMAs bind the table name.
- **Model:** links are named clear of columns; bad relationship keys are reported, not dropped; the metadata many-to-many reverse link works and two junctions between one pair both produce links. `policy-row-scope` and `ldap-base-dn` are validated with the runtime parse. Feed, LDAP, retention and chat timestamps share one date/time type list.
- **gRPC** delete reports the real affected-row count. **RESP** `RESET` re-arms the pre-auth deadline; an ambiguous bare name in `SCAN MATCH` is refused. **S3** ranged GETs fetch only the range and unranged GETs stream (`IStorageProvider.OpenReadRangeAsync`, default member).
- **Binary client:** a request over 4 MiB is refused before sending; a 1002 close no longer replays in a loop; requests past 16 per connection queue; `stream()` yields payload bytes only and acks on consume. The never-supported cross-reconnect resume is removed: after a reconnect, queries are re-sent, mutations are refused.
- **Desktop UI:** opening a SQLite file connects the server to it; Quick Start offers every schema the host serves; SQL batches keep `BEGIN…END` bodies and stop on error; bridge requests run concurrently and a timeout cancels the query on the host; vault SSH tunnels stop when their connect fails or is replaced; designer saved queries map DB names to GraphQL names, so a second schema's table is no longer queried by mistake.
- **edit-db:** grouping applies the grid's header and column filters, reads at most 1,000 groups and says when it cuts off; BigInt group keys sort numerically and BigInt columns can be summed; the "number" and "percent" formats show BigInt exactly. JSON column values past 2^53 keep their digits in the content panel and on save. The date filter takes each day boundary's own UTC offset (DST days), and date-only columns show their own day. The edit form saves NULL as NULL, and tabbing through a NULL cell stages nothing. Drill grids keep their own filters, and use the flat filter path only when the join references the parent's single-column key. Form navigation stays inside a subform's parent. Form and subform deletes ask for confirmation and show failures. An M2M pick attaches once. Composite foreign-key columns get no first-column-only dropdown. A failed FK preview shows an error, not "Record not found". Quick search keeps other URL state. The edit dialog no longer reuses a record cached with other columns.
- **edit-db CSV export** leaves a numeric literal (`-5`, `+12.50`) alone instead of prefixing an apostrophe.
- **`@bifrostql/react`:** BigInt columns sort and aggregate exactly; edits made during a save are kept; composite keys identify rows; URL page size is clamped to the configured options.
- Removed the unreachable stored-procedure and cross-database resolvers.

### Changed — second review pass

- pgwire flushes once per result and parses each statement once. LDAP resolves `member`/`memberOf` only for returned entries. The outbox drains a backlog without waiting, held events release in bounded set-based batches, and the mutation transformer chain stops at the first refusal (only its errors come back). The binary receive buffer is pooled. Chat connector tools are built once per model.

### Fixed — tables with the same name in two schemas

Several places looked a table up by its bare DB name, so a database with the same table name in two schemas crashed at load, bound to the wrong table, or could not address one of them.

- **Model load:** WordPress and Drupal detection, and the synthetic foreign keys they add, no longer throw "An item with the same key has already been added" for two sites in two schemas. Each schema's tables get their own metadata and links.
- **GraphQL names:** an emitted table name always wins over a `schema_name` alias of another table, and an alias two tables share resolves to neither. The schema that gets no alias is `schema-prefix-default`, not a hard-coded `dbo`.
- **Lookup-table enums:** enums are keyed by schema and table, so a same-named lookup table in a second schema no longer fails the endpoint or rewrites the other table's filters. A bare `enum-ref` resolves in the column's own schema first; if two other schemas both define it, schema build fails and asks you to qualify it as `schema.table`.
- **Name-based relationships:** a parent inferred from a column name is looked up in the child's schema first, and is not inferred when two other schemas both define it.
- **Nested links:** a link two levels below a role-named link (`orders { billing_address { countries } }`) resolves from the parent's table instead of failing with "A requested field does not name a queryable table". A link or `_agg` nested under a collection now reads its key from its own parent row; before, a parent past the first could get another parent's related record.
- **MCP:** `describe_table`, table resources and every data tool accept `schema.name`. A bare name two readable tables share is refused and the prompt lists the qualified names.
- **Feeds:** the route and a scoped token's allow-list entries resolve to a table the same way, and the scope check compares the resolved table, not the route text. A bare name two schemas share is a not-found.
- **Desktop UI:** Copy DDL and Edit-as-query send `schema.name`. The DDL bridge resolves DB names only; a GraphQL name is now a not-found.
- `EnumTableConfig.MetadataKey` moved to `MetadataKeys.Enum.Table` (the key is still `enum`). `IQueryField.ToSqlData` takes the parent's `IDbTable?` instead of the parent field.

### Fixed — every front door reports a read the row ceiling cut, instead of truncating it

`max-query-rows` clamps every LIMIT inside SQL generation. Adapters that paged or capped a read set `Limit = page + 1` themselves and compared the row count with their own page, so they never saw that clamp: under a ceiling at or below the page, the database returned the ceiling, the count never passed the page, and a cut answer read as complete. Each surface now takes its LIMIT, page and "more" test from one shared window that applies the same clamp the SQL does, and reports a cut in its own envelope. The page is at most one below the ceiling, so the probe row still fits; a surface with a fixed cap therefore refuses one row earlier than before at the defaults.

- **pgwire:** a `SELECT` with no `LIMIT` now returns up to the ceiling instead of 100 rows. A result the ceiling cuts fails with SQLSTATE `54000` and `result exceeds the server row limit; add a LIMIT clause`, on both the simple and extended protocols.
- **OData:** under a ceiling below `$top`, the page narrows and still carries a `@odata.nextLink`. `$top=0` no longer emits a nextLink that resumed at the same offset forever; `$top=0&$count=true` still counts. A `$expand` collection the ceiling cut is refused with the existing fan-out 400.
- **gRPC:** `List` mints a page token from a probe row instead of "the page came back full", so a ceiling no longer ends paging early or hands out a token to an empty page. A `Stream` cut by its page size or the ceiling sets the response trailer `bifrost-truncated: true`; a complete stream carries none.
- **RESP:** `MGET` and `EXISTS` with more keys for one table than the default window no longer answer nil / uncounted for the keys past row 100. A batch over the ceiling is refused: `ERR too many keys for one table: <n> requested, at most <ceiling> per command`. `SCAN` pages under a ceiling below `COUNT` instead of returning cursor `0` after the first page; a ceiling of 1 is refused.
- **LDAP:** under a ceiling below `SearchBatchSize`, a search no longer ends each family after one short batch (unpaged: partial result with `success`; paged: the empty last-page cookie). A ceiling of 1 is refused with `adminLimitExceeded`. `SearchBatchSize` now means rows consumed per round trip; each fetch reads one more.
- **S3:** a listing over the scan cap is refused instead of reporting `IsTruncated=false` on the first 10,000 keys. The effective cap is `min(MaxListMaterialize, max-query-rows - 1)`.
- **Prometheus:** grouped aggregates carried no LIMIT and were cut to 100 groups before the cardinality check, so a metric over its bound was emitted partially and never marked capped. The collector now probes one past the bound and caps the metric; the effective cap is `min(cap, max-query-rows - 1)`.
- **GraphQL `_agg`:** the per-row aggregate statement read the parent table under its filter but not its window, so `orders(limit: 100) { data { _agg(...) } }` grouped every matching order. It now reads the same paged window as the root select (filter, sort, offset, limit). Root aggregates gain the window's ORDER BY.
- **MCP:** `aggregate` and declarative query tools take their truncation flag from the same window.

### Fixed — SQLite BOOLEAN and BIT columns read as booleans

A SQLite column declared `BOOLEAN` or `BIT` stores 0/1 and the driver returns it as an integer. The schema advertises it as `Boolean`, and the stock scalar rejected the integer, so every read of such a column failed with `Unable to convert '1' value of type 'Int64' to the scalar type 'Boolean'`. The `Boolean` scalar now maps 0 and 1 to `false` and `true`. Any other integer still fails the field rather than being coerced.

### Changed — the binary transport copies less per frame

- A binary response used to be copied about four times on its way to the socket, and a received
  payload twice. `BifrostMessage.ToBytes` now sizes the frame first and writes into one array,
  wrapping the payload without copying it. `FromBytes` keeps the array the parser already made.
  Result JSON is serialized through a pooled buffer instead of a growing `MemoryStream`. Measured
  allocation per `ToBytes` of a 1,000-row result: 1,549 KB to 262 KB.
- The server now writes the payload as the last field of a frame. A payload of 16 KiB or more goes
  out as a second fragment of the same WebSocket message, after the other fields, so it is never
  copied into a frame-sized array. Chunked results are cut straight from those two parts instead of
  from a serialized copy of the whole result. Protobuf readers accept fields in any order, and both
  shipped decoders (.NET `BifrostMessage.FromBytes`, `@bifrostql/binary-client`) already did; a
  custom client that reads one `ReceiveAsync` as one message must loop until `EndOfMessage`.
- Transport bench allocation per end-to-end 10,000-row query (process-wide, client included): 62 MB
  to 30 MB (HTTP allocates 23 MB); 1,000 rows: 3.4 MB to 3.0 MB.

### Changed — edit-db formats grid cells from a per-column formatter

- edit-db built a new `Intl.NumberFormat` for every number and percent cell, called
  `Date.toLocaleString` for every `DateTime` grid cell, and re-resolved each column's display
  format and enum labels per cell. Each column now gets one compiled formatter (`columnFormatter`),
  cached on the column object, and the grid's cells call it. Output is unchanged. Measured median
  per cell over a 1,000-cell page (`EDITDB_PERF=1` timing test, jsdom): number 273 → 7.2 µs,
  percent 603 → 9.3 µs, datetime column 65 → 28 µs, `DateTime` grid cell 26 → 12.6 µs.

### Changed — the binary transport runs requests concurrently

- One `/bifrost-ws` connection served one request at a time: a slow query held up every request
  behind it, and a request sent while a chunked response was in transit was refused with "A
  chunked response is in transit". The connection now has one reader, which routes each
  `ChunkAck`/`ChunkNack` to the transfer its `request_id` names, and one serialized writer, so
  requests run concurrently and their frames interleave. A connection runs at most
  `BifrostBinaryMiddleware.MaxConcurrentRequestsPerConnection` (16) requests; one past that, or one
  reusing the `request_id` of a request still in flight, is refused with an `Error` frame. Each
  message now runs in its own DI scope instead of the upgrade request's, so a scoped service (a
  grant resolver and the `DbContext` it reads) is no longer shared across a connection's requests.
  A client `Close` lets requests still executing send their answers before the server closes.
- Breaking: `ChunkSender.SendChunkedAsync` is removed. `ChunkSender.StartTransfer` returns a
  `ChunkTransfer`, whose `RunAsync` sends the chunks and waits for the acks handed to it through
  `Acknowledge`; it never reads the socket.

### Fixed — unique violations recognized by driver code

- A database error whose text quoted a uniqueness phrase was reported as `CONFLICT`. Drivers quote
  the caller's value in other errors (PostgreSQL 22P02, MySQL 1366, SQL Server 2628), so a value
  reading "duplicate key" turned an invalid-value or truncation error into a conflict, and the
  operation-id claim treated any such error as a lost claim. `BifrostExecutionError.IsUniqueViolation`
  now reads the driver's code: PostgreSQL `23505`, MySQL error 1062, SQL Server 2627/2601, SQLite
  extended code 2067/1555. An exception that is not a `DbException` is never a unique violation.
- A workflow step was reported as `conflict` when its error text contained BifrostQL's own conflict
  message, so a value quoting that message failed its step as a conflict. The runner now reads the
  `CONFLICT` error code. `IBifrostWorkflowExecutor` errors keep their joined message and now carry
  the GraphQL error (the conflict, when there is one) as `InnerException`.

### Security

- A caller whose roles included `admin` bypassed every policy grant, row scope, column deny and
  state-machine role check, and saw encrypted columns in plaintext, whatever the model said:
  the role was hard-coded at every seam. An identity provider issues `admin` for its own
  administrators, so any such login was a BifrostQL superuser. Constructor arguments on the
  policy transformers changed only the two seams that read them, and the documented escape hatch
  (registering them with a role nobody holds) left the rest open. No role bypasses policy now
  unless the model names one in `:root { policy-admin-role: <role> }`, which the load stamps onto
  every table so every seam reads the one declaration; a table declaring a different value fails
  model load. The state-transition audit row passes policy as the engine, through an in-process
  marker no request can supply. Breaking: `MetadataKeys.Policy.DefaultAdminRole` is removed;
  `PolicyEvaluator`, the policy and state-machine transformers and the row-capability and
  transitions providers lose their `adminRole` constructor parameter; `PolicyEvaluator.IsAdmin`
  takes the table policy (or a role) and `HoldsAnyGrant` the admin role;
  `StateMachineRoleGate.CanUseTransition` takes the admin role. A model that relied on `admin`
  adds `:root { policy-admin-role: admin }`.

### Added

- Operation ids. A table with `operation-id: optional` records an `insert`, `update`, `upsert`
  or `delete` that carries `_operationId` or an `Idempotency-Key` header: tenant, caller, id,
  table, verb, target key, input hash and result go into the hidden store named by
  `:root { operation-id-store: <table> }`, on the write's own transaction. A refused write
  leaves no record; a write without an id runs as before. An id on `sync`, `delta` or
  `updateWhere` is refused with `OPERATION_ID_UNSUPPORTED`. Model load checks the
  store exists, is `visibility: hidden`, carries every column and has a primary key or unique
  index over exactly `(tenant, caller, operation_id)`. See the mutations guide.
- Operation-id replay. A retry with the same id and the same request answers with the
  recorded result, generated key included, and runs no SQL write, transformer or hook. The
  retry still passes the table's policy for its verb, checked against the column names the
  policy declares, so a caller who lost the grant gets `ACCESS_DENIED`; an `upsert` retry must
  pass both the create and the update check.
- Operation ids on `_batch` and `save`. One id covers the whole batch or saved tree: the
  actions or nodes and the record commit in one transaction, so a failed batch leaves no record,
  and a retry answers the recorded result without a second write. A batch with an id runs row
  by row, never on the bulk path. A `save` whose tree reaches an `approval` table is refused with
  `OPERATION_ID_UNSUPPORTED`.
- Concurrent operation ids. Two requests with the same id at the same time commit one effect:
  the second waits for the first to commit and answers as a retry would (the recorded result,
  or `OPERATION_ID_REUSED` for a different request) instead of a `CONFLICT` on the store.
- `OPERATION_ID_REUSED`. A known id sent with a different table, verb, target key or arguments
  is refused with this code and writes nothing, so a client can tell a reused id from a
  `CONFLICT` on its own data.
- `operation-id: required`. A table with this mode records a write that carries an id and
  refuses every write without one with `OPERATION_ID_REQUIRED`, writing nothing. The check runs
  on every write path, so `sync`, `delta`, `updateWhere`, file, custom-operation, chat plan and
  protocol adapter writes cannot write the table. Model load
  refuses `required` beside `retain`, `ttl`, `deferrable`, an `encrypt` column or a chat table,
  whose engines write without an id, and refuses `operation-id` on a hidden table.
- Operation ids need a caller with a user id. A write that carries an id from a caller without
  one is refused with `OPERATION_ID_ANONYMOUS` and writes nothing: such callers would share one
  id space, so one could be answered with another's recorded result.
- Operation-id store retention. A `ttl` on the store (`ttl: 30d after created_at`) bounds it:
  the retention purge deletes older records, and a retry of a purged id runs as a fresh write.
  Without a `ttl` the store keeps every record.

### Changed

- `HistoryErasure.BuildTrailPurgeSql` now takes the history table and the `entity` /
  `entity_id` values, so each comparison can follow the trail column's type. Callers outside
  BifrostQL pass the resolved history `IDbTable` and the two values they bind.
- The chat module uses the Anthropic C# SDK 13, which speaks Claude API version `2026-10-21`
  and sends the API key as `Authorization: Bearer` instead of `X-Api-Key`. A `Chat:BaseUrl`
  gateway or proxy that reads `X-Api-Key` must read `Authorization` instead. `BifrostQL.Core`
  now depends on `Anthropic` 13.x (Apache-2.0; 12.x was MIT), so a host that references
  `Anthropic` 12 directly must move to 13.

### Fixed

- On MySQL, three or more requests racing one operation id whose first attempt rolled back could
  answer one of them with `DATABASE_ERROR`: the two waiting claims deadlocked (error 1213). The
  claim the database rolls back now runs once more and answers from the recorded result.
  The victim is recognized by its driver code (SqlState `40001`/`40P01`, SQL Server error 1205),
  never by its text, so an unrelated error that mentions a deadlock is not retried.
- gRPC answered a write refused for its operation id with `INTERNAL`, a status clients retry.
  A write to an `operation-id: required` table now gets `FAILED_PRECONDITION` with
  `OPERATION_ID_REQUIRED: this write requires an operation id.`; `OPERATION_ID_REUSED` maps to
  `ALREADY_EXISTS`. The text is fixed per code and names no table.
- RESP and MCP answered the same refusal with `ERR internal error` and `execution_error`. RESP
  now replies `-OPERATION_ID_REQUIRED this write requires an operation id.` and MCP
  `OPERATION_ID_REQUIRED: this write requires an operation id.`; the other `OPERATION_ID_*`
  codes are named the same way.
- The binary WebSocket transport (`/bifrost-ws`) answered the same refusal with the bare GraphQL
  message, `This write requires an operation id.`, dropping the code the HTTP wire carries in
  `extensions.code`. It now sends `OPERATION_ID_REQUIRED: this write requires an operation id.`,
  and the other `OPERATION_ID_*` codes the same way; every other error keeps its GraphQL message.
- A `visibility: hidden` table's `retain` or `ttl` was not checked at model load, although the
  purge sweeps hidden tables. An invalid one (bad duration, missing or non-timestamp anchor)
  loaded and the purge skipped the table with an error on every pass. Model load now refuses it,
  as it does for an exposed table.
- A `computed-expr` column read through a relationship wrote its column references unqualified,
  so a many-to-many read whose junction shares a column name with the target (a surrogate `id`)
  failed with an ambiguous-column error, and any join could bind the name to the wrong table.
  Expression columns now qualify every column with the joined table's alias, as plain and
  `computed` columns already did. Breaking for third-party dialects: `ISqlDialect.LowerExpression`
  gains an optional `tableAlias`, and the `SqlDialectBase` hooks `LowerDateAdd`, `LowerDateDiff`,
  `LowerDatePart` and `LowerJsonGet` now take `(node, Func<SqlExpr, string> lowerOperand)` instead
  of `(node, IDbTable, SqlParameterCollection)`. Lower each operand with `lowerOperand(node.X)`.

- On PostgreSQL a write refused by an exclusion constraint (SQLSTATE `23P01`) or a foreign key
  (`23503`) answered `DATABASE_ERROR`, and one refused by a unique constraint (`23505`) answered
  `CONFLICT`, none of them naming the constraint, so a client could not say which rule the write
  broke. Exclusion violations now answer `EXCLUSION_VIOLATION` and foreign-key violations
  `FOREIGN_KEY_VIOLATION`, each with a constant message, and all three carry the constraint's name
  in `extensions.constraint` (`BifrostExecutionError.ConstraintName`). The statement and the values
  stay off the wire. SQL Server, SQLite and MySQL report no such SQLSTATE and are unchanged.
- A before-commit or in-transaction mutation hook was called for every table's writes on the per-row
  path, whatever its `AppliesTo` said, while the bulk-batch and filtered-update paths skipped it for
  the same table. The composites now call a hook only for a table its `AppliesTo` accepts, so both
  paths agree and a hook no longer needs to repeat the table check in its body. A hook that
  overrides `AppliesTo` to refuse a table its body still acts on stops running for that table;
  widen its `AppliesTo` to the tables it acts on.
- A retention erasure of a history-tracked row failed on PostgreSQL when the trail used the
  documented `JSONB` `entity_id` column: the trail purge compared it to a text parameter and
  PostgreSQL has no `jsonb = text` operator, so the purge rolled back and no tracked row could
  expire. The purge now compares each trail column in its own type.

- Retention deleted a row that changed between the expiry read and the delete: a session
  refreshed in that window was still expired, and a soft-deleted row restored in it was still
  hard-purged. Each delete now matches only while the anchor holds the value the read saw.
- SQL Server: a `DateTime` value was bound as `datetime`, which SqlClient rounds to 1/300 s.
  Since compatibility level 130 that rounded value no longer equals a `datetime2` column's, so an
  `_eq` filter or a key that includes a `datetime2` column matched no row, and a write stored the
  value rounded (`.1234567` became `.1233333`). Values now bind as `datetime2`. A comparison
  against a `datetime` or `smalldatetime` column casts the parameter to that type, so it still
  matches the value a client spells.
- A server operation whose writes touched two or more `undo-window` tables opened one deferred
  change set per write, so a reviewer could approve or undo half of an all-or-nothing operation.
  Every write in an operation now shares one change set.
- `HistoryErasure.Marker` was a public static field, so any `IMutationIntentExecutor` caller could
  place it in an intent's `UserContext` and have an authorized delete erase the row's whole
  change-history trail. It is now internal, like the other engine-only capabilities. Breaking for
  out-of-tree code that read it; there is no public replacement by design — erasure runs only from
  the retention engine.
- The tenant foreign-key check treated a foreign-key column left out of an insert as `NULL`. When
  the column has a database default, the database writes that default, so `account_id DEFAULT 2`
  let a tenant-1 insert reference tenant 2's account. An insert that leaves out a defaulted or
  computed foreign-key column is now refused with `ACCESS_DENIED` unless another column of the same
  key is `NULL`; send the value explicitly.
- An insert that supplies no columns (`insert: {}`, valid since default-aware inserts made every
  column of such a table optional) rendered `INSERT INTO t() VALUES()` and failed with
  `DATABASE_ERROR` on SQL Server, PostgreSQL and SQLite; a `_batch` insert of `{}` was silently
  skipped. Both now insert a row from the columns' defaults (`DEFAULT VALUES`, or `() VALUES()` on
  MySQL). A batch holding such an insert uses the per-row path. `ISqlDialect` gains
  `EmptyInsertValues`, with a default implementation.
- A mutation operation whose own code threw an ordinary exception (a `FormatException` from bad
  input) was reported as `DATABASE_ERROR`. It now fails with `OPERATION_FAILED`
  (`BifrostOperationContext.OperationFailedCode`) and a constant message, with the exception kept
  as the inner exception. A statement that failed earlier in the operation still names the error.
- A table whose `history-writer` names no registered writer refused each write with a message that
  held the schema-qualified table and every registered writer name. The client now gets a constant
  message ("The table's history writer is not registered, so the change was refused."), and the
  detail goes to the server log at Debug level through `BifrostErrorSink`.
- `transition-not-by` accepted an author column the client could write, so an author could store
  someone else's name and then approve their own row. It also compared the actor and the author
  case-sensitively, so a uuid read back in lowercase did not match an uppercase IdP subject. The
  named column must now declare `populate: created-by`, or model load fails (breaking for a model
  that named any other column). The comparison ignores case, and two uuids compare as values.
- On a host with more than one endpoint, `approve`, `undo` and the deferred review queue's reject
  failed with "Multiple BifrostQL endpoints are registered", because their replay intent named no
  endpoint; the change stayed pending. The replay also named its table by bare `DbName`, which is
  ambiguous when another schema holds the same name. Each endpoint's inputs now carry its own path,
  and the replay names that endpoint and the schema-qualified table. `ApprovalDecisionService`,
  `DeferredUndoEngine` and `DeferredReviewQueue` gain an optional `endpoint` constructor argument
  (source-compatible; recompile callers), and `IBifrostContext` gains `Endpoint`, which defaults to
  `null`.
- The pgwire, RESP and LDAP auth-attempt limiters stopped counting new keys once their tracking map
  held 20,000 live counters, so a peer that first filled the map from many addresses could then
  guess a fresh account's password without limit. A source or account the full map cannot track now
  counts against one shared window for its axis, under the same cap. During such a flood, new
  callers share that budget and may be refused; already-tracked sources and accounts are unaffected.

## 0.4.28 — 2026-11-09 (least-privilege logins and operations)

Tag `v0.4.28` · NuGet `0.4.740` · npm `@bifrostql/react` and `@bifrostql/types` `0.4.0`

### Added

- `BifrostOperationContext.LockRowAsync(table, key)` locks a row until the operation's
  transaction ends, so concurrent operations that read to decide what to write run one after
  another. It stays inside the caller's `tenant-filter` tenant, so a row of another tenant raises
  the same `LOCK_ROW_NOT_FOUND` as a missing one. On MySQL and SQL Server the attempt waits while
  that tenant holds the row, so the delay can show the row exists. On MySQL a caught
  `LOCK_ROW_NOT_FOUND` also leaves locks that hold up other writers and inserts until the operation
  ends. Read policy does not apply and the lock grants nothing. A dialect with no row lock (SQLite)
  is refused with `ROW_LOCK_UNSUPPORTED` rather than running unserialized.
- `BifrostOperationContext.QueryAsync` takes `sort` (`<column>_asc` / `<column>_desc`, as a
  generated field does), and `where` can test `BifrostOperationContext.NotNull` or
  `BifrostOperationContext.LessThan(value)`. A `null` value is now documented as IS NULL. See "Reading rows" and "Serializing on a row" in the Server Operations
  guide.
- `@bifrostql/react` rejects with `BifrostGraphQLError`, which keeps the server's
  `extensions.code` as `code` and the whole list as `errors`, so a client can tell a conflict from
  a denial without matching message text. `BatchError` gains `code`.

### Changed

- **Recompile operations.** `BifrostOperationContext.QueryAsync` gained an optional `sort`
  parameter. That keeps source compatible, but the method's binary signature changed, so an
  operation assembly compiled against an earlier BifrostQL fails with `MissingMethodException`
  until it is rebuilt.
- A database error inside a mutation operation now ends the operation on every dialect, even if the
  operation catches it, and so does a write the policy or the validator refuses. The operation's
  transaction rolls back, the client gets an error carrying the first failure's code, and no observer fires. On
  PostgreSQL a caught read failure used to return success while COMMIT silently rolled the writes
  back. A refusal that comes before any statement runs does not end it and may still be caught:
  `LOCK_ROW_NOT_FOUND`, `PARTIAL_PRIMARY_KEY`, a read of a denied or unknown column, `LessThan(null)`,
  and a write to an approval-gated or unknown table.
- A value the validator refuses because of its column's type now has the code `INVALID_VALUE`: text
  it cannot read as a number, date or time (`"2.4"` for an integer), a typed decimal with a fraction
  on an integer column, a number outside the integer type's range, too many digits before the decimal
  point, a date outside the type's storable range, and a binary value longer than the column. A
  refusal that also breaks a declared rule keeps no code, as before.
- The set-based batch fast path merges only adjacent rows with the same verb, columns and filter,
  and applies each run in document order. It used to group a verb's rows wherever they sat in the
  document, so `[insert x, delete y, insert y]` ran both inserts first and failed with `CONFLICT`
  when the later insert reused a key the delete freed. Batches of one verb and one column set stay
  one statement. A batch of more than 8 runs now takes the per-row loop, which includes a batch that
  alternates verbs or an optional column on every row: those were set-based, in the wrong order, and
  10,000 of them now take about as long as the per-row path. See "How the fast path keeps document
  order" in the bulk batch performance reference, which also names where the two paths still differ.

- `@bifrostql/react` decides whether a GraphQL error is an auth failure by its `extensions.code`
  when it has one: only `UNAUTHENTICATED` and `UNAUTHORIZED` take the session flow. A coded refusal
  whose message says "unauthorized" used to log the user out. An operation that relied on that
  wording must set `ErrorCode = "UNAUTHENTICATED"`. An error with no code is read as before.

- A database error for a value its column cannot read (SQLSTATE `22P02`, `22007`, `22008`, `22003`)
  now has the code `INVALID_VALUE` instead of `DATABASE_ERROR`, with a generic message. Code that
  matched `DATABASE_ERROR` for these needs the new word. An out-of-range key sent as text on a
  PostgreSQL integer column now fails this way where it used to match no row.

### Fixed

- On PostgreSQL, a `uuid` key sent as text failed with `uuid = text` on generated updates, deletes
  and upserts, and on `UpdateAsync`, `DeleteAsync` and `LockRowAsync`. GraphQL can only send a uuid
  as a string, so this blocked every uuid-keyed table. A comparison now casts a value that binds as
  text to the column's type. Any other value binds bare and compares by the database's own rules, so
  `1.5` on an integer key matches no row on a delete or a read, and answers `LOCK_ROW_NOT_FOUND` on a
  lock. On an update the validator refuses it first with `INVALID_VALUE`, which ends a mutation
  operation. The text `"2.4"` fails with `INVALID_VALUE` on all four. The one exception to binding
  bare is a double or decimal on a `real` column, which is narrowed so it can find the value the
  column reads back. A value past `real`'s precision narrows onto another row: 16777217 finds the row
  holding 16777216, and an update or delete changes that row. A decimal or double on an integer key
  compares as that type, so PostgreSQL scans the whole table rather than using the key's index. A
  long, double or decimal on `money`, an int on a `boolean` and a bool on an integer column have no
  comparison and fail with `DATABASE_ERROR`. The cast covers the types `PostgresDialect.NeedsParameterCast` lists: a
  text key on an enum or `bit` column still fails with `operator does not exist`, and a `citext` key
  stays bare, so a lookup in another case finds no row. Batches with uuid text also lost the fast
  path without saying so, because binary COPY refuses a string for a uuid column; canonical text now
  stays on it.
- Two spellings PostgreSQL reads as one uuid (case, hyphens, braces) are now one key in a batch, on
  both paths. Compared as text they were two rows, so the fast path let the database pick a winner,
  the count read 2, and `batch-duplicate-policy: reject` never fired. A SQL Server `uniqueidentifier`
  is treated the same way, and that includes a hyphenless spelling SQL Server itself refuses, so a
  batch can collapse it before the database would have said so. SQLite keeps a column declared `UUID`
  as text and MySQL has no uuid type, so each spelling stays its own key there. A whitespace-wrapped
  uuid now fails with `INVALID_VALUE` on both paths; the fast path used to write it.
- A deferred undo on a PostgreSQL uuid-keyed table that was interrupted after its inverse committed
  failed with `uuid = text` on every retry and never left `undoing`.
- A PostgreSQL login that does not own the schema saw no primary, foreign or unique keys, because
  `information_schema.constraint_column_usage` only shows the owner. Updates through such a login
  found no key and changed nothing or failed with "has no primary key columns". Keys now come from
  `pg_constraint`, and composite keys keep their declared order. For an owner, the one visible
  change is that same-named constraints on different tables no longer pick up each other's columns.

## 0.4.27 — 2026-11-02 (history writer plugins)

Tag `v0.4.27` · NuGet `0.4.731`

### Added

- History writer plugins. `history-writer` (model or table level) picks the `IHistoryWriter`
  that stores each change `HistoryMutationHook` records. The default, `table`, is the
  existing `history-table` writer, now `HistoryTableWriter`. A host registers its own writer
  as an `IHistoryWriter` singleton to write an application-owned audit table in the change's
  transaction. Before, an app with an audit table of its own could not use the history
  module at all, because the target had to match the fixed `history-table` contract. A table
  on a plugin writer needs no `history-table` and gets no `<table>History` read field. See
  "Writing to your own audit table" in the Change History guide.

## 0.4.26 — 2026-11-02 (packaging)

Tag `v0.4.26` · NuGet `0.4.729`

### Added

- `BifrostQL.Tool` (the `bifrost` CLI) is published to nuget.org with every release, so
  `dotnet tool install -g BifrostQL.Tool` works. It was packable but never pushed.

### Fixed

- CLI examples in the README and docs used `--connection`; the tool only accepts
  `--connection-string`.
- The desktop app guide no longer tells users to `dotnet tool install -g BifrostQL.UI`; the
  desktop app is not a dotnet tool. It now documents building from source and the Windows
  installer script.

## 0.4.25 — 2026-11-01 (server-secured operations, approval hardening)

Tag `v0.4.25` · NuGet `0.4.727`. Made in `v0.4.24`, whose publish failed.

### Added

- Server operations: `IBifrostOperation` + `AddOperation<T>()` add application-defined root
  query and mutation fields to `/graphql`. Exposure and grants come from
  `:root { operations: name[grant,list] }`, the tenant rule from `operations-tenant`. Data access
  through `BifrostOperationContext` always acts as the caller, and a mutation operation's reads
  and writes share one transaction. See the Server Operations guide.
- `transition-not-by: from->to:column` on a state machine refuses a transition to the caller
  whose audit actor equals the row's author column (the "approver is not the author" rule).
- `UseBifrostQL(BifrostAuthGateScope.BifrostRoutes)` gates only the GraphQL endpoint and
  playground. The parameterless `UseBifrostQL()` still gates every route after it.

### Fixed

- GraphQL errors carry `BifrostExecutionError.ErrorCode` as `extensions.code` (`ACCESS_DENIED`,
  `PENDING_APPROVAL`, `CONFLICT`, …) instead of always `BIFROST_EXECUTION_ERROR`.
- Any `storage`/file metadata no longer breaks the schema: the `Upload` scalar is defined (a
  base64 string in JSON requests; multipart is still unsupported).
- With Bifrost auth enabled, a host's own default scheme (for example
  `AddAuthentication(JwtBearerDefaults.AuthenticationScheme)`) is kept in either registration
  order; previously a valid bearer token got 401.
- An update drops client-supplied `created-on`/`created-by` values.
- Docs, README and the sample host config no longer use the never-supported `update: none` key.

### Security

Maker-checker approval (`approval: enabled`). See the repository's security advisory.

- `approve` and `reject` decide a pending change only for a caller in the change's tenant; a
  change in another tenant answers exactly like an id that does not exist.
- `pending_changes` is read-only to every API (GraphQL, batch, sync, filtered update, file
  mutations, protocol adapters, MCP) once a table is approval-gated. `reject` and `ExpireAsync`
  record their own transition, so a store declared `policy-actions: read` keeps working.
- Every read of `pending_changes` is scoped to the caller's tenant (a caller with no tenant claim
  sees only changes queued without one).
- An approved replay stamps the requester, not the approver, into `created-by`/`updated-by`/
  `deleted-by` and the change-history actor. The approver is recorded on `pending_changes.approver`.

Upgrading: follow the advisory's guidance on reviewing existing `pending_changes` rows.

## 0.4.23 — 2026-10-19 (retention covers hidden tables and every endpoint)

Tag `v0.4.23` · NuGet `0.4.711`

### Fixed

- The retention purge now sweeps `visibility: hidden` tables. `DbModel` dropped
  hidden tables from `Tables`, and the purge only walked `Tables`, so a hidden
  table's `ttl`/`retain` never ran: `public.sessions { visibility: hidden;
  ttl: 1d after expires_at }` kept expired sessions forever. Hidden tables now
  sit in `IDbModel.HiddenTables`. Query and mutation intents reach them only
  when they carry `HiddenTableAccess`, which only Core can mint, so hidden
  tables stay off GraphQL, REST, MCP and every protocol adapter.
- The purge covers every endpoint, not just the first one. It ran
  `PurgeOnceAsync` on the first registered endpoint with no endpoint path,
  which the intent executors refuse once two endpoints exist. Each pass now
  sweeps each physical table (connection data source + database + schema +
  table) at most once across all endpoints (`PurgeEndpointsOnceAsync`). When
  endpoints that declare retention for a table disagree on windows, anchors,
  tenant column, soft-delete column or hard-delete role, the table is skipped
  and an error logged (fail-closed). Neither window wins. Purge deletes now
  name the table schema-qualified.

## 0.4.22 — 2026-10-17 (write-path transactions, mutation input requiredness)

Tag `v0.4.22` · NuGet `0.4.709`. Made in `v0.4.21`, whose publish failed.

### Added

- `MutationTransformContext` carries the write's `Connection`, `Transaction`,
  `Dialect` and `CancellationToken`. Every transformer chain on a write path
  (single-row insert/update/delete/upsert, per-row batch, `updateWhere`,
  tree-sync) now runs inside the write's transaction — insert, delete and
  `updateWhere` previously ran their chain before the transaction opened — so
  a host guard reads state that commits with the write instead of opening its
  own connection. `Transaction` is null on tree-sync (SQL-level `BEGIN`), and
  the bulk set-based batch fast path still transforms before its transaction
  exists (`Connection` null).
- `MutationTransformContext.LoadRowForUpdateAsync(table, columns, keyColumns)`
  reads one row in the write's transaction under the dialect's update lock.
- `IMutationTransformer.RequiresWriteTransaction(table)` (default `false`): a
  transformer that reads through the connection declares it per table, and
  that table stays off the bulk batch fast path.

### Changed

- Update input types are partial: only the primary key is required. An UPDATE
  sets only the columns supplied, so `orders(update: { id: 3, status: "paid" })`
  now passes validation on a table with other NOT NULL columns (it previously
  failed with "field … of required type … was not provided").
- Insert input requiredness honours column defaults: a field is required only
  when the column is NOT NULL, has no default, and is neither identity nor
  computed. Schema readers now report `ColumnDto.HasDefault` on all four
  dialects (SQL Server `COLUMN_DEFAULT` or `rowversion`; Postgres
  `column_default` or identity; MySQL `COLUMN_DEFAULT`, `auto_increment` or
  `DEFAULT_GENERATED`; SQLite `dflt_value`). Upsert keeps its key required and
  applies the insert rule to the other fields.
- Computed / generated columns are now excluded from write input types on all
  four dialects. Previously only SQLite reported `IsComputed` (7286a09c); SQL
  Server (`COLUMNPROPERTY … 'IsComputed'`), Postgres (`is_generated = 'ALWAYS'`)
  and MySQL (`generation_expression`) now do too, so those columns also leave
  the insert/update/upsert inputs and are read-only in `_dbSchema`.
- Computed columns are never write inputs. A host must not rely on a computed
  column being a required (or present) input as a write-deny mechanism; use
  `policy-write-deny`, which the policy transformer enforces by refusing
  write-denied keys on every write path.
- An update that supplies only the primary key is now refused with
  `NO_UPDATE_COLUMNS` ("An update must set at least one non-key column.")
  instead of returning `0` with no statement run. Partial update inputs made
  `update: { id: 3 }` pass validation, so a caller that forgot its fields saw
  the same answer as "row not found". Applies to single-row update, `_batch`
  (per-row and bulk paths, the whole batch rolls back) and
  `IMutationIntentExecutor`; decided on the caller's own fields, not on
  columns a transformer stamps. A key-only upsert of an existing row stays a
  no-op returning `0`. **Behaviour change** for callers that relied on the
  silent `0`.

### Fixed

- State-machine transitions are race-free. The current-state read now takes
  the dialect's update lock, and the `UPDATE` re-checks the state it was
  validated from (`state = <loaded state>`); if the row moved between read and
  write the update fails with `CONFLICT` and rolls back instead of silently
  applying a transition nobody validated. Behaviour change: a concurrent
  transition that used to "win" by overwriting now surfaces `CONFLICT` (code
  `CONFLICT`, the existing concurrency-conflict message).
- Security: a write can no longer point a foreign key at another tenant's
  row. `TenantMutationTransformer` pinned a row's own tenant column but never
  checked what it referenced, so a tenant-1 caller could insert or update a
  row whose FK named tenant 2's parent. The new auto-registered
  `TenantForeignKeyMutationTransformer` checks, inside the write transaction
  and under the dialect's update lock, that every database FK whose parent
  declares `tenant-filter` names an existing parent in the caller's tenant
  (all columns of a composite FK; NULL FKs and untenanted shared parents are
  skipped; no admin bypass). Covers single-row insert/update/upsert, batch,
  tree-sync and `updateWhere`; tables with such an FK leave the bulk batch
  fast path. Refusal is `ACCESS_DENIED` with one constant message, "A
  referenced row is not available.", for a missing and a foreign parent alike.
  **Behaviour change:** cross-tenant FK writes that used to succeed are now
  refused, and an update that sets only part of a composite tenant-scoped FK
  is refused. Existing rows are not re-validated.
- A transformer that throws a non-`BifrostExecutionError` exception on insert,
  delete or `updateWhere` now surfaces as the sanitized `DATABASE_ERROR`, as it
  already did on update, because the chain runs inside the transaction.
- Build: `BifrostQL.SqlServer` pins `System.Security.Cryptography.Pkcs` per
  TFM (8.0.2 / 9.0.21 / 10.0.13) and moves to `Microsoft.Data.SqlClient`
  7.0.2; the Pkcs versions SqlClient pulls fall inside CVE-2026-84008 and
  CVE-2026-70162 and failed the NuGet audit. The `dotnet new bifrost`
  template carries the same SqlClient and Pkcs pins, so a scaffolded SQL
  Server project restores clean.
- Model load kept column length, precision and scale. The per-build column
  clone in `DbModelLoader.BuildModel` (every `LoadAsync`, every per-profile
  build) dropped `CharacterMaxLength`, `NumericPrecision` and `NumericScale`,
  so in production schema-derived validation never refused an over-length
  string or an out-of-precision decimal, and `_dbSchema` advertised no length.
  The clone and `ColumnDto.WithGraphQlName` now share one structural copy, so a
  column property added later is carried by both.
- The implied `required` form/meta hint (`ValidationRules.RequiredImplied`,
  surfaced as `required` in `_dbSchema` validation rules) no longer marks a NOT
  NULL column that has a database default; it now agrees with the insert input
  type. Both read one predicate, `ColumnDto.RequiresInsertValue` (NOT NULL, no
  default, not identity, not computed).
- The SQL Server schema reader reports an `IDENTITY` column as having a default, as the
  PostgreSQL and MySQL readers already did (`INFORMATION_SCHEMA.COLUMNS.COLUMN_DEFAULT` is
  `NULL` for identity). Insert requiredness was already right through `IsIdentity`; only
  `ColumnDto.HasDefault` was wrong. Added in `v0.4.22`.

## 0.4.20 — 2026-09-21 (edit-db host options)

Tag `v0.4.20` · NuGet `0.4.688`. Reconstructed from the commit history.

### Added

- edit-db: the host chooses which column a grid's quick search starts on, and the sort each
  grid opens with.

### Fixed

- edit-db: select menus open beneath their trigger.

## 0.4.19 — 2026-09-17 (authorization epic)

Tag `v0.4.19` · NuGet `0.4.685`. Made in `v0.4.18`, whose publish failed.

### Added

- `bifrost-codegen --grants <response.json>` (alongside `--proto-file` or `--endpoint`) emits the policy grant catalogue as a typed `Grant` union and `GRANTS` constant in `grants.ts` beside the message files, re-exported from the generated barrel so `@bifrostql/types` consumers get it.

- Packages: `usePolicy` in `@bifrostql/react` and `@bifrostql/app-shell` reads the server's `_grants` and `_dbSchema` projection, cached per session identity; `ProtectedRoute` gates on `requiredGrants` and `FieldControl` on the column's `writable` flag.
- Packages: `BifrostTable` and `useBifrostTable` derive editing from the caller's `_dbSchema` projection. `editable` defaults to `'auto'` (edits iff `allowedActions` includes `update` and a write handler is wired; explicit `true` still requires `onRowUpdate`, `false` wins), a column takes an editor only when projected `writable`, a `readable: false` column renders `—` rather than empty, and a row's `_can { update delete }` overrides the table-level answer for inline editing and for row actions that declare a `permission`. The projection is fetched once per `identity` and shared with `usePolicy`; a projection failure leaves the table read-only with the error surfaced. New hook surface: `policy`, `rowCan`, `isColumnMasked`, `identity`.
- Scoped `IPolicyGate` for custom endpoints to reuse GraphQL table and column policy decisions.
- Per-row `_can { update delete }` capabilities for row-scoped and self-deny tables.
- `policy-row-scope-exempt` grants for tenant-filtered row-scope bypass.
- Column-level `writable-values` literal allow-lists for mutation policy.
- `policy-self-deny` to prevent callers, including administrators, changing
  protected columns on their own row.
- HostedSpa sample: the membership-manager guards (closed baseline, role-backed
  grants, officer-only deletion, finance-only money writes, masked reads, own-row
  scope with officer exemption, constrained status, self-protected role) are
  metadata lines in `appsettings.json`, with `AddBifrostGrantResolver` resolving
  roles to permissions (the seeded admin to every permission the catalogue names,
  so `_grants` matches what the admin bypass already allows); the sidecar workflow
  endpoints ask the scoped `IPolicyGate`
  before their first write. The authorization guide's guards-to-metadata table
  quotes the sample's lines and `HostedSpaPolicyTests` holds the two in step.

### Fixed

- `writable-values`: a supplied value that cannot be coerced to the column type
  is refused with the generic column-write `ACCESS_DENIED` message instead of the
  tenant-context wording, and a non-coercible literal now fails model load
  naming the key, column and literal.
- History before/after images now apply tracked-table read policies, preventing
  denied and masked values from bypassing authorization in the trail.
- Read-deny now takes precedence over `read-requires`; schema projections retain
  masked columns and omit refused columns, and contradictory metadata fails load.
- Approved mutations keep permission-only policy grants when they replay.

### Removed

- The unused `schema-permissions` metadata key; it was parsed but never enforced, creating a silent fail-open permission declaration.

### Changed — `_dbSchema` is caller-projected; raw metadata is admin-only (BREAKING, S8)

- `_dbSchema` now resolves **per caller**: the model is projected through the same policy evaluator every other catalog uses, so a table or column the caller may not read is absent, and each table carries `allowedActions: [String!]!` (subset of `read, create, update, delete` the caller may perform) while each column carries `readable: Boolean!` / `writable: Boolean!` (a masked column is `readable: false` yet stays selectable — the value is nulled). The raw `metadata` bag — which contains the `policy-*` rules themselves — is now served to **admin callers only**; non-admin consumers that read table or column `metadata` must migrate to the typed fields. `isEditable` is retained and means exactly "the table has a key". New root fields: `_grants: [String!]!` (the caller's roles+permissions union) and `_policyGrants: [String!]!` (every grant name referenced in the model's policy metadata, sorted and de-duplicated — the catalogue a profile editor lists). `bifrost-codegen` is unaffected: it reads the `.proto` type schema, not `_dbSchema` data.

### Added — per-action grants in `policy-actions`

- `policy-actions` tokens accept one grant bracket each: `main.projects { policy-actions: read, create, update[projects.manage], delete[projects.manage,invoices.manage] }`. A bracketed action passes when the caller holds ANY listed grant; a bracketless token is unconditional. The bracket grammar is the same tokenizer the state-machine `transitions` key uses. Unknown tokens and malformed brackets fail model load naming the valid actions.

### Changed — admin bypass no longer resurrects an unlisted action (BREAKING, D7)

- `PolicyEvaluator.CanAct`'s admin bypass now covers the *grant* requirement only. When a policy lists any actions at all, an action it omits is refused to admins too — the allow-list is a product surface, and an admin silently passing `delete` on a table whose policy lists only `read,create,update` made the lockdown unauditable. Empty-actions policies (column denies only, or `policy-default: deny` with no further metadata) keep the previous admin behavior, so administrative reads on deny-default models are unchanged. Migration: where an admin must perform the action, declare it — e.g. `delete[projects.manage,invoices.manage]`; the admin bypass covers the bracket once the action is listed.

### Added — read-side column grants with masking (`read-requires`, `deny-mode`)

- The policy engine's read side gains the grant dimension and a choice of enforcement. Column-selector rules like `main.members.cost_rate { read-requires: rates.view_cost }` gate reading that column to callers holding any listed grant; a caller holding none gets the column **masked to null** in selections — one query, per-caller nulls, instead of the request being refused. The new `deny-mode: null | refuse` key (column selector or table; column wins) picks the enforcement: `refuse` keeps the existing throw, `null` masks. Defaults preserve shipped behaviour — `policy-read-deny` still refuses unless `deny-mode: null` is set; `read-requires` masks unless `deny-mode: refuse` is set. Masking is selection-only: a masked column is still refused as a filter, sort, or aggregate input (`_agg`, grouped `<table>Aggregate`), so it cannot be used as a value oracle. The mask rides `IQueryIntentExecutor`, so pgwire/OData/gRPC/MCP inherit it; mask-able columns are emitted nullable in the GraphQL type even when the column is `NOT NULL`. A typo'd `deny-mode` value fails model load.

### Added — write-side column grants (`write-requires`, `policy-write-deny-roles`)

- The policy engine's write side gains a grant dimension. Column-selector rules like `public.users.cost_rate { write-requires: team.manage }` (or `public.*.cost_rate { … }`) gate writing that column to callers holding any listed grant. The gate is presence-keyed: an update that omits the column is unaffected, and sending the currently stored value still counts as a write. It never applies to deletes. Table-level `policy-write-deny-roles` now qualifies `policy-write-deny` exactly as `policy-read-deny-roles` qualifies the read deny. Schema consequence: a column write-denied for every caller (unconditional `policy-write-deny`, no roles) leaves the table's insert/update input types, so a NOT NULL server-maintained column no longer makes the table un-insertable; a grant-conditional column stays in the shared input type but becomes optional.

### Added — per-request grant resolver (`IGrantResolver`)

- Applications may register `AddBifrostGrantResolver<T>()` (scoped) or a delegate overload to load a user's capability set from the database at each user-context assembly (a JWT lives for weeks; a permission change now takes effect when made). The resolver runs at the single user-context assembly point shared by every transport, and its grants are unioned into the owned `permissions` context key before any security module reads it. Transport shape: per request on HTTP mounts (GraphQL, binary WebSocket, MCP); once per connection at login on pgwire, RESP and LDAP (a permission change takes effect on the client's next connection); never for the Prometheus scrape identity. Fail closed: a throwing resolver empties the permission set (token roles remain) and logs a warning; a null result is treated as empty. Nothing changes when no resolver is registered.

### Added — deny-by-default authorization

- Models may set `:root { policy-default: deny }`; every table without its own policy then denies all actions and disappears from schema surfaces. The default is stamped onto tables from the model's unified metadata, so it applies whether it arrives as a rule string or through the hosting API's root metadata. The admin role still bypasses it.

### Fixed — policy grants

- Authorization policies now evaluate grants, the case-insensitive union of roles
  and permissions. Every `-roles` policy key accepts either kind of grant.

### Fixed — typed tenant and row-scope claims (E8)

- Tenant and policy row-scope claims are now coerced to the target column type before binding predicates or tenant insert pins. String and one-element array claims such as `"42"` bind as `bigint` 42; invalid or multi-element values fail closed with `ACCESS_DENIED` instead of reaching PostgreSQL as text.

### Fixed — write path resolves schema-qualified table names (M11-w)

- `MutationIntent.Table` / `MutationBatchIntent.Table` (the `IMutationIntentExecutor` adapter write seam) and the `table` argument of `_fileUpload` / `_fileDelete` / `_fileDownload` now accept a schema-qualified `schema.name` and resolve it exactly; a bare name still resolves when it is unique across schemas. Previously every client-supplied name went through a bare-`DbName` lookup, so a table existing in two schemas (`sales.orders` + `archive.orders`) was unwritable through these surfaces — the write was refused fail-closed. An ambiguous or unknown name produces the same sanitized error (`BifrostErrorSink.LookupMiss`), byte-identical and carrying no table name. The resolution rule is the new `IDbModel.TryGetTableFromClientName`; the five keyed-write seams (`TableMutationPipeline`, `BatchMutationPipeline`, `BulkBatchPlanBuilder`, `FilteredUpdatePipeline`, `FilePointerAccess`) are unchanged — they receive the resolved `IDbTable`.

### Fixed

- PostgreSQL array-column insert and update parameters now cast known array types (such as `text[]` and `integer[]`) instead of binding string literals bare. Apps that relied on this failure as an accidental guard (Track did) must gate the column (S3/S4a) before upgrading.

- Lost-update `CONFLICT` errors no longer expose the database schema-qualified table
  name. The stable message remains actionable (reload and retry), while the full
  table detail is logged server-side. Breaking for a caller that string-matched the
  old `Update of '<schema>.<table>' was rejected: …` text: branch on
  `ErrorCode == "CONFLICT"` instead; the code is unchanged.
- The `ConcurrencyMutationTransformer` pre-write rejects (missing token, and a token
  whose type is unsupported or whose numeric value cannot be advanced) no longer expose
  the database schema-qualified table name. The two conditions remain distinguishable on
  the wire by their message text — `The update must include the concurrency token column
  '<col>' …` versus `The concurrency token '<col>' …` — and carry no `ErrorCode` (as before,
  they surface as a generic fault); the model-derived `schema.table` is logged server-side
  through `BifrostErrorSink`. Breaking for a caller that string-matched the old
  `Update of '<schema>.<table>' must include …` / `Concurrency token '<col>' on
  '<schema>.<table>' …` text — match the token-column name and condition wording instead.
- Tree-sync soft-delete of a scoped-away inferred target now fails the sync instead of committing. An INFERRED delete is one the reconcile diff derived itself — an orphan `TreeSyncEngine` just read — so zero affected rows means the statement silently did nothing; it now throws and rolls the whole tree back, matching the hard-delete arm. Client-addressed operations are unaffected: an explicit save-tree `_op: delete` and a tree update of an out-of-scope row still return tolerantly, exactly as the per-row seam does. Provenance is carried by `TreeSyncOperation.Inferred`, stamped only by the engine's orphan producer, so the decision no longer depends on a `MutationType` the soft-delete rewrite has already changed.
- Tree-sync updates carrying a concurrency token now raise `CONFLICT` on zero affected rows, where the tree-sync seam previously accepted the count. This aligns it with the per-row and batch pipelines: all three now route zero-row handling through the single `MutationCommandExecutor.EnsureAffectedRows` policy and raise the same `CONFLICT` message the bulk executors already used.

- Bulk batch deletes now match the per-row predicate/SET split: audit stamps no longer enter hard-delete predicates, and client soft-delete predicates no longer get written into rows. Bulk delete plans also honor `ConflictOnNoRows`.
- Bulk batch delete predicates are rekeyed from GraphQL field names to database column names before the predicate/SET split, matching `TableMutationPipeline` and `BatchMutationPipeline`; previously a column whose GraphQL name differed from its database name dropped out of the delete predicate. (Grouping of rows by predicate shape was already correct — it is now pinned by a test, not changed.)

### Changed

- The keyed-write contract now has one home for argument/key shaping and one home for statement rendering and zero-row policy; a source scan guards every transformer-chain caller against hand-built predicates and key splits.

### Breaking — MCP `FailClosed` refuses a caller with no identity

- **The MCP adapter's default `McpAuthMode.FailClosed` refuses a request that establishes no identity.** Before, `FailClosed` ran the request with an empty user context, which only stopped reads of tables with tenant metadata; every other table stayed readable by a caller who presented nothing. Both stdio and Streamable HTTP now answer such a request with the constant MCP authentication refusal. A deployment that relied on anonymous access must set `McpAuthOptions.Mode = McpAuthMode.AnonymousDev` deliberately, which logs a startup warning.

### Breaking — read-path filter builders take `IDbTable`, not a bare table name

- `TableFilter.FromObject`, `TableFilter.FromPrimaryKey` and the `TableFilterFactory` builders (`Equals`, `IsNull`, `IsNotNull`, `In`) now take the resolved `IDbTable` where they used to take a `string` table name, and `TableFilter` carries that table as `Table` (`TableName` remains, as a derived read-only `Table?.DbName` for SQL rendering only). The bare-name overloads are removed rather than kept as a fallback. A bare `DbName` does not identify a table: `DbModel` rejects a name that occurs in more than one schema, so a model carrying both `sales.orders` and `archive.orders` made every query, join, filter, grouped aggregate and pivot on *either* table fail. Every call site already held the `IDbTable`, so the fix is to pass it instead of `table.DbName`. Migration: replace `TableFilterFactory.Equals(table.DbName, col, value)` with `TableFilterFactory.Equals(table, col, value)` and `TableFilter.FromObject(filter, table.DbName)` with `TableFilter.FromObject(filter, table)`; where only a name is in hand, resolve it with the schema-qualified `IDbModel.GetTableFromDbName(schema, dbName)` / `TryGetTableFromDbName(schema, dbName, out …)`.

### Breaking — `TableFilter.ToSqlParameterized` removed; no public read-side render remains

- The single-fragment render that concatenated `{joins} WHERE {where}` is gone. Splicing that fragment after a hard `WHERE` produced `WHERE INNER JOIN ...` once already, and with zero production callers left it survived only as a trap for the next assembler. The engine renders filters through the internal `RenderParts` (separate `Joins` / `Where` / `Parameters`, each placed in its own clause); that seam is deliberately not public. Out-of-tree code that rendered a `TableFilter` to SQL itself has no replacement: hand the filter to the engine instead (`GqlObjectQuery.Filter` / `IQueryIntentExecutor`, or `MutationTransformResult.AdditionalFilter` on the write path). `RenderForMutation` stays public but accepts only the equality/IS NULL shapes mutation transformers produce. The same-named `GqlAggregateColumn.ToSqlParameterized` / `GroupedAggregateQuery.ToSqlParameterized` overloads are different types and are unchanged.

### Breaking — `PgLogin.Secret` replaced by a SCRAM verifier; `RespLogin.Secret` by `PasswordHash`

- The pgwire and RESP credential stores no longer hold plaintext secrets. `PgLogin` now carries `PgScramVerifier` (salt, iterations, StoredKey, ServerKey per RFC 5802 §3): the SCRAM path verifies the client proof against the StoredKey directly, and the cleartext path re-derives and constant-time compares via `PgScramVerifier.VerifyPassword`. `RespLogin` now carries `PasswordHash`, a one-way ASP.NET Core `PasswordHasher<string>` hash verified with `VerifyHashedPassword` (same contract as `LocalUserStore` and the OData Basic store). The unknown-user decoy work is unchanged in cost — a structurally identical decoy verifier on pgwire whose salt is derived from the username so it is stable across connections, a precomputed dummy hash on RESP — so the anti-enumeration timing invariant still holds. Migration: provision pgwire logins with `PgScramVerifier.Derive(password)` and RESP logins with `new PasswordHasher<string>().HashPassword(username, password)` at credential-creation time, and discard the plaintext. See `docs/src/content/docs/guides/pgwire.md` and `docs/src/content/docs/guides/resp.md`.

### Breaking — `ODataBasicCredential.Secret` replaced by `PasswordHash`

- The OData Basic-auth contract no longer carries a plaintext-equivalent shared secret. `ODataAuthenticator` used to compare `SHA256(secret)` to `SHA256(password)`, which forced every `IODataBasicCredentialStore` to hold the password itself. The record now carries `PasswordHash`, a one-way ASP.NET Core `PasswordHasher<string>` hash verified with `VerifyHashedPassword` (same contract as `LocalUserStore`); the anti-enumeration dummy work for unknown/disabled usernames is a precomputed hash verification. Migration: provision the hash at credential-creation time with `new PasswordHasher<string>().HashPassword(username, password)` and discard the plaintext. See `docs/src/content/docs/guides/odata.md`.

### Breaking — `_fileUpload.accessUrl` removed; presigned URLs are no longer stored

- File metadata no longer persists a presigned access URL. `FileMetadata.AccessUrl` and the `accessUrl` field on `FileUploadResult` are gone from the schema and from the stored column JSON, so a capability URL is no longer written into the database (and thence into history, CDC and audit copies). Rows that already carry a persisted `AccessUrl` still deserialize. Migration: mint a URL per read with `_fileDownload`; the removed field was either an expired 15-minute S3 URL or a server filesystem path.
- `_fileDownload`'s `expirationMinutes` is now clamped to a per-bucket maximum (`maxurlexpiry` / `maxPresignedUrlExpirationMinutes`, default 60). A caller value may only narrow the window; a non-positive value is rejected and `expiresAt` reports the clamped time.

### Breaking — `_join` / `_single` containers and `dynamic-joins` removed

- Every row type used to advertise `_join: <T>_join` and `_single: <T>_single` container fields whose `<table>(on: [String!])` members could never execute (the query builder only understood an `on: { column: { _eq: column } }` object and threw on the bare container). The containers, their `<T>_join`/`<T>_single` types, and the model-level `dynamic-joins` metadata switch (`MetadataKeys.Relationships.DynamicJoins`) are gone. `dynamic-joins` is now an unrecognized `:root` key, so a model that still declares it fails to load with the standard unknown-key error. Migration: delete `dynamic-joins` from `:root` metadata and use the FK-derived and `join`-declared relationship fields. The explicit `_join_<table>` query path now accepts only `_eq`/`_neq` as the `on` operator and reports every shape fault as an identifier-free `BifrostExecutionError`.
- The name producers for the removed containers are gone too: the two `_join_`-/`_single_`-prefixed field-name properties on `IDbTable` (and their `DbTable` implementations) are deleted. They had no remaining consumer after the container removal, and keeping them invited a future SDL emitter to re-wire a shape the query builder cannot execute. Breaking for out-of-tree `IDbTable` implementers only.

### Breaking — `_hardDelete` requires the `soft-delete-hard-role` opt-in

- `_hardDelete` is no longer generated on every soft-delete table. The schema emits it only on tables declaring `soft-delete-hard-role: <role>`, and the caller must hold that role; a programmatic mutation intent carrying `hard_delete` on a non-opted-in table is denied (`ACCESS_DENIED`). `retain` retention therefore requires the role declaration. Migration: add `soft-delete-hard-role` to each table that needs physical deletes. See `docs/src/content/docs/reference/changelog.md`.

### Fixed — zero-row update/upsert no longer returns the key

- A single-key `update` (and the update branch of `upsert`) whose row was scoped away by tenant/policy/soft-delete, or vanished, returned the supplied key as if it had been written. Both now answer `0` — the same not-found answer composite-key tables already gave — so a caller cannot learn a cross-tenant key from the response. Batch `TotalAffected` was already count-only.

## 0.4.17 — 2026-09-02

Tag `v0.4.17` · NuGet `0.4.597`. Reconstructed from the commit history.

### Security

- Blind-index columns are hidden from every read surface and are always server-derived; a
  client can no longer write one.

### Fixed

- The `tenant-filter` column is optional in mutation input types; the server fills it.
- `@bifrostql/react`: table-name `invalidateQueries` entries invalidate, the three write hooks
  share one invalidation helper, built queries use BifrostQL's paged `data { }` envelope, and
  the library build externalizes `react/jsx-runtime`.

## 0.4.16 — 2026-08-31

Tag `v0.4.16` · NuGet `0.4.590`. Reconstructed from the commit history.

### Added

- Query row limits are clamped to the model's `max-query-rows` ceiling.
- RESP refuses credentials on a cleartext transport, and gRPC takes its admission slot before
  the TLS handshake.
- `@bifrostql/react`: `fields` and `sort` are constrained to the row's keys (`FieldNameOf`).
- edit-db `saveFile` extension point, so a host intercepts every editor download. The desktop
  app adds Open in ERD and Copy DDL.

### Fixed

- A batch delete's `WHERE` uses only the predicate columns.
- Wire context can no longer fill keys that the security modules resolve.

### Removed

- The obsolete two-argument `SqlExecutionManager` constructor.

## 0.4.15 — 2026-08-24

Tag `v0.4.15` · NuGet `0.4.583`

### Fixed

- `BifrostQL.Abstractions` is packed and published with each release. This is its first
  NuGet build.

## 0.4.14 — 2026-08-24 (multi-model mutation surface)

Tag `v0.4.14` · NuGet `0.4.581`

### Added — multi-model mutation surface (generous save recipes)

- **`delta:`** collection-diff save on every table's mutation field: `{ inserted, updated, deleted }` flattens onto the batch pipeline in that order — one transaction, `batch-max-size`, `batch-duplicate-policy`, and the set-based bulk fast path unchanged. Returns the total affected count.
- **`save:`** explicit-ops graph save: every node of a nested `<t>_save` document states its own `_op` (`bifrost_save_op` enum), defaults are key-present-updates / key-absent-inserts, unlisted children are untouched (no orphan inference — that stays `sync:`'s reconcile semantic), root delete is legal, and no current-state load is needed. Executes on the TreeSync executor: per-node transformer chain, instance-scoped FK flow, one transaction.
- **`updateWhere:`** filtered set-update (`UPDATE ... SET ... WHERE`), **opt-in** via `filtered-update: enabled` table metadata with a `filtered-update-max-affected` cap (default 100, COUNT-prechecked in-transaction with rollback). The caller's `where` reuses the read-side filter grammar, ANDs into transformer row scope, and its columns clear the same column-permission guards as reads. Tables with hooks, state machines, or concurrency tokens refuse the set-based form.
- `TableFilter.CombineAnd` public combinator (converges three private copies).

## 0.4.13 — 2026-07-07 (hardening)

Tag `v0.4.13` · NuGet `0.4.494`. Reconstructed from the commit history; no entries were
written for this release.

### Security

- GraphQL depth and complexity limits on every endpoint, including the binary WebSocket
  transport. Maximum depth is 20 even when unconfigured; set `BifrostQL:MaxQueryDepth` and
  `BifrostQL:MaxQueryComplexity` (single database) or `BindQueryLimits(section)` (multiple
  databases).
- Policy results are no longer memoized across callers, which leaked one caller's row scope to
  another.
- The binary WebSocket transport enforces profile authorization, and profile filtering of
  security modules fails closed.
- Raw SQL validation checks the exact SQL that runs and closes comment and quote bypasses.
- Desktop app: CORS, SSH and vault credentials are no longer exposed on loopback.

### Fixed

- Aggregate correlation, pagination, filter and join SQL; a relationship filter with several
  predicates renders as one ANDed subquery.
- Cancellation reaches mutation writes and SQL, and a composite-key update returns its key.
- A null foreign key resolves to null or empty, and table lookups ignore case.
- Binary client and edit-db fixes: reconnects, the shared ack window, BigInt keys and
  URL-driven filters.

## 0.4.12 — 2026-07-05 (package split, validation on by default)

Tag `v0.4.12` · NuGet `0.4.484`. Reconstructed from the commit history; no entries were
written for this release.

### Breaking

- SQL Server support moved from `BifrostQL.Core` to `BifrostQL.SqlServer`: the dialect, type
  mapper, schema reader, `DbAuthConnectionWrapper` and the SQL Server-backed metadata sources.
  A SQL Server host must reference `BifrostQL.SqlServer`. Core's default type mapper is now
  `AnsiSqlTypeMapper`.
- The S3 storage provider moved from Core to `BifrostQL.Aws`, registered with
  `AwsStorageRegistration.Register()`. `BifrostQL.Aws` is not published to NuGet.
- Core references only the GraphQL engine. `BifrostQL.Server` carries the GraphQL server
  bundle and GraphiQL, so code that got ASP.NET Core through Core must reference it directly.
- Server-side validation runs on every insert and update. Declared rules (pattern, min/max,
  length) used to need `server-validation: enabled`; set `server-validation: off` on a table
  or column to opt out there.

### Security

- Tenant isolation is enforced on the mutation path, and aggregate join chains are scoped by
  the tenant and soft-delete filters.
- Raw database error messages no longer reach clients.
- OIDC tokens from unmapped issuers and unknown `policy-actions` tokens are rejected instead of
  failing open.
- The desktop app binds `127.0.0.1` by default; `--expose` opts into the LAN.

### Fixed

- Single-row mutations are transactional.
- Malformed metadata (numeric, boolean, enum, filter operator, workflow template) fails fast
  instead of being ignored.
- GraphQL field names map to database columns in mutation SQL, tree-sync and filters.
- The `bifrost` CLI registers every dialect.

## 0.4.11 — 2026-06-23

### Fixed — polymorphic child with no scalar columns crashed SQL generation

- A polymorphic (or child) collection selected with only the relationship — no scalar fields of its own — produced a malformed connected projection `SELECT [a].[src_id], FROM (...)` → `Incorrect syntax near ','`. The builder hardcoded `"{src}, {childColumns}"` and `childColumns` was empty. Now the child projection is appended only when non-empty.
- Regression: `PolymorphicJoinSqlTests.CompaniesNotes_NoChildColumns_EmitsValidProjection`.

### Added — generated-SQL parse validation in tests

- New `SqlSyntax` test helper validates generated SQL against each engine's real grammar: Microsoft ScriptDom (TSql160) for SQL Server, `SqlParserCS` (new test-only dependency) for Postgres, MySQL, and SQLite.
- `GeneratedSqlValidityTests` parses the actual `AddSqlParameterized` output (single-table, select+join, paged child) across all four dialects, so structural defects (stray commas, empty projections) fail fast instead of surfacing only against a live database.

## 0.4.10 — 2026-06-22

### Fixed — `time`/`date` columns crashed the String scalar

- SQL `time`/`date` columns map to the GraphQL `String` scalar, but ADO providers hand back `TimeSpan`/`TimeOnly`/`DateOnly` (SQL Server `time` → `TimeSpan`; Npgsql `time`/`date` → `TimeOnly`/`DateOnly`). GraphQL.NET's `StringGraphType.Serialize` throws on non-string values, so these columns failed serialization.
- Fix normalizes them to round-trippable ISO strings in `ReaderEnum.DbConvert` — the single choke point for every read path (top-level, sub-table, single-row). `DateTime`/`DateTimeOffset` are untouched (their own scalars handle them).
- Regression: `ReaderEnumDbConvertTests`.

### Changed — conservative many-to-many auto-detection

- Auto-detection no longer treats a two-FK table as a pure junction when it carries **real extra (non-key, non-FK) columns** — such a table is a first-class entity (e.g. `sessions → session_entries → participants`), not a link table.
- Auto-detection now also requires the junction name to reference **both** endpoint tables (the conventional `tableA_tableB` link-table naming, singular/plural tolerant).
- Either guard is overridden by explicit `many-to-many:` metadata, which still supports payload junctions.
- Regression: `ManyToManyLinkTests`, `MetaSchemaResolverManyToManyTests`.

### Added — uniform metadata activate/deactivate convention

- New `MetadataSwitch` vocabulary shared by every boolean toggle: on (`true/on/yes/enabled/1/active`) and off (`false/off/no/disabled/0/!`). Blank/unrecognized falls back to each switch's default. Routed through all `GetMetadataBool` readers plus the `raw-sql` / `enable-generic-table` checks, so `auto-join`, `foreign-joins`, `dynamic-joins`, `de-pluralize`, etc. all deactivate consistently.
- Many-to-many metadata accepts an inline `!` negation to prune a single auto-detected bridge while keeping the wide auto-detection net (e.g. `many-to-many: Groups:Memberships, !Roles`). A negation on either endpoint suppresses the whole pair.
- Regression: `MetadataSwitchTests`, `ManyToManyLinkTests`.

### edit-db (`0.3.87`)

- **Stacking-mode toggle**: a graphical switch beside the Columns selector toggles parent/child drill-down ("Stacked") vs a flat standard grid. Off collapses any open drill columns and renders FK/multi-join cells as plain values.
- **Pagination fix**: switching tables no longer strands the grid on an out-of-range page ("page 2 of 1"). The page index is clamped into range (`clampPageIndex`), which also repairs the empty-window fetch and the stuck pager.
- **JSON data support**: native `json`/`jsonb` columns (and `paramType: JSON`) now route to the content viewer with pretty-print + format/minify; object values from the GraphQL JSON scalar are serialized instead of rendering as `[object Object]`.
- **Create-flow routing fix**: opening the New-record dialog (`/:table/edit`) no longer fires a bogus get-by-id with `$id="edit"`. The router matched `/:table/:id` and captured the `edit` keyword as an id because `Routes` rendered every match and lacked a bare create route. `Routes` now renders the single most-specific match (literal segment beats `:param`), and the DataPanel block gained the missing `/:table/edit` route. Regression: `usePath.test.ts`.
- **Drill-stack scroll & collapse**: the multi-generational drill stack now shares one outer scrollbar with a per-table min-height instead of squishing. Ancestor generations auto-collapse to their selected row (the row drilled into the next level); the deepest level stays full and is badged "active". Any ancestor re-expands from its header chevron.

## 0.4.9 — 2026-06-19

### Fixed — same-table-via-two-paths join nulling

- A table reached through two different join paths in one query nulled the deeper path. Example: `board → client → users` (the lead) and `board → deliverable → users` (the owner) — both single-links carry the join field name `users`. The result reader resolved nested join fields against the root query's flattened `RecurseJoins` matched by name only, so the second path read the wrong (or empty) result set.
- Fix threads each level's `GqlObjectQuery` into `SubTableEnumerable`/`SingleRowLookup` and scopes `GetJoin`/`GetAggregate` to that level's direct `Joins`. Also repairs nested aggregate resolution, which shared the root-scoping flaw. The bug was in post-SQL result assembly, so it was dialect independent.
- Regression: `SqliteDualPathSameTableTests`.

## 0.4.8 — 2026-06-18

### Security — dependency bumps (Dependabot)

- Resolved 7 of 8 Dependabot advisories in the JS workspace: `astro` → 6.4.8 (2× high/moderate), `vite` → 7.3.5 (high/moderate), `form-data` → 4.0.6 (high), `js-yaml` → 4.2.0 (moderate, via pnpm override), `@babel/core` → 7.29.7 (low). `form-data`/`js-yaml` pinned through root `pnpm.overrides`.
- Deferred: `esbuild` (low, build-time only) stays at 0.27.7 — pinned transitively by `vite@7.3.5`; will clear when Vite bumps its esbuild range. Forcing 0.28.1 across vite/storybook/webpack risks the build for a low-severity dev-only advisory.
- All workspace builds (docs, edit-db) and JS test suites (1389 tests) pass on the updated tree.

## 0.4.7 — 2026-06-18

### Changed — edit-db navigator

- Nested records now edit **in place**. The edit dialog is prop-driven (`DataEditDialog`) and opened from each grid's local state instead of routing, so editing a child / grandchild / side-column row no longer rewrites the root route and collapses the drill context. Saved changes refetch in the grid you edited.
- Row action toolbar (edit/delete) now **overlays the row** — pinned to the row's right edge, vertically centered — instead of floating below it, so it's easy to reach. Dismisses on outside tap/click.
- Touch: the row action overlay opens on a **long-press (hold)** rather than hover; a finger move (scroll) cancels, and the follow-up click is suppressed so it doesn't also select the row.
- Many-to-many panel always shows the junction payload fields (removed the show/hide toggle).

### Changed — shared cell formatting

- All grid/detail/popover cells render through one `formatColumnValue` path. The m2m panel and the FK preview popover previously used their own renderers and missed locale-aware formatting; they now match the main grid.
- Added a secondary, context-specific format template: `display-format-preview` column metadata, which falls back to the main `display-format` when unset (used by FK preview popovers). Removed the now-dead `renderScalarValue` and the popover's private `formatValue`.

### Docs

- New guides: Extending BifrostQL (hooks & providers), React Hooks & Components, Embeddable Data Editor; new concept: EAV & the `_meta` field.
- Sidebar now surfaces the previously-orphaned concept pages (computed columns, lookup-table enums, pivot, visual query builder) and a Desktop Navigator section.
- Documented the new API surface: generic `Add*Transformer<T>` registration + metadata auto-registration, before-commit veto hooks, async `TransformAsync`/`ValidateAsync`, soft-delete `_onlyDeleted`/`_hardDelete` args, `_availableTransitions`, and `_agg` aggregates.

## 0.4.1 — 2026-05-18

### Added — composite foreign keys

- `TableLinkDto` carries `ChildIds`/`ParentIds` ordered column lists alongside the back-compat scalar `ChildId`/`ParentId`; `IsComposite` shortcut on both `TableLinkDto` and `TableJoin`.
- `ForeignKeyRelationshipStrategy` now resolves and links composite FKs across all four dialects (previously skipped).
- SQL emitter routes single-column joins through the historical `JoinId` / `src_id` aliases and composite joins through suffixed `JoinId_<i>` / `src_id_<i>` aliases. Multi-column ON-clauses AND every per-column equality.
- `ReaderEnum` resolves composite join keys via `JoinKeyValues.FromParentRow` + `JoinKeyMatcher.FilterRows`/`FindRow`. Both `Single` and `Join` query types pass through one path.
- New `JoinKeyNames` is the single source of truth for the join-alias convention.
- `TableJoin` owns its own SQL emission (`EmitJoinIdProjection`, `EmitSrcProjection`, `EmitOnClause`); `GqlObjectQuery` shrinks ~60 LOC and no longer knows the alias scheme.

### Added — local dev infra

- `docker-compose.test.yml` stands up sqlserver 2022 + postgres 16 + mysql 8.4 with the same images, ports, and creds as `.github/workflows/dotnet.yml`.
- `scripts/test-env.sh` exports `BIFROST_TEST_{SQLSERVER,POSTGRES,MYSQL}` matching CI byte-for-byte.

### Added — tests

- 8 new composite-FK integration tests (2 per dialect × sqlite/sqlserver/postgres/mysql) exercising child→parent and parent→children navigation against a `TenantInventory`→`TenantLocations` fixture with a colliding `LocationId=10` across tenants. A single-column join would crosswire those rows; the composite emission keeps them isolated.
- New `CompositeJoin_EmitsAndedOnClause_WithSuffixedJoinIds` Core unit test asserts the suffixed-alias SQL shape.
- `ForeignKey_Composite_IsSkipped` flipped to `ForeignKey_Composite_LinksWithFullColumnLists`.

## Before 0.4.1

Changes from `3c42a60` up to 0.4.1.

### Added — state-machine + workflow

- New `Auth/StateMachineConfigCollector`, `StateMachineDefinition`, `StateTransitionInfo`, and `StateTransitionAuditObserver` wire a metadata-driven state machine into the mutation pipeline.
- `Modules/StateMachineMutationTransformer` enforces role-qualified transitions; `MutationObservers` and `StateTransitionObservers` fire post-commit and are fail-soft (per-observer try/catch + `ILogger`).
- `Workflows/` runtime: `IWorkflowRunner`, `IWorkflowDataExecutor`, `WorkflowDefinition`, `WorkflowScheduler`, `WorkflowTriggerHost`, `WorkflowConfigCollector`. Membership-manager sample wires it via `HostedSpa`.
- `DbTableBatchResolver` collects a `BatchActionOutcome` per action and notifies the observer chain after the batch transaction commits — previously batch insert/update/delete/upsert produced no notifications.

### Added — lookup-table enums

- Lookup-table enums: tables marked `enum:` emit GraphQL enum types (`{Table}Values`); FK / `enum-ref` columns are typed, filterable, and writable as enums with value↔name mapping across all four engines (value-valued / Approach A). Soft-deleted lookup rows are excluded from membership; membership is per-connection (not tenant-scoped); the redundant FK navigation field is suppressed when its column is an enum. Drift reads as `null` with a logged warning. See `concepts/lookup-table-enums`.

### Added — dialect support

- `ISqlDialect.SupportsNativePivot` (default `false`, `true` on SqlServer). `PivotSqlGenerator.GeneratePivot` is the dialect-aware entry point that routes to SqlServer native PIVOT or the engine-agnostic CASE WHEN cross-tab.
- `ISchemaReader.SchemaData` carries an `IReadOnlyList<DbForeignKey> ForeignKeys`; all four schema readers (`Sqlite`, `SqlServer`, `Postgres`, `MySql`, plus the legacy Core copy of `SqlServerSchemaReader`) now load FK metadata from the catalog. Enables self-FK relationship detection across all engines.
- `_agg(value: { joinTable: { column: ... } } operation: ...)` SQL emission flows through `ISqlDialect.EscapeIdentifier` + `TableReference` (was bracketed for SqlServer only). Verified end-to-end on SqlServer, Sqlite, Postgres, MySQL for Count/Sum/Avg/Min/Max.

### Added — tests

- Integration tests against real `mcr.microsoft.com/mssql/server:2022-latest`, `postgres:16`, and `mysql:8.4` containers via the `.NET` workflow service definitions. Sqlite runs in-memory.
- `Aggregate_NestedJoin{Count,Sum,Avg,Min,Max}_ShouldReturn*` in each `*FullIntegrationTests` suite.
- `SelfReferencingTable_ShouldHaveSelfJoin` un-skipped for all four `*SchemaLoadingTests` (was deferred — the FK-loader gap is closed).
- `BareColumnAggregate_ThrowsWithClearError` codifies the contract for `_agg` without a nested-FK link.
- `PageBaseQuerySuccess` un-skipped: linked sub-queries now forward parent `Offset`/`Limit`/`Sort` when bounds are positive.
- `FakeSchemaLoadsWith{,out}DynamicJoins` un-skipped after aligning `GetFakeTables` fixture columns with the schema generator (every column now carries `GraphQlName`; non-identifier characters sanitized to `_`).

### Changed — production

- `PostgresDialect.ReturningIdentityClause` is now `null`; the resolver falls back to `SELECT lastval() ID`. The hardcoded `RETURNING id AS ID` clause assumed an `id` column on every table, which broke the common `<table>_id` convention.
- `SqlServerDialect.ReturningIdentityClause` is now `null`; the resolver falls back to `SELECT SCOPE_IDENTITY() ID`. The previous `OUTPUT INSERTED.id AS ID` clause sat in the wrong syntactic position (after `VALUES` rather than between the column list and `VALUES`).
- `TableLinkDto.GetSqlSource{Columns,TableRef}` / `GetSqlDestTableRef` take an `ISqlDialect` and route quoting through the dialect.
- `GqlObjectQuery.GetRestrictedSqlParameterized` forwards parent pagination into the linked DISTINCT sub-query when `Offset > 0` or `Limit > 0` (skips the `Limit == -1` "no limit" sentinel and `Offset == 0` to avoid `42P10` and MySQL "DISTINCT incompatible with ORDER BY").
- `GqlObjectQuery` sort-token switches throw `BifrostExecutionError` with the offending token and supported suffixes instead of bare `NotSupportedException()`.
- Deleted unimplemented `SimpleAggQuerySuccess`, `SimpleAggAndJoinQuerySuccess`, and `SimpleCountQuerySuccess` tests; the top-level `__agg_<table>` field they exercised was never wired into production.

### Fixed

- Sqlite/Postgres/MySql schema-loading tests use per-test-instance DB names so xunit fixtures don't collide on the shared cache.
- `SqlServerSchemaLoadingTests` GO-batch split uses a multi-line, case-insensitive regex on lines containing just `GO` (the previous substring split fired inside identifiers like `Orders`).
- `ListDatabasesTests` Postgres finalizer splits `pg_terminate_backend` + `DROP DATABASE` into two separate `ExecuteNonQuery` round-trips (Npgsql 9 implicitly pipelines multi-statement CommandText, and `DROP DATABASE` is rejected inside a pipeline with `25001`).
- `BifrostUITemplateTests` resolves `Program.cs` via `[CallerFilePath]` instead of a hardcoded absolute path that broke outside one developer's checkout.
- `ParseWpConfigOutput` reframes the "expected JSON array" branch to call out wrong-format JSON (was misleadingly labelled "non-JSON output").

### CI

- `.github/workflows/dotnet.yml`: bumped `actions/checkout` v3 → v4 and `actions/setup-dotnet` v3 → v4. `FORCE_JAVASCRIPT_ACTIONS_TO_NODE24=true` set on all three workflows ahead of the 2026-09-16 Node.js 20 runner removal.
- `SqlServer 2022`, `Postgres 16`, and `MySQL 8.4` services attached to the build job. `Test Integration` step exercises Sqlite (always), SqlServer, Postgres, MySQL via `BIFROST_TEST_*` env vars. MySQL `max_connections` raised to 500 to survive parallel xunit fixtures.
- Dependabot alerts: 0 open (was 20). `pnpm audit` clean. vitest 2 → 3, vite 5 → 7, `@vitejs/plugin-react-swc` 3 → 4 in workspace packages.

### Docs

- `docs/research/agg-dialect-survey.md` enumerates every `_agg` SQL emission path, flags hardcoded dialect tokens, and pins the gap list the cross-dialect work closed.
- `SKILL.md` placeholder for agent skill discovery.
- `docs/src/content/docs/guides/state-machines.md` and `docs/src/content/docs/guides/workflows.md` cover the new subsystems.

### Known gaps (tracked in worktrack workspace `bifrostql`)

- Pivot end-to-end coverage across the four engines (`PivotSqlGenerator` is not yet wired into the GraphQL execution pipeline).
- Composite-key foreign keys are resolved, linked, and emitted by `ForeignKeyRelationshipStrategy` since 0.4.1, but the heuristic detection strategies (name-based, many-to-many, polymorphic) still skip composite keys.
- E2E coverage for state-machine + workflow + AppMetadata subsystems is unit-level only.
- `BifrostDispatcher` per-pair `_join_<table>` / `_single_<table>` wiring is inconsistent with the schema generator output (silently harmless today).
- `BifrostQL.Host` has no integration smoke test.
- `FORCE_JAVASCRIPT_ACTIONS_TO_NODE24` override removable once Actions runner default flips to Node.js 24 (or upstream actions publish v5).
- Two separate WorkTrack stores (REST container vs local MCP) for the planning workspace — drifted multiple times, needs consolidation.
