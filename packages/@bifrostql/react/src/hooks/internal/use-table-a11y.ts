import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import type { SortOption } from '../../types';
import type {
  AccessibilityState,
  AriaCellProps,
  AriaHeaderCellProps,
  AriaLiveRegionProps,
  AriaRowProps,
  AriaTableProps,
  ColumnConfig,
  FocusPosition,
} from '../use-bifrost-table.types';
import { rowIdentity, type RowKeyColumns } from '../../utils/row-identity';

export interface UseTableA11yOptions<T> {
  sort: SortOption[];
  columns: ColumnConfig[];
  activeFilterCount: number;
  data: T[];
  visibleColumns: string[];
  /**
   * Whether the cell at (row, field) takes an edit, row permission included.
   * `row` is undefined for a coordinate with no data behind it, where only
   * the column-level answer exists.
   */
  isCellEditable: (row: T | undefined, field: string) => boolean;
  rowKey: RowKeyColumns;
  /**
   * A row's identity, when the table resolves it itself (a keyless table's
   * `row-<index>`). Defaults to `rowIdentity(row, rowKey)`.
   */
  rowId?: (row: unknown) => string;
  selectedRows: T[];
  expandedRows: Set<string>;
  editingCell: { rowKey: string; field: string } | null;
  tableLabel: string | undefined;
  table: string;
  startEditing: (rowKey: string, field: string) => void;
  cancelEditing: () => void;
  toggleRow: (row: T) => void;
}

/**
 * Owns keyboard-navigation focus and screen-reader announcements, and derives
 * ARIA grid props for the table, rows, cells, and headers.
 */
export function useTableA11y<T = Record<string, unknown>>({
  sort,
  columns,
  activeFilterCount,
  data,
  visibleColumns,
  isCellEditable,
  rowKey,
  rowId,
  selectedRows,
  expandedRows,
  editingCell,
  tableLabel,
  table,
  startEditing,
  cancelEditing,
  toggleRow,
}: UseTableA11yOptions<T>): AccessibilityState {
  const idOf = useCallback(
    (row: unknown) =>
      rowId ? rowId(row) : rowIdentity(row as Record<string, unknown>, rowKey),
    [rowId, rowKey],
  );
  const [focusedCell, setFocusedCell] = useState<FocusPosition | null>(null);
  const [announcement, setAnnouncement] = useState('');
  const [prevSortKey, setPrevSortKey] = useState(() => sortKeyOf(sort));
  const [prevFilterCount, setPrevFilterCount] = useState(activeFilterCount);
  const [prevDataLen, setPrevDataLen] = useState(0);

  // Registry of the live DOM node behind each grid coordinate. Keyboard
  // navigation is only real once DOM focus follows the focused cell — moving
  // `focusedCell` alone changes tabIndex but announces nothing to a screen
  // reader and leaves the caret where it was.
  const cellNodesRef = useRef<Map<string, HTMLElement>>(new Map());

  const registerCell = useCallback(
    (rowIndex: number, colIndex: number, element: HTMLElement | null) => {
      const key = cellKey(rowIndex, colIndex);
      if (element) {
        cellNodesRef.current.set(key, element);
      } else {
        cellNodesRef.current.delete(key);
      }
    },
    [],
  );

  useEffect(() => {
    if (!focusedCell) return;
    const element = cellNodesRef.current.get(
      cellKey(focusedCell.rowIndex, focusedCell.colIndex),
    );
    if (element && element !== document.activeElement) {
      element.focus();
    }
  }, [focusedCell]);

  // Screen reader announcements for data, sort and filter changes. Each is
  // derived while rendering from the previous value kept in state (React's
  // "adjust state when a prop changes" pattern), so the live region updates
  // in the same commit instead of in a cascading render from an effect. The
  // order matters: when several change at once, the last announcement wins.
  const dataLen = data.length;
  if (dataLen !== prevDataLen) {
    setPrevDataLen(dataLen);
    setAnnouncement(
      `Table updated, ${dataLen} row${dataLen === 1 ? '' : 's'} displayed`,
    );
  }

  // Compared by content, not identity: a caller that rebuilds an equal sort
  // array every render must not re-trigger this render-phase update.
  const sortKey = sortKeyOf(sort);
  if (sortKey !== prevSortKey) {
    setPrevSortKey(sortKey);
    if (sort.length === 0 && prevSortKey !== '') {
      setAnnouncement('Sort cleared');
    } else if (sort.length > 0) {
      const primary = sort[0];
      const col = columns.find((c) => c.field === primary.field);
      const label = col?.header ?? primary.field;
      setAnnouncement(
        `Sorted by ${label} ${primary.direction === 'asc' ? 'ascending' : 'descending'}`,
      );
    }
  }

  if (activeFilterCount !== prevFilterCount) {
    setPrevFilterCount(activeFilterCount);
    if (activeFilterCount === 0 && prevFilterCount > 0) {
      setAnnouncement('Filters cleared');
    } else if (activeFilterCount > 0) {
      setAnnouncement(
        `${activeFilterCount} filter${activeFilterCount === 1 ? '' : 's'} active`,
      );
    }
  }

  const visibleColCount = visibleColumns.length;
  const dataRowCount = data.length;

  const getTableProps = useCallback(
    (label?: string): AriaTableProps => ({
      role: 'grid' as const,
      'aria-label': label ?? tableLabel ?? `${table} data table`,
      'aria-rowcount': dataRowCount + 1,
      'aria-colcount': visibleColCount,
      ...(selectedRows.length > 0 || columns.length > 0
        ? { 'aria-multiselectable': true }
        : {}),
    }),
    [
      tableLabel,
      table,
      dataRowCount,
      visibleColCount,
      selectedRows.length,
      columns.length,
    ],
  );

  // `getRowProps` is called once per rendered row, and re-fires on every arrow
  // key. Scanning `data` and `selectedRows` inside it made each render O(n²).
  // Index both once per data/selection change instead.
  const rowKeySet = useMemo(() => {
    const keys = new Set<string>();
    for (const row of data as Record<string, unknown>[]) {
      keys.add(idOf(row));
    }
    return keys;
  }, [data, idOf]);

  const selectedKeySet = useMemo(() => {
    const keys = new Set<string>();
    for (const row of selectedRows as Record<string, unknown>[]) {
      keys.add(idOf(row));
    }
    return keys;
  }, [selectedRows, idOf]);

  const getRowProps = useCallback(
    (rowIndex: number, rk?: string): AriaRowProps => {
      const isKnownRow = rk !== undefined && rowKeySet.has(rk);
      const isSelected = isKnownRow ? selectedKeySet.has(rk) : undefined;
      const isExpanded = rk ? expandedRows.has(rk) : undefined;
      return {
        role: 'row' as const,
        'aria-rowindex': rowIndex + 1,
        ...(isSelected !== undefined ? { 'aria-selected': isSelected } : {}),
        ...(isExpanded !== undefined ? { 'aria-expanded': isExpanded } : {}),
        tabIndex: focusedCell?.rowIndex === rowIndex ? 0 : -1,
      };
    },
    [rowKeySet, selectedKeySet, expandedRows, focusedCell],
  );

  const getCellProps = useCallback(
    (rowIndex: number, colIndex: number, field?: string): AriaCellProps => {
      const isReadOnly = field ? !isCellEditable(data[rowIndex], field) : true;
      // Both coordinates must match: keying the roving tabindex on the column
      // alone gave every row's cell in that column a tabIndex of 0, turning a
      // 1000-row grid into 1000 tab stops.
      const isFocused =
        focusedCell?.rowIndex === rowIndex &&
        focusedCell?.colIndex === colIndex;
      return {
        role: 'gridcell' as const,
        'aria-colindex': colIndex + 1,
        'aria-readonly': isReadOnly,
        tabIndex: isFocused ? 0 : -1,
        ref: (element: HTMLElement | null) =>
          registerCell(rowIndex, colIndex, element),
      };
    },
    [data, isCellEditable, focusedCell, registerCell],
  );

  const getHeaderCellProps = useCallback(
    (colIndex: number, field?: string): AriaHeaderCellProps => {
      // Only a sorted or sortable column says how it is sorted: a header the
      // user cannot sort (a checkbox or actions column, a column not marked
      // `sortable`) carries no aria-sort, not "none".
      let ariaSort: 'ascending' | 'descending' | 'none' | undefined;
      if (field) {
        const s = sort.find((so) => so.field === field);
        if (s) ariaSort = s.direction === 'asc' ? 'ascending' : 'descending';
        else if (columns.find((c) => c.field === field)?.sortable)
          ariaSort = 'none';
      }
      return {
        role: 'columnheader' as const,
        'aria-colindex': colIndex + 1,
        ...(ariaSort ? { 'aria-sort': ariaSort } : {}),
        tabIndex:
          focusedCell?.rowIndex === -1 && focusedCell?.colIndex === colIndex
            ? 0
            : -1,
        ref: (element: HTMLElement | null) =>
          registerCell(HEADER_ROW_INDEX, colIndex, element),
      };
    },
    [sort, columns, focusedCell, registerCell],
  );

  const getLiveRegionProps = useCallback(
    (): AriaLiveRegionProps => ({
      role: 'status' as const,
      'aria-live': 'polite' as const,
      'aria-atomic': true,
    }),
    [],
  );

  const handleKeyDown = useCallback(
    (e: { key: string; preventDefault: () => void; shiftKey?: boolean }) => {
      if (!focusedCell) return;
      const { rowIndex, colIndex } = focusedCell;
      const maxRow = dataRowCount - 1;
      const maxCol = visibleColCount - 1;

      switch (e.key) {
        case 'ArrowUp':
          e.preventDefault();
          if (rowIndex > -1) {
            setFocusedCell({ rowIndex: rowIndex - 1, colIndex });
          }
          break;
        case 'ArrowDown':
          e.preventDefault();
          if (rowIndex < maxRow) {
            setFocusedCell({ rowIndex: rowIndex + 1, colIndex });
          }
          break;
        case 'ArrowLeft':
          e.preventDefault();
          if (colIndex > 0) {
            setFocusedCell({ rowIndex, colIndex: colIndex - 1 });
          }
          break;
        case 'ArrowRight':
          e.preventDefault();
          if (colIndex < maxCol) {
            setFocusedCell({ rowIndex, colIndex: colIndex + 1 });
          }
          break;
        case 'Home':
          e.preventDefault();
          if (e.shiftKey) {
            setFocusedCell({ rowIndex: -1, colIndex: 0 });
          } else {
            setFocusedCell({ rowIndex, colIndex: 0 });
          }
          break;
        case 'End':
          e.preventDefault();
          if (e.shiftKey) {
            setFocusedCell({ rowIndex: maxRow, colIndex: maxCol });
          } else {
            setFocusedCell({ rowIndex, colIndex: maxCol });
          }
          break;
        case 'Enter': {
          e.preventDefault();
          if (rowIndex >= 0 && rowIndex <= maxRow) {
            const visField = visibleColumns[colIndex];
            const row = data[rowIndex];
            if (visField && row && isCellEditable(row, visField)) {
              startEditing(idOf(row), visField);
            }
          }
          break;
        }
        case 'Escape':
          e.preventDefault();
          if (editingCell) {
            cancelEditing();
          } else {
            // Nulling the focused cell drops every tabIndex to -1, leaving the
            // grid with no tab stop at all and stranding the user's focus.
            // Park on the first header cell instead: one reachable tab stop.
            setFocusedCell({ rowIndex: HEADER_ROW_INDEX, colIndex: 0 });
          }
          break;
        case ' ':
          e.preventDefault();
          if (rowIndex >= 0 && rowIndex <= maxRow) {
            const row = data[rowIndex];
            if (row) toggleRow(row);
          }
          break;
      }
    },
    [
      focusedCell,
      dataRowCount,
      visibleColCount,
      visibleColumns,
      isCellEditable,
      data,
      idOf,
      startEditing,
      editingCell,
      cancelEditing,
      toggleRow,
    ],
  );

  return {
    getTableProps,
    getRowProps,
    getCellProps,
    getHeaderCellProps,
    getLiveRegionProps,
    announcement,
    keyboard: {
      focusedCell,
      setFocusedCell,
      handleKeyDown,
      registerCell,
    },
  };
}

/** Row index representing the header row in the focus coordinate space. */
const HEADER_ROW_INDEX = -1;

function cellKey(rowIndex: number, colIndex: number): string {
  return `${rowIndex}:${colIndex}`;
}

/** Content key for a sort spec, so equal specs compare equal. */
function sortKeyOf(sort: SortOption[]): string {
  return sort.map((s) => `${s.field}:${s.direction}`).join(',');
}
