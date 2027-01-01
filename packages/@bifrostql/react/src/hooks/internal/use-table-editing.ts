import { useCallback, useLayoutEffect, useMemo, useRef, useState } from 'react';
import type {
  ColumnConfig,
  EditingState,
  RowEditState,
  RowUpdateFn,
  BatchSaveFn,
  SaveErrorFn,
} from '../use-bifrost-table.types';
import { BifrostGraphQLError } from '../../utils/graphql-client';
import { rowIdentity, type RowKeyColumns } from '../../utils/row-identity';
import { validateField, type TableRules } from '../../utils/validation';

export interface UseTableEditingOptions<T> {
  columns: ColumnConfig[];
  editable: boolean;
  /** Whether the policy projection lets this caller write the column. */
  writable: (field: string) => boolean;
  data: T[];
  rowKey: RowKeyColumns;
  /**
   * A row's identity, when the table resolves it itself (a keyless table's
   * `row-<index>`). Defaults to `rowIdentity(row, rowKey)`.
   */
  rowId?: (row: unknown) => string;
  autoSave: boolean;
  onRowUpdate: RowUpdateFn | undefined;
  /**
   * Why no row write may be sent (a keyless table), or `null`. Every save
   * path reports it as the row's `saveError` without calling a handler.
   */
  writeRefusal?: string | null;
  onBatchSave: BatchSaveFn | undefined;
  onSaveError?: SaveErrorFn | undefined;
  refetch: () => void;
  /** The table's `_dbSchema` rules; a changed cell that breaks one is not saved. */
  rules?: TableRules | undefined;
}

function toError(value: unknown): Error {
  return value instanceof Error ? value : new Error(String(value));
}

/** `cells` without `fields`. */
function withoutCells(
  cells: ReadonlyMap<string, string> | undefined,
  fields: string[],
): ReadonlyMap<string, string> | undefined {
  if (!cells || !fields.some((field) => cells.has(field))) return cells;
  return new Map([...cells].filter(([field]) => !fields.includes(field)));
}

/**
 * The cells a refused write was about, each with its sentence: the fields the
 * server named, when it named any that were sent, else every one sent.
 */
function refusedCells(
  error: Error,
  sent: Record<string, unknown>,
): Map<string, string> {
  const named =
    error instanceof BifrostGraphQLError
      ? error.fieldErrors.filter((entry) => entry.field in sent)
      : [];
  return new Map(
    named.length > 0
      ? named.map((entry) => [entry.field, entry.message])
      : Object.keys(sent).map((field) => [field, error.message]),
  );
}

/** A row has unsaved edits only when a value differs from its original. */
function hasChanges(state: RowEditState | undefined): boolean {
  return state !== undefined && Object.keys(state.changes).length > 0;
}

/**
 * Settle a successful write of `sent` against the row's CURRENT edit state.
 * The user can keep editing while a write is in flight, so only the fields
 * whose current value is still the one sent are cleared; a field edited since
 * (or a newer value in a sent field) stays dirty. The sent values become the
 * row's new baseline, since the server now holds them.
 */
function settleSavedChanges(
  prev: Map<string, RowEditState>,
  rk: string,
  sent: Record<string, unknown>,
): Map<string, RowEditState> {
  const state = prev.get(rk);
  if (!state) return prev;
  const original = { ...state.original };
  const remaining = { ...state.changes };
  for (const [field, value] of Object.entries(sent)) {
    original[field] = value;
    if (field in remaining && Object.is(remaining[field], value)) {
      delete remaining[field];
    }
  }
  const next = new Map(prev);
  if (Object.keys(remaining).length === 0) {
    next.delete(rk);
  } else {
    next.set(rk, {
      ...state,
      original,
      changes: remaining,
      saving: false,
      saveError: null,
      refusedCells: withoutCells(state.refusedCells, Object.keys(sent)),
    });
  }
  return next;
}

export interface UseTableEditingResult {
  editing: EditingState;
  editableColumnSet: Set<string>;
  editingCell: { rowKey: string; field: string } | null;
  startEditing: (rowKey: string, field: string) => void;
  cancelEditing: () => void;
}

/**
 * Owns inline-editing state: the active cell, per-row dirty changes and
 * validation errors, commit/save/discard flows, and optimistic row updates.
 */
export function useTableEditing<T = Record<string, unknown>>({
  columns,
  editable,
  writable,
  data,
  rowKey,
  rowId,
  autoSave,
  onRowUpdate,
  onBatchSave,
  writeRefusal = null,
  onSaveError,
  refetch,
  rules,
}: UseTableEditingOptions<T>): UseTableEditingResult {
  const idOf = useCallback(
    (row: unknown) =>
      rowId ? rowId(row) : rowIdentity(row as Record<string, unknown>, rowKey),
    [rowId, rowKey],
  );
  const [editingCell, setEditingCell] = useState<{
    rowKey: string;
    field: string;
  } | null>(null);
  const [dirtyRows, setDirtyRows] = useState<Map<string, RowEditState>>(
    () => new Map(),
  );

  // Held in a ref so a caller passing an inline arrow does not re-create every
  // save callback on each render. Synced after commit; failures are only ever
  // reported from async save callbacks, which run after it.
  const onSaveErrorRef = useRef(onSaveError);
  useLayoutEffect(() => {
    onSaveErrorRef.current = onSaveError;
  });

  // A commit awaits its validation; one that answers after the table unmounted settles nothing.
  const mountedRef = useRef(true);
  useLayoutEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
    };
  }, []);

  /**
   * Record a write failure against the row and hand it to the caller. The
   * row's dirty changes are deliberately preserved so the edit can be retried
   * — a rejected write must never look like a successful one.
   */
  const reportSaveFailure = useCallback(
    (
      rk: string,
      error: Error,
      row: Record<string, unknown>,
      changes: Record<string, unknown>,
    ) => {
      setDirtyRows((prev) => {
        const state = prev.get(rk);
        if (!state) return prev;
        const next = new Map(prev);
        next.set(rk, {
          ...state,
          saving: false,
          saveError: error,
          refusedCells: new Map([
            ...(state.refusedCells ?? []),
            ...refusedCells(error, changes),
          ]),
        });
        return next;
      });
      onSaveErrorRef.current?.(error, { rowKey: rk, row, changes });
    },
    [],
  );

  const editableColumnSet = useMemo(() => {
    const set = new Set<string>();
    for (const col of columns) {
      if (col.readOnly) continue;
      if (col.computed) continue;
      // A column config can opt in or out, but only the server can make a
      // column writable — an editor on a column the write would refuse is
      // an edit that looks saved and is not.
      if (!writable(col.field)) continue;
      if (editable ? col.editable !== false : col.editable) {
        set.add(col.field);
      }
    }
    return set;
  }, [columns, editable, writable]);

  const isColumnEditable = useCallback(
    (field: string) => editableColumnSet.has(field),
    [editableColumnSet],
  );

  // Build a key→row index once per data/rowKey change so cell lookups are O(1)
  // instead of O(n) `data.find` per cell (getCellValue calls this for every
  // rendered cell).
  const rowsByKey = useMemo(() => {
    const map = new Map<string, Record<string, unknown>>();
    for (const row of data as Record<string, unknown>[]) {
      map.set(idOf(row), row);
    }
    return map;
  }, [data, idOf]);

  const getRowByKey = useCallback(
    (key: string): Record<string, unknown> | undefined => rowsByKey.get(key),
    [rowsByKey],
  );

  const startEditing = useCallback(
    (rk: string, field: string) => {
      if (!editableColumnSet.has(field)) return;
      setEditingCell({ rowKey: rk, field });
      setDirtyRows((prev) => {
        if (prev.has(rk)) return prev;
        const row = getRowByKey(rk);
        if (!row) return prev;
        const next = new Map(prev);
        next.set(rk, {
          original: { ...row },
          changes: {},
          errors: new Map(),
          saving: false,
          saveError: null,
        });
        return next;
      });
    },
    [editableColumnSet, getRowByKey],
  );

  const cancelEditing = useCallback(() => {
    setEditingCell(null);
  }, []);

  const setCellValue = useCallback(
    (rk: string, field: string, value: unknown) => {
      if (!editableColumnSet.has(field)) return;
      setDirtyRows((prev) => {
        const existing = prev.get(rk);
        const row = existing?.original ?? getRowByKey(rk);
        if (!row) return prev;

        const next = new Map(prev);
        const editState: RowEditState = existing ?? {
          original: { ...row },
          changes: {},
          errors: new Map(),
          saving: false,
          saveError: null,
        };

        const originalValue = editState.original[field];
        const newChanges = { ...editState.changes };

        if (originalValue === value) {
          delete newChanges[field];
        } else {
          newChanges[field] = value;
        }

        if (Object.keys(newChanges).length === 0) {
          next.delete(rk);
        } else {
          next.set(rk, {
            ...editState,
            changes: newChanges,
            errors: new Map(editState.errors),
            refusedCells:
              field in newChanges
                ? editState.refusedCells
                : withoutCells(editState.refusedCells, [field]),
          });
        }
        return next;
      });
    },
    [editableColumnSet, getRowByKey],
  );

  const rulesByField = useMemo(
    () => new Map(rules?.columns.map((column) => [column.graphQlName, column])),
    [rules],
  );

  /**
   * The column's own validator first, then — for a value the user changed —
   * the table's `_dbSchema` rules, checked as an update of that one field so
   * the cell shows the server's sentence before the write is sent.
   */
  const validateCell = useCallback(
    async (
      field: string,
      value: unknown,
      row: Record<string, unknown>,
      changed = true,
    ): Promise<string | null> => {
      const col = columns.find((c) => c.field === field);
      const own = col?.validate ? await col.validate(value, row) : null;
      if (own) return own;
      const columnRules = changed ? rulesByField.get(field) : undefined;
      if (!columnRules) return null;
      return validateField(columnRules, value, 'update')[0]?.message ?? null;
    },
    [columns, rulesByField],
  );

  const commitCell = useCallback(async () => {
    if (!editingCell) return;
    const { rowKey: rk, field } = editingCell;
    const editState = dirtyRows.get(rk);
    if (!editState) {
      setEditingCell(null);
      return;
    }

    const value =
      field in editState.changes
        ? editState.changes[field]
        : editState.original[field];
    const mergedRow = { ...editState.original, ...editState.changes };
    const error = await validateCell(
      field,
      value,
      mergedRow,
      field in editState.changes,
    );
    if (!mountedRef.current) return;

    if (error) {
      setDirtyRows((prev) => {
        const state = prev.get(rk);
        if (!state) return prev;
        const next = new Map(prev);
        const errors = new Map(state.errors);
        errors.set(field, error);
        next.set(rk, { ...state, errors });
        return next;
      });
      return;
    }

    setDirtyRows((prev) => {
      const state = prev.get(rk);
      if (!state) return prev;
      const next = new Map(prev);
      const errors = new Map(state.errors);
      errors.delete(field);
      next.set(rk, {
        ...state,
        errors,
        refusedCells: autoSave
          ? withoutCells(state.refusedCells, [field])
          : state.refusedCells,
      });
      return next;
    });

    // Close the cell this commit was for, and only if it is still the one being edited: an async
    // validate can answer after the user opened another cell, which must stay open.
    setEditingCell((current) =>
      current && current.rowKey === rk && current.field === field
        ? null
        : current,
    );

    if (autoSave && onRowUpdate && editState.changes[field] !== undefined) {
      const changes = { [field]: editState.changes[field] };
      if (writeRefusal) {
        reportSaveFailure(
          rk,
          new Error(writeRefusal),
          editState.original,
          changes,
        );
        return;
      }
      try {
        await onRowUpdate(editState.original, changes);
        setDirtyRows((prev) => settleSavedChanges(prev, rk, changes));
        refetch();
      } catch (err) {
        reportSaveFailure(rk, toError(err), editState.original, changes);
      }
    }
  }, [
    editingCell,
    dirtyRows,
    validateCell,
    autoSave,
    onRowUpdate,
    writeRefusal,
    refetch,
    reportSaveFailure,
  ]);

  const getCellValue = useCallback(
    (rk: string, field: string): unknown => {
      const editState = dirtyRows.get(rk);
      if (editState && field in editState.changes) {
        return editState.changes[field];
      }
      const row = getRowByKey(rk);
      return row ? row[field] : undefined;
    },
    [dirtyRows, getRowByKey],
  );

  const isCellDirty = useCallback(
    (rk: string, field: string): boolean => {
      const editState = dirtyRows.get(rk);
      return editState ? field in editState.changes : false;
    },
    [dirtyRows],
  );

  const getCellError = useCallback(
    (rk: string, field: string): string | null => {
      const editState = dirtyRows.get(rk);
      return editState?.errors.get(field) ?? null;
    },
    [dirtyRows],
  );

  const getRowSaveError = useCallback(
    (rk: string): Error | null => dirtyRows.get(rk)?.saveError ?? null,
    [dirtyRows],
  );

  // Opening a cell editor records the row's original values with no changes
  // yet; a row is dirty only once a value differs from that original.
  const isRowDirty = useCallback(
    (rk: string): boolean => hasChanges(dirtyRows.get(rk)),
    [dirtyRows],
  );

  const getRowChanges = useCallback(
    (rk: string): Record<string, unknown> => dirtyRows.get(rk)?.changes ?? {},
    [dirtyRows],
  );

  const saveRow = useCallback(
    async (rk: string): Promise<boolean> => {
      const editState = dirtyRows.get(rk);
      if (!editState || Object.keys(editState.changes).length === 0)
        return true;

      const mergedRow = { ...editState.original, ...editState.changes };
      const errors = new Map<string, string>();
      for (const [field, value] of Object.entries(editState.changes)) {
        const error = await validateCell(field, value, mergedRow);
        if (error) errors.set(field, error);
      }

      if (errors.size > 0) {
        setDirtyRows((prev) => {
          const state = prev.get(rk);
          if (!state) return prev;
          const next = new Map(prev);
          next.set(rk, { ...state, errors });
          return next;
        });
        return false;
      }

      if (writeRefusal) {
        reportSaveFailure(
          rk,
          new Error(writeRefusal),
          editState.original,
          editState.changes,
        );
        return false;
      }

      if (!onRowUpdate) {
        // Editing is enabled but nothing can persist the change. Report it
        // rather than returning a bare `false` the caller cannot explain.
        reportSaveFailure(
          rk,
          new Error(
            'Cannot save row: no onRowUpdate handler was provided to useBifrostTable.',
          ),
          editState.original,
          editState.changes,
        );
        return false;
      }

      setDirtyRows((prev) => {
        const state = prev.get(rk);
        if (!state) return prev;
        const next = new Map(prev);
        next.set(rk, {
          ...state,
          saving: true,
          saveError: null,
          refusedCells: undefined,
        });
        return next;
      });

      try {
        const sent = editState.changes;
        await onRowUpdate(editState.original, sent);
        setDirtyRows((prev) => settleSavedChanges(prev, rk, sent));
        refetch();
        return true;
      } catch (err) {
        reportSaveFailure(
          rk,
          toError(err),
          editState.original,
          editState.changes,
        );
        return false;
      }
    },
    [
      dirtyRows,
      validateCell,
      onRowUpdate,
      writeRefusal,
      refetch,
      reportSaveFailure,
    ],
  );

  const saveAllDirty = useCallback(async (): Promise<{
    saved: number;
    failed: number;
  }> => {
    const dirtyEntries = Array.from(dirtyRows.entries()).filter(
      ([, state]) => Object.keys(state.changes).length > 0,
    );
    if (dirtyEntries.length === 0) return { saved: 0, failed: 0 };

    if (writeRefusal) {
      const error = new Error(writeRefusal);
      for (const [rk, state] of dirtyEntries) {
        reportSaveFailure(rk, error, state.original, state.changes);
      }
      return { saved: 0, failed: dirtyEntries.length };
    }

    if (onBatchSave) {
      const batch = dirtyEntries.map(([, state]) => ({
        row: state.original,
        changes: state.changes,
      }));

      const errorMap = new Map<string, Map<string, string>>();
      for (const [rk, state] of dirtyEntries) {
        const mergedRow = { ...state.original, ...state.changes };
        const rowErrors = new Map<string, string>();
        for (const [field, value] of Object.entries(state.changes)) {
          const error = await validateCell(field, value, mergedRow);
          if (error) rowErrors.set(field, error);
        }
        if (rowErrors.size > 0) errorMap.set(rk, rowErrors);
      }

      if (errorMap.size > 0) {
        setDirtyRows((prev) => {
          const next = new Map(prev);
          for (const [rk, errors] of errorMap) {
            const state = next.get(rk);
            if (state) next.set(rk, { ...state, errors });
          }
          return next;
        });
        return { saved: 0, failed: dirtyEntries.length };
      }

      try {
        await onBatchSave(batch);
        setDirtyRows((prev) => {
          let next = prev;
          for (const [rk, state] of dirtyEntries) {
            next = settleSavedChanges(next, rk, state.changes);
          }
          return next;
        });
        refetch();
        return { saved: dirtyEntries.length, failed: 0 };
      } catch (err) {
        // The batch is all-or-nothing from this hook's perspective: attribute
        // the failure to every row it covered so none of them looks saved.
        const error = toError(err);
        for (const [rk, state] of dirtyEntries) {
          reportSaveFailure(rk, error, state.original, state.changes);
        }
        return { saved: 0, failed: dirtyEntries.length };
      }
    }

    let saved = 0;
    let failed = 0;
    for (const [rk] of dirtyEntries) {
      const success = await saveRow(rk);
      if (success) saved++;
      else failed++;
    }
    return { saved, failed };
  }, [
    dirtyRows,
    onBatchSave,
    writeRefusal,
    validateCell,
    saveRow,
    refetch,
    reportSaveFailure,
  ]);

  const discardRow = useCallback((rk: string) => {
    setDirtyRows((prev) => {
      const next = new Map(prev);
      next.delete(rk);
      return next;
    });
    setEditingCell((prev) => (prev?.rowKey === rk ? null : prev));
  }, []);

  const discardAll = useCallback(() => {
    setDirtyRows(new Map());
    setEditingCell(null);
  }, []);

  let dirtyRowCount = 0;
  for (const state of dirtyRows.values())
    if (hasChanges(state)) dirtyRowCount++;
  const isDirty = dirtyRowCount > 0;

  return {
    editing: {
      editingCell,
      dirtyRows,
      isDirty,
      dirtyRowCount,
      startEditing,
      cancelEditing,
      setCellValue,
      commitCell,
      getCellValue,
      isCellDirty,
      getCellError,
      getRowSaveError,
      isRowDirty,
      getRowChanges,
      saveRow,
      saveAllDirty,
      discardRow,
      discardAll,
      isColumnEditable,
    },
    editableColumnSet,
    editingCell,
    startEditing,
    cancelEditing,
  };
}
