import type { UseBifrostOptions } from './use-bifrost';
import type { UsePolicyResult } from './use-policy';
import type {
  AdvancedFilter,
  FieldNameOf,
  SortOption,
  SortOptionFor,
  TableFilter,
  CompoundFilter,
} from '../types';
import type { RowKeyColumns } from '../utils/row-identity';
import type { DrillScope } from '../utils/row-queries';
import type { SelectionEntry } from '../utils/selection';
import type { UrlStateCodec } from '../utils/url-state';
import type { GroupingRow, GroupingSort } from '../utils/grid-grouping';
import type { GraphqlRequest, TableQueryOptions } from '../utils/query-builder';

export type { GroupingRow, GroupingSort } from '../utils/grid-grouping';
import type { SearchViaConfig } from '../utils/table-search';

export type { SearchViaConfig } from '../utils/table-search';

/** Built-in aggregate functions for column summaries. */
export type AggregateFn = 'sum' | 'avg' | 'min' | 'max' | 'count';

/** Display format for aggregate values. */
export type AggregateFormat = 'currency' | 'percentage' | 'number';

/** Sort direction: ascending or descending. */
export type SortDirection = 'asc' | 'desc';

/**
 * Custom comparator function for client-side sorting.
 * Return a negative number if `a` should come before `b`, positive if after, zero if equal.
 */
export type CustomSortFn = (
  a: unknown,
  b: unknown,
  direction: SortDirection,
) => number;

/** Configuration for a column aggregate (footer summary). */
export interface AggregateConfig {
  /** The field to aggregate (defaults to the column's own field). */
  field?: string;
  /** Built-in function name or a custom reducer. */
  fn: AggregateFn | ((values: unknown[]) => unknown);
  /** Display format for the computed value. */
  format?: AggregateFormat | ((value: unknown) => string);
}

/** Configuration for grouping rows by a field. */
export interface GroupByConfig {
  /** The field to group by. */
  field: string;
  /** Aggregate configs to compute per group. */
  aggregates: Record<string, AggregateConfig>;
}

/** Server-side grouping columns and bucket order, see `serverGrouping`. */
export interface ServerGroupingConfig {
  /** The column to group by at first (a GraphQL column name). */
  groupBy?: string;
  /** A numeric column whose `_sum` each bucket shows. */
  sumBy?: string;
  /** Bucket order; defaults to the key ascending. */
  sort?: GroupingSort;
}

/**
 * The table's server-side grouping: one aggregate request counting the rows
 * the grid's filter matches per value of `groupBy` (and summing `sumBy`),
 * as edit-db's grouped grid shows them. Buckets come from the server, never
 * from the page of rows.
 */
export interface ServerGroupingState {
  /** The column grouped by, or `null`: none chosen, or not a column of the table. */
  groupBy: string | null;
  /** The summed column, or `null`: none, or not a numeric column. */
  sumBy: string | null;
  sort: GroupingSort;
  setGroupBy: (column: string | null) => void;
  setSumBy: (column: string | null) => void;
  setSort: (sort: GroupingSort) => void;
  /** The buckets, ordered by `sort`. Empty while loading and without `groupBy`. */
  rows: GroupingRow[];
  /**
   * The server had more buckets than one request shows (1000, or one less
   * than its row ceiling `_maxQueryRows`). A count sort then ranks only the
   * buckets shown.
   */
  truncated: boolean;
  loading: boolean;
  /** The grouping read failed, or the server sent no row ceiling to size it. */
  error: Error | null;
  /**
   * The request for one bucket's rows inside the grid's filter (`null` and
   * `undefined` values are the null bucket). Send it with `useBifrost`.
   */
  memberRequest: (
    value: unknown,
    options?: TableQueryOptions,
  ) => GraphqlRequest;
}

/** A computed aggregate value with its formatted display string. */
export interface AggregateResult {
  /** The raw aggregate value. */
  value: unknown;
  /** The formatted string, or `null` if no formatter was configured. */
  formatted: string | null;
}

/** A group of rows sharing the same group key, with computed aggregates. */
export interface GroupRow {
  /** The value of the grouped field. */
  groupKey: unknown;
  /** All rows in this group. */
  rows: Record<string, unknown>[];
  /** Computed aggregates for this group. */
  aggregates: Record<string, AggregateResult>;
}

/** The type of inline cell editor to render. */
export type EditorType =
  'text' | 'number' | 'select' | 'date' | 'checkbox' | 'textarea';

/**
 * Validation function for inline cell editing.
 * Return `null` if valid, or a string error message if invalid.
 */
export type CellValidator = (
  value: unknown,
  row: Record<string, unknown>,
) => string | null | Promise<string | null>;

/** Configuration for a single table column. */
/** Per-row capability as the server projects it in `_can`. */
export type RowCapability = 'update' | 'delete';

export interface ColumnConfig {
  field: string;
  header: string;
  /**
   * The column's name for assistive technology when `header` is empty: the
   * visually hidden heading text, in place of `field`. A nonempty `header`
   * is drawn and names the column; this is then unused.
   */
  headerLabel?: string;
  width?: number;
  sortable?: boolean;
  filterable?: boolean;
  filterType?: 'text' | 'number' | 'select' | 'date';
  filterOptions?: Array<{ label: string; value: string | number }>;
  computed?: (row: Record<string, unknown>) => unknown;
  customSort?: CustomSortFn;
  editable?: boolean;
  readOnly?: boolean;
  editorType?: EditorType;
  editorOptions?: Array<{ label: string; value: string | number }>;
  validate?: CellValidator;
  editorComponent?: (props: CellEditorProps) => unknown;
  /**
   * What the table selects for this column, in place of `field`: an FK
   * label block (`fkLabelFields('client_id', 'client', ['id'], 'name')`, read
   * with `field: 'client.label'`), a multi-join preview
   * (`[multiJoinPreviewField('orders', ['id'], 'title')]`, read with
   * `field: 'orders.total'` and `orders.data`), or any other selection with
   * aliases and arguments. `field` stays the path the cell reads. Names in
   * it are validated GraphQL names; user values go in selection variables.
   */
  selection?: readonly SelectionEntry[];
}

/** Props passed to a custom cell editor component. */
export interface CellEditorProps {
  /** Current cell value. */
  value: unknown;
  /** Update the cell value (does not commit). */
  onChange: (value: unknown) => void;
  /** Commit the current value and close the editor. */
  onCommit: () => void;
  /** Discard changes and close the editor. */
  onCancel: () => void;
  /** The column configuration for this cell. */
  column: ColumnConfig;
  /** The full row data. */
  row: Record<string, unknown>;
  /**
   * The id of the element showing the cell's validation error, set only
   * while there is one. Put it on your control as `aria-describedby` and
   * mark the control `aria-invalid` so the error is announced with it.
   */
  errorId?: string;
}

/** Configuration for persisting table state to `localStorage`. */
export interface LocalStorageConfig {
  /** Storage key prefix. */
  key: string;
  /** Whether to persist filter state. Defaults to `false`. */
  persistFilters?: boolean;
}

/** A named filter preset that can be saved and loaded. */
export interface FilterPreset {
  /** Display name for the preset. */
  name: string;
  /** Simple field filters. */
  filters: TableFilter;
  /** Optional compound filter (AND/OR logic). */
  compoundFilter?: CompoundFilter;
}

/** Sorting state and actions returned by `useBifrostTable`. */
export interface SortState {
  current: SortOption[];
  setSorting: (sort: SortOption[]) => void;
  toggleSort: (field: string, multi?: boolean) => void;
  addSort: (field: string, direction: SortDirection) => void;
  removeSort: (field: string) => void;
  clearSort: () => void;
  getSortIndicator: (field: string) => string;
  getSortPriority: (field: string) => number;
  /**
   * Whether a header may offer `field` as a sort: the column is `sortable`,
   * and a dotted column (`clients.name`) is one level through a to-one link
   * whose column the server's sort enum offers (`clients__name_asc`). A
   * dotted column is not sortable while that is being read.
   */
  canSort: (field: string) => boolean;
}

/** Filter state and actions returned by `useBifrostTable`. */
export interface FilterState {
  current: TableFilter;
  compoundFilter: CompoundFilter | null;
  activeFilterCount: number;
  setFilters: (filters: TableFilter) => void;
  setColumnFilter: (field: string, value: TableFilter[string]) => void;
  setCompoundFilter: (filter: CompoundFilter | null) => void;
  clearFilters: () => void;
  presets: FilterPreset[];
  savePreset: (name: string) => void;
  loadPreset: (name: string) => void;
  deletePreset: (name: string) => void;
}

/** Pagination state and actions returned by `useBifrostTable`. */
export interface PaginationState {
  page: number;
  pageSize: number;
  setPage: (page: number) => void;
  setPageSize: (size: number) => void;
  nextPage: () => void;
  previousPage: () => void;
}

/**
 * Row selection state and actions returned by `useBifrostTable`.
 *
 * The selection survives paging and sorting, but is cleared whenever the
 * set of rows the query matches changes: a column or compound filter, the
 * controlled `filter`, or the search term (with `searchVia`'s child keys).
 * A bulk action therefore never reaches a row the current filter hides.
 * Call `clearSelection` to clear it yourself, for example after the action.
 */
export interface SelectionState<T = Record<string, unknown>> {
  selectedRows: T[];
  toggleRow: (row: T) => void;
  selectAll: (rows: T[]) => void;
  clearSelection: () => void;
}

/** Configuration for fetching child/detail rows when a parent row is expanded. */
export interface ChildQueryConfig {
  table: string;
  /**
   * Parent column(s) whose values select the children. Defaults to the
   * table's `rowKey`. A composite key lists every column.
   */
  parentKeyField?: RowKeyColumns;
  /**
   * Child column(s) matched against `parentKeyField`, paired by position.
   * Defaults to `parentKeyField`. Must name as many columns as
   * `parentKeyField`, or expanding a row reports an error.
   */
  childFilterField?: RowKeyColumns;
  /**
   * Child columns to read. The `childFilterField` columns are always read
   * as well, so the answer can be matched to its parent.
   */
  fields?: string[];
  /**
   * Most child rows one read returns: per expanded row, or per batch when
   * many rows open at once (`fetchChildDataForRows`, `defaultExpanded`,
   * Expand All). Defaults to 1000. The read asks for one row more: a batch
   * that gets it reads each parent on its own instead, and a single row
   * that gets it shows its first `limit` children with `truncated: true`.
   * The server's row ceiling (`max-query-rows`) also caps every read.
   */
  limit?: number;
}

/** State of fetched child data for an expanded row. */
export interface ChildRowData {
  data: unknown[] | null;
  loading: boolean;
  error: Error | null;
  /**
   * The row has more children than `childQuery.limit` (or the server's row
   * ceiling) let one read return; `data` holds the first `limit`.
   */
  truncated: boolean;
}

/** Row expansion state and actions returned by `useBifrostTable`. */
export interface ExpansionState {
  expandedRows: Set<string>;
  toggleExpand: (rowId: string) => void;
  expandAll: (rowIds: string[]) => void;
  collapseAll: () => void;
  getChildData: (rowId: string) => ChildRowData;
  fetchChildData: (rowId: string, parentRow: Record<string, unknown>) => void;
  /**
   * Read many rows' children in one request (`childFilterField: { _in }`,
   * or an OR of key equalities for a composite key) and split the answer by
   * key. Rows already read are skipped.
   */
  fetchChildDataForRows: (
    rows: ReadonlyArray<{ rowId: string; row: Record<string, unknown> }>,
  ) => void;
  isChildLoading: (rowId: string) => boolean;
  childError: (rowId: string) => Error | null;
  clearChildCache: (rowId?: string) => void;
}

/** Position for pinning a column: `'left'`, `'right'`, or `null` (unpinned). */
export type PinPosition = 'left' | 'right' | null;

/** A saved column layout preset. */
export interface ColumnPreset {
  name: string;
  visibleColumns: string[];
  columnOrder: string[];
  columnWidths: Record<string, number>;
  pinnedColumns: Record<string, PinPosition>;
}

/** Feature flags for column management capabilities. */
export interface ColumnManagementConfig {
  resizable?: boolean;
  reorderable?: boolean;
  hideable?: boolean;
  freezable?: boolean;
}

/** Supported export file formats. */
export type ExportFormat = 'csv' | 'excel' | 'json';

export type ExportFormatter = (
  value: unknown,
  field: string,
  row: Record<string, unknown>,
) => string;

export interface ExportConfig {
  formats?: ExportFormat[];
  filename?: string;
  formatters?: Record<string, ExportFormatter>;
  /**
   * Most rows an export of every page (`allPages`, `fetchAll`) reads.
   * Defaults to 100000, edit-db's limit. When the query matches more, the
   * export holds the first `maxRows` rows and reports `truncated: true`.
   */
  maxRows?: number;
  /**
   * Rows each page of an export of every page asks for. Defaults to 500,
   * and never more than the server's row ceiling (`_maxQueryRows`) when
   * `useDbSchema()` has read it.
   */
  pageSize?: number;
}

/** Options for {@link ExportState.fetchAll}. */
export interface FetchAllOptions {
  /**
   * Called after each page with the rows read so far and the server's
   * count of matching rows (when it sent one).
   */
  onProgress?: (fetched: number, total: number | undefined) => void;
}

/**
 * The server half of the table's current query: the filter (column and
 * compound filters, the controlled `filter`, and the search, including
 * `searchVia`'s `_in` branch), the sort, and the selected fields. With
 * `clientSideFilter` / `clientSideSort` on, those parts run in the client
 * and are not in it.
 */
export interface TableServerQuery {
  filter: AdvancedFilter | undefined;
  sort: SortOption[] | undefined;
  /** Field paths, plus any column's `selection` entries. */
  fields: readonly SelectionEntry[];
}

/** Every row the table's query matches, as {@link ExportState.fetchAll} read it. */
export interface FetchAllResult {
  /** At most `export.maxRows` rows, with computed columns filled in. */
  rows: Record<string, unknown>[];
  /** More rows matched than were read; `rows` holds the first `maxRows`. */
  truncated: boolean;
  /** The server's count of matching rows, when it sent one. */
  total: number | undefined;
}

/** What an export wrote. */
export interface ExportResult {
  /** Rows written. */
  rows: number;
  /** Rows were left out because the query matched more than `maxRows`. */
  truncated: boolean;
}

export interface ColumnManagementState {
  /**
   * The fields shown, in `columns` order: the `visibleColumns` option when
   * the caller owns visibility, else every column the user has not hidden.
   */
  visibleColumns: string[];
  toggleColumn: (field: string) => void;
  showColumn: (field: string) => void;
  hideColumn: (field: string) => void;
  showAllColumns: () => void;
  /**
   * Show exactly these fields. With the `visibleColumns` option this only
   * calls `onVisibleColumnsChange`; the caller's next list takes effect.
   * Change several columns at once with one call: with that option, each
   * action starts from the list the caller last passed, so of two
   * `hideColumn` calls in one event only the second is kept.
   */
  setVisibleColumns: (fields: readonly string[]) => void;
  columnOrder: string[];
  reorderColumn: (from: number, to: number) => void;
  columnWidths: Record<string, number>;
  resizeColumn: (field: string, width: number) => void;
  autoFitColumn: (field: string) => void;
  autoFitAllColumns: () => void;
  pinnedColumns: Record<string, PinPosition>;
  pinColumn: (field: string, position: PinPosition) => void;
  unpinColumn: (field: string) => void;
  presets: ColumnPreset[];
  savePreset: (name: string) => void;
  loadPreset: (name: string) => void;
  deletePreset: (name: string) => void;
  resetColumns: () => void;
}

/**
 * Export actions over the visible, ordered columns.
 *
 * Without `allPages` an export writes the loaded page. With `allPages` it
 * first reads every row the table's current query matches ({@link fetchAll}:
 * page by page, up to `export.maxRows`) and writes those. Each
 * action resolves to what it wrote; `truncated` means the query matched more
 * rows than `maxRows` and only the first `maxRows` were written. Rejects
 * where the rows cannot be written: a file with no `document` (React Native,
 * a server; use {@link fetchAll} there), a copy with no clipboard.
 */
export interface ExportState {
  exportCsv: (allPages?: boolean) => Promise<ExportResult>;
  exportExcel: (allPages?: boolean) => Promise<ExportResult>;
  exportJson: (allPages?: boolean) => Promise<ExportResult>;
  copyToClipboard: (allPages?: boolean) => Promise<ExportResult>;
  downloadFile: (
    format: ExportFormat,
    allPages?: boolean,
  ) => Promise<ExportResult>;
  /**
   * Read every row the table's current query matches, for an export of
   * your own: page by page (`export.pageSize` rows a request, below the
   * server's row ceiling), each page through the provider's transport, in
   * the table's sort (its key when it has none, so pages do not overlap),
   * up to `export.maxRows`. Aborting `signal` stops between pages and
   * rejects. See {@link FetchAllResult}.
   */
  fetchAll: (
    signal?: AbortSignal,
    options?: FetchAllOptions,
  ) => Promise<FetchAllResult>;
}

export interface CellError {
  field: string;
  message: string;
}

export interface RowEditState {
  original: Record<string, unknown>;
  changes: Record<string, unknown>;
  errors: Map<string, string>;
  saving: boolean;
  /**
   * The failure from the most recent write attempt for this row, or `null`
   * when the last attempt succeeded or none has been made. Set for auto-save,
   * `saveRow`, and `saveAllDirty` failures alike so a rejected write is never
   * silently discarded.
   */
  saveError: Error | null;
  /**
   * Why the server refused each cell it was last sent, by field. A cell
   * leaves it when it is sent again, saved or changed back.
   */
  refusedCells?: ReadonlyMap<string, string>;
}

export interface EditingState {
  editingCell: { rowKey: string; field: string } | null;
  dirtyRows: Map<string, RowEditState>;
  isDirty: boolean;
  dirtyRowCount: number;
  startEditing: (rowKey: string, field: string) => void;
  cancelEditing: () => void;
  setCellValue: (rowKey: string, field: string, value: unknown) => void;
  commitCell: () => Promise<void>;
  getCellValue: (rowKey: string, field: string) => unknown;
  isCellDirty: (rowKey: string, field: string) => boolean;
  getCellError: (rowKey: string, field: string) => string | null;
  /** The last write failure recorded for the row, or `null` when there is none. */
  getRowSaveError: (rowKey: string) => Error | null;
  isRowDirty: (rowKey: string) => boolean;
  getRowChanges: (rowKey: string) => Record<string, unknown>;
  saveRow: (rowKey: string) => Promise<boolean>;
  saveAllDirty: () => Promise<{ saved: number; failed: number }>;
  discardRow: (rowKey: string) => void;
  discardAll: () => void;
  isColumnEditable: (field: string) => boolean;
}

export type RowUpdateFn = (
  row: Record<string, unknown>,
  changes: Record<string, unknown>,
) => Promise<void>;

export type BatchSaveFn = (
  rows: Array<{
    row: Record<string, unknown>;
    changes: Record<string, unknown>;
  }>,
) => Promise<void>;

/**
 * Invoked whenever a row write rejects — auto-save, `saveRow`, or
 * `saveAllDirty`. The dirty changes are preserved so the caller can retry.
 */
export type SaveErrorFn = (
  error: Error,
  context: {
    rowKey: string;
    row: Record<string, unknown>;
    changes: Record<string, unknown>;
  },
) => void;

export interface VirtualScrollConfig {
  enabled?: boolean;
  rowHeight: number;
  containerHeight: number;
  overscan?: number;
}

export interface VisibleRange {
  startIndex: number;
  endIndex: number;
  overscanStartIndex: number;
  overscanEndIndex: number;
}

export interface VirtualScrollState {
  enabled: boolean;
  visibleRange: VisibleRange;
  totalHeight: number;
  offsetTop: number;
  visibleRows: Record<string, unknown>[];
  scrollToRow: (index: number) => void;
  scrollToTop: () => void;
  scrollToBottom: () => void;
  onScroll: (scrollTop: number) => void;
  scrollTop: number;
  containerHeight: number;
  rowHeight: number;
  isVirtualized: boolean;
}

export interface SearchState {
  debouncedSearch: string;
  setSearch: (value: string) => void;
  isSearchPending: boolean;
  requestCount: number;
  lastRequestTime: number | null;
  isStale: boolean;
  /**
   * `searchVia` read more child rows than its `limit` (or the server's row
   * ceiling) allowed, so rows matching only through a child may be missing.
   * Tell the user to narrow the search. Always `false` without `searchVia`.
   */
  truncated: boolean;
  /**
   * The `searchVia` child read failed: the search matched the table's own
   * `searchFields` only.
   */
  viaError: Error | null;
}

export type Breakpoint = 'xs' | 'sm' | 'md' | 'lg' | 'xl';

export type ColumnPriority = 1 | 2 | 3 | 4 | 5;

export interface ResponsiveColumnConfig {
  field: string;
  priority: ColumnPriority;
  minBreakpoint?: Breakpoint;
}

export interface BreakpointConfig {
  xs: number;
  sm: number;
  md: number;
  lg: number;
  xl: number;
}

export interface CardViewRow<T = Record<string, unknown>> {
  key: string;
  data: T;
  fields: Array<{ field: string; header: string; value: unknown }>;
}

export interface AriaTableProps {
  role: 'grid';
  'aria-label': string;
  'aria-rowcount': number;
  'aria-colcount': number;
  'aria-multiselectable'?: boolean;
}

export interface AriaRowProps {
  role: 'row';
  'aria-rowindex': number;
  'aria-selected'?: boolean;
  'aria-expanded'?: boolean;
  tabIndex?: number;
}

export interface AriaCellProps {
  role: 'gridcell';
  'aria-colindex': number;
  'aria-readonly'?: boolean;
  tabIndex?: number;
  /**
   * Ref callback registering the cell's DOM node so keyboard navigation can
   * move real focus to it. Spread onto the element along with the other props.
   */
  ref?: (element: HTMLElement | null) => void;
}

export interface AriaHeaderCellProps {
  role: 'columnheader';
  'aria-colindex': number;
  'aria-sort'?: 'ascending' | 'descending' | 'none';
  tabIndex?: number;
  /** Ref callback registering the header cell's DOM node for focus movement. */
  ref?: (element: HTMLElement | null) => void;
}

export interface AriaLiveRegionProps {
  role: 'status';
  'aria-live': 'polite';
  'aria-atomic': boolean;
}

export interface FocusPosition {
  rowIndex: number;
  colIndex: number;
}

export interface KeyboardNavigationState {
  focusedCell: FocusPosition | null;
  setFocusedCell: (pos: FocusPosition | null) => void;
  handleKeyDown: (e: {
    key: string;
    preventDefault: () => void;
    shiftKey?: boolean;
  }) => void;
  /**
   * Registers (or, with `null`, unregisters) the DOM node backing a grid
   * coordinate. Use the header row index `-1` for header cells. Callers
   * spreading {@link AriaCellProps} get this wiring for free via its `ref`.
   */
  registerCell: (
    rowIndex: number,
    colIndex: number,
    element: HTMLElement | null,
  ) => void;
}

export interface AccessibilityState {
  getTableProps: (label?: string) => AriaTableProps;
  getRowProps: (rowIndex: number, rowKey?: string) => AriaRowProps;
  getCellProps: (
    rowIndex: number,
    colIndex: number,
    field?: string,
  ) => AriaCellProps;
  getHeaderCellProps: (colIndex: number, field?: string) => AriaHeaderCellProps;
  getLiveRegionProps: () => AriaLiveRegionProps;
  announcement: string;
  keyboard: KeyboardNavigationState;
}

export interface ResponsiveState<T = Record<string, unknown>> {
  currentBreakpoint: Breakpoint;
  isMobile: boolean;
  isTablet: boolean;
  isDesktop: boolean;
  responsiveVisibleColumns: string[];
  cardViewData: CardViewRow<T>[];
}

export interface PaginationConfig {
  pageSize?: number;
  pageSizeOptions?: number[];
}

export interface UrlSyncConfig {
  enabled?: boolean;
  prefix?: string;
  debounceMs?: number;
  /**
   * The URL format. Defaults to react's own (`<prefix>_sort`,
   * `<prefix>_filter`, ...); pass another to keep an existing format so
   * bookmarked links keep working. Pass a stable object.
   */
  codec?: UrlStateCodec;
}

export interface ClientSideSortConfig {
  enabled: boolean;
  threshold?: number;
}

export interface ClientSideFilterConfig {
  enabled: boolean;
  threshold?: number;
}

export interface UseBifrostTableOptions<
  T = Record<string, unknown>,
> extends UseBifrostOptions {
  table: string;
  columns: ColumnConfig[];
  /**
   * Fields to fetch. Constrained to `keyof T` when a concrete row type is
   * supplied; untyped usage (`Record<string, unknown>` default) accepts any
   * string. Defaults to the non-computed columns' `field` values.
   *
   * A dotted path (`client.name`, `_can.update`) selects through a related
   * object as a nested selection; every segment must be a GraphQL name.
   * Columns, `groupBy` and cells read the nested value. A dotted sortable
   * column sorts through the server's `<link>__<column>` member (one to-one
   * link); see {@link defaultSort} for sort-only members.
   */
  fields?: readonly FieldNameOf<T>[];
  pagination?: PaginationConfig;
  /**
   * The sort the table starts with, before the URL or storage restores one.
   * A dotted entry names a server sort member through a relation and is sent
   * only when the table's sort enum lists it: `clients.name` (a to-one link's
   * column) or `pins.exists` (whether the row has a related row the caller
   * can read through the to-many `pins` link). The member needs no column,
   * so `[{ field: 'clients.name', direction: 'asc' }, { field: 'pins.exists',
   * direction: 'desc' }]` with `groupBy: { field: 'clients.name' }` puts each
   * group's rows that have a pin first.
   */
  defaultSort?: readonly SortOptionFor<T>[];
  /**
   * Uncontrolled seed for the filter state, read once on mount. Later changes
   * are ignored — the user is free to edit the filter away. Use {@link filter}
   * when the caller owns which data set the table is showing.
   */
  defaultFilter?: TableFilter;
  /**
   * Controlled filter. Seeds the filter state and re-seeds it whenever its
   * value changes, resetting to the first page — so switching a saved view or
   * an audience segment re-issues the query instead of silently keeping the
   * previous filter. In-table column filters still layer on top, and a
   * re-render carrying an equal value leaves them alone.
   */
  filter?: TableFilter;
  multiSort?: boolean;
  clientSideSort?: boolean | ClientSideSortConfig;
  clientSideFilter?: boolean | ClientSideFilterConfig;
  filterDebounceMs?: number;
  /**
   * The column(s) identifying a row. Defaults to the table's primary key as
   * the server's `_dbSchema` publishes it (every column of a composite key,
   * in key order). Pass it to identify rows by other columns, or before the
   * schema answers. Passing one column of a composite key would merge
   * distinct rows in selection, editing and expansion.
   *
   * A table with no primary key (and no `rowKey`) identifies rows by their
   * position on screen (`row-<index>`, valid for one render), and refuses
   * keyed writes: `rowCan(row, 'update' | 'delete')` is `false`, `editable`
   * is `false`, and a save reports the refusal as the row's `saveError`
   * without calling `onRowUpdate` / `onBatchSave`. The same holds while the
   * key is still being read.
   */
  rowKey?: RowKeyColumns;
  urlSync?: boolean | UrlSyncConfig;
  localStorage?: LocalStorageConfig;
  aggregates?: Record<string, AggregateConfig>;
  groupBy?: GroupByConfig;
  expandable?: boolean;
  childQuery?: ChildQueryConfig;
  /**
   * `'auto'` (default) derives editability from the server's policy
   * projection: the table takes edits iff `allowedActions` includes `update`
   * and a write handler (`onRowUpdate` or `onBatchSave`) is wired. `true`
   * asserts editing regardless of a handler; `false` switches it off. In
   * every mode a column takes an edit only when the projection marks it
   * `writable`, and a row carrying `_can` follows its own answer.
   */
  editable?: boolean | 'auto';
  /**
   * Who the policy answer is for. Forwarded to `usePolicy`, so the projection
   * is fetched once per identity and shared with every other consumer of the
   * same table in the QueryClient. Omit for an anonymous caller.
   */
  identity?: string;
  /**
   * Check each changed cell against the table's `_dbSchema` rules (the same
   * projection the policy comes from, so no extra request) before it is
   * saved. A cell that breaks one shows the server's sentence as its error
   * and the row is not sent. A column's own `validate` runs first. Defaults
   * to `true`.
   */
  validateSchema?: boolean;
  autoSave?: boolean;
  onRowUpdate?: RowUpdateFn;
  onBatchSave?: BatchSaveFn;
  onSaveError?: SaveErrorFn;
  columnManagement?: ColumnManagementConfig;
  /**
   * The fields of the columns to show, when the page owns column visibility
   * (its own columns menu, a stored choice). Columns not named are not shown
   * and their selections are left out of the query, as if they were not in
   * `columns`, unless a client-side sort, filter, grouping or aggregate reads
   * them; their sort and filter state is kept. Naming one again selects it
   * again, and rows read without it are not shown under it meanwhile. Omitted, every column is shown and the hook keeps visibility
   * itself (`columnManagement`); a column the user hides that way is still
   * selected.
   */
  visibleColumns?: readonly string[];
  /**
   * Called with the fields to show, in `columns` order, when they change.
   * With `visibleColumns` it is called when a `columnManagement` action asks
   * for a change, and the change is made by passing the list back; without,
   * after the change is drawn.
   */
  onVisibleColumnsChange?: (fields: string[]) => void;
  export?: ExportConfig;
  tableLabel?: string;
  responsiveColumns?: ResponsiveColumnConfig[];
  breakpoints?: Partial<BreakpointConfig>;
  virtualScroll?: VirtualScrollConfig;
  searchDebounceMs?: number;
  /**
   * Own columns the search term (`search.setSearch`) is matched against on
   * the server (`_contains`, any of them). Without `searchFields` or
   * `searchVia`, the term only feeds `search.debouncedSearch`.
   *
   * A dotted entry `link.column` (`clients.name`) matches a column of the
   * row's linked parent and is sent as `{ clients: { name: { _contains } } }`.
   * The link must be a to-one link with a single-column key, read from the
   * table's `_dbSchema` joins; a to-many or composite-key link, or a path
   * through two links, throws. Searching waits for that read.
   */
  searchFields?: readonly string[];
  /**
   * Also match the term against a child table's columns, keeping the rows a
   * matching child row points to. The filter sent is
   * `or: [<searchFields>…, { <parentKey>: { _in: <child keys> } }]`, plain
   * columns, so it runs on the server and paging stays correct. A composite
   * `rowKey` needs `parentKey`. See {@link SearchViaConfig}.
   */
  searchVia?: SearchViaConfig;
  /**
   * Keep the current rows (and `totalRows`) on screen while the next page,
   * sort, filter or search loads, instead of `data` emptying until it
   * answers; `isPlaceholderData` is `true` meanwhile. Rows of a previous
   * `table` are never kept. Defaults to `true`.
   */
  keepPreviousRows?: boolean;
  /**
   * Show one parent row's child rows as this grid (`table` is the child
   * table): `{ kind: 'foreignKey', childColumns, parentColumns, parentRow }`
   * filters the child table on its FK, every column of a composite FK
   * paired by position; `{ kind: 'parent', parentTable, parentKeyColumns,
   * parentKey, childField }` reads the parent's child collection, so the
   * server scopes it (use it for a polymorphic link). Paging, sort, filters,
   * search and export all stay inside the parent's scope.
   *
   * `null` is a drill whose parent is not known: it is refused, nothing is
   * sent, and `error` says why, because an unscoped read would return every
   * row of the child table. Leave it `undefined` for an ordinary grid.
   */
  drill?: DrillScope | null;
  /**
   * Opt in to server-side grouping (see {@link ServerGroupingState}):
   * `true`, or the columns to start with. The result's `serverGrouping` is
   * `null` without it. Needs the server's row ceiling, so it reads
   * `useDbSchema()` once a column is chosen.
   */
  serverGrouping?: boolean | ServerGroupingConfig;
}

export interface UseBifrostTableResult<T = Record<string, unknown>> {
  data: T[];
  columns: ColumnConfig[];
  sorting: SortState;
  filters: FilterState;
  pagination: PaginationState;
  selection: SelectionState<T>;
  aggregates: Record<string, unknown>;
  formattedAggregates: Record<string, AggregateResult>;
  groups: GroupRow[];
  expansion: ExpansionState;
  columnManagement: ColumnManagementState;
  editing: EditingState;
  /** Whether the table as a whole takes edits — see {@link UseBifrostTableOptions.editable}. */
  editable: boolean;
  /** The shared policy projection this table derives its affordances from. */
  policy: UsePolicyResult;
  /**
   * Whether `row` may take `action`: the row's own `_can` answer when it
   * carries one, else the table's `allowedActions`. `update` additionally
   * needs the table to be taking edits at all (a write handler under
   * `'auto'`, or an explicit `true`).
   */
  rowCan: (row: T, action: RowCapability) => boolean;
  /**
   * Whether policy withholds the column's value: the projection names the
   * column `readable: false`. A column the projection does not name (a
   * client computed column, an alias) is never masked. A masked cell reads
   * as '—' so it is distinguishable from a genuine null.
   */
  isColumnMasked: (field: string) => boolean;
  export: ExportState;
  /**
   * The query the table sends for its rows, minus paging: hand it to your
   * own read (an export, a count, a bulk action over every match).
   */
  serverQuery: TableServerQuery;
  a11y: AccessibilityState;
  responsive: ResponsiveState<T>;
  virtualScroll: VirtualScrollState;
  search: SearchState;
  /**
   * Unpaged match count from the server's paged envelope — the row count
   * across all pages under the current filter, not the current page's length.
   */
  totalRows: number | undefined;
  loading: boolean;
  /**
   * The rows shown are the previous query's, kept on screen while the
   * current one loads (see {@link UseBifrostTableOptions.keepPreviousRows}).
   */
  isPlaceholderData: boolean;
  /** Server-side grouping, when `serverGrouping` is set; else `null`. */
  serverGrouping: ServerGroupingState | null;
  /**
   * The key columns rows are identified by: `rowKey`, else the table's
   * primary key. `[]` for a keyless table and while the key is being read.
   */
  rowKey: RowKeyColumns;
  /** The table has no key (or it is not known yet): rows go by position, keyed writes are refused. */
  keyless: boolean;
  /** No `rowKey` was passed and the table's primary key is still being read. */
  keyPending: boolean;
  /**
   * A row's identity, as selection, editing (`editing.startEditing(rowId,
   * field)`), expansion and the ARIA props use it: its key, or
   * `row-<index>` on a keyless table.
   */
  rowId: (row: T) => string;
  error: Error | null;
  refetch: () => void;
}
