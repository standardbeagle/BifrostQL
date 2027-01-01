import {
  useState,
  useCallback,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useId,
  createContext,
  useContext,
} from 'react';
import type { CSSProperties, KeyboardEvent, ReactNode } from 'react';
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
  FieldFilter,
  FieldNameOf,
  SortOption,
  SortOptionFor,
  TableFilter,
} from '../types';
import { dayBoundary } from '../utils/filter-operators';
import { rowsToCsv, triggerDownload } from '../utils/table-export';
import { formatCellForDisplay } from '../utils/number-display';
import { getTheme } from './table-theme';
import type { AnyThemeName, TableTheme } from './table-theme';
import { InlineCellEditor } from './inline-cell-editor';
import { rowCapability } from '../utils/row-capability';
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

/**
 * The sort glyph. Decorative: the header's `aria-sort` carries the state to
 * assistive technology, and an `aria-label` on a bare span is not exposed.
 * The arrow's shape, not its colour, tells sighted users the direction.
 */
function SortArrow({ direction }: { direction: 'asc' | 'desc' | null }) {
  const glyph =
    direction === 'asc' ? '\u2191' : direction === 'desc' ? '\u2193' : '\u2195';
  return (
    <span aria-hidden="true" data-sort-direction={direction ?? 'none'}>
      {glyph}
    </span>
  );
}

// ---------------------------------------------------------------------------
// Accessibility: labels, hidden text, target size
// ---------------------------------------------------------------------------

/**
 * The English text the table gives assistive technology and its controls.
 * Pass `labels` to `BifrostTable` (or a sub-component) to translate or
 * reword any of it; what you leave out keeps its default.
 */
export interface TableLabels {
  /** Hidden heading of the row-selection column. */
  selectColumn: string;
  /** Name of the header checkbox that selects every row on the page. */
  selectAll: string;
  /** Name of one row's checkbox, given the row's name (see `rowLabel`). */
  selectRow: (rowName: string) => string;
  /** Hidden heading of the expand-toggle column. */
  expandColumn: string;
  /** Name of a collapsed row's expand toggle. */
  expandRow: (rowName: string) => string;
  /** Name of an expanded row's toggle. */
  collapseRow: (rowName: string) => string;
  /** Heading of the row-actions column. */
  actionsColumn: string;
  /** Name of a row's `rowActionsMenu` button: its visible label, then the row. */
  rowActionsMenu: (menuLabel: string, rowName: string) => string;
  /** Name of the pagination landmark; the table's label is put before it. */
  pagination: string;
  /** Name of the previous-page button (its visible text is "Previous"). */
  previousPage: string;
  /** Name of the next-page button (its visible text is "Next"). */
  nextPage: string;
  /** The current-page text, 1-based. */
  page: (page: number) => string;
  /**
   * What the table's status region says when a read settles: rows shown,
   * the matching total when the server reports it, and the 1-based page.
   */
  rowsSummary: (
    shown: number,
    page: number,
    total: number | undefined,
  ) => string;
  /** What the status region says while a read is in flight. */
  loading: string;
  /** Description of a cell that takes an inline edit. */
  editHint: string;
}

export const DEFAULT_TABLE_LABELS: TableLabels = {
  selectColumn: 'Select',
  selectAll: 'Select all rows on this page',
  selectRow: (rowName) => `Select ${rowName}`,
  expandColumn: 'Expand',
  expandRow: (rowName) => `Expand ${rowName}`,
  collapseRow: (rowName) => `Collapse ${rowName}`,
  actionsColumn: 'Actions',
  rowActionsMenu: (menuLabel, rowName) => `${menuLabel} for ${rowName}`,
  pagination: 'Pagination',
  previousPage: 'Previous page',
  nextPage: 'Next page',
  page: (page) => `Page ${page}`,
  rowsSummary: (shown, page, total) => {
    if (shown === 0) return 'No rows to show';
    const rows = `${shown} ${shown === 1 ? 'row' : 'rows'}`;
    const of = total !== undefined && total > shown ? ` of ${total}` : '';
    return `Showing ${rows}${of}, page ${page}`;
  },
  loading: 'Loading rows',
  editHint: 'Press Enter to edit',
};

function resolveLabels(labels: Partial<TableLabels> | undefined): TableLabels {
  return labels ? { ...DEFAULT_TABLE_LABELS, ...labels } : DEFAULT_TABLE_LABELS;
}

/** Visually hidden, still read by assistive technology. */
const VISUALLY_HIDDEN: CSSProperties = {
  position: 'absolute',
  width: 1,
  height: 1,
  padding: 0,
  margin: -1,
  border: 0,
  overflow: 'hidden',
  clip: 'rect(0 0 0 0)',
  whiteSpace: 'nowrap',
};

/**
 * The smallest pointer target WCAG 2.2 AA allows (2.5.8). Spread before a
 * theme's style so a theme that sizes a control larger still wins.
 */
const MIN_TARGET: CSSProperties = { minWidth: '24px', minHeight: '24px' };

/** A 24x24 clickable box around a native checkbox, which is smaller. */
const CHECKBOX_TARGET: CSSProperties = {
  display: 'inline-flex',
  alignItems: 'center',
  justifyContent: 'center',
  minWidth: '24px',
  minHeight: '24px',
  cursor: 'pointer',
};

/** A layout effect in the browser; a plain effect (no SSR warning) on the server. */
const useIsoLayoutEffect =
  typeof window !== 'undefined' ? useLayoutEffect : useEffect;

/** The `selectable` checkbox column's synthetic field. */
const SELECT_FIELD = '__select';
/** The expand-toggle column's synthetic field. */
const EXPAND_FIELD = '__expand';
/** The row-actions column's synthetic field. */
const ACTIONS_FIELD = '__actions';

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
  // At least 24x24 (WCAG 2.5.8) while still looking like header text.
  display: 'inline-flex',
  alignItems: 'center',
  minHeight: '24px',
  minWidth: '24px',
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
  /** Text for the synthetic columns' headings; see {@link TableLabels}. */
  labels?: Partial<TableLabels>;
}

export function TableHeader({
  columns,
  sortState = [],
  onSort,
  style,
  children,
  selectAll,
  canSort,
  labels: labelsProp,
}: TableHeaderProps) {
  const theme = useTableTheme();
  const labels = resolveLabels(labelsProp);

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
                {/* A heading with no text is announced as nothing at all
                    (axe empty-table-header): name the column, hidden. */}
                <span style={VISUALLY_HIDDEN}>{labels.selectColumn}</span>
                {selectAll && (
                  <label style={CHECKBOX_TARGET}>
                    <input
                      type="checkbox"
                      aria-label={labels.selectAll}
                      data-testid="select-all"
                      checked={selectAll.checked}
                      ref={(el) => {
                        // `indeterminate` is the native mixed state, exposed
                        // as aria-checked="mixed".
                        if (el) el.indeterminate = selectAll.indeterminate;
                      }}
                      onChange={selectAll.onToggle}
                    />
                  </label>
                )}
              </th>
            );
          }
          const sortDir = getSortDirection(sortState, col.field);
          // Sorting runs on the server: a dotted field is offered only when
          // the server's sort enum has its `<link>__<column>` member.
          const isSortable =
            col.field !== ACTIONS_FIELD &&
            col.field !== EXPAND_FIELD &&
            (canSort
              ? canSort(col.field)
              : Boolean(col.sortable) && !isNestedField(col.field));
          const heading =
            col.field === EXPAND_FIELD && !col.header ? (
              <span style={VISUALLY_HIDDEN}>{labels.expandColumn}</span>
            ) : col.field === ACTIONS_FIELD ? (
              col.header || labels.actionsColumn
            ) : col.header ? (
              col.header
            ) : (
              // A column given no heading still needs a name: its
              // `headerLabel`, else its field.
              <span style={VISUALLY_HIDDEN}>
                {col.headerLabel || col.field}
              </span>
            );
          const label = (
            <>
              {heading}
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
              // Only a column the user can sort says how it is sorted; a
              // header that cannot be sorted carries no aria-sort at all.
              aria-sort={
                !isSortable
                  ? undefined
                  : sortDir === 'asc'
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
                  data-testid={`sort-${col.field}`}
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
  /** Every row the query matches, when known: Next ends on the last page. */
  total?: number;
  onPrevious: () => void;
  onNext: () => void;
  style?: CSSProperties;
  /**
   * The landmark's accessible name. Make it unique on a page with more than
   * one table; `BifrostTable` passes "<table label> pagination". Defaults to
   * `labels.pagination` ("Pagination").
   */
  label?: string;
  /** Button names and page text; see {@link TableLabels}. */
  labels?: Partial<TableLabels>;
}

export function Pagination({
  page,
  pageSize,
  dataLength,
  total,
  onPrevious,
  onNext,
  style,
  label,
  labels: labelsProp,
}: PaginationProps) {
  const theme = useTableTheme();
  const labels = resolveLabels(labelsProp);
  const prevRef = useRef<HTMLButtonElement>(null);
  const nextRef = useRef<HTMLButtonElement>(null);
  const atStart = page === 0;
  const atEnd =
    dataLength < pageSize ||
    (total !== undefined && (page + 1) * pageSize >= total);

  // A button that disables itself under the keyboard drops focus to the
  // page body. Hand it to the other button instead (WCAG 2.4.3).
  const lastPressed = useRef<'prev' | 'next' | null>(null);
  useIsoLayoutEffect(() => {
    const pressed = lastPressed.current;
    if (!pressed) return;
    // The browser may still report the disabled button as focused until its
    // next focus fix-up, or may already have dropped focus to <body>.
    const pressedButton =
      pressed === 'next' ? nextRef.current : prevRef.current;
    const active = document.activeElement;
    if (active && active !== document.body && active !== pressedButton) return;
    if (pressed === 'next' && atEnd && !atStart) prevRef.current?.focus();
    if (pressed === 'prev' && atStart && !atEnd) nextRef.current?.focus();
  }, [atStart, atEnd]);

  return (
    <nav
      aria-label={label ?? labels.pagination}
      style={{ ...theme.pagination, ...style }}
      data-testid="pagination"
    >
      <button
        ref={prevRef}
        type="button"
        aria-label={labels.previousPage}
        style={{
          ...MIN_TARGET,
          ...(atStart
            ? theme.paginationButtonDisabled
            : theme.paginationButton),
        }}
        disabled={atStart}
        onClick={() => {
          lastPressed.current = 'prev';
          onPrevious();
        }}
        data-testid="pagination-prev"
      >
        Previous
      </button>
      <span
        style={theme.paginationInfo}
        aria-current="page"
        data-testid="pagination-info"
      >
        {labels.page(page + 1)}
      </span>
      <button
        ref={nextRef}
        type="button"
        aria-label={labels.nextPage}
        style={{
          ...MIN_TARGET,
          ...(atEnd ? theme.paginationButtonDisabled : theme.paginationButton),
        }}
        disabled={atEnd}
        onClick={() => {
          lastPressed.current = 'next';
          onNext();
        }}
        data-testid="pagination-next"
      >
        Next
      </button>
    </nav>
  );
}

/**
 * Open/close state for a toolbar disclosure (Columns, Export): Escape closes
 * it and puts focus back on its button, as does a click outside.
 */
function useDisclosure() {
  const [open, setOpen] = useState(false);
  const rootRef = useRef<HTMLDivElement>(null);
  const buttonRef = useRef<HTMLButtonElement>(null);
  const panelId = useId();

  useEffect(() => {
    if (!open) return;
    const onPointerDown = (e: MouseEvent) => {
      if (rootRef.current && !rootRef.current.contains(e.target as Node)) {
        setOpen(false);
      }
    };
    const onKeyDown = (e: globalThis.KeyboardEvent) => {
      if (e.key !== 'Escape') return;
      const hadFocus = rootRef.current?.contains(document.activeElement);
      setOpen(false);
      if (hadFocus) buttonRef.current?.focus();
    };
    document.addEventListener('mousedown', onPointerDown);
    document.addEventListener('keydown', onKeyDown);
    return () => {
      document.removeEventListener('mousedown', onPointerDown);
      document.removeEventListener('keydown', onKeyDown);
    };
  }, [open]);

  const close = useCallback(() => {
    setOpen(false);
    buttonRef.current?.focus();
  }, []);

  return {
    open,
    rootRef,
    panelId,
    close,
    buttonProps: {
      ref: buttonRef,
      'aria-expanded': open,
      'aria-controls': open ? panelId : undefined,
      onClick: () => setOpen((v) => !v),
    },
  };
}

export interface ColumnSelectorProps {
  columns: ColumnConfig[];
  visibleFields: Set<string>;
  onToggle: (field: string) => void;
  style?: CSSProperties;
  /** The button's text and the panel's group name. Defaults to "Columns". */
  label?: string;
}

export function ColumnSelector({
  columns,
  visibleFields,
  onToggle,
  style,
  label = 'Columns',
}: ColumnSelectorProps) {
  const theme = useTableTheme();
  const { open, rootRef, panelId, buttonProps } = useDisclosure();

  return (
    <div
      ref={rootRef}
      style={{ position: 'relative', ...style }}
      data-testid="column-selector"
    >
      <button
        type="button"
        style={{ ...MIN_TARGET, ...theme.toolbarButton }}
        {...buttonProps}
        data-testid="column-selector-toggle"
      >
        {label}
      </button>
      {open && (
        <div
          id={panelId}
          role="group"
          aria-label={label}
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
                minHeight: '24px',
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
              {col.header || col.headerLabel || col.field}
            </label>
          ))}
        </div>
      )}
    </div>
  );
}

/** The filter builder's text; see {@link FilterBuilderProps.labels}. */
export interface FilterBuilderLabels {
  /** Name of the group holding the controls. */
  group: string;
  /** Label of the column picker. */
  field: string;
  /** Label of the value input. */
  value: string;
  /** The apply button's text. */
  apply: string;
}

const DEFAULT_FILTER_LABELS: FilterBuilderLabels = {
  group: 'Filter',
  field: 'Filter column',
  value: 'Filter value',
  apply: 'Apply',
};

export interface FilterBuilderProps {
  columns: ColumnConfig[];
  onApply: (filter: TableFilter) => void;
  style?: CSSProperties;
  /** Labels of the group and its controls, in English by default. */
  labels?: Partial<FilterBuilderLabels>;
}

/** What was typed for a column, as the operator its `filterType` has. */
function typedFilter(column: ColumnConfig, text: string): FieldFilter {
  switch (column.filterType) {
    case 'number': {
      const value = Number(text);
      // Past 2^53 a number no longer holds every digit that was typed.
      const exact = !Number.isInteger(value) || Number.isSafeInteger(value);
      return { _eq: exact ? value : text };
    }
    case 'date':
      return {
        _between: [
          dayBoundary(text, 'start', 'DateTime'),
          dayBoundary(text, 'end', 'DateTime'),
        ],
      };
    case 'select':
      return {
        _eq:
          column.filterOptions?.find((option) => String(option.value) === text)
            ?.value ?? text,
      };
    default:
      return { _contains: text };
  }
}

/**
 * One column and one value, as the filter `BifrostTable` takes. A column's
 * `filterType` decides the control and the operator: `text` (the default)
 * matches a part of the value, `number` and `select` the value, `date` the
 * day. Set it on every column that is not text: the server refuses a
 * part-of-the-value filter on one.
 */
export function FilterBuilder({
  columns,
  onApply,
  style,
  labels: labelsProp,
}: FilterBuilderProps) {
  const theme = useTableTheme();
  const labels = { ...DEFAULT_FILTER_LABELS, ...labelsProp };
  const id = useId();
  const filterableColumns = columns.filter((c) => c.filterable);
  const [field, setField] = useState(filterableColumns[0]?.field ?? '');
  const [value, setValue] = useState('');

  const column = filterableColumns.find((c) => c.field === field);

  const handleApply = () => {
    if (!column || !value) return;
    onApply({ [field]: typedFilter(column, value) });
    setValue('');
  };

  if (filterableColumns.length === 0) return null;

  // The input's own theme (`searchInput`), whose border meets 3:1, minus the
  // toolbar-search sizing.
  const controlStyle: CSSProperties = {
    ...MIN_TARGET,
    ...theme.searchInput,
    flex: undefined,
    maxWidth: undefined,
    fontSize: '12px',
  };

  return (
    <div
      role="group"
      aria-label={labels.group}
      style={{
        display: 'flex',
        flexWrap: 'wrap',
        gap: '4px',
        alignItems: 'center',
        ...style,
      }}
      data-testid="filter-builder"
    >
      <label htmlFor={`${id}-field`} style={VISUALLY_HIDDEN}>
        {labels.field}
      </label>
      <select
        id={`${id}-field`}
        value={field}
        onChange={(e) => {
          setField(e.target.value);
          setValue('');
        }}
        style={controlStyle}
        data-testid="filter-field-select"
      >
        {filterableColumns.map((col) => (
          <option key={col.field} value={col.field}>
            {col.header}
          </option>
        ))}
      </select>
      <label htmlFor={`${id}-value`} style={VISUALLY_HIDDEN}>
        {labels.value}
      </label>
      {column?.filterType === 'select' ? (
        <select
          id={`${id}-value`}
          value={value}
          onChange={(e) => setValue(e.target.value)}
          style={controlStyle}
          data-testid="filter-value-input"
        >
          <option value=""></option>
          {column.filterOptions?.map((option) => (
            <option key={option.value} value={option.value}>
              {option.label}
            </option>
          ))}
        </select>
      ) : (
        <input
          id={`${id}-value`}
          type={column?.filterType ?? 'text'}
          step={column?.filterType === 'number' ? 'any' : undefined}
          value={value}
          onChange={(e) => setValue(e.target.value)}
          placeholder="Filter value..."
          onKeyDown={(e) => {
            if (e.key === 'Enter') handleApply();
          }}
          style={controlStyle}
          data-testid="filter-value-input"
        />
      )}
      <button
        type="button"
        style={{ ...MIN_TARGET, ...theme.toolbarButton }}
        onClick={handleApply}
        data-testid="filter-apply-button"
      >
        {labels.apply}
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
  const { open, rootRef, panelId, close, buttonProps } = useDisclosure();

  const handleExportCsv = () => {
    downloadRowsAsCsv(data, columns, queryName);
    close();
  };

  const handleExportJson = () => {
    const json = JSON.stringify(data, null, 2);
    triggerDownload(json, `${queryName}-export.json`, 'application/json');
    close();
  };

  return (
    <div
      ref={rootRef}
      style={{ position: 'relative', ...style }}
      data-testid="export-menu"
    >
      <button
        type="button"
        style={{ ...MIN_TARGET, ...theme.toolbarButton }}
        {...buttonProps}
        data-testid="export-menu-toggle"
      >
        Export
      </button>
      {open && (
        <div
          id={panelId}
          role="group"
          aria-label="Export"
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
                ...MIN_TARGET,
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
                ...MIN_TARGET,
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
  /** The button's accessible name: its label and the row it acts on. */
  accessibleName: string;
  rowId: string;
}

/** The enabled-or-not menu items of a menu, in order. */
function menuItems(menu: HTMLElement | null): HTMLElement[] {
  return menu
    ? Array.from(menu.querySelectorAll<HTMLElement>('[role="menuitem"]'))
    : [];
}

/**
 * The row's actions in one dropdown, as a WAI-ARIA menu button. Opening
 * moves focus to the first item (the last with ArrowUp); arrows, Home and End
 * move between items; Escape, a choice or a click outside closes it, and
 * focus goes back to the button unless the user moved it elsewhere. The panel
 * is positioned against the viewport so the table's scroll region cannot clip
 * it.
 */
function RowActionsMenu<T>({
  row,
  actions,
  label,
  accessibleName,
  rowId,
}: RowActionsMenuProps<T>) {
  const theme = useTableTheme();
  const [open, setOpen] = useState<false | 'first' | 'last'>(false);
  const ref = useRef<HTMLDivElement>(null);
  const triggerRef = useRef<HTMLButtonElement>(null);
  const menuRef = useRef<HTMLDivElement>(null);
  const id = useId();
  const menuId = `${id}-menu`;
  const triggerId = `${id}-trigger`;

  const close = useCallback((returnFocus: boolean) => {
    setOpen(false);
    if (returnFocus) triggerRef.current?.focus();
  }, []);

  // Pin the panel to the viewport under (or, near the bottom, over) its
  // button. Written to the node, not state: it follows scroll and resize.
  const place = useCallback(() => {
    const trigger = triggerRef.current;
    const menu = menuRef.current;
    if (!trigger || !menu) return;
    const rect = trigger.getBoundingClientRect();
    const menuHeight = menu.offsetHeight;
    const below =
      rect.bottom + menuHeight <= window.innerHeight || rect.top < menuHeight;
    Object.assign(menu.style, {
      position: 'fixed',
      left: 'auto',
      right: `${Math.max(0, window.innerWidth - rect.right)}px`,
      top: below ? `${rect.bottom}px` : 'auto',
      bottom: below ? 'auto' : `${window.innerHeight - rect.top}px`,
    });
  }, []);

  // Place the panel, then move focus into it. preventScroll keeps the focus
  // move from scrolling the table's region under the panel.
  useIsoLayoutEffect(() => {
    if (!open) return;
    place();
    const items = menuItems(menuRef.current);
    const target = open === 'last' ? items[items.length - 1] : items[0];
    target?.focus({ preventScroll: true });
  }, [open, place]);

  useEffect(() => {
    if (!open) return;
    const onPointerDown = (e: MouseEvent) => {
      if (ref.current && !ref.current.contains(e.target as Node)) {
        close(false);
      }
    };
    const onKeyDown = (e: globalThis.KeyboardEvent) => {
      if (e.key !== 'Escape') return;
      const hadFocus =
        ref.current?.contains(document.activeElement) ||
        document.activeElement === document.body;
      close(Boolean(hadFocus));
    };
    document.addEventListener('mousedown', onPointerDown);
    document.addEventListener('keydown', onKeyDown);
    window.addEventListener('resize', place);
    window.addEventListener('scroll', place, true);
    return () => {
      document.removeEventListener('mousedown', onPointerDown);
      document.removeEventListener('keydown', onKeyDown);
      window.removeEventListener('resize', place);
      window.removeEventListener('scroll', place, true);
    };
  }, [open, close, place]);

  if (actions.length === 0) return null;

  const onTriggerKeyDown = (e: KeyboardEvent<HTMLButtonElement>) => {
    if (e.key === 'ArrowDown') {
      e.preventDefault();
      setOpen('first');
    } else if (e.key === 'ArrowUp') {
      e.preventDefault();
      setOpen('last');
    }
  };

  const onMenuKeyDown = (e: KeyboardEvent<HTMLDivElement>) => {
    const items = menuItems(menuRef.current);
    const index = items.indexOf(document.activeElement as HTMLElement);
    let next: HTMLElement | undefined;
    if (e.key === 'ArrowDown') next = items[(index + 1) % items.length];
    else if (e.key === 'ArrowUp')
      next = items[(index - 1 + items.length) % items.length];
    else if (e.key === 'Home') next = items[0];
    else if (e.key === 'End') next = items[items.length - 1];
    else if (e.key === 'Tab') {
      // Tab leaves the menu: close it and let focus move on.
      setOpen(false);
      return;
    }
    if (next) {
      e.preventDefault();
      next.focus({ preventScroll: true });
    }
  };

  return (
    <div ref={ref} style={{ position: 'relative', display: 'inline-block' }}>
      <button
        ref={triggerRef}
        id={triggerId}
        type="button"
        style={{ ...MIN_TARGET, ...theme.actionButton }}
        aria-label={accessibleName}
        aria-haspopup="menu"
        aria-expanded={Boolean(open)}
        aria-controls={open ? menuId : undefined}
        onClick={() => (open ? close(false) : setOpen('first'))}
        onKeyDown={onTriggerKeyDown}
        data-testid={`row-actions-menu-${rowId}`}
      >
        {label} <span aria-hidden="true">{'\u25be'}</span>
      </button>
      {open && (
        <div
          ref={menuRef}
          id={menuId}
          role="menu"
          aria-labelledby={triggerId}
          style={theme.actionMenu}
          onKeyDown={onMenuKeyDown}
          data-testid={`row-actions-list-${rowId}`}
        >
          {actions.map((action) => (
            <RowActionButton
              key={action.label}
              action={action}
              row={row}
              role="menuitem"
              style={{ ...MIN_TARGET, ...theme.actionMenuItem }}
              onDone={() => close(true)}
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

const DISABLED_ACTION: CSSProperties = { opacity: 0.5, cursor: 'not-allowed' };

interface RowActionButtonProps<T> {
  action: RowAction<T>;
  row: T;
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
  style,
  role,
  onDone,
}: RowActionButtonProps<T>) {
  const reason = disabledReason(action, row);
  const testId = `action-${action.label.toLowerCase()}`;
  // useId, not the label: a label with a space split the old id in two and
  // aria-describedby pointed at nothing.
  const reasonId = `${useId()}-reason`;
  return (
    <button
      type="button"
      role={role}
      // A menu's items are reached with the arrow keys, not Tab.
      tabIndex={role === 'menuitem' ? -1 : undefined}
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
        // Hidden from the name (it is the description, via aria-describedby).
        <span id={reasonId} style={VISUALLY_HIDDEN} aria-hidden="true">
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
  /** Whether the caller may take `action` on the row, edited here or not. */
  rowPermits: (row: T, action: RowCapability) => boolean;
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
  labels: TableLabels;
  /** A row's name in control labels ("Select Alice"). */
  rowLabel: (row: T) => string;
  /** The id of the hidden "Press Enter to edit" text editable cells cite. */
  editHintId: string;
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

/** The key an editable cell is registered under for focus return. */
function editableCellKey(rowKey: string, field: string): string {
  return `${rowKey}\u0000${field}`;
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
  rowPermits,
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
  labels,
  rowLabel,
  editHintId,
}: TableRowsProps<T>) {
  const theme = useTableTheme();
  const runs = useMemo(
    () => (groupBy ? groupRuns(data, groupBy.field) : undefined),
    [data, groupBy],
  );
  const detailsIdPrefix = useId();

  // The editable cells, so focus can go back to the cell an editor closed in.
  // Enter, Escape and a commit unmount the input under the keyboard; without
  // this, focus fell to the page body (WCAG 2.4.3).
  const editableCells = useRef(new Map<string, HTMLTableCellElement>());
  const { editingCell } = editing;
  const lastEditing = useRef(editingCell);
  useEffect(() => {
    const previous = lastEditing.current;
    lastEditing.current = editingCell;
    if (!previous || editingCell) return;
    const active = document.activeElement;
    if (active && active !== document.body) return;
    editableCells.current
      .get(editableCellKey(previous.rowKey, previous.field))
      ?.focus();
  }, [editingCell]);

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

        const handleRowKeyDown =
          expandable || onRowClick
            ? (e: React.KeyboardEvent) => {
                if (expandable && e.key === 'ArrowRight' && !isExpanded) {
                  e.preventDefault();
                  handleExpandToggle();
                } else if (expandable && e.key === 'ArrowLeft' && isExpanded) {
                  e.preventDefault();
                  handleExpandToggle();
                } else if (
                  onRowClick &&
                  e.key === 'Enter' &&
                  e.target === e.currentTarget
                ) {
                  // A clickable row answers the keyboard too (WCAG 2.1.1);
                  // Enter on a control inside the row stays that control's.
                  e.preventDefault();
                  onRowClick(row);
                }
              }
            : undefined;
        const rowName = rowLabel(row);
        const detailsId = `${detailsIdPrefix}-details-${rowIndex}`;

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
            (!action.permission || rowPermits(row, action.permission)) &&
            (!action.visible || action.visible(row)),
        );
        const defaultRowElement = (
          <HoverableRow
            key={key}
            style={rowStyle}
            hoverStyle={hoverable ? theme.bodyRowHover : undefined}
            tabIndex={expandable || onRowClick ? 0 : undefined}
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
                    <label style={CHECKBOX_TARGET}>
                      <input
                        type="checkbox"
                        aria-label={labels.selectRow(rowName)}
                        checked={selection.isSelected(row)}
                        onChange={() => selection.toggle(row)}
                        data-testid={`select-row-${key}`}
                      />
                    </label>
                  </td>
                );
              }

              if (col.field === EXPAND_FIELD) {
                return (
                  <td
                    key={EXPAND_FIELD}
                    style={theme.bodyCell}
                    role="cell"
                    onClick={(e) => {
                      e.stopPropagation();
                      handleExpandToggle();
                    }}
                  >
                    <button
                      type="button"
                      style={{ ...MIN_TARGET, ...theme.expandToggle }}
                      aria-expanded={isExpanded}
                      // Only while the details row exists to point at.
                      aria-controls={isExpanded ? detailsId : undefined}
                      aria-label={
                        isExpanded
                          ? labels.collapseRow(rowName)
                          : labels.expandRow(rowName)
                      }
                      data-testid={`expand-toggle-${key}`}
                    >
                      <span aria-hidden="true">{isExpanded ? '▼' : '▶'}</span>
                    </button>
                  </td>
                );
              }

              if (col.field === ACTIONS_FIELD && rowActionsForRow) {
                return (
                  <td
                    key={ACTIONS_FIELD}
                    style={theme.bodyCell}
                    role="cell"
                    onClick={(e) => e.stopPropagation()}
                  >
                    {rowActionsMenuLabel !== undefined ? (
                      <RowActionsMenu
                        row={row}
                        actions={rowActionsForRow}
                        label={rowActionsMenuLabel}
                        accessibleName={labels.rowActionsMenu(
                          rowActionsMenuLabel,
                          rowName,
                        )}
                        rowId={key}
                      />
                    ) : (
                      rowActionsForRow.map((action) => (
                        <RowActionButton
                          key={action.label}
                          action={action}
                          row={row}
                          style={{ ...MIN_TARGET, ...theme.actionButton }}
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
              const cellError = isCellEditable
                ? ((isEditing ? editing.getCellError(key, col.field) : null) ??
                  editing.dirtyRows.get(key)?.refusedCells?.get(col.field))
                : undefined;
              const errorId = `${detailsIdPrefix}-error-${rowIndex}-${col.field}`;
              const cellKey = editableCellKey(key, col.field);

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
                  // Double-click is mouse-only: an editable cell is also a
                  // tab stop that opens its editor on Enter or F2.
                  tabIndex={isCellEditable && !isEditing ? 0 : undefined}
                  aria-describedby={
                    isCellEditable && !isEditing
                      ? cellError
                        ? `${errorId} ${editHintId}`
                        : editHintId
                      : undefined
                  }
                  onKeyDown={
                    isCellEditable && !isEditing
                      ? (e) => {
                          if (e.target !== e.currentTarget) return;
                          if (e.key === 'Enter' || e.key === 'F2') {
                            e.preventDefault();
                            editing.startEditing(key, col.field);
                          }
                        }
                      : undefined
                  }
                  ref={
                    isCellEditable
                      ? (el) => {
                          if (el) editableCells.current.set(cellKey, el);
                          else editableCells.current.delete(cellKey);
                        }
                      : undefined
                  }
                >
                  {isEditing ? (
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
                      errorId={cellError ? errorId : undefined}
                    />
                  ) : isColumnMasked(col.field) ? (
                    MASKED_CELL
                  ) : renderCell ? (
                    renderCell(value, row, col)
                  ) : (
                    formatCellValue(value)
                  )}
                  {cellError && (
                    <div
                      id={errorId}
                      role="alert"
                      data-testid={`cell-error-${key}-${col.field}`}
                      style={{
                        color: theme.errorContainer.color,
                        fontSize: '0.85em',
                        marginTop: '2px',
                      }}
                    >
                      {cellError}
                    </div>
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
              id={detailsId}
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
   * The fields of the columns to draw, when the page owns column visibility
   * (its own columns menu, a stored choice). A column not named is not drawn
   * and what only it reads is not selected; its sort and filter state is
   * kept. Omitted, every column is drawn. See `useBifrostTable`'s
   * `visibleColumns`.
   */
  visibleColumns?: readonly string[];
  /**
   * Called with the fields to draw, in `columns` order, when
   * `renderToolbar`'s `setVisibleColumns` changes them. With
   * `visibleColumns`, pass the list back to make the change; without, the
   * table keeps it and this only reports it.
   */
  onVisibleColumnsChange?: (fields: string[]) => void;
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
  /**
   * The table's accessible name: its hidden caption, which also names the
   * scrollable region around it and the pagination landmark. Defaults to
   * "<table> data table". Give each table on a page its own.
   */
  tableLabel?: string;
  /**
   * A row's name in its controls' labels ("Select Alice", "Actions for
   * Alice"). Defaults to the first data column's text, else the row key.
   */
  rowLabel?: (row: T) => string;
  /**
   * The English text the table gives assistive technology; override any of
   * it to reword or translate. See {@link TableLabels}.
   */
  labels?: Partial<TableLabels>;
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
  /** The fields of the columns drawn, in `columns` order. */
  visibleColumns: string[];
  /**
   * Draw exactly these columns. With the `visibleColumns` prop this only
   * calls `onVisibleColumnsChange`; the page's next list takes effect.
   */
  setVisibleColumns: (fields: readonly string[]) => void;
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
    visibleColumns: visibleColumnsProp,
    onVisibleColumnsChange,
    tableLabel: tableLabelProp,
    rowLabel: rowLabelProp,
    labels: labelsProp,
    ...bifrostOptions
  } = props;
  const tableLabel = tableLabelProp ?? `${tableName} data table`;
  const labels = useMemo(() => resolveLabels(labelsProp), [labelsProp]);
  const tableId = useId();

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

  // The group field is read off every row, so the hook keeps it selected
  // even while the page hides its column (`visibleColumns`).
  // Only needed when the page owns visibility: every column is selected
  // otherwise.
  const groupField =
    visibleColumnsProp === undefined ? undefined : groupBy?.field;
  const groupSelection = useMemo(
    () =>
      groupField === undefined
        ? undefined
        : { field: groupField, aggregates: {} },
    [groupField],
  );

  const table = useBifrostTable<T>({
    table: tableName,
    groupBy: groupSelection,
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
    tableLabel,
    visibleColumns: visibleColumnsProp,
    onVisibleColumnsChange,
    ...bifrostOptions,
  });
  // A row action runs the page's own code, so its permission decides alone;
  // `rowCan(row, 'update')` also asks whether this table saves edits.
  const hasRowKey =
    rowKey !== undefined || (table.policy.primaryKeys?.length ?? 0) > 0;
  const rowPermits = (row: T, action: RowCapability): boolean =>
    action === 'update'
      ? hasRowKey && (rowCapability(row, action) ?? table.policy.can(action))
      : table.rowCan(row, action);

  // The columns drawn: those `visibleColumns` names (else every column).
  const { visibleColumns: shownFields, setVisibleColumns } =
    table.columnManagement;
  const shownColumns = useMemo(() => {
    const shown = new Set(shownFields);
    return columns.filter((col) => shown.has(col.field));
  }, [columns, shownFields]);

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

  // The first data column a row shows, for its controls' names.
  const { isColumnMasked } = table;
  const rowLabel = useCallback(
    (row: T): string => {
      if (rowLabelProp) return rowLabelProp(row);
      const record = row as Record<string, unknown>;
      for (const col of shownColumns) {
        if (isColumnMasked(col.field)) continue;
        const text = formatCellValue(readField(record, col.field)).trim();
        if (text) return text;
      }
      return `row ${rowId(row)}`;
    },
    [rowLabelProp, shownColumns, isColumnMasked, rowId],
  );

  const withExpand = expandable
    ? [
        { field: EXPAND_FIELD, header: '', width: 40 } as ColumnConfig,
        ...shownColumns,
      ]
    : shownColumns;
  const baseColumns = selectable
    ? [{ field: SELECT_FIELD, header: '' } as ColumnConfig, ...withExpand]
    : withExpand;

  const visibleColumns =
    rowActions && rowActions.length > 0
      ? [
          ...baseColumns,
          {
            field: ACTIONS_FIELD,
            header: labels.actionsColumn,
          } as ColumnConfig,
        ]
      : baseColumns;

  const handleExport = useCallback(() => {
    downloadRowsAsCsv(table.data, shownColumns, tableName);
  }, [table.data, shownColumns, tableName]);

  const { fetchAll } = table.export;
  const handleExportAll = useCallback(
    (): Promise<ExportResult> =>
      fetchAll().then(({ rows, truncated }) => {
        downloadRowsAsCsv(rows, shownColumns, tableName);
        return { rows: rows.length, truncated };
      }),
    [fetchAll, shownColumns, tableName],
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

  // What the table's own polite live region says (WCAG 4.1.3). It changes on
  // every read: "Loading..." while one is in flight (first load, or a page,
  // sort, filter or search change showing the previous rows), then the rows
  // shown, so each settled read is announced even when the count is the same.
  const busy = table.loading || table.isPlaceholderData;
  const statusMessage = busy
    ? labels.loading
    : [
        labels.rowsSummary(
          table.data.length,
          table.pagination.page + 1,
          table.totalRows,
        ),
        searchNotice,
      ]
        .filter(Boolean)
        .join('. ');
  const editHintId = `${tableId}-edit-hint`;
  const captionId = `${tableId}-caption`;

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
            visibleColumns: shownFields,
            setVisibleColumns,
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
              flexWrap: 'wrap',
              gap: '8px',
            }}
          >
            {searchable && (
              <input
                type="search"
                role="searchbox"
                aria-label={searchPlaceholder}
                placeholder={searchPlaceholder}
                style={{ ...MIN_TARGET, ...theme.searchInput }}
                value={searchText}
                onChange={(e) => setSearch(e.target.value)}
                data-testid="table-search"
              />
            )}
            {searchNotice && (
              // Announced through the table's status region, not here: a
              // live region inserted with its text is often not read.
              <span style={theme.searchNotice} data-testid="search-notice">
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
                  style={{ ...MIN_TARGET, ...theme.actionButton }}
                  onClick={handleExpandAll}
                  data-testid="expand-all-button"
                >
                  Expand All
                </button>
                <button
                  type="button"
                  style={{ ...MIN_TARGET, ...theme.actionButton }}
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
                style={{ ...MIN_TARGET, ...theme.actionButton }}
                onClick={handleExport}
                data-testid="export-button"
              >
                Export CSV
              </button>
            )}
          </div>
        ) : null}
        {/* The table scrolls inside its own region instead of widening the
            page at 320px (WCAG 1.4.10); the region is focusable and named so
            a keyboard user can scroll it (axe scrollable-region-focusable). */}
        <div
          role="region"
          aria-labelledby={captionId}
          tabIndex={0}
          style={{ overflowX: 'auto', maxWidth: '100%' }}
          data-testid="table-scroll-region"
        >
          <table style={theme.table} role="table" aria-busy={busy || undefined}>
            <caption id={captionId} style={VISUALLY_HIDDEN}>
              {tableLabel}
            </caption>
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
                labels={labels}
                selectAll={
                  selectable
                    ? {
                        checked: allPageSelected,
                        indeterminate:
                          pageSelectedCount > 0 && !allPageSelected,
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
                  rowPermits={rowPermits}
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
                  labels={labels}
                  rowLabel={rowLabel}
                  editHintId={editHintId}
                />
              )}
            </tbody>
          </table>
        </div>
        <span id={editHintId} style={VISUALLY_HIDDEN} aria-hidden="true">
          {labels.editHint}
        </span>
        <div
          role="status"
          aria-live="polite"
          aria-atomic="true"
          style={VISUALLY_HIDDEN}
          data-testid="table-status"
        >
          {statusMessage}
        </div>
        {showPagination && (
          <Pagination
            page={table.pagination.page}
            pageSize={table.pagination.pageSize}
            dataLength={table.data.length}
            total={table.totalRows}
            onPrevious={table.pagination.previousPage}
            onNext={table.pagination.nextPage}
            label={`${tableLabel}, ${labels.pagination}`}
            labels={labels}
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
