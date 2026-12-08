# Changelog

All notable changes to `@standardbeagle/edit-db` are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/).

## [Unreleased]

### Breaking changes
- **The data layer is `@bifrostql/react`** (issue #88). `@bifrostql/react` is now a dependency (installed with the editor, and external in the bundle so an app that also uses it gets one copy). Every editor request goes through its client: with `uri` its own HTTP POST, with `fetcher` your fetcher as its transport. What a host sees:
  - `GraphQLRequestError` now extends `@bifrostql/react`'s `BifrostGraphQLError`: `instanceof` either class holds, `name` is still `'GraphQLRequestError'`, `errors`, `data` and the `; `-joined message are unchanged, and `code` and `fieldErrors` are new. `GraphQLError` is react's `GraphQLErrorEntry` (`extensions.code` typed as a string); `errors` is now a readonly array.
  - `HttpGraphQLFetcher` and the `uri` prop: a non-2xx response rejects with `BifrostQL request failed: HTTP 500 Internal Server Error` (was `GraphQL request failed: 500 Internal Server Error`); a 401 rejects with react's `BifrostAuthError` (was a plain `Error`); an answer with neither `data` nor `errors` rejects (it resolved `undefined`); an empty `variables` object is left out of the body (was sent as `{}`). Match on `instanceof` or `code`, not the text.
  - A `fetcher` now receives a third argument's `headers` (`GraphQLQueryOptions.headers`): the headers the data layer adds, such as a write's `Idempotency-Key`. A fetcher over HTTP should send them. A fetcher rejection that carries an `errors` list is read as the server's answer; any other rejection as a failure with no answer.
- **Query-cache keys are `@bifrostql/react`'s** (`['bifrost', scope, query, variables, view]`, from `bifrostQueryKey`; `scope` is the `uri`, or `'edit-db'` with a `fetcher`). Keys such as `['tableData', table, …]`, `['editRecord', …]` and `['dbSchema']` are gone: a host that reads, seeds or invalidates the editor's cache by those keys must match `queryKey[0] === 'bifrost'` and the view name in `queryKey[4]` instead.
- **A write invalidates every cached data entry of the editor**, not a fixed list of views: only the schema read is kept. Seven views used to stay stale after a write (grouped grids and their members, content panels, composite FK labels, FK filter lookups, form runners); they now refetch. Views on screen refetch at once, the rest on their next mount.
- **Every write sends an `Idempotency-Key` header** (`@bifrostql/react`'s write hooks: a v4 UUID per save, delete and bulk save, made with `randomUuid`, so also on a plain-HTTP or LAN origin). A save retried after a call that got no answer (the request failed, or a non-2xx status) repeats the key, so a server recording operation ids applies it once; a GraphQL answer forgets it. A host with a CORS allow-list must allow the `Idempotency-Key` request header, or every write's preflight fails. A custom `fetcher` receives the header in `options.headers` and should send it.
- **Bulk deletes and bulk saves are checked against the primary key before sending**: an updated or deleted row missing any key column, or a row with no columns, is refused (react's `buildDeltaVariables`). The document text is react's `mutation Delta($delta: <table>_delta) { <table>(delta: $delta) }` (was `mutation deleteMany(...)` / `mutation saveDelta(...)`); the wire shape is the same.
- **Field validation is `@bifrostql/react`'s `validateField`**, so a form shows the server's own sentence before submit: messages name the field and end with a period (`qty must be at least 1.`, `email must be a valid email address.`) instead of the label (`Qty must be at least 1`, `Invalid email address`). Newly refused, as the server refuses them: a value off the column's `step`, a value outside its `enumValues`, and a pattern written with a leading `^` that only matched a prefix (patterns are wrapped as `^(?:pattern)$`, as the server wraps them). No longer refused on the client: a pattern JavaScript cannot compile (the server decides) and a `time` value with a day part (`1.12:30`). `anchorPattern` and `temporalKindOf` are gone from `lib/field-validation` (internal; not exported from the package).
- **The schema is read by `@bifrostql/react`'s `useDbSchema()`**: its `query DbSchema` document replaces the editor's `query dbSchema`, and also selects each table's `allowedActions` and each column's `readable`, `writable` and `required`. A server whose `_dbSchema` lacks those fields (BifrostQL builds before the policy projection) refuses the read and the editor shows the schema error. The model is cached once per provider, with no expiry, and shared with react's `usePolicy` and write validation; a test double answering the schema read must answer react's `DB_SCHEMA_QUERY` text.
- **Grid filters travel as one `$filter` variable** (`TableFilter<Table>Input`, built by `@bifrostql/react`'s `buildFilterInput`) instead of GraphQL text with one `$cf_<column>_<n>` variable per value. This covers the grid, its export, the grouped summary, the group member rows and drill and by-id grids, where the row key stays a typed `$id`/`$pk_*` variable and the grid's own filters join it as `{and: [<key>, $filter]}`. The document text no longer changes with filter values. Values are still coerced to the column's scalar (BigInt and Decimal as exact decimal text), and a date-only bound is still widened to the day. The `cf` and `filter` URL parameters and the per-scalar operator menus are unchanged. A range now reaches the server as `_gte` + `_lte` rather than `_between`. The `bifrostql:visualize` event's `filter` is the grid's own `$filter` value, so a chart now receives coerced values and day-widened dates, as the grid sends them.

### Performance
- Grid cells format through one compiled formatter per column (`columnFormatter`): no `Intl.NumberFormat` built per number/percent cell, no `toLocaleString` per `DateTime` cell. Number cells go from ~273 to ~7 µs each.

### Fixed
- **The record dialog checks a typed value on every change** (`fieldValidators` `onChange`): `12abc` in a number field reads as invalid before blur. An empty field still waits for blur or submit, so a required field does not complain while it is being filled.
- **PostgreSQL timestamps format as date-times in the grid** (`resolveDisplayFormat`): `timestamp without time zone`, `timestamp with time zone` and `timestamptz` read as `Jan 1, 2025, 7:00 AM`, not raw ISO text. A SQL Server `timestamp` (rowversion, GraphQL `String`) is not a date.
- **Large text columns read inline in the grid, and NULL reads NULL** (`isDeferredGridColumn`, `isLargeTextDbType`). MySQL TEXT/LONGTEXT and SQL Server `nvarchar(max)`/`ntext`/xml were left out of the grid read and showed a "content" badge on every row, NULLs included. Only large non-text values are deferred now.
- **Filling a money or decimal field in one go replaces its value** (`useExactNumberField`). An autofill, dictation or assistive insert that selects the field's text and inserts at once appended to the old value (`10` then `575` saved `10575`): the display-to-edit text swap ran after the selection. It now runs in the focus handler, which selects the whole edit text unless a pointer press caused the focus (the hook returns an `onPointerDown` to put on the input). The edit text trims the database's padding back to the grid's places (`575.0000` edits as `575.00`; `exactNumericEditText`).
- The table toolbar is a named region (`Table tools`) instead of a `<header>`, which outside `<main>` was a second banner landmark beside the host page's.
- The table list is one Tab stop (roving tabindex): ArrowUp/ArrowDown/Home/End move between tables and schema headers, ArrowRight reaches a table's actions button and ArrowLeft comes back. New `skipLink` prop (default `true`): a host with its own header above the editor turns the editor's skip link off and renders its own as the page's first Tab stop.
- The grid is named for its table (`DataTable`'s new `label` prop, set by the table view): a screen reader announced an unnamed grid.
- An open `Select` makes the rest of the page `inert` while its list is open (Radix hid it with `aria-hidden` only, leaving its controls focusable: axe `aria-hidden-focus`). Restored when the list closes; elements that were already inert stay inert.
- Opening a table sends its grid read once. `TableView` waits for the grid's fitted page size before the first read (`useDataTable`'s new `waitForPageSize` option); the first read used to go out at the 50-row default and be aborted a frame later by the fitted size.
- A relationship to a view (or any table) with no primary key selects the relationship's own columns, never a guessed `id`; the grid of a table joined to a PK-less view used to fail with "Cannot query field 'id'". One pair of helpers (`joinKeyColumns`, `joinLabelColumn`) replaces the four `?? 'id'` fallbacks.
- The schema error screen offers Retry, which re-reads the schema, and no longer blames the connection string.
- The edit dialog shows a server refusal under the field it names (`extensions.columns`), as well as in the banner, which is now announced (`role="alert"`). Editing the field clears it.
- **Keyboard and screen-reader access (WCAG 2.2 AA).** Every control is named (quick search, filter operators and values, bulk edit, icon buttons); a sidebar table link reads its stats as a sentence. Resize handles, including each grid column's, are separators with their size and arrow-key control. The grid is one Tab stop (the ARIA data grid pattern, `useGridKeyboard`): arrow keys, Home/End and Ctrl+Home/End move between cells, Enter or F2 goes into a cell's controls and Escape comes back. It reports its row position across pages, marks the selected row, names its keys (Enter, E, Delete, F2) on each cell and edits the focused cell in place with F2; a "Skip to table data" link jumps to the grid. Closing a dialog returns focus to the row or button that opened it (or to the grid's region when that row is gone). The detail panel's related tables are tabs. Save and load errors are `role="alert"`; the character counter announces only its last ten characters. Text on filled controls reaches 4.5:1, an open menu no longer sets `aria-hidden` on the page, animations stop under `prefers-reduced-motion`, and below 480px of width or height the editor keeps a usable height (the sidebar starts closed below `md`).
- **Theme tokens `--ui-primary-fill` and `--ui-destructive-fill`** paint filled buttons, checkboxes and toggles under `--ui-*-foreground` text. They default to `--ui-primary` / `--ui-destructive`, so an existing theme is unchanged; set a darker shade when the brand colour is too light for white text.
- **`exportHeaders(columns, format)`**: JSON keys are column names, CSV headers labels; both export paths use it (UI-020).
- **`chartFilter(filters, table, quickSearch)`** carries the header filter into the Visualize event (UI-018).
- **`InlineCellEditor` uses a textarea past 60 characters or with a newline; the footer shows `totalRows`** (UI-021, UI-023).
- **`summableColumns(table)`** excludes key, identity and foreign-key columns; `DataTable` takes `sumColumns` for the group-by sum picker (UI-017).
- **`DataPanel` drill scope and not-found state; `RowActions` hides when its row is detached and follows scrolling** (UI-014, UI-022).
- **Quick search.** `pickDefaultSearchColumn(options, configured, labelColumn)` prefers the label column, then the first text column; `Header` reports an unsearchable term (`role="alert"`, `aria-invalid`) and an empty Filter clears the `filter` param (UI-012).
- **Delete confirm lists dependents.** `buildDependentCountsQuery(table, pks)` reads `<link>(limit: 1) { total }` per multi-join for the rows being deleted; `TableView` shows the non-zero counts in the confirm (`data-testid="delete-dependents"`) (UI-007).
- **Staged inline edits: validated on commit, guarded on navigation.** `DataTable` takes `validateCell(rowId, columnId, value)`; `TableView` answers with `validateFieldValue` (the server's rule), and a refused value keeps the cell editor open with the message (`role="alert"`, `aria-invalid`) instead of staging it. `usePath` gains `useNavigationBlocker`: `PathProvider` asks every registered blocker before a navigate/back/forward and holds a blocked one behind a "Discard unsaved changes?" confirm; `TableView` blocks leaving its table while edits are staged, and warns on `beforeunload`. `blankMeansNull(column)` (nullable numbers, dates, enums, FKs) gets the inline "Set NULL" button, and a cleared cell of such a column is staged as null, not `''`.
- **An insert leaves a NOT NULL column with a DEFAULT to the database.** `Column` carries the server's `required`; `dbSuppliesInsertValue(column)` (NOT NULL and `required: false`) and `isFieldRequired(column, isInsert)` in `lib/mutation-payload.ts` are the one rule the record dialog, the form runner and subforms use. Such a column is optional on insert, seeded as null ("Database default"; a boolean gets a "(database default)" / Yes / No select, the form runner an indeterminate checkbox), and `coerceDetail` leaves it out of the insert while untouched or blank. An untouched NOT NULL boolean with a DEFAULT was sent as `false`. Updates still require every NOT NULL column.
- **Typing over a tabbed-into `money` / `decimal` field replaces its value** (`useExactNumberField`). Swapping the at-rest text (`575.00`) for the stored value (`575.0000`) on focus collapsed the selection Tab made to a caret at the end, so typing `600` sent `575.0000600`. A focus that selected the whole text selects the whole stored value again.
- **A column is named by its `label` metadata.** The grid header, filter picker and edit form use the column's `label` (`dbo.SalesOrder.OrderDate { label: Ordered }` heads the column "Ordered"), through `@bifrostql/react`'s `columnLabel`; a column without one keeps its humanized name.
- **A foreign-key cell shows its row when the linked table is labelled by its own key** (`dbo.SalesOrder { label: OrderId }`): the grid selects the key once and no `label` alias, and the cell read only the alias, so it was blank.
- **A form field names a linked row by its label, and shows money as the grid does.** The form runner's single-column foreign-key field is a dropdown named by the linked row's label (it held the bare key), through `lib/row-label.ts`, the one label resolution the grid's FK cell, the record dialog and the reference queries share. A subform's rows show a foreign key by its label too, selected through `singleJoinSelection`, the grid's own nested block. A `money` / `decimal` field in the form runner and the record dialog shows the grid's text at rest (`575.00`, was `575.0000`) and the stored value while focused (`useExactNumberField`); the form runner's is a text input, as the dialog's already was, so a value never passes through a double.
- **The drill breadcrumb names a row by its label** (`from Customer Ashgrove School`, was `#8`): a drill frame carries the drilled row's label (`DrillFrame.filterLabel`) from every drill source; a table labelled by its key keeps `#key`.
- **The form runner binds a form saved with database column names** (`OrderId`, as the desktop form builder saves them) to the schema's GraphQL names (`orderId`), for fields, subform columns and widget hints. On a PascalCase schema it showed "This form has no fields that match the current schema."
- **Pasting a very long number no longer freezes the editor.** Numeric cell parsing (`parseScalarNumber`, the write payload's numeric coercion) and dbType classification (`isBinaryDbType`, `isJsonDbType`, `isLongTextDbType`) used regular expressions that backtracked quadratically on long digit runs or many `(`; they now run in linear time with the same answers.
- Nullable `DateTime` grid columns render like every other date column: `display-format` (`relative`, `date`, `time`, …) applies, the exact instant shows on hover, and the column sorts and filters on the stored value instead of localized text. Before, only NOT NULL and `DateTimeOffset` columns got this; nullable ones fell to a separate `toLocaleString` path
- A placeholder instant (Unix epoch, year 0001) in a date column shows a muted `unset` with the stored value on hover. Nullable columns used to blank it to an empty-looking cell and NOT NULL ones printed it (`Dec 31, 1, …`); an unparseable date now shows its raw text instead of a blank
- The form runner and its subforms (`FormRunner`, `FormRunnerView`, `FormSubformPanel`) style with the theme tokens instead of hard-coded light colors, so they follow dark mode and host themes like the rest of the editor
- Select menus open directly beneath their trigger (`position="popper"` default); the item-aligned mode drifted long FK lists away from their label inside the scrolling edit dialog
- Table labels drop a legacy `tbl` prefix (`tblStock` → "Stock", `tbl_order_hdr` → "Order Hdr"); column labels keep every word. `money`/`smallmoney`/`decimal`/`numeric` cells with no `display-format` are grouped and trimmed to their significant places, at least to the cent (`5000.0000` → `5,000.00`, `1.2345` kept), with the stored value on hover; `display-format: raw` keeps the stored text
- A change made outside the editor (another client, a script) stayed off the grid until a page reload: rows are cached for five minutes and nothing pushes changes. The grid toolbar has a Refresh button (`aria-label="Refresh rows"`) that re-reads every cached data entry of the editor (`refreshTableData` in `lib/invalidate`, the same reach as a write), spinning while the grid fetches; staged cell edits survive it
- **The drill breadcrumb pairs each level with its own row (#91).** Opening a customer from an order's FK cell labelled the crumb "from Order Hdr #1151", and the collapsed order level showed "#1151", although 1151 is the customer's key. A drill that opens one row now reads "Customer #1151"; a child list reads "from Customer #1151"; a collapsed level shows its selected row only when the level below is scoped to it. A composite key names every column, `#(Order 7, Line 2)`, instead of the route text.
- **A legacy `tbl` table reads the same on every screen.** `tblOrderHdr` showed as "Order Hdr" in the editor but as "Tbl Order Hdr" or `dbo.tblOrderHdr` in the desktop UI's ER diagram, query builder palette and canvas, form builder (table picker, form title, field and subform labels), chart and pivot table pickers and dashboard count labels. Every surface now uses one humanizer, `humanizeName` / `humanizeTableName` from `@bifrostql/react`, which drops the schema and a `tbl`/`TBL_` prefix; the form builder adds the schema only when two tables would read the same. A source scan (`examples/edit-db/src/lib/display-names-hygiene.test.ts`) fails on a second copy in any of the three client packages.
- **Money and decimals read the same on every screen; exports stay raw.** After the grid learned to show a `money` value of `5000.0000` as `5,000.00`, the form subform grid, grouped-grid group keys and sums, the `BifrostTable` component, the desktop UI's pivot cells, chart axes and tooltips, report cells, band headers and totals, and dashboard count and table tiles still printed the stored text. All of them now go through one formatter, `formatNumberForDisplay` / `formatCellForDisplay` from `@bifrostql/react`, which formats decimal text exactly (no rounding through a double). CSV exports keep the raw value, and the inline cell editor keeps decimal input with more than 15 significant digits as text. A source scan fails on an `Intl.NumberFormat` built anywhere else in the three client packages.
- **A collapsed panel gives its space back.** Two more layouts kept a hidden neighbour's track. Closing the editor's sidebar in a narrow window and then widening it left the sidebar unreachable: its grid column stayed `0px` at every width, and the toggle that reopens it is hidden on wide screens. The column is now `0px` only below the `md` breakpoint. Collapsing the detail panel under the grid hid its body but kept the split height, so the grid stayed short above an empty band; the region now shrinks to the panel's header and the resize handle hides until it is expanded again.
- **"Unsaved changes" means a value changed, not that a field was touched.** Three more places counted a touch: `@bifrostql/react`'s table editing marked a row dirty (and raised the leave-page prompt) as soon as a cell editor opened; the form runner treated a field typed back to its loaded value as an edit, so a refetch never re-seeded it and Save could write the old values over another client's change; and the query builder asked to discard an untouched design that the Visualize action had just seeded.
- **Every data view can re-read data changed elsewhere.** After the grid's **Refresh rows** button, the other views still showed their first read until reopened: the form runner gains **Refresh record** (unsaved edits are kept), the row edit dialog reads the row again each time it opens instead of seeding from a 5-minute cache, and the desktop UI's chart, pivot, dashboard and report gain **Refresh** / **Re-run** buttons.
- **A selected row stays with its own table.** Clicking an order's customer cell selected the order row and then opened the customer table, whose detail panel looked up the customer with the order's key and showed "No results". The selection now records its table, so another table opens with no row selected.
- The toolbar above the grid (`DataTable`) was one non-wrapping `justify-between` row: with Refresh, Visualize, Export, the Stacked/Grid toggle and the two `w-40` Group selects showing, a 1280 px window clipped its right-hand controls. The toolbar and the pagination footer now `flex-wrap`, the right-hand group keeping right (`ml-auto justify-end`) when it drops to its own line
- **The start page has no "(Select)" bar.** Before any table was chosen, the editor's top bar read "(Select)" beside a disabled back button, under the page's own "Select a Table" heading. It now shows nothing until there is a table, or history to go back to.
- **Record dialogs no longer treat a plural table label as one row.** The add dialog read "New Customers" and the edit dialog "Customers : Søren Perlman"; they now read "New row in Customers" and "Customers: Søren Perlman". The not-found message ("No row in Customers matches the key 7") and the form runner's delete confirmations ("Delete this row from Customers?") are worded the same way.
- **A grouped grid's totals over money read as the column does.** The Group by summary showed a sum over a `money` or `decimal` column with the bare number rule ("2,755.8"); it now uses the column's scale ("2,755.80"), through `@bifrostql/react`'s `formatMeasureForDisplay`.
- **The form runner's navigation says what it does.** The record buttons read « First, ‹ Previous, Next ›, Last », Refresh and Close (their accessible names are unchanged) instead of glyphs that render as emoji. The position reads "Record 3 of 60" while browsing and "Record with key 62" for a record opened by key (composite keys as "10, 3"); it used to switch between "3 of 60" and the raw route "key 10::3", and an empty table now reads "No records" (was "0 of 0").
- **A subform grid names its actions column** ("Actions", visually hidden), and its Edit and Delete buttons no longer run together.
- **An export capped at the row limit asks in an in-app dialog** ("Export the first rows only?") instead of the browser's `confirm`.

### Changed
- Boolean cells (grid, FK previews, many-to-many panels) render a check or a cross with the value as hover and screen-reader text, instead of the words `true`/`false`. A non-boolean value in a Boolean column still shows raw

### Added
- `onUnsavedChange` editor prop: called with `true` when the editor starts holding staged (unsaved) inline grid edits, in any grid, and `false` when they are saved, discarded or unmounted. A host that unmounts or remounts the editor (disconnect, a transport or profile switch) can ask the user first; moves inside the editor were already guarded.
- `PromptDialog` (a one-field text dialog: title, label, initial value, `onSubmit` with the trimmed text) and `ConfirmDialog` are exported, so a host can replace `window.prompt` / `window.confirm` with the editor's own dialogs.
- `defaultSort` editor prop: the sort each grid opens with, per table or `"*"` for all (e.g. newest-first); an entry naming a missing or non-orderable column falls back to the built-in default
- `defaultSearchColumns` editor prop: the column the header quick-search starts on, per table, for tables people navigate by a business key
- Comprehensive JSDoc comments for all public components and hooks ([DART-Y619slzDqm04])
- SEO-optimized README with installation guide, usage examples, and API documentation ([DART-Y619slzDqm04])
- Type documentation in `src/types/schema.ts` with inline examples ([DART-Y619slzDqm04])

### Changed
- Improved documentation for `Editor`, `DataTable`, `DataEdit` components ([DART-Y619slzDqm04])
- Enhanced hook documentation for `useSchema`, `useDataTable`, `getFilterOperators` ([DART-Y619slzDqm04])

## [0.3.80] - 2025-03-18

### Added
- Character counter for text inputs with maxLength validation
- Range hints for numeric inputs with min/max constraints
- Pattern validation with custom error messages
- Enum field support with labeled options
- Content viewer component for long text and binary fields

### Changed
- Improved form layout with grouped field types (standard, boolean, content)
- Enhanced error handling in mutation operations

## [0.3.0] - 2025-02-15

### Added
- Multi-column side panel navigation for related records
- Foreign key cell popover for quick record preview
- Column visibility toggle in data table
- Row selection with bulk delete operations
- Auto-fit page size based on viewport

### Changed
- Refactored data table to use TanStack Table v8
- Improved column resizing with localStorage persistence

## [0.2.0] - 2025-01-20

### Added
- Initial release of @standardbeagle/edit-db
- React component library for database administration
- GraphQL schema introspection for automatic form generation
- Data table with sorting, filtering, and pagination
- Edit forms with validation support
- Foreign key navigation
- Tailwind CSS styling with shadcn/ui components

### Features
- Automatic form generation from database schema
- Built-in validation (required, pattern, range, length)
- Responsive data tables with column resizing
- Relationship navigation (single and multi joins)
- TypeScript support with full type definitions
