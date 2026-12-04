import { useCallback, useState } from 'react';
import type { SelectionState } from '../use-bifrost-table.types';
import { sameRowKey, type RowKeyColumns } from '../../utils/row-identity';

export interface UseTableSelectionResult<T> {
  selection: SelectionState<T>;
  toggleRow: (row: T) => void;
}

/**
 * Owns row-selection state keyed by `rowKey` (every key column).
 *
 * `resultSetKey` names the set of rows the table's query matches (its
 * filters and search). When it changes the selection is cleared: rows
 * checked under the old filter may no longer match, and a bulk action must
 * never reach rows the user can no longer see. Paging and sorting keep the
 * same result set, so the selection survives them.
 */
export function useTableSelection<T = Record<string, unknown>>(
  rowKey: RowKeyColumns,
  resultSetKey = '',
): UseTableSelectionResult<T> {
  const [selectedRows, setSelectedRows] = useState<T[]>([]);
  const [selectedFor, setSelectedFor] = useState(resultSetKey);

  // Cleared while rendering, so no render ever pairs the new rows with the
  // old selection.
  let current = selectedRows;
  if (selectedFor !== resultSetKey) {
    setSelectedFor(resultSetKey);
    if (selectedRows.length > 0) setSelectedRows([]);
    current = [];
  }

  const toggleRow = useCallback(
    (row: T) => {
      setSelectedRows((prev) => {
        const target = row as Record<string, unknown>;
        const isTarget = (r: T) =>
          sameRowKey(r as Record<string, unknown>, target, rowKey);
        if (prev.some(isTarget)) {
          return prev.filter((r) => !isTarget(r));
        }
        return [...prev, row];
      });
    },
    [rowKey],
  );

  const selectAll = useCallback((rows: T[]) => {
    setSelectedRows(rows);
  }, []);

  const clearSelection = useCallback(() => {
    setSelectedRows([]);
  }, []);

  return {
    selection: {
      selectedRows: current,
      toggleRow,
      selectAll,
      clearSelection,
    },
    toggleRow,
  };
}
