import {
  useCallback,
  useContext,
  useEffect,
  useMemo,
  useRef,
  useState,
} from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import type { AdvancedFilter } from '@bifrostql/types';
import { BifrostContext } from '../../components/bifrost-provider';
import {
  retryUnlessExpired,
  useRetryUnlessExpired,
} from '../../utils/auth-retry';
import { canAccessUrl } from '../../utils/dom-env';
import { executeWithConfig } from '../../utils/graphql-client';
import { bifrostCacheScope, bifrostQueryKey } from '../../utils/invalidation';
import { buildFilterInput } from '../../utils/query-builder';
import {
  DB_SCHEMA_QUERY,
  dbSchemaQueryKey,
  runSchemaQuery,
  type DbSchemaQueryData,
} from '../../utils/table-schema';
import {
  DEFAULT_GROUPING_SORT,
  buildGroupMemberRequest,
  buildGroupingRequest,
  isExactScalar,
  isSummableScalar,
  readGroupingResult,
  type GroupingSort,
} from '../../utils/grid-grouping';
import type { TableRules } from '../../utils/validation';
import { keyEqualityFilter } from '../../utils/row-identity';
import {
  readFromUrl,
  writeGroupingToUrl,
  type UrlStateCodec,
} from '../../utils/url-state';
import type { DrillScope } from '../../utils/row-queries';
import type { TableQueryOptions } from '../../utils/query-builder';
import type {
  ServerGroupingConfig,
  ServerGroupingState,
} from '../use-bifrost-table.types';

export interface UseTableServerGroupingOptions {
  table: string;
  config: boolean | ServerGroupingConfig | undefined;
  /** The table's columns as the schema publishes them (types included). */
  rules: TableRules | undefined;
  /** The grid's server filter: the buckets count exactly the rows it shows. */
  filter: AdvancedFilter | undefined;
  identity: string | undefined;
  /** Why grouping cannot run here (reported as `error`, nothing sent). */
  refusal?: string | null;
  /**
   * The table's URL sync: the group-by and sum columns are read from the
   * URL once, on mount, and written back as they change (through the
   * codec, so edit-db's `gb` parameter can carry them).
   */
  urlSync?: { enabled: boolean; prefix: string; codec?: UrlStateCodec };
}

interface GroupingSelection {
  table: string;
  groupBy: string | null;
  sumBy: string | null;
  sort: GroupingSort;
}

function seed(
  table: string,
  config: boolean | ServerGroupingConfig | undefined,
  initial: { groupBy?: string; sumBy?: string } | undefined,
): GroupingSelection {
  const own = typeof config === 'object' ? config : {};
  return {
    table,
    groupBy: initial?.groupBy ?? own.groupBy ?? null,
    sumBy: initial?.sumBy ?? own.sumBy ?? null,
    sort: own.sort ?? DEFAULT_GROUPING_SORT,
  };
}

/**
 * The filter a grouped grid's buckets count by: the grid's own, plus a
 * flat-FK drill's scope (every FK column paired). A parent drill reads its
 * rows through the parent, which an aggregate cannot, so it is refused.
 */
export function drillGroupingScope(
  table: string,
  drill: DrillScope | null | undefined,
  filter: AdvancedFilter | undefined,
): { filter: AdvancedFilter | undefined; refusal: string | null } {
  if (drill === undefined) return { filter, refusal: null };
  if (drill === null || drill.kind !== 'foreignKey') {
    return {
      filter,
      refusal: `Server grouping of "${table}" needs a flat foreign-key drill scope (or none): it counts rows at the table's root.`,
    };
  }
  const scope = keyEqualityFilter(
    drill.parentRow,
    drill.parentColumns,
    drill.childColumns,
  ) as AdvancedFilter;
  return { filter: filter ? { _and: [scope, filter] } : scope, refusal: null };
}

/**
 * Server-side grouping for the table, ported from edit-db's grouped grid:
 * one `<table>Aggregate(groupBy: [col])` request counting (and optionally
 * summing) the rows the grid's filter matches, sized from the server's row
 * ceiling (`_maxQueryRows`, from the schema model `useDbSchema` caches)
 * with a cap+1 sentinel. The buckets
 * are never computed from the page of rows.
 *
 * The group-by and sum columns are checked against the table's schema
 * before any request: an unknown column (a stale URL, another table's
 * column) is ignored, and a sum column must be numeric. A new `table`
 * starts over from the configured columns.
 */
export function useTableServerGrouping({
  table,
  config,
  rules,
  filter,
  identity,
  refusal = null,
  urlSync,
}: UseTableServerGroupingOptions): ServerGroupingState | null {
  const enabled = config !== undefined && config !== false;
  const syncEnabled = enabled && urlSync?.enabled === true && canAccessUrl();
  const [selection, setSelection] = useState<GroupingSelection>(() => {
    if (!syncEnabled) return seed(table, config, undefined);
    const fromUrl = readFromUrl(urlSync.prefix, urlSync.codec);
    return seed(table, config, {
      groupBy: fromUrl.groupBy,
      sumBy: fromUrl.groupSum,
    });
  });
  // A new table starts over: another table's column is never grouped by.
  const tableChanged = selection.table !== table;
  const current = tableChanged ? seed(table, config, undefined) : selection;
  if (tableChanged) setSelection(current);

  const columnType = useCallback(
    (name: string | null): string | undefined => {
      if (name === null) return undefined;
      const column = rules?.columns.find((c) => c.graphQlName === name);
      return column ? (column.paramType ?? '') : undefined;
    },
    [rules],
  );
  const groupByType = columnType(current.groupBy);
  const groupBy = enabled && groupByType !== undefined ? current.groupBy : null;
  const sumByType = columnType(current.sumBy);
  const sumBy =
    groupBy !== null && sumByType !== undefined && isSummableScalar(sumByType)
      ? current.sumBy
      : null;

  // The grouping read: the server's row ceiling first (from the schema
  // model, read once and cached as `useDbSchema` reads it), then the
  // aggregate sized under it. Nothing touches the model until a column is
  // chosen, so an ungrouped table sends no full-schema read.
  const config_ = useContext(BifrostContext);
  if (!config_) {
    throw new Error('useBifrostTable must be used within a BifrostProvider');
  }
  const queryClient = useQueryClient();
  const scope = bifrostCacheScope(config_);
  const filterInput = useMemo(
    () => (filter ? buildFilterInput(filter) : undefined),
    [filter],
  );
  const active = groupBy !== null && !refusal;
  const queryKey = bifrostQueryKey(
    scope,
    `query GridGrouping { ${table}Aggregate }`,
    { groupBy, sumBy, filter: filterInput },
    identity ?? '',
  );
  const retry = useRetryUnlessExpired(queryKey);
  const answer = useQuery({
    queryKey,
    retry,
    queryFn: async ({ signal }) => {
      const modelKey = dbSchemaQueryKey(scope, identity);
      const model = await queryClient.fetchQuery<DbSchemaQueryData>({
        queryKey: modelKey,
        retry: retryUnlessExpired(queryClient, modelKey),
        queryFn: ({ signal: own }) =>
          runSchemaQuery<DbSchemaQueryData>(
            config_,
            DB_SCHEMA_QUERY,
            undefined,
            own,
          ),
        staleTime: Infinity,
      });
      const request = buildGroupingRequest(table, groupBy!, {
        sumBy,
        filter,
        maxQueryRows: model._maxQueryRows ?? undefined,
      });
      const data = await executeWithConfig<unknown>(
        config_,
        request.query,
        request.variables,
        { signal },
      );
      return { request, data };
    },
    // Old buckets are never carried into a new grouping: a summary labelled
    // with the new column but counted for the old one is worse than a wait.
    enabled: active,
  });

  const exactKeys = isExactScalar(groupByType);
  const result = useMemo(
    () =>
      answer.data
        ? readGroupingResult(
            answer.data.data,
            answer.data.request,
            current.sort,
            exactKeys,
          )
        : { rows: [], truncated: false },
    [answer.data, current.sort, exactKeys],
  );

  const setGroupBy = useCallback(
    (column: string | null) =>
      setSelection((prev) => ({
        ...prev,
        groupBy: column,
        // A measure means something only beside a grouping key.
        sumBy: column === null ? null : prev.sumBy,
      })),
    [],
  );
  const setSumBy = useCallback(
    (column: string | null) =>
      setSelection((prev) => ({ ...prev, sumBy: column })),
    [],
  );
  const setSort = useCallback(
    (sort: GroupingSort) => setSelection((prev) => ({ ...prev, sort })),
    [],
  );
  // The chosen columns follow into the URL, as the user picked them (a
  // column the schema refused stays out of the request, not the link).
  const syncPrefix = urlSync?.prefix ?? '';
  const syncCodec = urlSync?.codec;
  const written = useRef<string | null>(null);
  useEffect(() => {
    if (!syncEnabled) return;
    const next = JSON.stringify([current.groupBy, current.sumBy]);
    if (written.current === null) {
      // Mount: the URL already says what was read from it.
      written.current = next;
      return;
    }
    if (written.current === next) return;
    written.current = next;
    writeGroupingToUrl(
      { groupBy: current.groupBy, groupSum: current.sumBy },
      syncPrefix,
      syncCodec,
    );
  }, [syncEnabled, syncPrefix, syncCodec, current.groupBy, current.sumBy]);

  const memberRequest = useCallback(
    (value: unknown, options: TableQueryOptions = {}) => {
      if (groupBy === null) {
        throw new Error(`No grouping column is selected for "${table}".`);
      }
      return buildGroupMemberRequest(table, groupBy, value, {
        ...options,
        filter:
          filter && options.filter
            ? { _and: [filter, options.filter] }
            : (options.filter ?? filter),
      });
    },
    [table, groupBy, filter],
  );

  if (!enabled) return null;
  const error = refusal ? new Error(refusal) : answer.error;
  return {
    groupBy,
    sumBy,
    sort: current.sort,
    setGroupBy,
    setSumBy,
    setSort,
    rows: result.rows,
    truncated: result.truncated,
    loading: active && answer.isLoading,
    error: groupBy === null ? null : error,
    memberRequest,
  };
}
