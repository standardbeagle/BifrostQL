import {
  useState,
  useCallback,
  useEffect,
  useMemo,
  useRef,
  createContext,
  useContext,
} from 'react';
import type { CSSProperties, ReactNode } from 'react';
import { useBifrostTable } from '../hooks/use-bifrost-table';
import type {
  ColumnConfig,
  PaginationConfig,
  ChildQueryConfig,
  ChildRowData,
  ExpansionState,
  EditingState,
  ExportResult,
  RowCapability,
  TableServerQuery,
  RowUpdateFn,
  SaveErrorFn,
  UseBifrostTableOptions,
} from '../hooks/use-bifrost-table';
import type { UseBifrostOptions } from '../hooks/use-bifrost';
import type {
  FieldNameOf,
  SortOption,
  SortOptionFor,
  TableFilter,
} from '../types';
import { rowsToCsv, triggerDownload } from '../utils/table-export';
import { formatCellForDisplay } from '../utils/number-display';
import { getTheme } from './table-theme';
import type { AnyThemeName, TableTheme } from './table-theme';
import { InlineCellEditor } from './inline-cell-editor';
import type { RowKeyColumns } from '../utils/row-identity';
import type { SearchViaConfig } from '../utils/table-search';
import { isNestedField, readField, readGroupField } from '../utils/field-path';

// ---------------------------------------------------------------------------
// Theme context for composable sub-components
// ---------------------------------------------------------------------------

interface TableThemeContextValue {
  theme: TableTheme;
}

const TableThemeContext = createContext<TableThemeContextValue>({
  theme: getTheme('modern'),
});

function useTableTheme(): TableTheme {
  return useContext(TableThemeContext).theme;
}

// ---------------------------------------------------------------------------
// Shared helpers
// ---------------------------------------------------------------------------

/** A cell's display text: money and decimals through the shared number formatter. */
function formatCellValue(value: unknown): string {
  if (typeof value === 'boolean') return value ? 'Yes' : 'No';
  if (value instanceof Date) return value.toLocaleDateString();
  return formatCellForDisplay(value);
}

/** A cell's CSV text: as the table shows it, except numbers stay raw for re-import. */
function exportCellValue(value: unknown): string {
  if (value === null || value === undefined) return '';
  if (typeof value === 'boolean') return value ? 'Yes' : 'No';
  if (value instanceof Date) return value.toLocaleDateString();
  return String(value);
}

/** Download the given rows as CSV, rendering cells the way the table does (numbers raw). */
function downloadRowsAsCsv<T>(
  data: T[],
  columns: ColumnConfig[],
  table: string,
): void {
  const fields = columns.map((c) => c.field);
  const headers = columns.map((c) => c.header);
  const formatters = Object.fromEntries(
    fields.map((field) => [field, (value: unknown) => exportCellValue(value)]),
  );
  const csv = rowsToCsv(
    data as Record<string, unknown>[],
    fields,
    headers,
    formatters,
  );
  triggerDownload(csv, `${table}-export.csv`, 'text/csv;charset=utf-8;');
}

function getSortDirection(
  sort: SortOption[],
  field: string,
): 'asc' | 'desc' | null {
  const entry = sort.find((s) => s.field === field);
  return entry?.direction ?? null;
}

function SortArrow({ direction }: { direction: 'asc' | 'desc' | null }) {
  if (direction === 'asc')
    return <span aria-label="sorted ascending">{'\u2191'}</span>;
  if (direction === 'desc')
    return <span aria-label="sorted descending">{'\u2193'}</span>;
  return <span aria-label="unsorted">{'\u2195'}</span>;
}

// ---------------------------------------------------------------------------
// Composable sub-components
// ---------------------------------------------------------------------------

/** Strip native button chrome so the header cell's theme styling shows. */
const SORT_BUTTON_STYLE: CSSProperties = {
  background: 'none',
  border: 0,
  padding: 0,
  margin: 0,
  font: 'inherit',
  color: 'inherit',
  textAlign: 'inherit',
  cursor: 'pointer',
};

/** The header checkbox of a `selectable` table: every row on the page. */
export interface SelectAllControl {
  checked: boolean;
  /** Some, but not all, of the page's rows are selected. */
  indeterminate: boolean;
  onToggle: () => void;
}

export interface TableHeaderProps {
  columns: ColumnConfig[];
  sortState?: SortOption[];
  onSort?: (field: string) => void;
  style?: CSSProperties;
  children?: ReactNode;
  /** Renders the `__select` column's header as a select-all checkbox. */
  selectAll?: SelectAllControl;
  /**
   * Whether a column may be offered as a sort (`useBifrostTable`'s
   * `sorting.canSort`). Omitted, a `sortable` column is offered unless it is
   * dotted.
   */
  canSort?: (field: string) => boolean;
}

export function TableHeader({
  columns,
  sortState = [],
  onSort,
  style,
  children,
  selectAll,
  canSort,
}: TableHeaderProps) {
  const theme = useTableTheme();

  if (children) {
    return <thead style={style}>{children}</thead>;
  }

  return (
    <thead style={style}>
      <tr style={theme.headerRow} role="row">
        {columns.map((col) => {
          if (col.field === SELECT_FIELD) {
            return (
              <th
                key={col.field}
                style={{ ...theme.headerCell, ...theme.selectCell }}
                role="columnheader"
              >
                {selectAll && (
                  <input
                    type="checkbox"
                    aria-label="Select all rows on this page"
                    data-testid="select-all"
                    checked={selectAll.checked}
                    ref={(el) => {
                      if (el) el.indeterminate = selectAll.indeterminate;
                    }}
                    onChange={selectAll.onToggle}
                  />
                )}
              </th>
            );
          }
          const sortDir = getSortDirection(sortState, col.field);
          // Sorting runs on the server: a dotted field is offered only when
          // the server's sort enum has its `<link>__<column>` member.
          const isSortable =
            col.field !== '__actions' &&
            col.field !== '__expand' &&
            (canSort
              ? canSort(col.field)
              : Boolean(col.sortable) && !isNestedField(col.field));
          const label = (
            <>
              {col.header}
              {isSortable && (
                <span style={theme.sortIndicator}>
                  <SortArrow direction={sortDir} />
                </span>
              )}
            </>
          );
          return (
            <th
              key={col.field}
              style={{
                ...theme.headerCell,
                ...(col.width ? { width: col.width } : {}),
              }}
              role="columnheader"
              aria-sort={
                sortDir === 'asc'
                  ? 'ascending'
                  : sortDir === 'desc'
                    ? 'descending'
                    : 'none'
              }
            >
              {/* A real button, so the sort is reachable by Tab and fires on
                  Enter/Space; a click handler on the <th> is mouse-only. */}
              {isSortable && onSort ? (
                <button
                  type="button"
                  style={SORT_BUTTON_STYLE}
                  onClick={() => onSort(col.field)}
                >
                  {label}
                </button>
              ) : (
                label
              )}
            </th>
          );
        })}
      </tr>
    </thead>
  );
}

export interface TableBodyProps {
  children: ReactNode;
  style?: CSSProperties;
}

export function TableBody({ children, style }: TableBodyProps) {
  return <tbody style={style}>{children}</tbody>;
}

export interface TableRowProps {
  style?: CSSProperties;
  onClick?: () => void;
  hoverable?: boolean;
  striped?: boolean;
  children: ReactNode;
  testId?: string;
}

export function TableRow({ style, onClick, children, testId }: TableRowProps) {
  const theme = useTableTheme();

  return (
    <tr
      style={{ ...theme.bodyRow, ...style }}
      role="row"
      onClick={onClick}
      data-testid={testId}
    >
      {children}
    </tr>
  );
}

export interface TableCellProps {
  style?: CSSProperties;
  children?: ReactNode;
  colSpan?: number;
}

export function TableCell({ style, children, colSpan }: TableCellProps) {
  const theme = useTableTheme();

  return (
    <td style={{ ...theme.bodyCell, ...style }} role="cell" colSpan={colSpan}>
      {children}
    </td>
  );
}

export interface TableFooterProps {
  children: ReactNode;
  style?: CSSProperties;
}

export function TableFooter({ children, style }: TableFooterProps) {
  return (
    <div data-testid="table-footer" style={style}>
      {children}
    </div>
  );
}

export interface TableToolbarProps {
  children: ReactNode;
  style?: CSSProperties;
}

export function TableToolbar({ children, style }: TableToolbarProps) {
  const theme = useTableTheme();

  return (
    <div style={{ ...theme.toolbar, ...style }} data-testid="table-toolbar">
      {children}
    </div>
  );
}

export interface ExpandedRowProps {
  colSpan: number;
  children: ReactNode;
  style?: CSSProperties;
  testId?: string;
}

export function ExpandedRow({
  colSpan,
  children,
  style,
  testId,
}: ExpandedRowProps) {
  const theme = useTableTheme();

  return (
    <tr
      style={{ ...theme.expandedRow, ...style }}
      role="row"
      data-testid={testId}
    >
      <td colSpan={colSpan} role="cell" style={theme.expandedRowContent}>
        {children}
      </td>
    </tr>
  );
}

export interface PaginationProps {
  page: number;
  pageSize: number;
  dataLength: number;
  onPrevious: () => void;
  onNext: () => void;
  style?: CSSProperties;
}

export function Pagination({
  page,
  pageSize,
  dataLength,
  onPrevious,
  onNext,
  style,
}: PaginationProps) {
  const theme = useTableTheme();

  return (
    <div style={{ ...theme.pagination, ...style }} data-testid="pagination">
      <button
        type="button"
        style={
          page === 0 ? theme.paginationButtonDisabled : theme.paginationButton
        }
        disabled={page === 0}
        onClick={onPrevious}
        data-testid="pagination-prev"
      >
        Previous
      </button>
      <span style={theme.paginationInfo} data-testid="pagination-info">
        Page {page + 1}
      </span>
      <button
        type="button"
        style={
          dataLength < pageSize
            ? theme.paginationButtonDisabled
            : theme.paginationButton
        }
        disabled={dataLength < pageSize}
        onClick={onNext}
        data-testid="pagination-next"
      >
        Next
      </button>
    </div>
  );
}

export interface ColumnSelectorProps {
  columns: ColumnConfig[];
  visibleFields: Set<string>;
  onToggle: (field: string) => void;
  style?: CSSProperties;
}

export function ColumnSelector({
  columns,
  visibleFields,
  onToggle,
  style,
}: ColumnSelectorProps) {
  const theme = useTableTheme();
  const [open, setOpen] = useState(false);

  return (
    <div
      style={{ position: 'relative', ...style }}
      data-testid="column-selector"
    >
      <button
        type="button"
        style={theme.toolbarButton}
        onClick={() => setOpen((v) => !v)}
        data-testid="column-selector-toggle"
      >
        Columns
      </button>
      {open && (
        <div
          style={{
            position: 'absolute',
            right: 0,
            top: '100%',
            zIndex: 10,
            background: theme.actionButton.background as string,
            border: `1px solid ${theme.actionButton.borderColor ?? '#d1d5db'}`,
            borderRadius: theme.actionButton.borderRadius as string,
            padding: '8px',
            minWidth: '160px',
          }}
          data-testid="column-selector-menu"
        >
          {columns.map((col) => (
            <label
              key={col.field}
              style={{
                display: 'flex',
                alignItems: 'center',
                gap: '6px',
                padding: '4px 0',
                fontSize: '13px',
                color: theme.bodyCell.color as string,
                cursor: 'pointer',
              }}
            >
              <input
                type="checkbox"
                checked={visibleFields.has(col.field)}
                onChange={() => onToggle(col.field)}
                data-testid={`column-toggle-${col.field}`}
              />
              {col.header}
            </label>
          ))}
        </div>
      )}
    </div>
  );
}

export interface FilterBuilderProps {
  columns: ColumnConfig[];
  onApply: (filter: TableFilter) => void;
  style?: CSSProperties;
}

export function FilterBuilder({ columns, onApply, style }: FilterBuilderProps) {
  const theme = useTableTheme();
  const filterableColumns = columns.filter((c) => c.filterable);
  const [field, setField] = useState(filterableColumns[0]?.field ?? '');
  const [value, setValue] = useState('');

  const handleApply = () => {
    if (!field || !value) return;
    onApply({ [field]: { _contains: value } });
    setValue('');
  };

  if (filterableColumns.length === 0) return null;

  return (
    <div
      style={{ display: 'flex', gap: '4px', alignItems: 'center', ...style }}
      data-testid="filter-builder"
    >
      <select
        value={field}
        onChange={(e) => setField(e.target.value)}
        style={{
          ...theme.toolbarButton,
          padding: '4px 8px',
        }}
        data-testid="filter-field-select"
      >
        {filterableColumns.map((col) => (
          <option key={col.field} value={col.field}>
            {col.header}
          </option>
        ))}
      </select>
      <input
        type="text"
        value={value}
        onChange={(e) => setValue(e.target.value)}
        placeholder="Filter value..."
        onKeyDown={(e) => {
          if (e.key === 'Enter') handleApply();
        }}
        style={{
          padding: '4px 8px',
          border: `1px solid ${theme.actionButton.borderColor ?? '#d1d5db'}`,
          borderRadius: theme.actionButton.borderRadius as string,
          fontSize: '12px',
          outline: 'none',
        }}
        data-testid="filter-value-input"
      />
      <button
        type="button"
        style={theme.toolbarButton}
        onClick={handleApply}
        data-testid="filter-apply-button"
      >
        Apply
      </button>
    </div>
  );
}

/**
 * Formats the standalone ExportMenu can emit — a strict subset of the
 * table-hook's `ExportFormat` ('excel' is only available via
 * `useBifrostTable`'s export state).
 */
export type ExportMenuFormat = 'csv' | 'json';

export interface ExportMenuProps {
  data: Record<string, unknown>[];
  columns: ColumnConfig[];
  queryName: string;
  formats?: ExportMenuFormat[];
  style?: CSSProperties;
}

export function ExportMenu({
  data,
  columns,
  queryName,
  formats = ['csv', 'json'],
  style,
}: ExportMenuProps) {
  const theme = useTableTheme();
  const [open, setOpen] = useState(false);

  const handleExportCsv = () => {
    downloadRowsAsCsv(data, columns, queryName);
    setOpen(false);
  };

  const handleExportJson = () => {
    const json = JSON.stringify(data, null, 2);
    triggerDownload(json, `${queryName}-export.json`, 'application/json');
    setOpen(false);
  };

  return (
    <div style={{ position: 'relative', ...style }} data-testid="export-menu">
      <button
        type="button"
        style={theme.toolbarButton}
        onClick={() => setOpen((v) => !v)}
        data-testid="export-menu-toggle"
      >
        Export
      </button>
      {open && (
        <div
          style={{
            position: 'absolute',
            right: 0,
            top: '100%',
            zIndex: 10,
            background: theme.actionButton.background as string,
            border: `1px solid ${theme.actionButton.borderColor ?? '#d1d5db'}`,
            borderRadius: theme.actionButton.borderRadius as string,
            padding: '4px',
            minWidth: '120px',
          }}
          data-testid="export-menu-dropdown"
        >
          {formats.includes('csv') && (
            <button
              type="button"
              style={{
                ...theme.toolbarButton,
                display: 'block',
                width: '100%',
                textAlign: 'left',
                border: 'none',
              }}
              onClick={handleExportCsv}
              data-testid="export-csv-button"
            >
              CSV
            </button>
          )}
          {formats.includes('json') && (
            <button
              type="button"
              style={{
                ...theme.toolbarButton,
                display: 'block',
                width: '100%',
                textAlign: 'left',
                border: 'none',
              }}
              onClick={handleExportJson}
              data-testid="export-json-button"
            >
              JSON
            </button>
          )}
        </div>
      )}
    </div>
  );
}

/** What a cell shows when policy withholds its value, so it never reads as null. */
const MASKED_CELL = '\u2014';

/** The `selectable` checkbox column's synthetic field. */
const SELECT_FIELD = '__select';

/**
 * Group rows for `BifrostTable`'s `groupBy`: a full-width row before each run
 * of rows sharing `field`'s value, in the order the rows arrive. Sort by
 * `field` (e.g. `defaultSort`) for one group per value; the table does not
 * regroup rows the server returned in another order. The sort keys after
 * `field` order rows within each group: `pins.exists` descending puts rows
 * with a related `pins` row the caller can read first.
 */
export interface TableGroupBy<T = Record<string, unknown>> {
  /** The row field whose change starts a new group; a dotted path reads a related object. */
  field: string;
  /**
   * Renders the group row's content (a heading, a link). Receives the group
   * value and the run of rows it heads on this page. Defaults to the value.
   */
  renderGroup?: (value: unknown, rows: T[]) => ReactNode;
}

/**
 * The row index \u2192 the run of consecutive rows that share `field`'s value,
 * for the first row of each run only.
 */
function groupRuns<T>(data: T[], field: string): Map<number, T[]> {
  const runs = new Map<number, T[]>();
  let start = 0;
  data.forEach((row, index) => {
    // A to-many path has no single value per row: refused, not one group per row.
    const value = readGroupField(row as Record<string, unknown>, field);
    const previous =
      index > 0
        ? readGroupField(data[index - 1] as Record<string, unknown>, field)
        : value;
    if (index === 0 || !Object.is(value, previous)) {
      start = index;
      runs.set(start, []);
    }
    runs.get(start)!.push(row);
  });
  return runs;
}

interface RowActionsMenuProps<T> {
  row: T;
  actions: RowAction<T>[];
  label: string;
  rowId: string;
}

/**
 * The row's actions in one dropdown. Closes on a choice, on Escape and on a
 * click outside it.
 */
function RowActionsMenu<T>({
  row,
  actions,
  label,
  rowId,
}: RowActionsMenuProps<T>) {
  const theme = useTableTheme();
  const [open, setOpen] = useState(false);
  const ref = useRef<HTMLDivElement>(null);

  useEffect(() => {
    if (!open) return;
    const onPointerDown = (e: MouseEvent) => {
      if (ref.current && !ref.current.contains(e.target as Node)) {
        setOpen(false);
      }
    };
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'Escape') setOpen(false);
    };
    document.addEventListener('mousedown', onPointerDown);
    document.addEventListener('keydown', onKeyDown);
    return () => {
      document.removeEventListener('mousedown', onPointerDown);
      document.removeEventListener('keydown', onKeyDown);
    };
  }, [open]);

  if (actions.length === 0) return null;

  return (
    <div ref={ref} style={{ position: 'relative', display: 'inline-block' }}>
      <button
        type="button"
        style={theme.actionButton}
        aria-haspopup="menu"
        aria-expanded={open}
        onClick={() => setOpen((value) => !value)}
        data-testid={`row-actions-menu-${rowId}`}
      >
        {label} {'\u25be'}
      </button>
      {open && (
        <div
          role="menu"
          style={theme.actionMenu}
          data-testid={`row-actions-list-${rowId}`}
        >
          {actions.map((action) => (
            <RowActionButton
              key={action.label}
              action={action}
              row={row}
              rowId={rowId}
              role="menuitem"
              style={theme.actionMenuItem}
              onDone={() => setOpen(false)}
            />
          ))}
        </div>
      )}
    </div>
  );
}

interface ChildRowsProps {
  rows: unknown[] | null;
  truncated: boolean;
  fields: readonly string[] | undefined;
  testId: string;
}

/**
 * The default body of an expanded `childQuery` row: the child rows in a
 * nested table, one column per `childQuery.fields` entry (or, without
 * `fields`, per column the first child row carries).
 */
function ChildRows({ rows, truncated, fields, testId }: ChildRowsProps) {
  const theme = useTableTheme();
  if (rows === null) return null;
  if (rows.length === 0) {
    return <div data-testid={testId}>No related rows</div>;
  }
  const records = rows as Record<string, unknown>[];
  const columns =
    fields && fields.length > 0 ? fields : Object.keys(records[0] ?? {});
  return (
    <>
      <table style={theme.table} role="table" data-testid={testId}>
        <thead>
          <tr style={theme.headerRow} role="row">
            {columns.map((field) => (
              <th key={field} style={theme.headerCell} role="columnheader">
                {field}
              </th>
            ))}
          </tr>
        </thead>
        <tbody>
          {records.map((child, index) => (
            <tr key={index} style={theme.bodyRow} role="row">
              {columns.map((field) => (
                <td key={field} style={theme.bodyCell} role="cell">
                  {formatCellValue(readField(child, field))}
                </td>
              ))}
            </tr>
          ))}
        </tbody>
      </table>
      {truncated && (
        <div
          role="status"
          style={theme.searchNotice}
          data-testid={`${testId}-truncated`}
        >
          Showing the first {records.length} related rows; there are more.
        </div>
      )}
    </>
  );
}

// ---------------------------------------------------------------------------
// Main BifrostTable component
// ---------------------------------------------------------------------------

export interface RowAction<T = Record<string, unknown>> {
  label: string;
  onClick: (row: T) => void;
  /**
   * The capability this action needs. A gated action is rendered on a row
   * only when the row's `_can`, or failing that the table's
   * `allowedActions`, allows it. An ungated action is the app's business
   * and always renders.
   */
  permission?: RowCapability;
  /**
   * Whether the action shows on `row` at all. Omit to always show it (subject
   * to `permission`). Use it for actions that make no sense for some rows,
   * such as "Reopen" on a row that is not closed.
   */
  visible?: (row: T) => boolean;
  /**
   * Why the action cannot run on `row` right now, or `false` when it can.
   * A disabled action still shows, marked `aria-disabled`, with the reason
   * as its `title` and accessible description, and clicking it does nothing.
   */
  disabled?: (row: T) => string | false;
}

/** The action's reason for being disabled on `row`, or `null`. */
function disabledReason<T>(action: RowAction<T>, row: T): string | null {
  const reason = action.disabled?.(row);
  return typeof reason === 'string' ? reason : null;
}

/** Visually hidden, still read by assistive technology. */
const VISUALLY_HIDDEN: CSSProperties = {
  position: 'absolute',
  width: 1,
  height: 1,
  overflow: 'hidden',
  clip: 'rect(0 0 0 0)',
  whiteSpace: 'nowrap',
};

const DISABLED_ACTION: CSSProperties = { opacity: 0.5, cursor: 'not-allowed' };

interface RowActionButtonProps<T> {
  action: RowAction<T>;
  row: T;
  rowId: string;
  style: CSSProperties;
  role?: 'menuitem';
  /** Runs after the action (closes the menu). */
  onDone?: () => void;
}

/**
 * One row action. A disabled one stays focusable (`aria-disabled`, not the
 * `disabled` attribute) so keyboard and screen-reader users reach its reason.
 */
function RowActionButton<T>({
  action,
  row,
  rowId,
  style,
  role,
  onDone,
}: RowActionButtonProps<T>) {
  const reason = disabledReason(action, row);
  const testId = `action-${action.label.toLowerCase()}`;
  const reasonId = `${testId}-${rowId}-reason`;
  return (
    <button
      type="button"
      role={role}
      style={reason === null ? style : { ...style, ...DISABLED_ACTION }}
      aria-disabled={reason === null ? undefined : true}
      aria-describedby={reason === null ? undefined : reasonId}
      title={reason ?? undefined}
      onClick={() => {
        if (reason !== null) return;
        onDone?.();
        action.onClick(row);
      }}
      data-testid={testId}
    >
      {action.label}
      {reason !== null && (
        <span id={reasonId} style={VISUALLY_HIDDEN}>
          {reason}
        </span>
      )}
    </button>
  );
}

interface TableRowsProps<T> {
  data: T[];
  visibleColumns: ColumnConfig[];
  /** A row's identity, as `useBifrostTable` resolves it. */
  rowId: (row: T) => string;
  striped: boolean;
  hoverable: boolean;
  rowCan: (row: T, action: RowCapability) => boolean;
  isColumnMasked: (field: string) => boolean;
  expandable: boolean;
  childQuery: ChildQueryConfig | undefined;
  expansion: ExpansionState;
  onRowClick: ((row: T) => void) | undefined;
  rowActions: RowAction<T>[] | undefined;
  renderRow:
    | ((row: T, rowIndex: number, defaultRow: ReactNode) => ReactNode)
    | undefined;
  renderCell:
    ((value: unknown, row: T, column: ColumnConfig) => ReactNode) | undefined;
  renderExpandedRow: ((row: T, child: ChildRowData) => ReactNode) | undefined;
  /**
   * The table hook's editing surface. Inline edits are committed through it,
   * so a keystroke actually reaches `onRowUpdate`.
   */
  editing: EditingState;
  groupBy: TableGroupBy<T> | undefined;
  /** Set when the table is `selectable`. */
  selection:
    { isSelected: (row: T) => boolean; toggle: (row: T) => void } | undefined;
  /** The dropdown's button label when `rowActionsMenu` is on. */
  rowActionsMenuLabel: string | undefined;
}

interface HoverableRowProps {
  style: CSSProperties;
  /** Merged over `style` while the pointer is over the row; none = no hover. */
  hoverStyle: CSSProperties | undefined;
  tabIndex: number | undefined;
  onClick: (() => void) | undefined;
  onKeyDown: ((e: React.KeyboardEvent) => void) | undefined;
  testId: string;
  children: ReactNode;
}

/**
 * A body row that owns its own hover state. Hover used to live in
 * BifrostTable, so every mouse move between rows re-rendered the whole
 * table; now only the row entered and the row left re-render, and their
 * cells (already-built `children`) are reused as is.
 */
function HoverableRow({
  style,
  hoverStyle,
  tabIndex,
  onClick,
  onKeyDown,
  testId,
  children,
}: HoverableRowProps) {
  const [hovered, setHovered] = useState(false);
  return (
    <tr
      style={hovered && hoverStyle ? { ...style, ...hoverStyle } : style}
      role="row"
      tabIndex={tabIndex}
      onClick={onClick}
      onKeyDown={onKeyDown}
      onMouseEnter={hoverStyle ? () => setHovered(true) : undefined}
      onMouseLeave={hoverStyle ? () => setHovered(false) : undefined}
      data-testid={testId}
    >
      {children}
    </tr>
  );
}

/**
 * Renders the data rows (and their expanded child rows) of a BifrostTable.
 * Extracted from BifrostTable so the main component body stays composition
 * only; consumes the shared theme via context like the other sub-components.
 */
function TableRows<T>({
  data,
  visibleColumns,
  rowId,
  striped,
  hoverable,
  rowCan,
  isColumnMasked,
  expandable,
  childQuery,
  expansion,
  onRowClick,
  rowActions,
  renderRow,
  renderCell,
  renderExpandedRow,
  editing,
  groupBy,
  selection,
  rowActionsMenuLabel,
}: TableRowsProps<T>) {
  const theme = useTableTheme();
  const runs = useMemo(
    () => (groupBy ? groupRuns(data, groupBy.field) : undefined),
    [data, groupBy],
  );

  return (
    <>
      {data.map((row, rowIndex) => {
        const rowRecord = row as Record<string, unknown>;
        const key = rowId(row);
        const isStriped = striped && rowIndex % 2 === 1;
        const isExpanded = expandable && expansion.expandedRows.has(key);

        const rowStyle: CSSProperties = {
          ...theme.bodyRow,
          ...(isStriped ? theme.bodyRowStriped : {}),
          ...(onRowClick ? { cursor: 'pointer' } : {}),
        };

        const handleExpandToggle = () => {
          expansion.toggleExpand(key);
          if (!expansion.expandedRows.has(key) && childQuery) {
            expansion.fetchChildData(key, rowRecord);
          }
        };

        const handleRowKeyDown = expandable
          ? (e: React.KeyboardEvent) => {
              if (e.key === 'ArrowRight' && !isExpanded) {
                e.preventDefault();
                handleExpandToggle();
              } else if (e.key === 'ArrowLeft' && isExpanded) {
                e.preventDefault();
                handleExpandToggle();
              }
            }
          : undefined;

        const rows: ReactNode[] = [];

        const run = runs?.get(rowIndex);
        if (groupBy && run) {
          const value = readGroupField(rowRecord, groupBy.field);
          rows.push(
            <tr
              key={`__group-${rowIndex}`}
              role="row"
              data-testid={`group-row-${String(value)}`}
            >
              <td
                colSpan={visibleColumns.length}
                role="cell"
                style={theme.groupRow}
              >
                {groupBy.renderGroup
                  ? groupBy.renderGroup(value, run)
                  : formatCellValue(value) || MASKED_CELL}
              </td>
            </tr>,
          );
        }

        const rowEditable = rowCan(row, 'update');
        const rowActionsForRow = rowActions?.filter(
          (action) =>
            (!action.permission || rowCan(row, action.permission)) &&
            (!action.visible || action.visible(row)),
        );
        const defaultRowElement = (
          <HoverableRow
            key={key}
            style={rowStyle}
            hoverStyle={hoverable ? theme.bodyRowHover : undefined}
            tabIndex={expandable ? 0 : undefined}
            onClick={onRowClick ? () => onRowClick(row) : undefined}
            onKeyDown={handleRowKeyDown}
            testId={`table-row-${key}`}
          >
            {visibleColumns.map((col) => {
              if (col.field === SELECT_FIELD && selection) {
                return (
                  <td
                    key={SELECT_FIELD}
                    style={{ ...theme.bodyCell, ...theme.selectCell }}
                    role="cell"
                    onClick={(e) => e.stopPropagation()}
                  >
                    <input
                      type="checkbox"
                      aria-label="Select row"
                      checked={selection.isSelected(row)}
                      onChange={() => selection.toggle(row)}
                      data-testid={`select-row-${key}`}
                    />
                  </td>
                );
              }

              if (col.field === '__expand') {
                return (
                  <td
                    key="__expand"
                    style={theme.bodyCell}
                    role="cell"
                    onClick={(e) => {
                      e.stopPropagation();
                      handleExpandToggle();
                    }}
                  >
                    <button
                      type="button"
                      style={theme.expandToggle}
                      aria-expanded={isExpanded}
                      aria-label={isExpanded ? 'Collapse row' : 'Expand row'}
                      data-testid={`expand-toggle-${key}`}
                    >
                      {isExpanded ? '▼' : '▶'}
                    </button>
                  </td>
                );
              }

              if (col.field === '__actions' && rowActionsForRow) {
                return (
                  <td
                    key="__actions"
                    style={theme.bodyCell}
                    role="cell"
                    onClick={(e) => e.stopPropagation()}
                  >
                    {rowActionsMenuLabel !== undefined ? (
                      <RowActionsMenu
                        row={row}
                        actions={rowActionsForRow}
                        label={rowActionsMenuLabel}
                        rowId={key}
                      />
                    ) : (
                      rowActionsForRow.map((action) => (
                        <RowActionButton
                          key={action.label}
                          action={action}
                          row={row}
                          rowId={key}
                          style={theme.actionButton}
                        />
                      ))
                    )}
                  </td>
                );
              }

              const value = readField(rowRecord, col.field);
              // A nested field belongs to another table: not edited here.
              const isCellEditable =
                rowEditable &&
                !isNestedField(col.field) &&
                editing.isColumnEditable(col.field);
              const isEditing =
                isCellEditable &&
                editing.editingCell?.rowKey === key &&
                editing.editingCell?.field === col.field;

              return (
                <td
                  key={col.field}
                  style={theme.bodyCell}
                  role="cell"
                  onDoubleClick={
                    isCellEditable
                      ? () => editing.startEditing(key, col.field)
                      : undefined
                  }
                >
                  {isEditing ? (
                    <>
                      <InlineCellEditor
                        column={col}
                        value={editing.getCellValue(key, col.field)}
                        originalValue={value}
                        row={rowRecord}
                        onChange={(next) =>
                          editing.setCellValue(key, col.field, next)
                        }
                        onCommit={() => {
                          void editing.commitCell();
                        }}
                        onCancel={() => editing.discardRow(key)}
                      />
                      {editing.getCellError(key, col.field) && (
                        <div
                          role="alert"
                          data-testid={`cell-error-${key}-${col.field}`}
                          style={{
                            color: theme.errorContainer.color,
                            fontSize: '0.85em',
                            marginTop: '2px',
                          }}
                        >
                          {editing.getCellError(key, col.field)}
                        </div>
                      )}
                    </>
                  ) : isColumnMasked(col.field) ? (
                    MASKED_CELL
                  ) : renderCell ? (
                    renderCell(value, row, col)
                  ) : (
                    formatCellValue(value)
                  )}
                </td>
              );
            })}
          </HoverableRow>
        );

        rows.push(
          renderRow
            ? renderRow(row, rowIndex, defaultRowElement)
            : defaultRowElement,
        );

        if (isExpanded) {
          const childData = expansion.getChildData(key);
          rows.push(
            <tr
              key={`${key}-expanded`}
              style={theme.expandedRow}
              role="row"
              data-testid={`expanded-row-${key}`}
            >
              <td
                colSpan={visibleColumns.length}
                role="cell"
                style={theme.expandedRowContent}
              >
                {childData.loading ? (
                  <div
                    style={theme.childLoadingIndicator}
                    data-testid={`child-loading-${key}`}
                  >
                    Loading...
                  </div>
                ) : childData.error ? (
                  <div role="alert" data-testid={`child-error-${key}`}>
                    Error: {childData.error.message}
                  </div>
                ) : renderExpandedRow ? (
                  renderExpandedRow(row, childData)
                ) : childQuery ? (
                  <ChildRows
                    rows={childData.data}
                    truncated={childData.truncated}
                    fields={childQuery.fields}
                    testId={`child-rows-${key}`}
                  />
                ) : null}
              </td>
            </tr>,
          );
        }

        return rows;
      })}
    </>
  );
}

export interface BifrostTableProps<
  T = Record<string, unknown>,
> extends UseBifrostOptions {
  table: string;
  columns: ColumnConfig[];
  fields?: readonly FieldNameOf<T>[];
  theme?: AnyThemeName;
  customTheme?: TableTheme;
  themeOverrides?: Partial<TableTheme>;
  striped?: boolean;
  hoverable?: boolean;
  /**
   * `'auto'` (default) takes edits iff the server's policy projection allows
   * `update` and {@link onRowUpdate} is wired. `true` asserts editing and
   * requires {@link onRowUpdate} — an editable table with nowhere to write to
   * would silently discard the user's typing. `false` switches editing off.
   * Whatever the mode, only columns the projection marks `writable` take an
   * editor, and a row carrying `_can` follows its own answer.
   */
  editable?: boolean | 'auto';
  /** Identity the policy answer is for; see `useBifrostTable`'s `identity`. */
  identity?: string;
  /**
   * Check each edited cell against the table's `_dbSchema` rules before it is
   * saved; see `useBifrostTable`'s `validateSchema`. Defaults to `true`.
   */
  validateSchema?: boolean;
  /**
   * Persist each cell as it is committed. Defaults to `true`: this component
   * renders no explicit save control, so a deferred edit would sit dirty and
   * unsaved with nothing to flush it.
   */
  autoSave?: boolean;
  /** Persists a committed row edit. Required whenever `editable` is set. */
  onRowUpdate?: RowUpdateFn;
  /** Invoked when a row write rejects. The edit is kept for retry. */
  onSaveError?: SaveErrorFn;
  exportable?: boolean;
  expandable?: boolean;
  childQuery?: ChildQueryConfig;
  /**
   * Renders an expanded row's content. Receives the parent row and, with
   * `childQuery`, its child rows (`child.data`, `null` until they arrive).
   * Without it, a `childQuery` table lists the child rows in a nested table
   * of `childQuery.fields`.
   */
  renderExpandedRow?: (row: T, child: ChildRowData) => ReactNode;
  onRowClick?: (row: T) => void;
  rowActions?: RowAction<T>[];
  /**
   * The column(s) identifying a row. Defaults to the table's primary key
   * from the schema; see `useBifrostTable`'s `rowKey`.
   */
  rowKey?: RowKeyColumns;
  pagination?: PaginationConfig;
  defaultSort?: readonly SortOptionFor<T>[];
  /** Uncontrolled filter seed, read once on mount. */
  defaultFilter?: TableFilter;
  /**
   * Controlled filter. Re-seeds the table (and resets to the first page)
   * whenever its value changes, so a screen that swaps data sets does not keep
   * issuing the previous filter. Prefer this over remounting via `key`.
   */
  filter?: TableFilter;
  multiSort?: boolean;
  urlSync?: boolean | UseBifrostTableOptions['urlSync'];
  emptyMessage?: string;
  loadingMessage?: string;
  renderHeader?: (
    columns: ColumnConfig[],
    sortState: SortOption[],
  ) => ReactNode;
  renderFooter?: (
    data: T[],
    pagination: { page: number; pageSize: number },
  ) => ReactNode;
  renderRow?: (row: T, rowIndex: number, defaultRow: ReactNode) => ReactNode;
  renderCell?: (value: unknown, row: T, column: ColumnConfig) => ReactNode;
  renderEmpty?: () => ReactNode;
  renderLoading?: () => ReactNode;
  renderError?: (error: Error) => ReactNode;
  renderToolbar?: (actions: TableToolbarActions<T>) => ReactNode;
  /**
   * A full-width group row (themed `groupRow`) before each run of rows that
   * share `field`'s value, rendered by `renderGroup`. Rows are not reordered:
   * sort by the field for one group per value.
   */
  groupBy?: TableGroupBy<T>;
  /**
   * A checkbox column (themed `selectCell`) with a select-all for the page.
   * The selection is `useBifrostTable`'s; `renderToolbar` receives
   * `selectedRows` and `clearSelection` for bulk actions.
   */
  selectable?: boolean;
  /**
   * Show each row's `rowActions` as one dropdown (themed `actionMenu` /
   * `actionMenuItem`) instead of inline buttons. `true` labels the button
   * "Actions"; pass `{ label }` for another label.
   */
  rowActionsMenu?: boolean | { label?: string };
  /**
   * Open every row's child rows when it first loads (and fetch them through
   * `childQuery`). Implies `expandable`. A row the user collapses stays
   * collapsed.
   */
  defaultExpanded?: boolean;
  /**
   * Own columns the toolbar search matches (`_contains`, on the server).
   * Setting this or `searchVia` shows a search input (themed `searchInput`).
   * `link.column` (`clients.name`) matches through one to-one link; a path
   * through a to-many link throws. See `useBifrostTable`'s `searchFields`.
   */
  searchFields?: readonly string[];
  /**
   * Also match the search against a child table and keep the rows its
   * matches point to; see `useBifrostTable`'s `searchVia`. When the child
   * read is truncated or fails, the toolbar says so (themed `searchNotice`)
   * and `renderToolbar` receives `search.truncated` / `search.error`.
   */
  searchVia?: SearchViaConfig;
  /** Placeholder of the toolbar search input. Defaults to "Search". */
  searchPlaceholder?: string;
  /** Milliseconds between the last keystroke and the search query. Defaults to 300. */
  searchDebounceMs?: number;
}

/** What `BifrostTable`'s `renderToolbar` receives. */
export interface TableToolbarActions<T = Record<string, unknown>> {
  /** Download the loaded page as CSV. */
  export: () => void;
  /**
   * Download every row the current query matches as CSV, read page by
   * page up to `export.maxRows` (default 100000). Resolves to what was
   * written; `truncated` means more rows matched than were exported.
   */
  exportAll: () => Promise<ExportResult>;
  /** The query the table sends for its rows, minus paging. */
  query: TableServerQuery;
  expandAll: () => void;
  collapseAll: () => void;
  /**
   * The rows checked in a `selectable` table, across pages. Cleared when the
   * filters or the search change.
   */
  selectedRows: T[];
  clearSelection: () => void;
  search: {
    /** The search input's current text. */
    value: string;
    /** Sets the search text; the query follows after the debounce. */
    setSearch: (value: string) => void;
    /** `searchVia` read more child matches than it could use; narrow the search. */
    truncated: boolean;
    /** The `searchVia` child read failed; only `searchFields` were searched. */
    error: Error | null;
  };
}

export function BifrostTable<T = Record<string, unknown>>(
  props: BifrostTableProps<T>,
) {
  const {
    table: tableName,
    columns,
    fields,
    theme: themeName = 'modern',
    customTheme,
    themeOverrides,
    striped = false,
    hoverable = true,
    editable = 'auto',
    autoSave = true,
    onRowUpdate,
    onSaveError,
    exportable = false,
    expandable: expandableProp = false,
    childQuery,
    renderExpandedRow,
    onRowClick,
    rowActions,
    groupBy,
    selectable = false,
    rowActionsMenu,
    defaultExpanded = false,
    searchFields,
    searchVia,
    searchPlaceholder = 'Search',
    searchDebounceMs,
    rowKey,
    pagination: paginationConfig,
    defaultSort,
    defaultFilter,
    filter,
    multiSort,
    urlSync,
    emptyMessage = 'No data available',
    loadingMessage = 'Loading...',
    renderHeader,
    renderFooter,
    renderRow,
    renderCell,
    renderEmpty,
    renderLoading,
    renderError,
    renderToolbar,
    ...bifrostOptions
  } = props;

  const expandable = expandableProp || defaultExpanded;

  // An editable table with no write handler renders a working-looking input
  // whose contents go nowhere — the user believes the edit saved. Refuse the
  // configuration rather than ship a UI that quietly loses input.
  if (editable === true && !onRowUpdate) {
    throw new Error(
      'BifrostTable: `editable` requires `onRowUpdate` — without it, inline edits are silently discarded.',
    );
  }

  // Memoised so the context value below keeps its identity across renders;
  // a fresh theme object re-rendered every useTableTheme() consumer. An
  // inline `themeOverrides={{…}}` still defeats this: hoist it.
  const resolvedTheme = customTheme ?? getTheme(themeName);
  const theme = useMemo(
    () => mergeThemeOverrides(resolvedTheme, themeOverrides),
    [resolvedTheme, themeOverrides],
  );
  const themeContextValue = useMemo(() => ({ theme }), [theme]);

  const table = useBifrostTable<T>({
    table: tableName,
    columns,
    fields,
    pagination: paginationConfig,
    defaultSort,
    defaultFilter,
    filter,
    multiSort,
    rowKey,
    urlSync,
    expandable,
    childQuery,
    editable,
    autoSave,
    onRowUpdate,
    onSaveError,
    searchFields,
    searchVia,
    searchDebounceMs,
    ...bifrostOptions,
  });

  // Seeded from the term the table restored (from the URL, with urlSync).
  const [searchText, setSearchText] = useState(
    () => table.search.debouncedSearch,
  );
  const { setSearch: setDebouncedSearch } = table.search;
  const setSearch = useCallback(
    (value: string) => {
      setSearchText(value);
      setDebouncedSearch(value);
    },
    [setDebouncedSearch],
  );
  const searchable = Boolean(searchFields?.length || searchVia);

  // Open each row's children the first time the row is seen; a row the user
  // collapsed afterwards is not reopened when the data refetches.
  const seenForExpansionRef = useRef<Set<string>>(new Set());
  const { expansion, rowId } = table;
  useEffect(() => {
    if (!defaultExpanded) return;
    const fresh: Array<[string, Record<string, unknown>]> = [];
    for (const row of table.data) {
      const record = row as Record<string, unknown>;
      const id = rowId(row);
      if (!seenForExpansionRef.current.has(id)) {
        seenForExpansionRef.current.add(id);
        fresh.push([id, record]);
      }
    }
    if (fresh.length === 0) return;
    expansion.expandAll([
      ...expansion.expandedRows,
      ...fresh.map(([id]) => id),
    ]);
    if (childQuery) {
      // One child read for the whole page, split by key on arrival.
      expansion.fetchChildDataForRows(
        fresh.map(([rowId, row]) => ({ rowId, row })),
      );
    }
  }, [defaultExpanded, table.data, rowId, childQuery, expansion]);

  const { selectedRows, toggleRow, selectAll, clearSelection } =
    table.selection;
  const isSelected = useCallback(
    (row: T) => selectedRows.some((selected) => rowId(selected) === rowId(row)),
    [selectedRows, rowId],
  );
  const pageSelectedCount = selectable
    ? table.data.filter(isSelected).length
    : 0;
  const allPageSelected =
    table.data.length > 0 && pageSelectedCount === table.data.length;
  const toggleSelectAll = useCallback(() => {
    if (allPageSelected) {
      // Deselect this page only; rows checked on other pages stay checked.
      selectAll(
        selectedRows.filter(
          (selected) =>
            !table.data.some((row) => rowId(row) === rowId(selected)),
        ),
      );
    } else {
      selectAll([
        ...selectedRows,
        ...table.data.filter((row) => !isSelected(row)),
      ]);
    }
  }, [allPageSelected, selectAll, selectedRows, table.data, isSelected, rowId]);
  const rowSelection = useMemo(
    () => (selectable ? { isSelected, toggle: toggleRow } : undefined),
    [selectable, isSelected, toggleRow],
  );
  const rowActionsMenuLabel = rowActionsMenu
    ? (typeof rowActionsMenu === 'object' && rowActionsMenu.label) || 'Actions'
    : undefined;

  const withExpand = expandable
    ? [{ field: '__expand', header: '', width: 40 } as ColumnConfig, ...columns]
    : columns;
  const baseColumns = selectable
    ? [{ field: SELECT_FIELD, header: '' } as ColumnConfig, ...withExpand]
    : withExpand;

  const visibleColumns =
    rowActions && rowActions.length > 0
      ? [
          ...baseColumns,
          { field: '__actions', header: 'Actions' } as ColumnConfig,
        ]
      : baseColumns;

  const handleExport = useCallback(() => {
    downloadRowsAsCsv(table.data, columns, tableName);
  }, [table.data, columns, tableName]);

  const { fetchAll } = table.export;
  const handleExportAll = useCallback(
    (): Promise<ExportResult> =>
      fetchAll().then(({ rows, truncated }) => {
        downloadRowsAsCsv(rows, columns, tableName);
        return { rows: rows.length, truncated };
      }),
    [fetchAll, columns, tableName],
  );

  const handleExpandAll = useCallback(() => {
    const allKeys = table.data.map((row) => rowId(row));
    table.expansion.expandAll(allKeys);
    if (childQuery) {
      table.expansion.fetchChildDataForRows(
        table.data.map((row) => {
          const record = row as Record<string, unknown>;
          return { rowId: rowId(row), row: record };
        }),
      );
    }
  }, [table.data, table.expansion, rowId, childQuery]);

  const handleCollapseAll = useCallback(() => {
    table.expansion.collapseAll();
  }, [table.expansion]);

  if (table.error) {
    if (renderError) return <>{renderError(table.error)}</>;
    return (
      <div style={theme.errorContainer} role="alert">
        Error: {table.error.message}
      </div>
    );
  }

  const showPagination = table.data.length > 0 || table.pagination.page > 0;
  const showToolbar =
    searchable ||
    (selectable && selectedRows.length > 0) ||
    (exportable && table.data.length > 0) ||
    (expandable && table.data.length > 0);
  const searchNotice = table.search.viaError
    ? `Related search unavailable: ${table.search.viaError.message}`
    : table.search.truncated
      ? 'Too many related matches: some rows may be missing. Narrow the search.'
      : null;

  return (
    <TableThemeContext.Provider value={themeContextValue}>
      <div style={theme.container} data-testid="bifrost-table">
        {table.policy.error && (
          // The data arrived but the policy document did not: the table is
          // read-only, and the user should know it is not by design.
          <div
            style={theme.errorContainer}
            role="alert"
            data-testid="policy-error"
          >
            Editing unavailable: {table.policy.error.message}
          </div>
        )}
        {renderToolbar ? (
          renderToolbar({
            export: handleExport,
            exportAll: handleExportAll,
            query: table.serverQuery,
            expandAll: handleExpandAll,
            collapseAll: handleCollapseAll,
            selectedRows,
            clearSelection,
            search: {
              value: searchText,
              setSearch,
              truncated: table.search.truncated,
              error: table.search.viaError,
            },
          })
        ) : showToolbar ? (
          <div
            style={{
              padding: '8px 16px',
              display: 'flex',
              justifyContent: 'flex-end',
              gap: '8px',
            }}
          >
            {searchable && (
              <input
                type="search"
                role="searchbox"
                aria-label={searchPlaceholder}
                placeholder={searchPlaceholder}
                style={theme.searchInput}
                value={searchText}
                onChange={(e) => setSearch(e.target.value)}
                data-testid="table-search"
              />
            )}
            {searchNotice && (
              <span
                role="status"
                style={theme.searchNotice}
                data-testid="search-notice"
              >
                {searchNotice}
              </span>
            )}
            {selectable && selectedRows.length > 0 && (
              <span style={theme.searchNotice} data-testid="selection-count">
                {selectedRows.length} selected
              </span>
            )}
            {expandable && table.data.length > 0 && (
              <>
                <button
                  type="button"
                  style={theme.actionButton}
                  onClick={handleExpandAll}
                  data-testid="expand-all-button"
                >
                  Expand All
                </button>
                <button
                  type="button"
                  style={theme.actionButton}
                  onClick={handleCollapseAll}
                  data-testid="collapse-all-button"
                >
                  Collapse All
                </button>
              </>
            )}
            {exportable && table.data.length > 0 && (
              <button
                type="button"
                style={theme.actionButton}
                onClick={handleExport}
                data-testid="export-button"
              >
                Export CSV
              </button>
            )}
          </div>
        ) : null}
        <table style={theme.table} role="table">
          {renderHeader ? (
            <TableHeader
              columns={visibleColumns}
              sortState={table.sorting.current}
            >
              <>{renderHeader(visibleColumns, table.sorting.current)}</>
            </TableHeader>
          ) : (
            <TableHeader
              columns={visibleColumns}
              sortState={table.sorting.current}
              onSort={table.sorting.toggleSort}
              canSort={table.sorting.canSort}
              selectAll={
                selectable
                  ? {
                      checked: allPageSelected,
                      indeterminate: pageSelectedCount > 0 && !allPageSelected,
                      onToggle: toggleSelectAll,
                    }
                  : undefined
              }
            />
          )}
          <tbody>
            {table.data.length === 0 && !table.loading ? (
              <tr role="row">
                <td
                  colSpan={visibleColumns.length}
                  style={theme.emptyContainer}
                  role="cell"
                >
                  {renderEmpty ? renderEmpty() : emptyMessage}
                </td>
              </tr>
            ) : (
              <TableRows<T>
                data={table.data}
                visibleColumns={visibleColumns}
                rowId={rowId}
                striped={striped}
                hoverable={hoverable}
                rowCan={table.rowCan}
                isColumnMasked={table.isColumnMasked}
                expandable={expandable}
                childQuery={childQuery}
                expansion={table.expansion}
                onRowClick={onRowClick}
                rowActions={rowActions}
                renderRow={renderRow}
                renderCell={renderCell}
                renderExpandedRow={renderExpandedRow}
                editing={table.editing}
                groupBy={groupBy}
                selection={rowSelection}
                rowActionsMenuLabel={rowActionsMenuLabel}
              />
            )}
          </tbody>
        </table>
        {showPagination && (
          <Pagination
            page={table.pagination.page}
            pageSize={table.pagination.pageSize}
            dataLength={table.data.length}
            onPrevious={table.pagination.previousPage}
            onNext={table.pagination.nextPage}
          />
        )}
        {renderFooter && (
          <div data-testid="table-footer">
            {renderFooter(table.data, {
              page: table.pagination.page,
              pageSize: table.pagination.pageSize,
            })}
          </div>
        )}
        {table.loading && (
          <div style={theme.loadingOverlay} data-testid="loading-overlay">
            {renderLoading ? renderLoading() : loadingMessage}
          </div>
        )}
      </div>
    </TableThemeContext.Provider>
  );
}

function mergeThemeOverrides(
  theme: TableTheme,
  overrides: Partial<TableTheme> | undefined,
): TableTheme {
  if (!overrides) return theme;
  const result = { ...theme };
  for (const key of Object.keys(overrides) as (keyof TableTheme)[]) {
    const override = overrides[key];
    if (override) {
      result[key] = { ...theme[key], ...override };
    }
  }
  return result;
}
