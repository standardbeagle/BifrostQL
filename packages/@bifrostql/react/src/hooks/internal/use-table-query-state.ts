import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  readFromUrl,
  writeToUrl,
  type UrlStateCodec,
} from '../../utils/url-state';
import { canAccessWindow } from '../../utils/dom-env';
import { clampPageSize } from '../../utils/page-size';
import { countActiveFilters } from '../../utils/table-client-ops';
import { isNestedField } from '../../utils/field-path';
import {
  readFiltersFromLocalStorage,
  readPresetsFromLocalStorage,
  readSortFromLocalStorage,
  writeFiltersToLocalStorage,
  writePresetsToLocalStorage,
  writeSortToLocalStorage,
} from '../../utils/table-storage';
import type { SortOption, TableFilter, CompoundFilter } from '../../types';
import type {
  ColumnConfig,
  FilterPreset,
  FilterState,
  LocalStorageConfig,
  PaginationState,
  SortDirection,
  SortState,
} from '../use-bifrost-table.types';

interface ResolvedUrlSyncConfig {
  enabled: boolean;
  prefix: string;
  debounceMs: number;
  codec?: UrlStateCodec;
}

export interface UseTableQueryStateOptions {
  columns: ColumnConfig[];
  multiSort: boolean;
  defaultSort: readonly SortOption[];
  defaultFilter: TableFilter;
  /**
   * Controlled filter. When supplied it seeds the filter state and re-seeds it
   * whenever its *value* changes, so a screen that swaps data sets (a saved
   * view, an audience segment) does not keep running the previous filter.
   * A re-render carrying an equal value leaves in-table edits alone.
   */
  controlledFilter: TableFilter | undefined;
  syncConfig: ResolvedUrlSyncConfig;
  localStorageConfig: LocalStorageConfig | undefined;
  initialPageSize: number;
  /** Page sizes a URL or history entry may restore; anything else falls back. */
  allowedPageSizes: readonly number[];
  filterDebounceMs: number;
  /**
   * Whether the server can sort by a dotted column (`clients.name`). A dotted
   * column is sortable only when this says so; omitted, none is.
   */
  canSortNested?: (field: string) => boolean;
}

export interface UseTableQueryStateResult {
  sort: SortOption[];
  filters: TableFilter;
  debouncedFilters: TableFilter;
  compoundFilter: CompoundFilter | null;
  page: number;
  pageSize: number;
  activeFilterCount: number;
  sorting: SortState;
  filtersApi: FilterState;
  pagination: PaginationState;
}

/**
 * Owns the core query-driving state: sorting, filtering (with debounce and
 * compound filters), pagination, and filter presets. Wires URL synchronization,
 * browser history (popstate), and `localStorage` persistence.
 */
export function useTableQueryState({
  columns,
  multiSort,
  defaultSort,
  defaultFilter,
  controlledFilter,
  syncConfig,
  localStorageConfig,
  initialPageSize,
  allowedPageSizes,
  filterDebounceMs,
  canSortNested,
}: UseTableQueryStateOptions): UseTableQueryStateResult {
  // -------------------------------------------------------------------------
  // Initial state: one-time reads from the URL and localStorage
  // -------------------------------------------------------------------------
  const initialUrlState = useMemo(() => {
    if (!syncConfig.enabled || !canAccessWindow()) return null;
    return readFromUrl(syncConfig.prefix, syncConfig.codec);
    // Only read URL on mount
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  const initialLocalStorageSort = useMemo(() => {
    if (!localStorageConfig?.key) return null;
    return readSortFromLocalStorage(localStorageConfig.key);
    // Only read localStorage on mount
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  const initialLocalStorageFilters = useMemo(() => {
    if (!localStorageConfig?.key || !localStorageConfig.persistFilters)
      return null;
    return readFiltersFromLocalStorage(localStorageConfig.key);
    // Only read localStorage on mount
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  const initialPresets = useMemo(() => {
    if (!localStorageConfig?.key) return [];
    return readPresetsFromLocalStorage(localStorageConfig.key);
    // Only read localStorage on mount
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  // -------------------------------------------------------------------------
  // Core query state: sort, filters (raw + debounced), page
  // -------------------------------------------------------------------------
  // A URL that carries any table state describes the whole view: the URL
  // writer drops a default sort and an empty filter, so their absence there
  // means "default", and the reader's stored preference must not fill the gap
  // (a shared "page 3" would otherwise open page 3 of a different ordering).
  const urlDescribesView =
    initialUrlState !== null && Object.keys(initialUrlState).length > 0;
  const [sort, setSort] = useState<SortOption[]>(() =>
    urlDescribesView
      ? (initialUrlState?.sort ?? [...defaultSort])
      : (initialLocalStorageSort ?? [...defaultSort]),
  );
  // A controlled filter is authoritative: it outranks URL and localStorage
  // restoration, because the caller is describing which data set this table is
  // showing, not a user preference about how to view it.
  const initialFilters =
    controlledFilter ??
    (urlDescribesView
      ? (initialUrlState?.filter ?? defaultFilter)
      : (initialLocalStorageFilters ?? defaultFilter));
  const [filters, setFilters] = useState<TableFilter>(initialFilters);
  const [debouncedFilters, setDebouncedFilters] =
    useState<TableFilter>(initialFilters);
  const [compoundFilter, setCompoundFilterState] =
    useState<CompoundFilter | null>(null);
  const [presets, setPresets] = useState<FilterPreset[]>(initialPresets);
  const [page, setPage] = useState(initialUrlState?.page ?? 0);
  const [pageSize, setPageSizeState] = useState(() =>
    clampPageSize(initialUrlState?.pageSize, allowedPageSizes, initialPageSize),
  );

  const urlDebounceTimerRef = useRef<ReturnType<typeof setTimeout>>();
  const filterDebounceTimerRef = useRef<ReturnType<typeof setTimeout>>();
  const columnFields = useMemo(
    () => columns.map((column) => column.field),
    [columns],
  );
  const previousColumnFieldsRef = useRef(columnFields);

  // -------------------------------------------------------------------------
  // Column pruning: drop sort/filter entries for removed columns
  // -------------------------------------------------------------------------
  useEffect(() => {
    const previousFields = previousColumnFieldsRef.current;
    const currentFieldSet = new Set(columnFields);
    const removedFieldSet = new Set(
      previousFields.filter((field) => !currentFieldSet.has(field)),
    );

    if (removedFieldSet.size === 0) {
      previousColumnFieldsRef.current = columnFields;
      return;
    }

    setSort((prev) => {
      const next = prev.filter((entry) => !removedFieldSet.has(entry.field));
      return sortOptionsEqual(prev, next) ? prev : next;
    });

    setFilters((prev) => {
      const next = pruneRemovedTableFilter(prev, removedFieldSet);
      return shallowFilterEqual(prev, next) ? prev : next;
    });

    setDebouncedFilters((prev) => {
      const next = pruneRemovedTableFilter(prev, removedFieldSet);
      return shallowFilterEqual(prev, next) ? prev : next;
    });

    setCompoundFilterState((prev) =>
      prev ? pruneRemovedCompoundFilter(prev, removedFieldSet) : prev,
    );

    previousColumnFieldsRef.current = columnFields;
  }, [columnFields]);

  // -------------------------------------------------------------------------
  // Controlled filter: re-seed whenever the caller's filter value changes
  // -------------------------------------------------------------------------
  // `defaultFilter` is a mount-only seed by design, which left every screen
  // that swaps data sets showing the previous set's filter. Compare by value,
  // not identity, so an inline object literal re-created on each render does
  // not stomp the user's in-table column filters.
  const controlledFilterKey =
    controlledFilter === undefined ? null : JSON.stringify(controlledFilter);
  const appliedControlledFilterRef = useRef(controlledFilterKey);

  useEffect(() => {
    if (controlledFilterKey === null) return;
    if (appliedControlledFilterRef.current === controlledFilterKey) return;
    appliedControlledFilterRef.current = controlledFilterKey;

    const next = controlledFilter as TableFilter;
    setFilters(next);
    setDebouncedFilters(next);
    // The old offset indexes a result set that no longer exists.
    setPage(0);
    // `controlledFilter` is tracked through its serialized value.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [controlledFilterKey]);

  // -------------------------------------------------------------------------
  // Filter debounce: delay server-bound filter updates
  // -------------------------------------------------------------------------
  useEffect(() => {
    if (filterDebounceTimerRef.current) {
      clearTimeout(filterDebounceTimerRef.current);
    }

    filterDebounceTimerRef.current = setTimeout(() => {
      setDebouncedFilters(filters);
    }, filterDebounceMs);

    return () => {
      if (filterDebounceTimerRef.current) {
        clearTimeout(filterDebounceTimerRef.current);
      }
    };
  }, [filters, filterDebounceMs]);

  // -------------------------------------------------------------------------
  // URL sync: debounced write to the URL + popstate restore
  // -------------------------------------------------------------------------
  useEffect(() => {
    if (!syncConfig.enabled || !canAccessWindow()) return;

    if (urlDebounceTimerRef.current) {
      clearTimeout(urlDebounceTimerRef.current);
    }

    urlDebounceTimerRef.current = setTimeout(() => {
      writeToUrl(
        { sort, page, pageSize, filter: debouncedFilters },
        syncConfig.prefix,
        syncConfig.codec,
      );
    }, syncConfig.debounceMs);

    return () => {
      if (urlDebounceTimerRef.current) {
        clearTimeout(urlDebounceTimerRef.current);
      }
    };
  }, [
    sort,
    page,
    pageSize,
    debouncedFilters,
    syncConfig.enabled,
    syncConfig.prefix,
    syncConfig.debounceMs,
    syncConfig.codec,
  ]);

  useEffect(() => {
    if (!syncConfig.enabled || !canAccessWindow()) return;

    const handlePopState = () => {
      const urlState = readFromUrl(syncConfig.prefix, syncConfig.codec);
      setSort(urlState.sort ?? [...defaultSort]);
      setFilters(urlState.filter ?? defaultFilter);
      setDebouncedFilters(urlState.filter ?? defaultFilter);
      setPage(urlState.page ?? 0);
      if (urlState.pageSize) {
        setPageSizeState(
          clampPageSize(urlState.pageSize, allowedPageSizes, initialPageSize),
        );
      }
    };

    window.addEventListener('popstate', handlePopState);
    return () => window.removeEventListener('popstate', handlePopState);
  }, [
    syncConfig.enabled,
    syncConfig.prefix,
    syncConfig.codec,
    defaultSort,
    defaultFilter,
    allowedPageSizes,
    initialPageSize,
  ]);

  // -------------------------------------------------------------------------
  // localStorage persistence: sort and (opt-in) filters
  // -------------------------------------------------------------------------
  useEffect(() => {
    if (!localStorageConfig?.key) return;
    writeSortToLocalStorage(localStorageConfig.key, sort);
  }, [sort, localStorageConfig?.key]);

  useEffect(() => {
    if (!localStorageConfig?.key || !localStorageConfig.persistFilters) return;
    writeFiltersToLocalStorage(localStorageConfig.key, filters);
  }, [filters, localStorageConfig?.key, localStorageConfig?.persistFilters]);

  const activeFilterCount = useMemo(
    () => countActiveFilters(filters, compoundFilter),
    [filters, compoundFilter],
  );

  // -------------------------------------------------------------------------
  // Sorting actions
  // -------------------------------------------------------------------------
  // A column the caller marked sortable; a dotted one only when the server
  // has a sort member for it.
  const canSort = useCallback(
    (field: string) => {
      const col = columns.find((c) => c.field === field);
      if (!col?.sortable) return false;
      return !isNestedField(field) || canSortNested?.(field) === true;
    },
    [columns, canSortNested],
  );

  const toggleSort = useCallback(
    (field: string, multi?: boolean) => {
      if (!canSort(field)) return;

      const useMulti = multi ?? multiSort;

      setSort((prev) => {
        const existing = prev.find((s) => s.field === field);

        if (!existing) {
          const newSort: SortOption = { field, direction: 'asc' };
          return useMulti ? [...prev, newSort] : [newSort];
        }

        if (existing.direction === 'asc') {
          const updated = prev.map((s) =>
            s.field === field ? { ...s, direction: 'desc' as const } : s,
          );
          return updated;
        }

        return prev.filter((s) => s.field !== field);
      });
      setPage(0);
    },
    [canSort, multiSort],
  );

  const addSort = useCallback(
    (field: string, direction: SortDirection) => {
      if (!canSort(field)) return;

      setSort((prev) => {
        const filtered = prev.filter((s) => s.field !== field);
        return [...filtered, { field, direction }];
      });
      setPage(0);
    },
    [canSort],
  );

  const removeSort = useCallback((field: string) => {
    setSort((prev) => prev.filter((s) => s.field !== field));
    setPage(0);
  }, []);

  const clearSort = useCallback(() => {
    setSort([]);
    setPage(0);
  }, []);

  const getSortIndicator = useCallback(
    (field: string): string => {
      const entry = sort.find((s) => s.field === field);
      if (!entry) return '';
      return entry.direction === 'asc' ? '▲' : '▼';
    },
    [sort],
  );

  const getSortPriority = useCallback(
    (field: string): number => {
      const index = sort.findIndex((s) => s.field === field);
      return index === -1 ? -1 : index + 1;
    },
    [sort],
  );

  const handleSetSorting = useCallback((newSort: SortOption[]) => {
    setSort(newSort);
    setPage(0);
  }, []);

  // -------------------------------------------------------------------------
  // Filter and preset actions
  // -------------------------------------------------------------------------
  const setColumnFilter = useCallback(
    (field: string, value: TableFilter[string]) => {
      setFilters((prev) => {
        if (
          value === null ||
          value === undefined ||
          value === '' ||
          (typeof value === 'object' && Object.keys(value).length === 0)
        ) {
          return Object.fromEntries(
            Object.entries(prev).filter(([key]) => key !== field),
          );
        }
        return { ...prev, [field]: value };
      });
      setPage(0);
    },
    [],
  );

  const clearFilters = useCallback(() => {
    setFilters({});
    setCompoundFilterState(null);
    setPage(0);
  }, []);

  const handleSetFilters = useCallback((newFilters: TableFilter) => {
    setFilters(newFilters);
    setPage(0);
  }, []);

  const setCompoundFilter = useCallback((filter: CompoundFilter | null) => {
    setCompoundFilterState(filter);
    setPage(0);
  }, []);

  const presetStorageKey = localStorageConfig?.key;
  const savePreset = useCallback(
    (name: string) => {
      setPresets((prev) => {
        const existing = prev.findIndex((p) => p.name === name);
        const preset: FilterPreset = {
          name,
          filters: { ...filters },
          compoundFilter: compoundFilter ?? undefined,
        };
        const updated =
          existing >= 0
            ? prev.map((p, i) => (i === existing ? preset : p))
            : [...prev, preset];
        if (presetStorageKey) {
          writePresetsToLocalStorage(presetStorageKey, updated);
        }
        return updated;
      });
    },
    [filters, compoundFilter, presetStorageKey],
  );

  const loadPreset = useCallback(
    (name: string) => {
      const preset = presets.find((p) => p.name === name);
      if (!preset) return;
      setFilters(preset.filters);
      setCompoundFilterState(preset.compoundFilter ?? null);
      setPage(0);
    },
    [presets],
  );

  const deletePreset = useCallback(
    (name: string) => {
      setPresets((prev) => {
        const updated = prev.filter((p) => p.name !== name);
        if (presetStorageKey) {
          writePresetsToLocalStorage(presetStorageKey, updated);
        }
        return updated;
      });
    },
    [presetStorageKey],
  );

  // -------------------------------------------------------------------------
  // Pagination actions
  // -------------------------------------------------------------------------
  const handleSetPage = useCallback((newPage: number) => {
    if (newPage < 0) return;
    setPage(newPage);
  }, []);

  const handleSetPageSize = useCallback((size: number) => {
    setPageSizeState(size);
    setPage(0);
  }, []);

  const nextPage = useCallback(() => {
    setPage((prev) => prev + 1);
  }, []);

  const previousPage = useCallback(() => {
    setPage((prev) => Math.max(0, prev - 1));
  }, []);

  return {
    sort,
    filters,
    debouncedFilters,
    compoundFilter,
    page,
    pageSize,
    activeFilterCount,
    sorting: {
      current: sort,
      setSorting: handleSetSorting,
      toggleSort,
      addSort,
      removeSort,
      clearSort,
      getSortIndicator,
      getSortPriority,
      canSort,
    },
    filtersApi: {
      current: filters,
      compoundFilter,
      activeFilterCount,
      setFilters: handleSetFilters,
      setColumnFilter,
      setCompoundFilter,
      clearFilters,
      presets,
      savePreset,
      loadPreset,
      deletePreset,
    },
    pagination: {
      page,
      pageSize,
      setPage: handleSetPage,
      setPageSize: handleSetPageSize,
      nextPage,
      previousPage,
    },
  };
}

// ---------------------------------------------------------------------------
// Pure helpers: equality checks and removed-column filter pruning
// ---------------------------------------------------------------------------

function sortOptionsEqual(left: SortOption[], right: SortOption[]): boolean {
  return (
    left.length === right.length &&
    left.every(
      (entry, index) =>
        entry.field === right[index].field &&
        entry.direction === right[index].direction,
    )
  );
}

function shallowFilterEqual(left: TableFilter, right: TableFilter): boolean {
  const leftKeys = Object.keys(left);
  const rightKeys = Object.keys(right);
  return (
    leftKeys.length === rightKeys.length &&
    leftKeys.every((key) => Object.is(left[key], right[key]))
  );
}

function pruneRemovedTableFilter(
  filter: TableFilter,
  removedFieldSet: ReadonlySet<string>,
): TableFilter {
  return Object.fromEntries(
    Object.entries(filter).filter(([field]) => !removedFieldSet.has(field)),
  );
}

function pruneRemovedCompoundFilter(
  filter: CompoundFilter,
  removedFieldSet: ReadonlySet<string>,
): CompoundFilter | null {
  const next: CompoundFilter = {};
  const andFilters = filter._and
    ?.map((child) => pruneRemovedAdvancedFilter(child, removedFieldSet))
    .filter((child): child is TableFilter | CompoundFilter => child !== null);
  const orFilters = filter._or
    ?.map((child) => pruneRemovedAdvancedFilter(child, removedFieldSet))
    .filter((child): child is TableFilter | CompoundFilter => child !== null);

  if (andFilters?.length) next._and = andFilters;
  if (orFilters?.length) next._or = orFilters;

  return next._and || next._or ? next : null;
}

function pruneRemovedAdvancedFilter(
  filter: TableFilter | CompoundFilter,
  removedFieldSet: ReadonlySet<string>,
): TableFilter | CompoundFilter | null {
  if (isCompoundFilter(filter)) {
    return pruneRemovedCompoundFilter(filter, removedFieldSet);
  }

  const next = pruneRemovedTableFilter(filter, removedFieldSet);
  return Object.keys(next).length > 0 ? next : null;
}

function isCompoundFilter(
  filter: TableFilter | CompoundFilter,
): filter is CompoundFilter {
  return '_and' in filter || '_or' in filter;
}
