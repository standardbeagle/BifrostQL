import {
  useCallback,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
} from 'react';
import {
  DEFAULT_COLUMN_WIDTH,
  estimateColumnWidth,
} from '../../utils/table-client-ops';
import {
  readColumnPresetsFromLocalStorage,
  writeColumnPresetsToLocalStorage,
} from '../../utils/table-storage';
import type {
  ColumnConfig,
  ColumnManagementConfig,
  ColumnManagementState,
  ColumnPreset,
  LocalStorageConfig,
  PinPosition,
} from '../use-bifrost-table.types';

// Layout timing in the browser, so an action called from an effect reads this
// render's columns; a plain effect on the server, where layout effects warn.
const useIsomorphicLayoutEffect =
  typeof window !== 'undefined' ? useLayoutEffect : useEffect;

export interface UseTableColumnManagementOptions {
  columns: ColumnConfig[];
  data: Record<string, unknown>[];
  localStorageConfig: LocalStorageConfig | undefined;
  /**
   * Capability gates. An omitted config (or omitted flag) leaves every
   * operation enabled — disabling a flag turns the matching mutator into a
   * no-op so a host can present read-only column controls.
   */
  config: ColumnManagementConfig | undefined;
  /**
   * The fields to show, when the caller owns visibility. Omitted, the hook
   * keeps it: every column is shown until one is hidden.
   */
  controlledVisible?: readonly string[];
  /** Told the fields to show after every visibility change, in column order. */
  onVisibleColumnsChange?: (fields: string[]) => void;
}

export interface UseTableColumnManagementResult {
  columnManagement: ColumnManagementState;
  visibleColumns: string[];
  columnOrder: string[];
}

/**
 * Owns column visibility, ordering, widths, pinning, and layout presets.
 */
export function useTableColumnManagement({
  columns,
  data,
  localStorageConfig,
  config,
  controlledVisible,
  onVisibleColumnsChange,
}: UseTableColumnManagementOptions): UseTableColumnManagementResult {
  const hideable = config?.hideable ?? true;
  const reorderable = config?.reorderable ?? true;
  const resizable = config?.resizable ?? true;
  const freezable = config?.freezable ?? true;
  const defaultColumnFields = useMemo(
    () => columns.map((c) => c.field),
    [columns],
  );
  const previousColumnFieldsRef = useRef(defaultColumnFields);
  const defaultColumnWidths = useMemo(() => {
    const widths: Record<string, number> = {};
    for (const col of columns) {
      widths[col.field] = col.width ?? DEFAULT_COLUMN_WIDTH;
    }
    return widths;
  }, [columns]);

  // Uncontrolled, the hook keeps the fields the user hid rather than the
  // ones shown, so a column added to `columns` is shown on the render that
  // adds it, not one effect later.
  const [hiddenColumns, setHiddenColumns] = useState<ReadonlySet<string>>(
    () => new Set(),
  );
  // A column taken out of `columns` forgets that it was hidden, so putting it
  // back shows it. Settled while rendering (React's derived-state pattern),
  // and only when the fields change, not their array's identity.
  const [fieldsSettled, setFieldsSettled] = useState(defaultColumnFields);
  if (!arraysEqual(fieldsSettled, defaultColumnFields)) {
    setFieldsSettled(defaultColumnFields);
    const fieldSet = new Set(defaultColumnFields);
    if ([...hiddenColumns].some((field) => !fieldSet.has(field))) {
      setHiddenColumns(
        new Set([...hiddenColumns].filter((field) => fieldSet.has(field))),
      );
    }
  }
  const controlledKey = controlledVisible?.join('\u0000');
  const visibleColumns = useMemo(() => {
    if (controlledKey === undefined) {
      return defaultColumnFields.filter((field) => !hiddenColumns.has(field));
    }
    const shown = new Set(
      controlledKey === '' ? [] : controlledKey.split('\u0000'),
    );
    return defaultColumnFields.filter((field) => shown.has(field));
  }, [controlledKey, defaultColumnFields, hiddenColumns]);
  const controlled = controlledKey !== undefined;

  // The actions read what they need from here when called, so they keep one
  // identity for the table's life: an effect that depends on `toggleColumn`
  // runs once, not after every toggle.
  const latestRef = useRef({
    controlled,
    visibleColumns,
    defaultColumnFields,
    onVisibleColumnsChange,
  });
  useIsomorphicLayoutEffect(() => {
    latestRef.current = {
      controlled,
      visibleColumns,
      defaultColumnFields,
      onVisibleColumnsChange,
    };
  });
  // Controlled, the list asked for earlier in this event, so a second change
  // before the page has passed the first back builds on it, not on the prop.
  const pendingRef = useRef<string[] | null>(null);

  // Every visibility change goes through here. Controlled, the next list is
  // only reported; uncontrolled, the hidden set is updated in place, so two
  // changes in one event both land.
  const updateVisible = useCallback(
    (update: (shown: readonly string[]) => readonly string[]) => {
      const latest = latestRef.current;
      if (latest.controlled) {
        const base = pendingRef.current ?? latest.visibleColumns;
        const shown = new Set(update(base));
        const next = latest.defaultColumnFields.filter((field) =>
          shown.has(field),
        );
        if (arraysEqual(next, base)) return;
        if (pendingRef.current === null) {
          queueMicrotask(() => {
            pendingRef.current = null;
          });
        }
        pendingRef.current = next;
        latest.onVisibleColumnsChange?.(next);
        return;
      }
      setHiddenColumns((prev) => {
        const fields = latestRef.current.defaultColumnFields;
        const shown = new Set(
          update(fields.filter((field) => !prev.has(field))),
        );
        const hidden = fields.filter((field) => !shown.has(field));
        return hidden.length === prev.size &&
          hidden.every((field) => prev.has(field))
          ? prev
          : new Set(hidden);
      });
    },
    [],
  );
  // Uncontrolled, the caller hears of a change once it has rendered.
  const reportedVisibleRef = useRef(visibleColumns);
  useEffect(() => {
    if (arraysEqual(reportedVisibleRef.current, visibleColumns)) return;
    reportedVisibleRef.current = visibleColumns;
    if (!controlled) onVisibleColumnsChange?.(visibleColumns);
  }, [controlled, visibleColumns, onVisibleColumnsChange]);
  const [columnOrder, setColumnOrder] = useState<string[]>(() =>
    columns.map((c) => c.field),
  );
  const [columnWidths, setColumnWidths] = useState<Record<string, number>>(
    () => ({ ...defaultColumnWidths }),
  );
  const [pinnedColumns, setPinnedColumns] = useState<
    Record<string, PinPosition>
  >(() => ({}));
  const initialColumnPresets = useMemo(() => {
    if (!localStorageConfig?.key) return [];
    return readColumnPresetsFromLocalStorage(localStorageConfig.key);
    // Only read localStorage on mount
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);
  const [columnPresets, setColumnPresets] =
    useState<ColumnPreset[]>(initialColumnPresets);
  const presetStorageKey = localStorageConfig?.key;

  useEffect(() => {
    const fieldSet = new Set(defaultColumnFields);
    const previousFieldSet = new Set(previousColumnFieldsRef.current);
    const newFields = defaultColumnFields.filter(
      (field) => !previousFieldSet.has(field),
    );

    setColumnOrder((prev) => {
      const next = [
        ...prev.filter((field) => fieldSet.has(field)),
        ...newFields.filter((field) => !prev.includes(field)),
      ];
      return arraysEqual(prev, next) ? prev : next;
    });

    setColumnWidths((prev) => {
      let changed = false;
      const next: Record<string, number> = {};
      for (const field of defaultColumnFields) {
        next[field] = prev[field] ?? defaultColumnWidths[field];
        if (next[field] !== prev[field]) changed = true;
      }
      for (const field of Object.keys(prev)) {
        if (!fieldSet.has(field)) {
          changed = true;
          break;
        }
      }
      return changed ? next : prev;
    });

    setPinnedColumns((prev) => {
      let changed = false;
      const next: Record<string, PinPosition> = {};
      for (const [field, position] of Object.entries(prev)) {
        if (fieldSet.has(field)) {
          next[field] = position;
        } else {
          changed = true;
        }
      }
      return changed ? next : prev;
    });

    previousColumnFieldsRef.current = defaultColumnFields;
  }, [defaultColumnFields, defaultColumnWidths]);

  const toggleColumn = useCallback(
    (field: string) => {
      if (!hideable) return;
      updateVisible((shown) =>
        shown.includes(field)
          ? shown.filter((f) => f !== field)
          : [...shown, field],
      );
    },
    [hideable, updateVisible],
  );

  const showColumn = useCallback(
    (field: string) => {
      if (!hideable) return;
      updateVisible((shown) => [...shown, field]);
    },
    [hideable, updateVisible],
  );

  const hideColumn = useCallback(
    (field: string) => {
      if (!hideable) return;
      updateVisible((shown) => shown.filter((f) => f !== field));
    },
    [hideable, updateVisible],
  );

  const showAllColumns = useCallback(() => {
    if (!hideable) return;
    updateVisible(() => latestRef.current.defaultColumnFields);
  }, [hideable, updateVisible]);

  const setVisibleColumns = useCallback(
    (fields: readonly string[]) => {
      if (!hideable) return;
      updateVisible(() => fields);
    },
    [hideable, updateVisible],
  );

  const reorderColumn = useCallback(
    (from: number, to: number) => {
      if (!reorderable) return;
      setColumnOrder((prev) => {
        if (from < 0 || from >= prev.length || to < 0 || to >= prev.length) {
          return prev;
        }
        const next = [...prev];
        const [moved] = next.splice(from, 1);
        next.splice(to, 0, moved);
        return next;
      });
    },
    [reorderable],
  );

  const resizeColumn = useCallback(
    (field: string, width: number) => {
      if (!resizable) return;
      const clamped = Math.max(30, width);
      setColumnWidths((prev) => ({ ...prev, [field]: clamped }));
    },
    [resizable],
  );

  const autoFitColumn = useCallback(
    (field: string) => {
      if (!resizable) return;
      const col = columns.find((c) => c.field === field);
      if (!col) return;
      const width = estimateColumnWidth(field, col.header, data);
      setColumnWidths((prev) => ({ ...prev, [field]: width }));
    },
    [resizable, columns, data],
  );

  const autoFitAllColumns = useCallback(() => {
    if (!resizable) return;
    const widths: Record<string, number> = {};
    for (const col of columns) {
      widths[col.field] = estimateColumnWidth(col.field, col.header, data);
    }
    setColumnWidths(widths);
  }, [resizable, columns, data]);

  const pinColumn = useCallback(
    (field: string, position: PinPosition) => {
      if (!freezable) return;
      setPinnedColumns((prev) => {
        if (position === null) {
          const next = { ...prev };
          delete next[field];
          return next;
        }
        return { ...prev, [field]: position };
      });
    },
    [freezable],
  );

  const unpinColumn = useCallback(
    (field: string) => {
      if (!freezable) return;
      setPinnedColumns((prev) => {
        if (!(field in prev)) return prev;
        const next = { ...prev };
        delete next[field];
        return next;
      });
    },
    [freezable],
  );

  const saveColumnPreset = useCallback(
    (name: string) => {
      setColumnPresets((prev) => {
        const preset: ColumnPreset = {
          name,
          visibleColumns: [...visibleColumns],
          columnOrder: [...columnOrder],
          columnWidths: { ...columnWidths },
          pinnedColumns: { ...pinnedColumns },
        };
        const existing = prev.findIndex((p) => p.name === name);
        const updated =
          existing >= 0
            ? prev.map((p, i) => (i === existing ? preset : p))
            : [...prev, preset];
        if (presetStorageKey) {
          writeColumnPresetsToLocalStorage(presetStorageKey, updated);
        }
        return updated;
      });
    },
    [
      visibleColumns,
      columnOrder,
      columnWidths,
      pinnedColumns,
      presetStorageKey,
    ],
  );

  const loadColumnPreset = useCallback(
    (name: string) => {
      const preset = columnPresets.find((p) => p.name === name);
      if (!preset) return;
      const fieldSet = new Set(defaultColumnFields);
      updateVisible(() => preset.visibleColumns);
      setColumnOrder([
        ...preset.columnOrder.filter((field) => fieldSet.has(field)),
        ...defaultColumnFields.filter(
          (field) => !preset.columnOrder.includes(field),
        ),
      ]);
      const widths: Record<string, number> = {};
      for (const field of defaultColumnFields) {
        widths[field] =
          preset.columnWidths[field] ?? defaultColumnWidths[field];
      }
      setColumnWidths(widths);
      const pinned: Record<string, PinPosition> = {};
      for (const [field, position] of Object.entries(preset.pinnedColumns)) {
        if (fieldSet.has(field)) {
          pinned[field] = position;
        }
      }
      setPinnedColumns(pinned);
    },
    [columnPresets, defaultColumnFields, defaultColumnWidths, updateVisible],
  );

  const deleteColumnPreset = useCallback(
    (name: string) => {
      setColumnPresets((prev) => {
        const updated = prev.filter((p) => p.name !== name);
        if (presetStorageKey) {
          writeColumnPresetsToLocalStorage(presetStorageKey, updated);
        }
        return updated;
      });
    },
    [presetStorageKey],
  );

  const resetColumns = useCallback(() => {
    updateVisible(() => defaultColumnFields);
    setColumnOrder([...defaultColumnFields]);
    setColumnWidths({ ...defaultColumnWidths });
    setPinnedColumns({});
  }, [defaultColumnFields, defaultColumnWidths, updateVisible]);

  return {
    columnManagement: {
      visibleColumns,
      toggleColumn,
      showColumn,
      hideColumn,
      showAllColumns,
      setVisibleColumns,
      columnOrder,
      reorderColumn,
      columnWidths,
      resizeColumn,
      autoFitColumn,
      autoFitAllColumns,
      pinnedColumns,
      pinColumn,
      unpinColumn,
      presets: columnPresets,
      savePreset: saveColumnPreset,
      loadPreset: loadColumnPreset,
      deletePreset: deleteColumnPreset,
      resetColumns,
    },
    visibleColumns,
    columnOrder,
  };
}

function arraysEqual(left: string[], right: string[]): boolean {
  return (
    left.length === right.length &&
    left.every((value, index) => value === right[index])
  );
}
