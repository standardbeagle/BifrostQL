import {
  useCallback,
  useContext,
  useEffect,
  useMemo,
  useRef,
  useState,
} from 'react';
import { useQueries, useQueryClient } from '@tanstack/react-query';
import type { QueryKey } from '@tanstack/react-query';
import { BifrostContext } from '../../components/bifrost-provider';
import { executeGraphQL } from '../../utils/graphql-client';
import { bifrostQueryKey } from '../../utils/invalidation';
import {
  buildGraphqlQuery,
  type GraphqlRequest,
} from '../../utils/query-builder';
import {
  keyEqualityFilter,
  type RowKeyColumns,
} from '../../utils/row-identity';
import type {
  ChildQueryConfig,
  ChildRowData,
  ExpansionState,
} from '../use-bifrost-table.types';
import type { AdvancedFilter, PagedResult } from '../../types';

export interface UseTableExpansionOptions {
  expandable: boolean;
  childQuery: ChildQueryConfig | undefined;
  rowKey: RowKeyColumns;
  /**
   * When the parent rows last arrived (TanStack's `dataUpdatedAt`). Each
   * later arrival — a refetch, an invalidation, a write elsewhere — marks
   * every child read stale too, so expanded rows refresh with their parent.
   */
  parentDataUpdatedAt?: number;
}

export interface UseTableExpansionResult {
  expansion: ExpansionState;
  expandedRows: Set<string>;
}

/** The child read serving one or more expanded rows. */
interface ChildRead {
  queryKey: QueryKey;
  request: GraphqlRequest;
}

type ChildAnswer = Record<string, PagedResult | undefined>;

const NO_ROWS: ChildRowData = { data: null, loading: false, error: null };

/**
 * Owns row-expansion state plus the reads of child/detail rows for expanded
 * parents. Each child read is a TanStack query under the shared bifrost key
 * scheme, so a write that invalidates the child table, and every refetch of
 * the parent rows, refreshes the expanded rows' children.
 */
export function useTableExpansion({
  expandable,
  childQuery,
  rowKey,
  parentDataUpdatedAt = 0,
}: UseTableExpansionOptions): UseTableExpansionResult {
  const bifrostConfig = useContext(BifrostContext);
  const queryClient = useQueryClient();
  const [expandedRows, setExpandedRows] = useState<Set<string>>(new Set());
  // rowId -> the read that serves it. A row is read once and then kept fresh
  // by the query cache; `clearChildCache` forgets it.
  const [reads, setReads] = useState<Map<string, ChildRead>>(new Map());
  // A row whose read could not be built (mismatched key columns, a missing
  // parent value) carries the reason instead of a guessed read.
  const [setupErrors, setSetupErrors] = useState<Map<string, Error>>(new Map());

  const toggleExpand = useCallback(
    (rowId: string) => {
      if (!expandable) return;
      setExpandedRows((prev) => {
        const next = new Set(prev);
        if (next.has(rowId)) {
          next.delete(rowId);
        } else {
          next.add(rowId);
        }
        return next;
      });
    },
    [expandable],
  );

  const expandAll = useCallback(
    (rowIds: string[]) => {
      if (!expandable) return;
      setExpandedRows(new Set(rowIds));
    },
    [expandable],
  );

  const collapseAll = useCallback(() => {
    setExpandedRows(new Set());
  }, []);

  const endpoint = bifrostConfig?.endpoint;

  const fetchChildData = useCallback(
    (rowId: string, parentRow: Record<string, unknown>) => {
      if (!childQuery || endpoint === undefined) return;

      // Join every key column. A composite parent key matched on one column
      // would load other parents' children; a mismatched column count or a
      // missing parent value is reported on the row instead of guessed.
      const parentKeyField = childQuery.parentKeyField ?? rowKey;
      const childFilterField = childQuery.childFilterField ?? parentKeyField;
      let childFilter: AdvancedFilter;
      try {
        childFilter = keyEqualityFilter(
          parentRow,
          parentKeyField,
          childFilterField,
        ) as AdvancedFilter;
      } catch (err) {
        setSetupErrors((prev) =>
          new Map(prev).set(
            rowId,
            err instanceof Error ? err : new Error(String(err)),
          ),
        );
        return;
      }

      const request = buildGraphqlQuery(childQuery.table, {
        fields: childQuery.fields,
        filter: childFilter,
      });
      const existing = reads.get(rowId);
      if (existing) {
        // Expanding a row whose read failed tries it again.
        if (queryClient.getQueryState(existing.queryKey)?.status === 'error') {
          void queryClient.refetchQueries({
            queryKey: existing.queryKey,
            exact: true,
          });
        }
        return;
      }
      setReads((prev) => {
        if (prev.has(rowId)) return prev;
        return new Map(prev).set(rowId, {
          queryKey: bifrostQueryKey(endpoint, request.query, request.variables),
          request,
        });
      });
      setSetupErrors((prev) => {
        if (!prev.has(rowId)) return prev;
        const next = new Map(prev);
        next.delete(rowId);
        return next;
      });
    },
    [childQuery, endpoint, rowKey, reads, queryClient],
  );

  const readList = useMemo(() => [...reads.entries()], [reads]);
  const results = useQueries({
    queries: readList.map(([, read]) => ({
      queryKey: read.queryKey,
      queryFn: ({ signal }: { signal: AbortSignal }) => {
        if (!bifrostConfig) {
          throw new Error(
            'useBifrostTable must be used within a BifrostProvider',
          );
        }
        return executeGraphQL<ChildAnswer>(
          bifrostConfig.endpoint,
          bifrostConfig.headers ?? {},
          read.request.query,
          read.request.variables,
          signal,
          bifrostConfig.getToken,
          {
            refreshToken: bifrostConfig.refreshToken,
            onSessionExpired: bifrostConfig.onSessionExpired,
          },
        );
      },
      // A failed child read is reported on its row; expanding it again
      // retries, rather than a backoff running behind a spinner.
      retry: false,
    })),
  });

  const childTable = childQuery?.table;
  const getChildData = useCallback(
    (rowId: string): ChildRowData => {
      const setupError = setupErrors.get(rowId);
      if (setupError) return { data: null, loading: false, error: setupError };
      const index = readList.findIndex(([id]) => id === rowId);
      if (index === -1) return NO_ROWS;
      const result = results[index];
      if (!result) return NO_ROWS;
      const data =
        result.data && childTable !== undefined
          ? ((result.data[childTable]?.data as unknown[] | undefined) ?? [])
          : null;
      return {
        data,
        loading: result.isLoading,
        error: result.error ?? null,
      };
    },
    [setupErrors, readList, results, childTable],
  );

  const isChildLoading = useCallback(
    (rowId: string): boolean => getChildData(rowId).loading,
    [getChildData],
  );

  const childErrorFn = useCallback(
    (rowId: string): Error | null => getChildData(rowId).error,
    [getChildData],
  );

  const clearChildCache = useCallback(
    (rowId?: string) => {
      // Scoped clear: only this row's read. Wiping every read here would
      // drop other rows' in-flight spinners and unread error messages.
      const one = rowId === undefined ? undefined : reads.get(rowId);
      const forgotten =
        rowId === undefined ? [...reads.values()] : one ? [one] : [];
      const kept =
        rowId === undefined
          ? new Map<string, ChildRead>()
          : new Map([...reads].filter(([id]) => id !== rowId));
      const stillUsed = new Set(kept.values());
      for (const read of forgotten) {
        if (stillUsed.has(read)) continue;
        void queryClient.cancelQueries({
          queryKey: read.queryKey,
          exact: true,
        });
        queryClient.removeQueries({ queryKey: read.queryKey, exact: true });
      }
      if (forgotten.length > 0) setReads(kept);
      setSetupErrors((prev) => {
        if (rowId === undefined) return prev.size === 0 ? prev : new Map();
        if (!prev.has(rowId)) return prev;
        const next = new Map(prev);
        next.delete(rowId);
        return next;
      });
    },
    [queryClient, reads],
  );

  // Children follow their parent: every later arrival of the parent rows
  // marks the child reads stale, and the observed ones refetch.
  const lastParentUpdateRef = useRef(parentDataUpdatedAt);
  useEffect(() => {
    const previous = lastParentUpdateRef.current;
    lastParentUpdateRef.current = parentDataUpdatedAt;
    if (previous === 0 || previous === parentDataUpdatedAt) return;
    for (const read of new Set(reads.values())) {
      void queryClient.invalidateQueries({
        queryKey: read.queryKey,
        exact: true,
      });
    }
  }, [parentDataUpdatedAt, queryClient, reads]);

  return {
    expansion: {
      expandedRows,
      toggleExpand,
      expandAll,
      collapseAll,
      getChildData,
      fetchChildData,
      isChildLoading,
      childError: childErrorFn,
      clearChildCache,
    },
    expandedRows,
  };
}
