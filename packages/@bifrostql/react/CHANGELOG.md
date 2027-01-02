# Changelog

All notable changes to this project will be documented in this file.

While the major version is 0, breaking changes may land in any release, but
never silently: each one is listed under a `### Breaking changes` heading with
the call-site update it requires.

## Unreleased

## 0.5 — 2027-01-02

Everything since 0.4.0; parts of it were in later 0.4 builds.

### Changed

- Developed and tested on React 19, and tested on React 18.2 and 18.3. The peer range already allowed both, and nothing changes for an app on React 18.

### Added

- `tableTitle(table)` reads a table's `title` metadata, and `tableLabels` and `tableLabel` take it as `title`: a table that has one is shown by it.
- `uploadFile(client, table, column, file, { recordId, onProgress, signal })` sends the file of a column that declares `upload` and resolves with its upload token; `fileContentFromToken(token)` is the file column's value for `insertWithFiles`. A refusal of the bytes rejects with `BifrostUploadError` (`status`). `useBifrostClient()` now also carries the provider's `endpoint`, and its `mutate` takes a `signal`. Needs a BifrostQL server from this release.

### Fixed

- An expired session is one event: a read that ends in `BifrostAuthError` is not retried, and the requests of one `BifrostProvider` that fail together share one `refreshToken` call and one `onSessionExpired`.
- `useBifrostTable` renders where `window` has no `location` (React Native): URL sync is off there. `uploadFile` with an absolute endpoint sends there too.
- Exports reject where nothing can be written: `exportCsv`, `exportExcel` and `exportJson` with no `document`, `copyToClipboard` with no clipboard. `triggerDownload` throws with no `document`.
- `BifrostTable` shows a refused save at the cell, with or without `onSaveError`. `RowEditState.refusedCells` carries each refused cell's sentence.
- A row action's `permission: 'update'` no longer also asks for `onRowUpdate`. `rowCan(row, 'update')` still does: it answers whether this table saves edits.
- A primary-key column takes no inline editor, and `usePolicy(table).writable` is `false` for a column the database or the server fills (`isReadOnly`).
- `Pagination` takes `total`, and `BifrostTable` passes it: Next is disabled on a last page that is full.
- `FilterBuilder` uses each column's `filterType` and `filterOptions`: `_eq` for `number` and `select`, the whole day for `date`, `_contains` for text. It sent `_contains` for every column.
- `groupBy` through a to-many relation throws for the page (`{ total, data }`) the server answers; `useBifrostDiff` invalidates nothing when nothing changed; `usePolicy` names itself when used outside a provider.
- `useBifrostInfinite` keys its cache on the first page's variables too: a new filter read through `buildVariables` refetches instead of keeping the previous filter's pages.
- `useBifrostSubscription` clears `data` and `error` when the subscription or its variables change, so the previous stream's last value no longer shows.
- `useBifrostTable` inline editing: a commit whose async `validate` answers late closes only the cell it was for, and one answering after unmount updates nothing.
- `useBifrostTable` all-pages export (`exportCsv(true)` and friends) passes an `AbortSignal` to `fetchAll` and aborts it when the table unmounts, so no file is downloaded after the table is gone.

### Breaking changes

- **`TableToolbarActions` and `ColumnManagementState` have new required
  members.** `TableToolbarActions` gains `visibleColumns` and
  `setVisibleColumns`; `ColumnManagementState` gains `setVisibleColumns`. Code
  that builds either object itself (a typed test mock, a stand-in toolbar) no
  longer compiles until it adds them, for example `visibleColumns: []` and
  `setVisibleColumns: () => {}`. Objects the table and hook hand you already
  carry them.

- **The schema read needs a server that publishes `lengthUnit`.**
  `COLUMN_RULE_FIELDS` now selects `_dbSchema`'s `lengthUnit`, so against a
  BifrostQL server from before this release the schema query fails with an
  unknown-field error. Upgrade the server with this package (they ship as a
  matched version). On `@bifrostql/types`, `DbSchemaColumn.lengthUnit` is
  optional; a column without it counts UTF-16 code units, as before.

- **`humanizeName`, `humanizeColumnName` and `humanizeTableName` spell
  acronyms and split digits from letters.** `customer_id` and `CustomerID`
  read "Customer ID" (was "Customer Id"); `external_guid` "External GUID";
  `api_url` "API URL"; `client_ipv4` "Client IPv4"; `Wide001` "Wide 001".
  An all-capitals run in a mixed-case name stays as written, and `IDs` stays
  "IDs". A `v`/`vw` view prefix is dropped like `tbl` (`vOpenOrders` reads
  "Open Orders"). Code or tests that match the old labels need the new text;
  a `label` from metadata is unchanged.
- **A plain `toggleSort(field)` on one key of a multi-column sort makes it the
  only key.** It used to flip that key's direction and keep the other keys, so
  a single click could never leave a multi-column sort. It now steps the field
  (asc, desc, off) and drops the others, as a header click does in
  spreadsheet grids. To keep the other keys, call `toggleSort(field, true)` (a
  table with `multiSort: true` already does).
- **A table name in `invalidateQueries` reaches every data query in the
  provider's scope.** It used to invalidate only queries whose text named
  the table, so a grid of `customers` selecting `billing_address { street }`
  kept showing the old address after a write to `addresses`. Now every
  cached query in the scope is invalidated except those that read only
  schema metadata (`_dbSchema`, `_grants`, `_maxQueryRows`,
  introspection). Queries on screen refetch after a write; to refetch less,
  pass full query strings (an entry containing `{`) instead of table names.
- **A GraphQL error is an auth failure only by its code.** An error with no
  `extensions.code` whose message said "unauthorized" or "unauthenticated"
  used to become a `BifrostAuthError` and fire `refreshToken` /
  `onSessionExpired`; it is now a `BifrostGraphQLError`. Only HTTP 401 (or a
  transport's `status: 401`) and the codes `UNAUTHENTICATED` /
  `UNAUTHORIZED` take the session flow. A gateway or server operation that
  expires a session must send one of those codes (`ErrorCode = "UNAUTHENTICATED"`) or a 401.
- **Error text changed.** `BifrostGraphQLError.message` joins the server's
  messages with `"; "` (was `", "`). A non-2xx response reads
  `BifrostQL request failed: HTTP 500 Internal Server Error` (was
  `BifrostQL request failed: 500 Internal Server Error`); a 401 the same
  way. An answer with neither `data` nor `errors` reads `BifrostQL answer had no data and no errors` (was `BifrostQL response contained no data`).
  Match on `code`, `instanceof` or `isGraphQLAnswer` instead of the text.
- **An empty `errors` list is not an error.** An answer with `errors: []`
  and `data` resolves with the data; it used to throw a
  `BifrostGraphQLError` with an empty message.
- **Client-side `_contains`, `_ncontains`, `_starts_with` and `_ends_with`
  are case-sensitive.** With `clientSideFilter` (and on computed columns)
  they used to fold case, unlike the server's `LIKE` and the
  `@bifrostql/types` docs. Switch a filter that should ignore case to
  `_icontains` / `_istarts_with` / `_iends_with`.
- **Query-cache keys include the endpoint.** `useBifrost` and
  `fetchBifrostQuery` now key on `['bifrost', endpoint, query, vars]`, and
  `useBifrostInfinite` on `['bifrost', endpoint, query, 'infinite', initialPageParam]`.
  Two `BifrostProvider`s with different endpoints under one app `QueryClient`
  used to serve each other's rows for the same query text. Code that reads or
  invalidates the cache by hand must add the endpoint after `'bifrost'`;
  `invalidateQueries` entries on the write hooks now reach only the provider's
  own endpoint, and now also reach infinite queries.
- **`buildGraphqlQuery` returns `{ query, variables }` and sends filters as a
  variable.** The filter is no longer inlined as GraphQL text: the document
  declares `$filter: TableFilter<table>Input` and the translated filter object
  travels in `variables.filter`. Callers of `buildGraphqlQuery` must send both
  halves (`executeGraphQL(endpoint, headers, query, variables)`), and
  `createCrudHelpers` `list`/`detail`/`lookup` operations now carry
  `variables` too. `buildFilterInput` and `tableFilterTypeName` are exported
  for callers that build their own documents. One document now serves every
  filter value, so the query cache keys on the variables instead of the text.
- **`useBifrostDiff` refuses to change a key column.** The key columns in the
  update's `detail` select the row, and a changed key value used to overwrite
  the `id`, retargeting the update at another row. The mutation now rejects
  without sending; change a key with a dedicated mutation.
- **`useBifrostTable` / `BifrostTable` check edited cells against the
  table's `_dbSchema` rules before saving.** A changed cell that breaks a
  rule (`required`, length, range, step, pattern, input type, enum values,
  type) shows the server's sentence as its cell error and the row is not
  sent to `onRowUpdate` / `onBatchSave`. The rules come with the policy
  projection the table already reads, so there is no extra request. Pass
  `validateSchema: false` to leave them to the server.
- **`UsePolicyResult` has a `rules` field**, and `usePolicy(table)` selects
  each column's rules in the same `_dbSchema` read. Code that builds a
  `UsePolicyResult` by hand (a test double) must add `rules`; code that
  reads the policy query from the cache by its text must use the new text.
- **`TableTheme` has six new required keys**: `groupRow`, `selectCell`,
  `actionMenu`, `actionMenuItem`, `searchInput` and `searchNotice`. Every
  built-in theme and `createBifrostTheme` fill them; a theme object built by
  hand and passed as `customTheme` must add them (or build from
  `createBifrostTheme` and override). `themeOverrides` is unaffected.
- **`SearchState` has `truncated` and `viaError`.** Code that builds a
  `SearchState` by hand must add them.
- **`FieldValidationError.code` is `ValidationErrorCode | string`.** A server refusal tied to a field carries the server's code (`CONFLICT`, `FOREIGN_KEY_VIOLATION`, …). Code that assigns `code` to a `ValidationErrorCode` variable needs a narrowing check.
- **`usePolicy(table)` and write `validate` read from `useDbSchema()`'s
  model when it is cached for the same identity.** Instead of the per-table
  `query Policy($table)` document, `usePolicy(table)` then takes the table
  from the full model and sends one `query Policy { _grants }` read (shared
  with `usePolicy()`); a write's `validate: { table }` takes the rules from
  the model and sends nothing. Its `refresh()` then also re-reads the full
  model and the grants. Without `useDbSchema()` on the page nothing changes.
  No call-site change; a test double that answers only the per-table
  document must also answer `query DbSchema` and `query Policy { _grants }`
  when the page uses `useDbSchema()`.
- **`useBifrostTable` keeps the current rows on screen while the next page,
  sort, filter or search loads** (edit-db's grid does the same). `data` and
  `totalRows` used to empty until the new answer arrived; now they hold the
  previous answer, and the new `isPlaceholderData` is `true` meanwhile.
  Rows of a previous `table` are never kept. A screen that showed a spinner
  on `data.length === 0` should read `isPlaceholderData` (or `loading` for
  the first load); pass `keepPreviousRows: false` for the old behaviour.
- **`useBifrostTable` / `BifrostTable` no longer default `rowKey` to
  `'id'`.** Without a `rowKey` the key now comes from the table's primary
  key in `_dbSchema` (every column of a composite key, in key order), read
  by the policy request the table already sends, and those columns are
  always selected. A table with no primary key used to collapse every row
  onto one identity (`"undefined"`), so selecting or editing one row hit
  them all; its rows are now identified by position (`row-<index>`, one
  render's rows), and keyed writes are refused before anything is sent:
  `rowCan(row, 'update' | 'delete')` and `editable` are `false`, and a save
  sets the row's `saveError` without calling `onRowUpdate` / `onBatchSave`.
  The same refusal holds while the key is still being read. Migration: a
  table whose rows were identified by a column other than its primary key
  must pass `rowKey` (it wins over the schema). Code that built
  `editing.startEditing(String(row.id), …)` should use the new
  `table.rowId(row)`. A test double that answers the policy read must add
  `primaryKeys: ['id']` to the table it projects, or the table is keyless.
- **`createCrudHelpers(table)` has no `['id']` default.** Without
  `primaryKeys`, `detail`, `update` and `delete` throw before building
  anything (`list`, `create`, `lookup` still work), and `primaryKeys: []`
  no longer throws at creation. Migration: pass
  `createCrudHelpers(table, { primaryKeys: ['id'] })`, or read the key from
  `useDbSchema().findTable(table)?.primaryKeys`.
- **`searchVia` on a table with no primary key needs `parentKey`.** It used
  to match the child's key against `id`; it now throws at render naming the
  missing key, and waits (searches nothing) while the key is being read.
- **A table export of every page is paged, and reads up to 100000 rows.**
  `export.fetchAll()` and `exportCsv(true)` (and the other `allPages`
  exports, and `BifrostTable`'s `exportAll`) used to send one request for
  `export.maxRows + 1` rows (default 10000). They now page as edit-db's
  export does: `export.pageSize` rows a request (default 500, never above
  the server's `_maxQueryRows` when `useDbSchema()` has read it), each
  offset advancing by the rows the server actually returned, in the
  table's sort (its key when it has none), until the server's `total`, an
  empty page, or `export.maxRows` (default now 100000, edit-db's limit).
  `truncated` still reports a cut. Migration: pass `export: { maxRows: 10000 }` to keep the old cap; a test double must answer `limit`/`offset`
  pages rather than one `limit: N+1` read.
- **`TableServerQuery.fields` (`useBifrostTable().serverQuery.fields`) is
  `readonly SelectionEntry[]`** (was `readonly string[]`): it carries a
  column's `selection` entries beside the field paths. Code that treats
  every entry as a string must narrow with `typeof entry === 'string'`, or
  hand the list to `buildGraphqlQuery` / `buildSelectionSet`, which take
  both.

### Added

- **`buildInsertWithFilesMutation(table)` and `fileContent(file)` insert a row with
  its files in one mutation.** `fileContent` reads a picked `File` (or any `Blob`)
  into the value a file column takes, and the document sends the row to the
  table's `insertWithFiles`, which needs create on the table and not update.

- **`ColumnConfig.headerLabel`: a name for a column drawn with no heading.**
  A column with `header: ''` was announced by its field path
  (`project_budget_status.percent_used`, `grant_count`), the text of its
  visually hidden heading. `headerLabel` is that text now when set, so a
  compact bar or count column keeps its look and has a name in words. Without
  it the field is used, as before; a nonempty `header` is drawn and still
  names the column. `ColumnSelector` lists the column by it too.

- **Column visibility the page controls: `visibleColumns` and
  `onVisibleColumnsChange`.** On `BifrostTable` and `useBifrostTable`. A page
  with its own columns menu or a stored choice passes the fields to show; a
  column not named is not drawn (header, cells, CSV export) and what only it
  reads is not selected, while its sort and filter are kept; a field a
  client-side sort, filter, grouping or aggregate reads stays selected, not
  shown. Naming it again selects it again, and the rows on screen give way to
  a loading state rather than drawing the new column over rows read without
  it. `renderToolbar` receives `visibleColumns` and
  `setVisibleColumns(fields)`, and `columnManagement` gains
  `setVisibleColumns`; with the prop set, every such change is a call to
  `onVisibleColumnsChange` (fields in `columns` order) that takes effect
  when the page passes the list back; change several columns at
  once with one `setVisibleColumns` call. Without it, the table keeps visibility itself, as before: a column
  added to `columns` is shown on the render that adds it, a hidden column
  taken out and put back is shown, and the actions keep one identity.

- **`textLength(text, unit)`, `integerRange(paramType)` and
  `ColumnRules.lengthUnit`.** `_dbSchema` columns publish `lengthUnit`, what
  `maxLength`/`minLength` count (`codePoints` on MySQL, PostgreSQL and SQLite;
  `utf16CodeUnits` on SQL Server `nvarchar`; `utf8Bytes` on SQL Server
  `varchar` under a UTF-8 collation), and `COLUMN_RULE_FIELDS` selects it.
  `textLength` counts a value in that unit, for a counter beside an input.
  `integerRange` gives the whole numbers an `Int`, `Short`, `Byte` or `BigInt`
  accepts, as `bigint` bounds, so typed key text can be checked before it is
  sent. The selection needs a server that publishes `lengthUnit`.

- **`tableLabels(tables)` and `tableLabel(table, all)`.** Display labels for a
  list of `{ name, schema }` tables, unique where names collide: two
  `Customer` tables read "Customer (dbo)" and "Customer (sales)"; a table
  whose name is unique keeps its plain label. When the schema does not tell
  them apart either, the database name is added.
- **`validateRow` refuses a malformed GUID or IP address** in a
  `uniqueidentifier`/`uuid` or `inet`/`cidr` column, in the server's words
  ("x must be a valid GUID (for example …)."), mirroring the server's new
  schema-derived check.
- **`BifrostTable` accessibility props: `tableLabel`, `rowLabel` and
  `labels`.** `tableLabel` names the table (a visually hidden `<caption>`),
  the scroll region around it and its pagination landmark; it defaults to
  "`<table>` data table", so give each table on a page its own. `rowLabel(row)`
  is the row's name in its controls ("Select Alice", "Expand Alice", "Actions
  for Alice"); it defaults to the first data column's text, else the row key.
  `labels` (type `TableLabels`, defaults in `DEFAULT_TABLE_LABELS`) rewords or
  translates every string the table gives assistive technology. `TableHeader`
  and `Pagination` take `labels`, `Pagination` takes `label`, `ColumnSelector`
  takes `label`, and `FilterBuilder` takes `labels` (`FilterBuilderLabels`).
  `CellEditorProps.errorId` gives a custom `editorComponent` the id of its
  cell's error text, for `aria-describedby`.

- **`@bifrostql/react/chat`: the client for the BifrostQL chat endpoints.** A new entry point with no React and no TanStack Query: `createChatClient({ fetchFn, basePath, headers, credentials })` returns `createConversation`, `streamMessage` (an async iterator of `ChatStreamEvent`s), `resolveConfirmation`, `mediaFetchPath` and `resolveMediaUrl`. `fetchFn` is required, as `(url, init) => fetch(url, init)` or a function that adds your profile header: outside the GraphQL client's transport this package makes no request of its own. `parseSseStream` is the SSE parser underneath. `ChatStreamEvent` adds two events: `view` (a live grid, chart, pivot or dashboard a chat tool produced, as a spec of GraphQL names and filter values to fetch through your own GraphQL client) and `pin-proposal` (the model proposes pinning a view to a dashboard; nothing is saved until the user acts). `parseChatView` and `parseChatPinProposal` drop a malformed envelope, so an unknown view kind never reaches a renderer. The client moved here from `examples/chat`, which now imports it.

- **`labelSortTokens(link, direction, members)`: sort a foreign-key column by its label.** The sort tokens for a foreign-key column that shows its linked row's label: the server's `<link>__<label>` member, then the key columns, or the key columns alone when `members` (from `SORT_MEMBERS_QUERY`, read with `readSortMembers`) does not offer it. `sortEnumTypeName(table)` names the enum to read.

- **`cycleSort(sort, field, additive)`: the header-click sort cycle.** A plain
  click makes the field the only key and steps it asc, desc, off; an additive
  (Shift) click appends it, flips it in place, or removes it. `useBifrostTable`'s
  `toggleSort` uses it (see Breaking changes).
- **Row copy text: `cellCopyText`, `rowsToTsv`, `rowToJson`, `rowToInsert`,
  `quoteSqlIdentifier`, `sqlLiteral`** (types `SqlDialectName`, `CopyColumn`,
  `SqlValueKind`, `InsertTarget`). `rowToInsert` writes one INSERT quoted as the
  server's `ISqlDialect` quotes for `sqlserver`, `postgres`, `mysql` or `sqlite`;
  a number column's value is written bare only when it is a number literal.
- **`pageSizesUnderCeiling(options, ceiling)`**: the page sizes to offer under the
  server's `_maxQueryRows`, with the ceiling in place of larger sizes.

- **`formatMeasureForDisplay(value, column)` formats an aggregate as its column's cells.**
  A `sum`, `avg`, `min` or `max` over a `money` or `decimal` column arrives as a JSON
  number (`2755.8`); with the column's `dbType`/`scale` it reads `2,755.80`, as the
  column's cells do. With no column (a `count`) or an inexact one it is
  `formatNumberForDisplay(value)`.

- **`columnLabel(column)` names a column for display.** It returns the column's `label`
  metadata pair from `_dbSchema` when it has a non-blank one, else `humanizeName(dbName)`.
  edit-db's grid, filter and forms use it, so `{ label: Ordered }` heads the column "Ordered".

- **A `defaultSort` entry may name a dotted sort member no column shows.**
  `{ field: 'pins.exists', direction: 'desc' }` is sent as the server's
  `pins__exists_desc` (rows with a related `pins` row the caller can read
  first) when the table's sort enum lists it, and left out otherwise, as a
  dotted column's sort is. After the `groupBy` field it orders rows within
  each group: `defaultSort: [clients.name asc, pins.exists desc, name asc]`
  with `groupBy: { field: 'clients.name' }` shows the caller's pinned rows
  first in each client. Before, a dotted sort was sent only for a sortable
  column of that field.
- **`bifrostQueryKey`, `bifrostCacheScope`, `invalidateBifrostQueries` and
  `readsOnlySchema` are exported**, so code that runs its own `useQuery`
  (with `useBifrostClient`) can key its entries the way the hooks do
  (`['bifrost', scope, query, variables, suffix?]`) and have a write's
  `invalidateQueries` reach them. `bifrostCacheScope(config)` is the
  provider's scope (`cacheScope`, else `endpoint`).
- **`DB_SCHEMA_QUERY` and `dbSchemaQueryKey(scope, identity?)` are
  exported**: the document `useDbSchema()` sends and the key it caches the
  answer under, for a test double that answers it or code that seeds or
  reads the model from the cache.

- **`useBifrostClient()`**: imperative `query(text, variables, { signal })`
  and `mutate(text, variables, { invalidateQueries })` on the provider's
  config, through the same transport, headers, token, refresh flow and error
  types as the hooks. `mutate` sends an `Idempotency-Key`; a call that ended
  with no answer leaves its key for the next call with the same text and
  variables (the retry), and an answer forgets it. For code that builds its
  own documents.
- **`BifrostGraphQLError.data`**: the answer's `data` on a partial success
  (the fields that resolved), `undefined` when the server sent none.
- **`isGraphQLAnswer` and the `GraphQLErrorEntry` type are exported**, to
  tell a server answer from a failure with no answer (only the latter may
  have applied unseen).
- **`BifrostConfig.transport`: one seam for every request.** Set it to a
  `BifrostTransport`, `({ query, variables, headers, signal }) => Promise<{ data?, errors?, status?, statusText? }>`, and every GraphQL
  request react makes uses it instead of an HTTP POST to `endpoint`:
  `useBifrost`, the write hooks, `useBifrostInfinite`, `useBifrostTable`'s
  page, export and child reads, `useDbSchema`, `usePolicy` and the
  `_dbSchema` rule read, and `fetchBifrostQuery` (which takes `transport` too). react still adds the
  headers, token and `Idempotency-Key`, runs the refresh flow and classifies
  the answer: status 401 is auth, another non-2xx status is a failure with
  no answer, an `errors` list becomes a `BifrostGraphQLError` with each
  entry (and its `extensions.code`) unchanged. Subscriptions still use
  `endpoint`. The types `BifrostTransport`, `BifrostTransportRequest` and
  `BifrostTransportResponse` are exported.
- **`BifrostConfig.cacheScope`** names the provider's share of the query
  cache (`['bifrost', cacheScope, …]`) and of the write hooks'
  invalidation. It defaults to `endpoint`, so keys are unchanged unless you
  set it. `fetchBifrostQuery` takes `cacheScope` to prefetch under the same
  keys.
- **`randomUuid()`**: a v4 UUID on every runtime. It uses
  `crypto.randomUUID` when present, else `crypto.getRandomValues` (which
  also works on a non-secure origin), else a `Math.random` id with a
  monotonic part that never repeats in one process (unique, not
  unpredictable). react makes every id it sends with it.
- **`useDbSchema({ identity?, enabled? })`** reads the caller's full
  `_dbSchema` model and `_maxQueryRows` in one request and returns
  `{ tables, maxQueryRows, findTable, isLoading, isError, error, refresh }`,
  with `tables` typed as `DbSchemaTable[]` from `@bifrostql/types`: columns
  (types, nullability, key and identity flags, validation rules,
  `readable`/`writable`), single and multi joins with source and
  destination columns, many-to-many links, indexes, metadata, `labelColumn`,
  `schema` and `allowedActions`. Cached per identity with no expiry, and
  shared with `usePolicy(table)` and write validation, so a page using them
  together sends one `_dbSchema` request. `maxQueryRows` is `undefined` when
  the answer does not carry it. `_grants` is not selected, so the read also
  works on a schema-field server.
- **`@bifrostql/types`: `DbSchemaTable`** and its parts `DbSchemaColumn`,
  `DbSchemaJoin`, `DbSchemaManyToManyJoin`, `DbSchemaIndex` and
  `DbSchemaMetadataEntry`, typed field by field from the server's
  `dbTableSchema` SDL (`primaryKeys` nullable; `min`/`max`/`step` strings).
- **`useBifrostDelta`, `buildDeltaMutation` and `buildDeltaVariables`: the
  collection-diff save.** `useBifrostDelta(table, { primaryKeys })` sends
  `{ inserted, updated, deleted }` as one `<table>(delta: <table>_delta)`
  mutation, the document `@standardbeagle/edit-db` sends. The server applies
  it in one transaction and, at or above the table's `bulk-batch-threshold`,
  as set-based statements, which `useBifrostBatch` does not. The hook is
  `useBifrostMutation` underneath: the same `Idempotency-Key`, typed errors
  and invalidation (default `[table]`). `buildDeltaVariables` refuses an
  updated or deleted row missing any primary-key column (a key value of `0`
  counts), reduces each deleted row to its key, and refuses a row with no
  columns, before anything is sent. The server suite runs the bodies in
  `src/hooks/__fixtures__/delta-wire-contract.json`
  (`ReactDeltaWireContractTests`).
- **Aliases and field arguments in a selection.** `fields` (in
  `buildGraphqlQuery` and the new builders) also takes
  `{ name, alias?, args?, fields? }` entries, so a grid can select
  `client_id client { id: client_id label: name }` or
  `orders(limit: 11) { total data { id title } }`. Argument values are
  numbers, booleans, `null`, `{ enum }` members, or
  `{ variable, type, value }`, which is declared on the operation and sent in
  `variables`; a string literal is refused. `buildSelection` and
  `buildSelectionSet` are exported, with `TableQueryOptions` and the
  `Selection*` types.
- **Grid selection helpers, ported from edit-db.** `fkLabelFields` (an FK
  cell's key and label through the relationship field; every key column for
  a composite destination), `multiJoinPreviewField` (a capped preview plus
  the true `total`, `MULTI_JOIN_PREVIEW_LIMIT` = 11) and `gridColumnNames`
  (`omitLargeValues` leaves out columns the server flags `isLargeValue`, but
  keeps key columns).
- **Row builders.** `buildByIdRequest`, `buildSingleRowRequest` and
  `buildRowsByPkRequest` read rows by key, and `buildDrillRequest` reads one
  parent's child rows as a pageable grid, scoped by a flat FK
  (`kind: 'foreignKey'`, composite FKs pair every column) or through the
  parent's child collection (`kind: 'parent'`, which the server scopes,
  polymorphic joins included); `readDrillPage` reads either answer shape.
  An unscoped drill throws instead of reading the whole table. Every key goes
  through `rowKeyFilter`: composite keys match on every column, `0` is a key
  like any other, and BigInt values passed as decimal strings stay strings.
  Filters stay in the `$filter` variable.
- **Per-scalar filter operators.** `filterOperatorsFor(scalar)` returns the
  operators edit-db's column menu offers for a GraphQL scalar (String,
  Int/Float/Short/Byte/BigInt/Decimal, Boolean, DateTime/DateTimeOffset,
  JSON); `{ extended: true }` returns every operator the server's
  `FilterType<T>Input` takes for it, plus `_nnull`. `isFilterOperatorFor`
  checks one.
- **Date-only filters on timestamp columns.** `widenDateOnlyFilter(filter, columnScalars)` widens a `YYYY-MM-DD` value on a DateTime or DateTimeOffset
  column to that local day: `_eq` becomes the day's `_between`, `_neq`
  `_nbetween`, and `_gt`/`_gte`/`_lt`/`_lte`/`_between` take the edge that
  keeps them true for the whole day, as edit-db's `toWireFilter` does
  (`toWireFilter` and `dayBoundary` are exported too). The result is still a
  client filter for the `$filter` variable.
- **Search through a to-one link.** A `searchFields` entry `link.column`
  (`['name', 'code', 'clients.name']`) matches the parent's column and is
  sent as `{ clients: { name: { _contains: term } } }` inside the search's
  `or`; it used to go out as the flat key `"clients.name"`, which the server
  refused. The table reads its links from `_dbSchema` and throws at render
  for a path through a to-many or composite-key link or a name that is no
  link; a path through two links throws before any request. No search is
  sent until the links are known. Needs a server that accepts a relationship
  filter under `or` (BifrostQL after v0.4.34). `buildFilterInput` (and so
  every `filter` option) now passes a relationship sub-filter through: a
  field whose value is an object with no `_`-prefixed key is the related
  table's filter.
- **`BifrostTable` layout props.** `groupBy={{ field, renderGroup }}` puts a
  full-width group row before each run of rows sharing `field`'s value;
  `selectable` adds a checkbox column with a page select-all over
  `useBifrostTable`'s selection, and `renderToolbar` now receives
  `selectedRows` and `clearSelection`; `rowActionsMenu` shows `rowActions`
  in one dropdown (closes on a choice, Escape or an outside click);
  `defaultExpanded` opens each row's child rows on first load and leaves a
  row the user collapsed collapsed. Themed by the new `TableTheme` keys.
- **Server-side search with `searchFields` and `searchVia`**, on
  `useBifrostTable` and `BifrostTable` (which adds a toolbar search input
  and a `searchDebounceMs` prop). `searchFields` matches the term against
  the table's own columns. `searchVia: { table, fields, key }` also reads
  the `key` of child rows matching the term and filters with
  `or: [<own fields>, { <rowKey>: { _in: keys } }]`, so paging stays on
  the server. Keys are de-duplicated and an empty `_in` is never sent. The
  child read asks for `limit + 1` rows (default 1000), and
  `search.truncated` reports when matches may be missing (also when the
  server's row ceiling clamped the read); `BifrostTable` says so in the
  toolbar. A composite `rowKey` needs `parentKey` (it throws at render
  otherwise). Each term is its own query, so a slow older answer never
  replaces a newer one, and the table keeps the previous search until the
  new term's keys arrive. A failed child read falls back to own fields and
  sets `search.viaError`. A new search returns to the first page.

- **Client-side validation from `_dbSchema`.** `validateRow(rules, row, mode)` checks a row against the rules the server publishes per column
  and returns each refusal as `{ field, message, code }`, worded as the
  server words it (`name is required.`, `age must be at least 18.`), so a
  form shows the same sentence before submit as after. `required` follows
  the server: an insert must send every required field; an update is
  checked only on the fields it sends. `validateField` checks one value.
  `usePolicy(table).rules` holds a table's rules.
- **`validate` on the write hooks.** `useBifrostMutation` (`validate: { table, mode }`), `useBifrostDiff` (`validate: true`) and
  `useBifrostBatch` (`validate: true`) check each row before sending. A row
  that breaks a rule is not sent: the call rejects with a
  `BifrostValidationError`, a `BifrostGraphQLError` carrying the server's
  message (refusals joined with `; `) and `extensions.code`
  (`INVALID_VALUE` when every refusal is type-derived, else
  `BIFROST_EXECUTION_ERROR`), plus `fieldErrors`. A batch refuses whole with
  nothing written, and each field error names its operation `index` and
  `table`. With `true` or a table name the rules are read once per table
  from `_dbSchema`, shared with `usePolicy`; rules you already hold can be
  passed instead. Off by default.

- **`useBifrostMutation` sends an `Idempotency-Key` with every call.** A
  new `crypto.randomUUID()` per call; the instance's next call after an
  unanswered one (failed fetch or non-2xx status) repeats its key, so a
  server recording operation ids applies a resend once. The memory is the
  instance's own: other instances' calls leave it. A GraphQL answer,
  `reset()` or unmount forget it.
- **`rowsToCsv`, `triggerDownload` and `neutralizeFormula` are exported from
  `@bifrostql/react`.** An app building its own export (an export-all button,
  a report) can write CSV with the table's quoting and formula neutralisation
  and save it the same way, instead of copying them.
- **Row actions can be hidden or disabled per row.** `RowAction` takes
  `visible: (row) => boolean`, which leaves the action off rows it does not
  apply to, and `disabled: (row) => string | false`, which shows it greyed out
  with the returned reason as its `title` and accessible description
  (`aria-disabled`, still focusable; a click does nothing and the menu stays
  open). Both apply to inline actions and to `rowActionsMenu`, on top of
  `permission`.
- **The table's search term is kept in the URL.** With `urlSync` on (the
  default), `useBifrostTable` writes the debounced search term to
  `<prefix>_search` and seeds the term from it on mount, so a reload or a
  shared link reopens the same search, on the page the URL names;
  `BifrostTable`'s search input shows it. `UrlTableState` has a `search`
  field: `writeToUrl` leaves the URL's term alone when `search` is not given
  and removes it for `''`. A term longer than 500 characters in the URL is
  ignored.
- **Export every row of a table's current query, with truncation reported.**
  `useBifrostTable` returns `serverQuery` (`{ filter, sort, fields }`, the
  query its rows come from, including `searchVia`'s `_in` branch, minus
  paging), and `BifrostTable`'s `renderToolbar` receives it as `query` along
  with `exportAll()`. `export.exportCsv(true)` (and `exportExcel`,
  `exportJson`, `copyToClipboard`, `downloadFile` with `allPages`) now reads
  every matching row in one request instead of writing the loaded page with a
  console warning, and `export.fetchAll()` hands those rows to your own
  export. The read asks for one row past `export.maxRows` (default 10000):
  when that row comes back, or the server's row ceiling cut the read short,
  the export holds the first `maxRows` rows and resolves `{ rows, truncated: true }`.
- **Table columns can read through a relation.** `BifrostTable` and
  `useBifrostTable` accept dotted selection paths in `fields`,
  `columns[].field`, `groupBy.field` and `renderCell`: `client.name` or
  `_can.update` is selected as `client { name }` / `_can { update }`, and
  cells, group rows and exports read the nested value. Every segment must be a
  GraphQL name, so a path cannot add text to the document. A nested column is
  read-only and is not offered as a sort: the server sorts by the table's own
  columns only, so sorting is limited to those until it sorts through
  relations.
- **`useBifrostBatch` says which operation the server refused.** `BatchError.failed.index` is
  the original index (in the operations passed to `mutate`) of the operation the server
  named in `extensions.actionIndex`. It is absent when the server names none: a refusal of
  the whole document, or a lost connection.
- **`BifrostGraphQLError.fieldErrors`.** Every GraphQL error now has `fieldErrors`. A server refusal that carries `extensions.columns` (a constraint listed in the table's `constraint-messages`) lists each field as `{ field, message, code }`, the shape `BifrostValidationError.fieldErrors` uses, so one form path shows client- and server-side refusals under their fields. Empty when no error names a field.
- **A one-level nested column sorts through a to-one link.** `BifrostTable` / `useBifrostTable` send a `sortable` dotted column such as `client.name` as the server's `client__name_asc` / `_desc` member, and offer its sort button only when the table's sort enum (read once by introspection, `__type(name: "<Table>SortEnum")`) has that member; a collection, an unpublished column or a deeper path stays unsortable, and a restored or default sort the enum lacks is held back. `sorting.canSort(field)` and `TableHeader`'s `canSort` prop expose the check. `buildGraphqlQuery` / `useBifrostQuery` map a one-level `sort` field the same way and still refuse a deeper one.
- **`useBifrost` / `useBifrostQuery` option `keepPreviousData`**: keep the
  previous answer (with `isPlaceholderData: true`) while a query whose key
  changed loads; a function form decides per previous answer.
- **`useBifrostTable` row identity in the result**: `rowKey` (the resolved
  key columns), `keyless`, `keyPending` and `rowId(row)`, the identity
  selection, editing, expansion and the ARIA props use.
- **`usePolicy(table).primaryKeys`**: the table's key columns from
  `_dbSchema` (`[]` for a keyless table); the per-table policy read now
  selects `primaryKeys`. `DbSchemaProjection` in `@bifrostql/types` gains
  the optional `primaryKeys`.
- **`export.pageSize` and `fetchAll(signal, { onProgress })`**: the rows
  each export page asks for, and a callback with the rows read so far and
  the server's total after each page.
- **`useBifrostTable({ drill })`: a child grid scoped to one parent row**,
  as edit-db's drill-down: a flat-FK scope (every column of a composite FK
  paired) or a parent traversal, built with `buildDrillRequest` and read
  with `readDrillPage`. Paging, sort, filters, search and the paged export
  stay inside the scope. `drill: null` (a drill whose parent is not known)
  is refused: nothing is sent and `error` says why. The previous page is
  never kept on screen across another parent.
- **`ColumnConfig.selection`: a grid column selects what it shows**, as
  edit-db's grid does: an FK label block (`fkLabelFields`, read with
  `field: 'client.label'`), a multi-join count preview
  (`multiJoinPreviewField`, read with `field: 'orders.total'`), or any
  selection with aliases and arguments. The column's `field` stays the
  path its cells read and is not selected on its own. `gridColumnNames`
  picks the plain columns (large values left out).
- **`useBifrostTable({ serverGrouping })`: server-side grouping**, ported
  from edit-db's grouped grid. One `<table>Aggregate(groupBy: [col])`
  request counts (and with `sumBy`, sums) the rows the grid's filter
  matches, sized one below the server's `_maxQueryRows` (at most 1000
  buckets) with a cap+1 sentinel reported as `truncated`. The group-by and
  sum columns are checked against the table's schema first (a stale or
  foreign column is ignored, a sum column must be numeric), BigInt and
  Decimal keys order by value, and `memberRequest(value)` reads one
  bucket's rows inside the grid filter (`null` is the null bucket). Inside
  a flat-FK drill the buckets count the drill's rows; a parent drill is
  refused. The result's `serverGrouping` is `null` without the option.
  The builders are exported: `buildGroupingRequest`, `readGroupingResult`,
  `buildGroupMemberRequest`, `groupingPage`, `compareGroupingRows`,
  `GROUPING_BUCKET_CAP`.
- **Pluggable URL format: `urlSync: { codec }`.** A `UrlStateCodec`
  (`read(params, prefix)` / `write(state, params, prefix)`) decides which
  query parameters hold the table's sort, page, page size, filter, search
  term and server-grouping columns, so an app can keep an existing format
  (edit-db's `cf` / `filter` / `gb`) and its bookmarks. What a codec reads
  is still checked (non-GraphQL field names dropped, out-of-range numbers
  ignored). The default, `defaultUrlCodec`, is the current format,
  unchanged; it adds `<prefix>_group` / `<prefix>_groupSum` for
  `serverGrouping`, whose columns now follow the URL when `urlSync` is on.
  `readFromUrl`, `writeToUrl` take the codec as an optional last argument;
  `writeGroupingToUrl` and `UrlTableState.groupBy` / `groupSum` are new.

### Fixed

- **`validateRow`/`validateField` count lengths in the column's unit.** A
  MySQL `VARCHAR(10)` holding `TooLong🌻🌻🌻` (ten characters, thirteen UTF-16
  units) was refused with `must be at most 10 characters.`, though the server
  now accepts it. Rules without `lengthUnit` still count UTF-16 code units.

- **A failed refresh of a related search leaves the list standing.** A table
  with `searchVia` whose child read had answered, and then failed when it ran
  again (window focus, a refetch after a write), died with React's "Too many
  re-renders": the query cache keeps the earlier answer beside the error, and
  the hook took the two in turn on every render. It now settles on the error
  whenever the current read has one: the list keeps searching its own fields,
  `search.viaError` is set, and the next good answer is taken again.
- **`BifrostTable` meets WCAG 2.2 AA in the parts an app inherits.**
  - _Headers._ The select, expand and actions columns have names (visually
    hidden "Select" and "Expand", visible "Actions"), so none is an empty
    header (axe `empty-table-header`). `aria-sort` is set only on a column the
    user can sort: a checkbox, expand, actions or unsortable column used to
    carry `aria-sort="none"`. The sort arrow is hidden from assistive
    technology; its state is the header's `aria-sort`. The headless
    `a11y.getHeaderCellProps` follows the same rule.
  - _Selection._ Each row checkbox is named for its row ("Select Alice", was
    "Select row" on every row); the header checkbox shows the mixed state when
    some rows are selected.
  - _Expand toggles_ are named for their row and, while open, point at the
    details row with `aria-controls`.
  - _Row actions menu_ follows the WAI-ARIA menu button pattern: the button is
    named for its row ("Actions for Alice", visible text unchanged), opening
    moves focus to the first item (ArrowUp: the last), arrows, Home and End
    move between items, and Escape or a choice closes it and returns focus to
    the button. The panel is positioned against the viewport, so the table's
    scroll region no longer clips it. A disabled action whose label had a
    space lost its reason: its `aria-describedby` id was split in two.
  - _Keyboard._ A row with `onRowClick` is a tab stop that runs it on Enter,
    and an editable cell is a tab stop that opens its editor on Enter or F2;
    both were mouse-only. When the inline editor closes (Enter, Escape),
    focus returns to its cell instead of the page.
  - _Inline editor errors._ The editor is `aria-invalid` and described by its
    error text while there is one, and shows a thicker red border, so the
    error is not carried by colour alone. Its focus ring is no longer removed.
  - _Pagination_ is a `<nav>` landmark named "`<table label>`, Pagination";
    the page text is `aria-current="page"`, the buttons are named "Previous
    page" and "Next page", and when a button disables itself under the
    keyboard, focus moves to the other one.
  - _Reflow._ The table scrolls inside its own focusable, named region
    instead of widening the page at 320 px; the toolbar and pagination wrap.
  - _Status._ A polite live region announces "Loading rows" while a read is
    in flight and then "Showing 25 rows of 120, page 2" (or "No rows to show"),
    plus a search notice, so a page, sort, filter or search change is heard.
    The table is `aria-busy` meanwhile.
  - _Target size._ Every button, checkbox and input the table, filter builder,
    column selector, export menu and pagination draw is at least 24 x 24 px.
  - _`FilterBuilder`_ is a named group whose column picker and value input
    have labels; its input's focus ring is no longer removed.
  - _`ColumnSelector` and `ExportMenu`_ report `aria-expanded` and
    `aria-controls`, and Escape closes them and returns focus to their button.
- **Theme defaults meet AA contrast, light and dark.** `mutedColor` was
  `#9ca3af` (2.5:1 on white) on the pagination, empty, loading and notice
  text; it is `#6b7280`. `errorColor` is `#b91c1c` (light) and `#fca5a5`
  (dark), which hold 4.5:1 on a hovered row. Text inputs take a new
  `inputBorderColor` token (`#6b7280`), 3:1 against the background, instead of
  the decorative `buttonBorder`. A test computes the ratio of every default
  pair in every theme, so a token change cannot regress it.

- **`sqlLiteral` classifies a long digit run in linear time.** Its number
  check let a run of digits split between two quantifiers, so text such as
  50,000 zeros followed by `x` in a number column backtracked quadratically
  (over a second) in `sqlLiteral` and `rowToInsert`. The expression now matches
  each run one way; the accepted number literals are unchanged.
- **`formatCellForDisplay` formats ISO 8601 date-time text** (`2025-01-01T14:00:00`, with or without fraction and offset) as a locale date and short time, as edit-db's grid shows a date-time column. A bare date and other text are unchanged. Reports, pivots and dashboards in the desktop UI read timestamps through it.
- **Long numeric text no longer stalls validation, export or number
  display.** `validateField` / `validateRow` on a numeric enum column,
  `neutralizeFormula` (CSV export) and `exactNumericScale` used regular
  expressions that backtracked quadratically: a value such as `1` followed by
  100,000 zeros and a `1`, or `-` and 100,000 digits ending in a letter, took
  seconds. Each now runs in linear time with the same answers.
- **Writes work on a non-secure origin.** `useBifrostMutation` built its
  `Idempotency-Key` with `crypto.randomUUID()`, which exists only in secure
  contexts, so every write threw on a LAN IP over plain HTTP (`bifrostui --expose`). Keys now come from `randomUuid()` (see Added).
- **`validateRow` compares an `enumValues` list on a numeric field by value**,
  as the server now does: on an `Int`, `Short`, `Byte`, `BigInt`, `Float` or
  `Decimal` field, `1.0` (or `"1.0"`) is the listed `1`. A text field still
  compares the text exactly. The comparison is exact, so a `BigInt` past
  2^53 is not rounded into a listed neighbour.
- **`groupBy` through a to-many relation throws** (`BifrostTable` and
  `useBifrostTable`), naming the field, instead of giving every row a group
  of its own.
- **`useBifrostTable` `groupBy` reads a dotted field through the related
  object**, as `BifrostTable`'s `groupBy` and the cells do, instead of
  putting every row in one `undefined` group.
- **Client-side filtering applies `_nstarts_with`, `_nends_with`,
  `_nbetween`, `_like` and `_nlike`, and throws on an operator it cannot
  evaluate** instead of matching every row. `@bifrostql/types` declares the
  five operators on `FieldFilter`.
- **Client-side sorting orders a dotted column.** With `clientSideSort`, a
  sort on `client.name` read `row['client.name']` and left the rows in
  arrival order; it now reads through the related object.
- **Client-side filtering applies `_icontains`, `_istarts_with` and
  `_iends_with`.** With `clientSideFilter`, an unknown operator matched every
  row, so these filters kept every row; they now match ignoring case.
- **`validateRow` refuses blank text outside a column's `enumValues`.** A blank
  or whitespace-only string skipped every rule, the enum list included, so the
  form sent `""` to a column whose list does not have it. The list now checks
  it, as the server does; `null` still passes and blank text still skips
  length, range, pattern and input type.
- **`humanizeName` and `humanizeTableName`** turn a column or table name into a display label (`customer_id` reads "Customer Id"; `dbo.tblOrderHdr` reads "Order Hdr"). edit-db and the desktop UI label tables and columns with them, so every screen shows the same name.
- **`BifrostTable` shows money and decimals formatted, and exports them raw.** A `money` cell of `5000.0000` read `5000.0000`; it now reads `5,000.00` through the new `formatCellForDisplay` (also exported, with `formatNumberForDisplay` and `exactNumericScale`), while CSV export keeps `5000.0000`. `formatAggregateValue` uses the same formatter. The inline cell editor keeps a decimal entry with more than 15 significant digits as text instead of rounding it to a double.
- **Opening a cell editor no longer marks the row dirty.** `isRowDirty`, `dirtyRowCount` and `isDirty` from the table editing state counted every row a cell editor had opened on, so `BifrostTable` showed a row as edited and a host's leave-page guard fired with nothing changed. They now count only rows with a value that differs from the original.
- **A URL with table state outranks the stored sort and filters.** With `urlSync` and `localStorage` persistence both on, a link carrying only `page=3` opened page 3 of the reader's remembered ordering and filters, not the sender's view. When the URL carries any table state, sort and filters now come from the URL or the table's defaults; stored preferences apply only to a URL with no table state.

- **Composite primary keys.** `useBifrostTable`/`BifrostTable` `rowKey`,
  `childQuery.parentKeyField`/`childFilterField` and `useBifrostDiff`
  `idField` accept a list of key columns. Selection, editing and expansion
  identify a row by every listed column, child rows are filtered on an AND
  over every column pair, and `useBifrostDiff` sends every key column and
  keeps last-known state per row. A scalar `id` for a composite key, a row
  missing a key column, or parent/child lists of different lengths fail
  with an error instead of matching on one column.
- **A URL page size is limited to the table's page sizes.** `useBifrostTable`
  restored any `<prefix>_size` from the URL or browser history, so a crafted
  link could request a page of any size. Only `pagination.pageSizeOptions`
  (default `[10, 25, 50, 100]`) plus the table's own `pageSize` are accepted;
  anything else falls back to `pageSize`.
- **Sortable headers are keyboard-operable.** `TableHeader`/`BifrostTable`
  render a `<button type="button">` inside each sortable `<th>` (which keeps
  `aria-sort`) instead of a click handler on the `<th>`, so sorting is in the
  tab order and fires on Enter/Space. Tests or styles that targeted the
  `<th>` click should target the button.
- **Hovering a row no longer re-renders the whole table.** Each
  `BifrostTable` row owns its hover state, and the merged theme and its
  context value are memoised. Pass `themeOverrides` as a stable object
  (not an inline literal) to keep the memo effective.
- **`BifrostTable` shows the child rows `childQuery` reads.** An expanded row
  fetched its children and then rendered only `renderExpandedRow(row)`, which
  never saw them, so the read was wasted. `renderExpandedRow` now receives
  them as a second argument, `(row, { data, loading, error })`, and without a
  renderer a `childQuery` table lists the child rows in a nested table of
  `childQuery.fields`. Renderers that take one argument keep working.
- **Expanded rows' child rows refresh.** `useBifrostTable` cached each
  expanded row's children for the life of the table, so a refetch, a filter
  change or a write never reached them. Child reads are now query-cache
  entries under the usual bifrost keys: a write that invalidates the child
  table (`invalidateQueries: ['orders']`) re-reads them, and so does every
  refetch of the parent rows. Re-expanding a row whose read failed tries it
  again. `clearChildCache` still forgets a row's read.
- **A table's selection is cleared when its filters or search change.**
  `useBifrostTable` kept checked rows after a column filter, the controlled
  `filter` or the search term changed, so `renderToolbar`'s `selectedRows`
  could hand a bulk action rows the user could no longer see. The selection
  now clears whenever the set of rows the query matches changes; paging and
  sorting still keep it, and `selection.clearSelection()` is unchanged.
- **Table exports neutralise spreadsheet formulas.** A CSV, Excel (TSV) or
  clipboard export wrote cell text such as `=HYPERLINK(...)` or `@SUM(...)` as
  is, so opening the file in a spreadsheet ran it (CSV injection). A cell that
  starts with `=`, `+`, `-`, `@`, a tab or a carriage return now gets a
  leading `'`, per the OWASP guidance, headers included. Plain numbers such as
  `-5` are left alone.

### Changed

- **Accessible text in `BifrostTable` changed; update tests that query it.**
  The sort arrow's `aria-label` ("sorted ascending", "unsorted") is gone:
  assert the header's `aria-sort` instead. Row checkboxes are "Select
  <row>", expand toggles "Expand <row>" / "Collapse <row>", the
  `rowActionsMenu` button "<label> for <row>", and the pagination buttons
  "Previous page" / "Next page" (visible text unchanged). `Pagination`
  renders a `<nav>` where it rendered a `<div>`. The table now sits inside a
  `role="region"` wrapper, and a visually hidden status region and caption
  are rendered beside it. Test ids are unchanged.

- **No longer experimental.** `@bifrostql/react` is BifrostQL's supported hook and client layer, and `@standardbeagle/edit-db` is moving its data layer onto it, so each breaking change here is listed with its call-site update and reaches the shipped editor. The package description and README say so; the React Native guide no longer says `useBifrostMutation` needs a `crypto.randomUUID()` polyfill (write keys come from `randomUuid()`, which falls back on its own).

- **`defaultExpanded` and Expand All read a page's child rows in one
  request.** `BifrostTable` sent one `childQuery` read per parent row. It now
  sends one read per page (`childFilterField: { _in: [page keys] }`, or an OR
  of key equalities for a composite key) and splits the answer by key;
  `expansion.fetchChildDataForRows(rows)` does the same for a custom table.
  Every child read now asks for one row past `childQuery.limit` (default 1000)
  instead of relying on the server's row ceiling silently: a batch that gets
  the extra row reads each parent on its own, and a single parent with more
  children than the limit shows its first `limit` with `truncated: true` on
  `getChildData(rowId)` (`BifrostTable` says so under the rows). The
  `childFilterField` columns are always selected now, so the answer can be
  matched to its parent.
- **`useBifrostTable`'s export actions return a promise.** `exportCsv`,
  `exportExcel`, `exportJson` and `downloadFile` returned `void`; with
  `allPages` they read from the server first, so each now resolves to `{ rows, truncated }` (as does `copyToClipboard`, which resolved to `void`). A caller
  that ignores the result is unaffected; one with `no-floating-promises`
  linting should `void` or await the call.

### Deprecated

- **`useBifrostSubscription` is unsupported.** No BifrostQL server serves a
  GraphQL `Subscription` root, a `graphql-transport-ws` socket or a
  subscription SSE stream, so the hook has nothing to connect to. It stays
  exported so existing imports compile and will be removed; poll with
  `useBifrost`'s `refetchInterval` instead.

## 0.4.0 — 2026-11-09

### Breaking changes

- **A coded GraphQL error is judged by its code, not its message.** An error whose
  `extensions.code` is anything but `UNAUTHENTICATED` or `UNAUTHORIZED` is now a
  `BifrostGraphQLError`, even when its message says "unauthorized", and no longer
  calls `refreshToken` or `onSessionExpired`. A `BifrostExecutionError` thrown on the
  server always reaches the client with a code (`BIFROST_EXECUTION_ERROR` when it
  names none), so a server operation that relied on the word "unauthorized" to start
  the session flow must set `ErrorCode = "UNAUTHENTICATED"`. An `UNAUTHENTICATED` or
  `UNAUTHORIZED` code now starts that flow whatever the message says. An error with
  no code is judged by its message, as before.
- **`useBifrostBatch` writes through the server's `<table>_batch` field.** It
  used to send one mutation per operation, with no transaction and none of the
  server's set-based fast path. Each document is now one transaction, so a failure
  rolls back that whole document. All of a table's operations share a document
  unless operations on another table have to run between them. BifrostQL has no
  transaction across tables for this, so a batch over several tables is several
  transactions, and a later failure does not undo an earlier document.
- **`allowPartialSuccess` is removed.** A transaction has no partial success.
  Call `mutate` once per table if each table should succeed or fail on its own.
  There is no runtime check: untyped code that still passes it gets a rejected
  `BatchError` where it used to get a resolved result with `errors`.
- **`BatchResult` changed.** `results` holds one
  `{ table, indices, affected }` per document, replacing one `{ index, data }`
  per operation, and `errors` is gone because a resolved batch has no failures.
  `affected` counts rows across the document and is the only thing the server
  returns, so inserted keys and per-operation data are no longer available. Use
  `useBifrostMutation` for an insert whose generated key you need.
- **`BatchError` changed.** `results` holds the documents that committed, and
  `errors` is replaced by `failed: { table, indices, error }` for the one
  document that failed, plus `notAttempted`, the original indices never sent. The
  server reports no failing row index, so read `failed.indices` as the whole
  document, not as the culprit.
- **`BatchProgress` changed.** `current` is replaced by `documents` and
  `documentsSettled`. `completed` and `failed` still count operations but move a
  document at a time, and `onProgress` fires at the start and once per document.
- **Batches over the table's `batch-max-size` (default 100) are refused whole.**
  The hook does not split them, because that would make them several
  transactions. Raise `batch-max-size` on tables that take bulk writes.
- **The server's `batch-duplicate-policy` now applies.** Several updates or
  deletes of one key collapse to their net effect (`last-wins`, the default) or
  are refused (`reject`). An upsert sharing a key with an update, delete or another
  upsert is always refused, which includes a delete-then-upsert replace: use
  delete-then-insert.
- **An operation that cannot be built refuses the whole batch before anything is
  sent**, with a plain `Error` naming its index. That covers a missing row
  identity (previously a `BatchError` after the operations ahead of it had been
  written) and an insert with no columns, which the server would skip silently.

### Added

- **`BifrostGraphQLError` keeps the server's error code.** A GraphQL `errors` reply
  now rejects with this `Error` subclass, carrying `code` (the first
  `extensions.code`) and `errors` (the whole list as the server sent it), so a
  client can tell a conflict from a denial without matching message text. `message`
  is unchanged. `error.name` is now `BifrostGraphQLError`. It reaches `onError` and
  `error` on the hooks, and the subscription transports. `BatchError` gains `code`
  as well. `BifrostAuthError` and HTTP failures are unchanged and have no `code`.

## 0.3.0 — 2026-09-01

### Breaking changes

- **Built queries now emit BifrostQL's paged `data{}` envelope.**
  `buildGraphqlQuery` produces `{ users(...) { total data { id name } } }`
  instead of a flat field selection — the server's table fields are typed as
  the paged envelope, so the 0.2.0 flat form was rejected by every real
  BifrostQL server (it only ever worked against flat test mocks).
  `useBifrostQuery`/`useBifrostTable` unwrap the envelope, so their `data`
  is still the row array; code consuming `fetchBifrostQuery`'s hydrated
  cache or `createCrudHelpers` result types now sees `PagedResult<TRow>`
  (`{ data, total, offset, limit }`) instead of a bare row array.
- `useBifrostQuery` results carry `total` and `UseBifrostTableResult` carries
  `totalRows` — the envelope's unpaged match count (additive, listed here
  because they change the result object shape).

### Fixed

- The library build externalizes `react/jsx-runtime`/`react/jsx-dev-runtime`.
  0.2.0's dist inlined a JSX runtime compiled against React 18 internals and
  crashed React 19 hosts at import time (`ReactCurrentDispatcher`).
- `invalidateQueries: ['users']` (table-name form) on `useBifrostMutation`,
  `useBifrostDiff`, and `useBifrostBatch` now actually invalidates. Queries
  are keyed by full query string, so the table-name form used to build a key
  prefix that matched nothing — a silent no-op. Table names now match any
  cached bifrost query whose text references the table; full-query-string
  entries keep exact-prefix matching.

## 0.2.0 — 2026-08-31 (first npm release)

### Breaking changes

- `QueryOptions.fields` and `QueryOptions.sort` (in `@bifrostql/types`, re-exported
  here) are now `readonly` arrays. Passing a mutable array still compiles;
  only code that mutated an options object's arrays in place needs a copy.
- `SortOption` lost no members, but sort entries on the typed option surfaces
  (`UseBifrostQueryOptions`, `UseBifrostTableOptions`, `BifrostTableProps`)
  are now `SortOptionFor<TRow>`, whose `field` is `keyof TRow` when a concrete
  row type argument is supplied. Untyped call sites are unaffected.

Naming cleanup across the table API. This package is experimental and has no
external consumers, so the old names were renamed rather than aliased — the
option objects are structurally typed, so a stale `query`/`defaultFilters` key
is silently ignored rather than reported as an error. Update call sites:

- `UseBifrostTableOptions.query` and `BifrostTableProps.query` are now `table`.
  The value was always a table name, never a GraphQL document; `useBifrostQuery`
  already called it `table`. `useBifrost(query)`, which does take raw GraphQL,
  is unchanged.
- `ChildQueryConfig.query` is now `ChildQueryConfig.table`, for the same reason.
- `defaultFilters` is now `defaultFilter` — the option is a single `TableFilter`,
  and the matching query option is `filter`.
- `useBifrostTable(...)` returns `search` instead of `performance`, and the type
  `PerformanceState` is now `SearchState`. The state is debounced search input;
  request metrics were the secondary concern.
- `TableExportFormat` is now `ExportMenuFormat`, to distinguish the export
  menu's `'csv' | 'json'` from the hook's wider `ExportFormat`.

### Fixed

- `BifrostTable`'s CSV export now shares `utils/table-export`, which quotes
  header cells and values containing newlines or carriage returns. The previous
  inline implementation escaped only commas and quotes, so a cell containing a
  newline corrupted the row structure of the exported file.

### Added

- Typed field selection: `useBifrostQuery<User[]>` and `useBifrostTable<User>`
  now constrain `fields` and `sort[].field` to `keyof User`; a misspelled
  field name is a compile error. Supplying no row type keeps the previous
  plain-string behavior. `FieldNameOf<TRow>` and `SortOptionFor<TRow>` are
  exported from `@bifrostql/types` and re-exported here.
- An npm publish workflow (`bifrostql-npm-publish`) publishes
  `@bifrostql/types` and `@bifrostql/react` as a matched version pair, with
  the `workspace:*` dependency rewritten to the concrete version at pack time.
- `UseBifrostQueryOptions` is now exported, as every sibling hook's options type
  already was.
- `VirtualScrollConfig`, `VirtualScrollState`, `VisibleRange`, and `SearchState`
  are exported from the package root; they appear in `UseBifrostTableResult` but
  consumers previously could not name them.

## 0.1.0 - 2026-02-14

Initial release of `@bifrostql/react`.

### Components

- `BifrostProvider` - context provider for BifrostQL configuration (endpoint, headers)
- `BifrostTable` - pre-built table component with theming, inline editing, CSV export, row actions, sorting, filtering, and pagination

### Hooks

- `useBifrost` - low-level GraphQL query hook with TanStack Query integration, retry with exponential backoff, and query invalidation
- `useBifrostQuery` - table-oriented query hook with declarative filter, sort, and pagination options
- `useBifrostMutation` - mutation hook with automatic query invalidation
- `useBifrostInfinite` - infinite scroll / cursor-based pagination hook
- `useBifrostSubscription` - real-time data via WebSocket (graphql-transport-ws) or Server-Sent Events with automatic reconnection
- `useBifrostDiff` - diff-based update mutations that send only changed fields, with three-way conflict detection
- `useBifrostBatch` - sequential batch mutation execution with progress tracking and dependency-ordered operations
- `useBifrostTable` - headless table state management (sorting, filtering, pagination, row selection, column visibility/reorder, URL sync, computed columns, aggregates)

### Server-Side Rendering (`@bifrostql/react/server`)

- `getQueryClient` - singleton QueryClient for server-side prefetching
- `resetServerQueryClient` - reset the server singleton between requests
- `fetchBifrostQuery` - prefetch BifrostQL queries into a QueryClient for hydration
- `parseTableParams` - parse URL search parameters into QueryOptions (Directus-style filter syntax)

### Utilities

- `buildGraphqlQuery` - construct GraphQL query strings from table name and options
- `executeGraphQL` - execute GraphQL requests via fetch
- `buildMutation` / `buildInsertMutation` / `buildUpdateMutation` / `buildUpsertMutation` / `buildDeleteMutation` - mutation string builders
- `diff` / `detectConflicts` - object diffing and three-way conflict detection
- `serializeSort` / `parseSort` / `serializeFilter` / `parseFilter` - state serialization for URL persistence
- `writeToUrl` / `readFromUrl` - URL search parameter state management

### Theming

- Four built-in table themes: `modern`, `classic`, `minimal`, `dense`
- `getTheme` utility for accessing theme objects
- Theme override support via `themeOverrides` prop on `BifrostTable`
