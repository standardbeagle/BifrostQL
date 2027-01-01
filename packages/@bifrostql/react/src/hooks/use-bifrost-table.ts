import { useMemo } from 'react';
import type { TableFilter } from '../types';
import { usePolicy } from './use-policy';
import {
  resolveClientSideFilterConfig,
  resolveClientSideSortConfig,
  resolveUrlSyncConfig,
} from '../utils/table-option-resolvers';
import { mergeFiltersForQuery } from '../utils/table-client-ops';
import { andFilters } from '../utils/table-search';
import { useTableSearchFilter } from './internal/use-table-search-filter';
import { resolveAllowedPageSizes } from '../utils/page-size';
import { useTableA11y } from './internal/use-table-a11y';
import { useTableColumnManagement } from './internal/use-table-column-management';
import { useTableData } from './internal/use-table-data';
import { useTableEditing } from './internal/use-table-editing';
import { useTableExpansion } from './internal/use-table-expansion';
import { useTableExport } from './internal/use-table-export';
import { useTableFetchAll } from './internal/use-table-fetch-all';
import { useTableExportSource } from './internal/use-table-export-source';
import {
  drillGroupingScope,
  useTableServerGrouping,
} from './internal/use-table-server-grouping';
import {
  rowsScopeKey,
  useTableRowsQuery,
} from './internal/use-table-rows-query';
import { useTableSearch } from './internal/use-table-search';
import { useTableQueryState } from './internal/use-table-query-state';
import { useTableSortMembers } from './internal/use-table-sort-members';
import { sortMemberStem } from '../utils/query-builder';
import { useTableResponsive } from './internal/use-table-responsive';
import { useTableSelection } from './internal/use-table-selection';
import { useVirtualScroll } from './internal/use-table-virtual-scroll';
import { useTableRowKey } from './internal/use-table-row-key';
import { rowCapability } from '../utils/row-capability';
import { rowKeyColumnList } from '../utils/row-identity';
import type { SelectionEntry } from '../utils/selection';
import type { CompoundFilter } from '../types';
import type {
  AggregateConfig,
  GroupByConfig,
  RowCapability,
  TableServerQuery,
  UseBifrostTableOptions,
  UseBifrostTableResult,
} from './use-bifrost-table.types';

export type * from './use-bifrost-table.types';

// Shared frozen defaults. A `= []` / `= {}` default parameter allocates a new
// value on every render, and these feed effect dependency arrays (notably the
// popstate listener in useTableQueryState) — a fresh identity each render tore
// the listener down and re-added it on every single render. The sort default
// is `readonly never[]` so the one shared instance satisfies every
// `SortOptionFor<T>` instantiation without a cast.
const NO_DEFAULT_SORT: readonly never[] = [];
const NO_DEFAULT_FILTER: TableFilter = {};
// Frozen at runtime so an accidental in-place mutation of a shared default
// fails loudly instead of leaking into every table on the page.
Object.freeze(NO_DEFAULT_SORT);
Object.freeze(NO_DEFAULT_FILTER);

/**
 * All-in-one headless table state management hook.
 *
 * Provides sorting, filtering, pagination, row selection, column management,
 * URL synchronization, computed columns, aggregates, inline editing, export,
 * accessibility (ARIA), responsive breakpoints, virtual scrolling, and
 * debounced search.
 *
 * Internally uses {@link useBifrost} for data fetching and composes a set
 * of focused feature hooks (see `hooks/internal/`); this function is a thin
 * orchestrator that wires their shared state together.
 *
 * Must be used within a {@link BifrostProvider}.
 *
 * @typeParam T - The row data type.
 * @param options - Table configuration including table name, columns, and feature flags.
 * @returns A comprehensive state object with all table features.
 *
 * @example
 * ```tsx
 * const table = useBifrostTable<User>({
 *   table: 'users',
 *   columns: [
 *     { field: 'id', header: 'ID', sortable: true },
 *     { field: 'name', header: 'Name', sortable: true, filterable: true },
 *   ],
 *   fields: ['id', 'name', 'email'],
 *   pagination: { pageSize: 25 },
 *   defaultSort: [{ field: 'name', direction: 'asc' }],
 *   urlSync: true,
 * });
 * ```
 */
export function useBifrostTable<T = Record<string, unknown>>(
  // NoInfer: the row type is opt-in via the explicit type argument; without it
  // TS would reverse-infer T from `fields` literals at untyped call sites.
  options: UseBifrostTableOptions<NoInfer<T>>,
): UseBifrostTableResult<T> {
  const {
    table,
    columns,
    fields: fieldsProp,
    pagination: paginationConfig,
    defaultSort = NO_DEFAULT_SORT,
    defaultFilter = NO_DEFAULT_FILTER,
    filter: controlledFilter,
    multiSort = false,
    clientSideSort: clientSideSortProp,
    clientSideFilter: clientSideFilterProp,
    filterDebounceMs = 300,
    rowKey: rowKeyProp,
    urlSync,
    localStorage: localStorageConfig,
    aggregates: aggregateConfigs,
    groupBy: groupByConfig,
    expandable = false,
    childQuery,
    editable = 'auto',
    identity,
    validateSchema = true,
    autoSave = false,
    onRowUpdate,
    onBatchSave,
    onSaveError,
    columnManagement: columnManagementConfig,
    visibleColumns: visibleColumnsProp,
    onVisibleColumnsChange,
    export: exportConfig,
    tableLabel,
    responsiveColumns,
    breakpoints: breakpointsProp,
    virtualScroll: virtualScrollConfig,
    searchDebounceMs = 300,
    searchFields,
    searchVia,
    keepPreviousRows = true,
    drill: drillProp,
    serverGrouping: serverGroupingConfig,
    ...bifrostOptions
  } = options;

  // A drill scope written inline is a new object every render: key it on
  // its contents, so the request and the selection's result set hold still.
  const drillKey =
    drillProp === undefined ? 'none' : rowsScopeKey(table, drillProp);
  // eslint-disable-next-line react-hooks/exhaustive-deps
  const drill = useMemo(() => drillProp, [drillKey]);

  const syncConfig = resolveUrlSyncConfig(urlSync);
  const clientSortConfig = resolveClientSideSortConfig(clientSideSortProp);
  const clientFilterConfig =
    resolveClientSideFilterConfig(clientSideFilterProp);
  const initialPageSize = paginationConfig?.pageSize ?? 25;
  const pageSizeOptions = paginationConfig?.pageSizeOptions;
  // Keyed on the options' contents, not the array's identity: callers pass a new literal each render.
  const pageSizeOptionsKey = pageSizeOptions?.join(',');
  const allowedPageSizes = useMemo(
    () => resolveAllowedPageSizes(pageSizeOptions, initialPageSize),
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [pageSizeOptionsKey, initialPageSize],
  );

  // A dotted column (`clients.name`) sorts by the server's
  // `<link>__<column>` member, so it is offered only when the table's sort
  // enum has one: one level through a to-one link, a published column.
  // A dotted `defaultSort` entry needs no column: `pins.exists` sends the
  // server's `pins__exists` member (rows with a related row the caller can
  // read), e.g. after the group field so those rows lead each group.
  const wantsNestedSort =
    columns.some((c) => c.sortable && c.field.split('.').length === 2) ||
    defaultSort.some((s) => s.field.split('.').length === 2);
  const sortMembers = useTableSortMembers(table, wantsNestedSort);
  const canSortNested = useMemo(
    () => (field: string) => {
      if (!sortMembers || field.split('.').length !== 2) return false;
      try {
        return sortMembers.has(`${sortMemberStem(field)}_asc`);
      } catch {
        return false;
      }
    },
    [sortMembers],
  );

  const queryState = useTableQueryState({
    canSortNested,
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
  });
  const {
    sort,
    debouncedFilters,
    compoundFilter,
    page,
    pageSize,
    activeFilterCount,
  } = queryState;

  // One policy document per table per identity, shared through the query
  // cache with every other usePolicy(table, { identity }) in the tree. It
  // also carries the table's primary key, used when no rowKey is passed.
  const policy = usePolicy(table, { identity });

  // Row identity (selection, expansion, editing) reads the key columns off
  // each row, so the key (the caller's rowKey, else the schema's primary
  // key) is always selected even when no displayed column names it. There
  // is no 'id' guess: a table without a key is identified by row index.
  const knownKeyColumns: readonly string[] | undefined =
    rowKeyProp !== undefined
      ? rowKeyColumnList(rowKeyProp)
      : policy.primaryKeys;
  const explicitKeyColumns = knownKeyColumns?.join('\u0000') ?? '';
  // A column the page has hidden (`visibleColumns`) is not selected: what
  // only that column reads is not fetched until it is shown again. A field a
  // client-side operation reads (sort, filter, grouping, an aggregate) stays
  // selected while that operation needs it, though the column is not shown.
  const shownKey = visibleColumnsProp?.join('\u0000');
  const localFields =
    shownKey === undefined
      ? []
      : localOperationFields({
          sort: clientSortConfig.enabled ? sort : [],
          filters: clientFilterConfig.enabled ? debouncedFilters : {},
          compound: clientFilterConfig.enabled ? compoundFilter : null,
          groupBy: groupByConfig,
          aggregates: aggregateConfigs,
        });
  // `null`: an operation reads whole rows, so every column stays selected.
  const localKey = localFields && localFields.join('\u0000');
  const { selectedColumns, hiddenEntries } = useMemo(() => {
    const none: readonly SelectionEntry[] = [];
    if (shownKey === undefined || localKey === null) {
      return { selectedColumns: columns, hiddenEntries: none };
    }
    const local = localKey === '' ? [] : localKey.split('\u0000');
    const kept = new Set([
      ...(shownKey === '' ? [] : shownKey.split('\u0000')),
      ...local,
    ]);
    return {
      selectedColumns: columns.filter((c) => kept.has(c.field)),
      // A field can also come from another column's `selection` (the
      // `client_id` an FK label block reads): keep the entries supplying it.
      hiddenEntries: columns
        .filter((c) => !c.computed && !kept.has(c.field))
        .flatMap((c) => c.selection ?? [])
        .filter((entry) => local.some((field) => suppliesField(entry, field))),
    };
  }, [columns, shownKey, localKey]);
  const columnFields = useMemo<readonly SelectionEntry[]>(() => {
    // A column with its own `selection` (an FK label block, a multi-join
    // preview) is read through it; its `field` is the path the cell reads.
    const own: readonly SelectionEntry[] =
      fieldsProp ??
      selectedColumns
        .filter((c) => !c.computed && !c.selection)
        .map((c) => c.field);
    const selected = [
      ...selectedColumns.flatMap((c) =>
        c.computed ? [] : (c.selection ?? []),
      ),
      ...hiddenEntries,
    ];
    return selected.length === 0 ? own : [...own, ...selected];
  }, [fieldsProp, selectedColumns, hiddenEntries]);
  const fields = useMemo(() => {
    const base = columnFields;
    if (explicitKeyColumns === '') return base;
    const missing = explicitKeyColumns
      .split('\u0000')
      .filter((k) => !base.includes(k));
    return missing.length === 0 ? base : [...base, ...missing];
  }, [columnFields, explicitKeyColumns]);

  // A sort restored from the URL, storage or `defaultSort` may name a dotted
  // field the server cannot sort by (or not yet known to): hold it back
  // rather than send a member the server's enum does not have. A dotted
  // field the enum has is sent whether or not a column shows it, so a
  // `defaultSort` can order by a sort-only member such as `pins.exists`.
  const canSort = queryState.sorting.canSort;
  const sendableSort = useMemo(
    () =>
      sort.filter(
        (s) =>
          !s.field.includes('.') || canSort(s.field) || canSortNested(s.field),
      ),
    [sort, canSort, canSortNested],
  );
  const serverSort =
    !clientSortConfig.enabled && sendableSort.length > 0
      ? sendableSort
      : undefined;

  const {
    term: searchTerm,
    via,
    searchFilter,
  } = useTableSearchFilter({
    table,
    searchDebounceMs,
    searchFields,
    searchVia,
    rowKey: knownKeyColumns,
    setPage: queryState.pagination.setPage,
    urlSync: syncConfig,
  });

  const serverFilter = useMemo(() => {
    const own = clientFilterConfig.enabled
      ? undefined
      : mergeFiltersForQuery(debouncedFilters, compoundFilter);
    // The search always runs on the server: searchVia's keys exist only there.
    return andFilters(own, searchFilter);
  }, [
    debouncedFilters,
    compoundFilter,
    clientFilterConfig.enabled,
    searchFilter,
  ]);

  // The query minus paging, for reads of every match (export-all).
  const serverQuery = useMemo<TableServerQuery>(
    () => ({ filter: serverFilter, sort: serverSort, fields }),
    [serverFilter, serverSort, fields],
  );

  // The internal fetch runs in the untyped field-name space: sort/filter state
  // also carries computed-column keys that are not on the row type. The row
  // shape is asserted back to T at the single hand-off below.
  const pageQuery = useMemo(
    () => ({
      fields,
      filter: serverFilter,
      sort: serverSort,
      pagination: { limit: pageSize, offset: page * pageSize },
    }),
    [fields, serverFilter, serverSort, pageSize, page],
  );
  // Keep the rows on screen while the next page, sort or filter loads, as
  // edit-db's grid does, but never another table's (or drill parent's) rows.
  const queryResult = useTableRowsQuery({
    table,
    drill,
    query: pageQuery,
    columnFields,
    keepPreviousRows,
    bifrostOptions,
  });

  // Whether the caller wants edits at all; the server then decides where.
  const wantsEditing =
    editable === 'auto' ? Boolean(onRowUpdate ?? onBatchSave) : editable;
  const tableEditable = wantsEditing && policy.can('update');
  // Only a column the projection names readable:false is withheld. While
  // loading, on error, and for a table the server does not project, nothing
  // is masked — the cells show what the data query returned, which is all the
  // caller has. A column the projection never names (a client computed
  // column, an alias) is not policy's to withhold either.
  const isColumnMasked = (field: string): boolean =>
    policy.hasColumn(field) && !policy.readable(field);

  const { dataWithComputed, computedAggregates, formattedAggregates, groups } =
    useTableData<T>({
      rawData: queryResult.data as T[] | undefined,
      columns,
      sort,
      debouncedFilters,
      compoundFilter,
      clientSortConfig,
      clientFilterConfig,
      aggregateConfigs,
      groupByConfig,
    });

  const dataAsRecords = dataWithComputed as Record<string, unknown>[];

  const { rowKey, keyless, keyPending, rowId, sameRow, writeRefusal } =
    useTableRowKey({
      table,
      explicit: rowKeyProp,
      schemaKeys: policy.primaryKeys,
      data: dataWithComputed,
    });
  const rowCan = (row: T, action: RowCapability): boolean => {
    // A keyless table (or one whose key is not read yet) takes no keyed
    // write: nothing would target this one row.
    if (writeRefusal !== null) return false;
    const allowed = rowCapability(row, action) ?? policy.can(action);
    return action === 'update' ? wantsEditing && allowed : allowed;
  };

  // The rows the query matches, whatever page shows them: column filters,
  // the compound filter and the search (with searchVia's keys). A change
  // clears the selection; paging and sorting do not.
  const resultSetKey = useMemo(
    () =>
      JSON.stringify(
        [
          debouncedFilters,
          compoundFilter,
          searchFilter,
          // Another drill parent is another set of rows.
          rowsScopeKey(table, drill),
        ],
        (_k, v) => (typeof v === 'bigint' ? `${v}n` : v),
      ),
    [debouncedFilters, compoundFilter, searchFilter, table, drill],
  );
  const { selection, toggleRow } = useTableSelection<T>(sameRow, resultSetKey);

  const { expansion, expandedRows } = useTableExpansion({
    expandable,
    childQuery,
    rowKey,
    parentDataUpdatedAt: queryResult.dataUpdatedAt,
  });

  const { columnManagement, visibleColumns, columnOrder } =
    useTableColumnManagement({
      columns,
      data: dataAsRecords,
      localStorageConfig,
      config: columnManagementConfig,
      controlledVisible: visibleColumnsProp,
      onVisibleColumnsChange,
    });

  // The client-side half of the list's query, applied to fetched rows too.
  const clientFilter = useMemo(
    () =>
      clientFilterConfig.enabled
        ? { filters: debouncedFilters, compound: compoundFilter }
        : null,
    [clientFilterConfig.enabled, debouncedFilters, compoundFilter],
  );
  const exportSource = useTableExportSource({
    table,
    drill,
    serverQuery,
    rowKey,
  });
  const fetchAll = useTableFetchAll({
    source: exportSource,
    columns,
    maxRows: exportConfig?.maxRows,
    pageSize: exportConfig?.pageSize,
    identity,
    clientFilter,
    clientSort: clientSortConfig.enabled ? sort : null,
  });

  const exportState = useTableExport({
    columnOrder,
    visibleColumns,
    columns,
    data: dataAsRecords,
    exportConfig,
    table,
    fetchAll,
  });

  const {
    editing,
    editableColumnSet,
    editingCell,
    startEditing,
    cancelEditing,
  } = useTableEditing<T>({
    columns,
    // Column-level: which columns take an edit on a row that may be updated.
    // The table/row permission is applied per row through `rowCan`.
    editable: wantsEditing,
    // A key names the row a write goes to, so no write changes it.
    writable: (field) =>
      policy.writable(field) && !policy.primaryKeys?.includes(field),
    data: dataWithComputed,
    rowKey,
    rowId,
    writeRefusal,
    autoSave,
    onRowUpdate,
    onBatchSave,
    onSaveError,
    refetch: queryResult.refetch,
    rules: validateSchema ? policy.rules : undefined,
  });

  const a11y = useTableA11y<T>({
    sort,
    columns,
    activeFilterCount,
    data: dataWithComputed,
    visibleColumns,
    isCellEditable: (row, field) =>
      editableColumnSet.has(field) && (!row || rowCan(row, 'update')),
    rowKey,
    rowId,
    selectedRows: selection.selectedRows,
    expandedRows,
    editingCell,
    tableLabel,
    table,
    startEditing,
    cancelEditing,
    toggleRow,
  });

  const responsive = useTableResponsive<T>({
    breakpointsProp,
    responsiveColumns,
    visibleColumns,
    columns,
    rowKey,
    rowId,
    data: dataWithComputed,
  });

  const virtualScroll = useVirtualScroll({
    config: virtualScrollConfig,
    data: dataAsRecords,
  });

  // The buckets count the rows the grid shows: inside a flat-FK drill that
  // is the FK scope too. A parent drill has no root filter to count by.
  const groupingScope = useMemo(
    () => drillGroupingScope(table, drill, serverFilter),
    [table, drill, serverFilter],
  );
  const serverGrouping = useTableServerGrouping({
    table,
    config: serverGroupingConfig,
    rules: policy.rules,
    filter: groupingScope.filter,
    refusal: groupingScope.refusal,
    identity,
    urlSync: syncConfig,
  });

  const search = useTableSearch({
    term: searchTerm,
    isLoading: queryResult.isLoading,
    dataLength: dataWithComputed.length,
    truncated: via.truncated,
    viaError: via.error,
  });

  return {
    data: dataWithComputed,
    columns,
    sorting: queryState.sorting,
    filters: queryState.filtersApi,
    pagination: queryState.pagination,
    selection,
    aggregates: computedAggregates,
    formattedAggregates,
    groups,
    expansion,
    columnManagement,
    editing,
    editable: tableEditable && writeRefusal === null,
    policy,
    rowCan,
    isColumnMasked,
    export: exportState,
    serverQuery,
    a11y,
    responsive,
    virtualScroll,
    search,
    totalRows: queryResult.total,
    loading: queryResult.isLoading,
    isPlaceholderData: queryResult.isPlaceholderData,
    serverGrouping,
    rowKey,
    keyless,
    keyPending,
    rowId,
    error: queryResult.error,
    refetch: queryResult.refetch,
  };
}

/**
 * The fields the table's client-side operations read from each row: the
 * sort keys, every field a filter or compound filter names, the group field
 * and its aggregates, and the table's aggregates. Sorted, for a stable key.
 * `null` when a custom reducer with no `field` reads whole rows.
 */
function localOperationFields({
  sort,
  filters,
  compound,
  groupBy,
  aggregates,
}: {
  sort: readonly { field: string }[];
  filters: TableFilter;
  compound: CompoundFilter | null;
  groupBy: GroupByConfig | undefined;
  aggregates: Record<string, AggregateConfig> | undefined;
}): string[] | null {
  const fields = new Set<string>();
  let wholeRows = false;
  for (const entry of sort) fields.add(entry.field);
  const walk = (filter: TableFilter | CompoundFilter) => {
    for (const [key, value] of Object.entries(filter)) {
      if ((key === '_and' || key === '_or') && Array.isArray(value)) {
        for (const child of value) walk(child as TableFilter | CompoundFilter);
      } else {
        fields.add(key);
      }
    }
  };
  walk(filters);
  if (compound) walk(compound);
  const addAggregates = (configs: Record<string, AggregateConfig>) => {
    for (const config of Object.values(configs)) {
      // The built-in count is the number of rows; it reads no field.
      if (config.fn === 'count') continue;
      if (config.field) fields.add(config.field);
      else if (typeof config.fn === 'function') wholeRows = true;
    }
  };
  if (groupBy) {
    fields.add(groupBy.field);
    addAggregates(groupBy.aggregates);
  }
  if (aggregates) addAggregates(aggregates);
  return wholeRows ? null : [...fields].sort();
}

/** Whether a selection entry puts `path` (or fields under it) on the row. */
function suppliesField(entry: SelectionEntry, path: string): boolean {
  if (typeof entry === 'string') {
    return entry === path || entry.startsWith(`${path}.`);
  }
  const key = entry.alias ?? entry.name;
  if (path === key) return true;
  if (!path.startsWith(`${key}.`)) return false;
  const rest = path.slice(key.length + 1);
  return (entry.fields ?? []).some((child) => suppliesField(child, rest));
}
