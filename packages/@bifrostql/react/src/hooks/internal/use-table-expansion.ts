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
import type { BifrostConfig } from '../../types';
import { executeGraphQL } from '../../utils/graphql-client';
import { bifrostQueryKey } from '../../utils/invalidation';
import type { GraphqlRequest } from '../../utils/query-builder';
import type { RowKeyColumns } from '../../utils/row-identity';
import {
  buildChildBatchRequest,
  buildChildRowRequest,
  groupChildRows,
  isChildReadTruncated,
  keyTupleId,
  resolveChildJoin,
  type ChildJoin,
} from '../../utils/child-query';
import type {
  ChildQueryConfig,
  ChildRowData,
  ExpansionState,
} from '../use-bifrost-table.types';
import type { PagedResult } from '../../types';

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

/** A child read: one parent's children, or a batch of parents'. */
interface ChildRead {
  queryKey: QueryKey;
  request: GraphqlRequest;
  join: ChildJoin;
  /** Set on a batch read: each parent's key tuple and its own read. */
  batch?: {
    parentKeys: Map<string, string>;
    /** Used instead of the batch when the batch hits its cap. */
    perRow: Map<string, ChildRead>;
  };
}

type ChildAnswer = Record<string, PagedResult | undefined>;

interface ReadResult {
  data: ChildAnswer | undefined;
  isLoading: boolean;
  error: Error | null;
}

const NO_ROWS: ChildRowData = {
  data: null,
  loading: false,
  error: null,
  truncated: false,
};

function childEnvelope(read: ChildRead, data: ChildAnswer | undefined) {
  const envelope = data?.[read.join.table];
  const rows = (envelope?.data ?? []) as Record<string, unknown>[];
  return {
    rows,
    truncated: isChildReadTruncated(
      rows.length,
      envelope?.total,
      read.join.limit,
    ),
  };
}

function runChildRead(
  config: BifrostConfig | null,
  read: ChildRead,
  signal: AbortSignal,
) {
  if (!config) {
    throw new Error('useBifrostTable must be used within a BifrostProvider');
  }
  return executeGraphQL<ChildAnswer>(
    config.endpoint,
    config.headers ?? {},
    read.request.query,
    read.request.variables,
    signal,
    config.getToken,
    {
      refreshToken: config.refreshToken,
      onSessionExpired: config.onSessionExpired,
    },
  );
}

/**
 * Owns row-expansion state plus the reads of child/detail rows for expanded
 * parents. Each child read is a TanStack query under the shared bifrost key
 * scheme, so a write that invalidates the child table, and every refetch of
 * the parent rows, refreshes the expanded rows' children.
 *
 * `fetchChildDataForRows` reads many parents' children in one request and
 * splits the answer by key. Every read asks for one row past its `limit`:
 * a batch that hits it falls back to one read per parent, and a single
 * parent's read that hits it reports `truncated` on the row.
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

  const fetchChildDataForRows = useCallback(
    (rows: ReadonlyArray<{ rowId: string; row: Record<string, unknown> }>) => {
      if (!childQuery || endpoint === undefined) return;
      const join = resolveChildJoin(childQuery, rowKey);
      const makeRead = (request: GraphqlRequest): ChildRead => ({
        queryKey: bifrostQueryKey(endpoint, request.query, request.variables),
        request,
        join,
      });

      const failed = new Map<string, Error>();
      const perRow = new Map<string, ChildRead>();
      const fresh: Array<{ rowId: string; row: Record<string, unknown> }> = [];
      for (const { rowId, row } of rows) {
        const existing = reads.get(rowId);
        if (existing) {
          // Expanding a row whose read failed tries it again.
          if (
            queryClient.getQueryState(existing.queryKey)?.status === 'error'
          ) {
            void queryClient.refetchQueries({
              queryKey: existing.queryKey,
              exact: true,
            });
          }
          continue;
        }
        // Join every key column. A composite parent key matched on one
        // column would load other parents' children; a mismatched column
        // count or a missing parent value is reported on the row instead.
        try {
          perRow.set(rowId, makeRead(buildChildRowRequest(join, row)));
          fresh.push({ rowId, row });
        } catch (err) {
          failed.set(
            rowId,
            err instanceof Error ? err : new Error(String(err)),
          );
        }
      }

      const assigned = new Map<string, ChildRead>();
      if (fresh.length === 1) {
        assigned.set(fresh[0].rowId, perRow.get(fresh[0].rowId)!);
      } else if (fresh.length > 1) {
        const batch: ChildRead = {
          ...makeRead(
            buildChildBatchRequest(
              join,
              fresh.map(({ row }) => row),
            ),
          ),
          batch: {
            parentKeys: new Map(
              fresh.map(({ rowId, row }) => [
                rowId,
                keyTupleId(row, join.parentColumns),
              ]),
            ),
            perRow,
          },
        };
        for (const { rowId } of fresh) assigned.set(rowId, batch);
      }

      if (assigned.size > 0) {
        setReads((prev) => {
          const next = new Map(prev);
          for (const [rowId, read] of assigned) {
            if (!next.has(rowId)) next.set(rowId, read);
          }
          return next;
        });
      }
      setSetupErrors((prev) => {
        const touched = rows.some(
          ({ rowId }) => prev.has(rowId) || failed.has(rowId),
        );
        if (!touched) return prev;
        const next = new Map(prev);
        for (const { rowId } of rows) next.delete(rowId);
        for (const [rowId, error] of failed) next.set(rowId, error);
        return next;
      });
    },
    [childQuery, endpoint, rowKey, reads, queryClient],
  );

  const fetchChildData = useCallback(
    (rowId: string, parentRow: Record<string, unknown>) =>
      fetchChildDataForRows([{ rowId, row: parentRow }]),
    [fetchChildDataForRows],
  );

  // Every distinct read, once: a batch serves many rows.
  const distinct = useMemo(() => [...new Set(reads.values())], [reads]);
  const primary = useQueries({
    queries: distinct.map((read) => ({
      queryKey: read.queryKey,
      queryFn: ({ signal }: { signal: AbortSignal }) =>
        runChildRead(bifrostConfig, read, signal),
      // A failed child read is reported on its row; expanding it again
      // retries, rather than a backoff running behind a spinner.
      retry: false,
    })),
  }) as ReadResult[];

  // A batch that hit its cap may have dropped some parents' children:
  // those parents are read one by one instead.
  const fallbacks = useMemo(() => {
    const list: ChildRead[] = [];
    distinct.forEach((read, i) => {
      const data = primary[i]?.data;
      if (read.batch && data && childEnvelope(read, data).truncated) {
        list.push(...read.batch.perRow.values());
      }
    });
    return list;
  }, [distinct, primary]);
  const secondary = useQueries({
    queries: fallbacks.map((read) => ({
      queryKey: read.queryKey,
      queryFn: ({ signal }: { signal: AbortSignal }) =>
        runChildRead(bifrostConfig, read, signal),
      retry: false,
    })),
  }) as ReadResult[];

  const resultOf = useCallback(
    (read: ChildRead): ReadResult | undefined => {
      const i = distinct.indexOf(read);
      if (i !== -1) return primary[i];
      const j = fallbacks.indexOf(read);
      return j === -1 ? undefined : secondary[j];
    },
    [distinct, primary, fallbacks, secondary],
  );

  const getChildData = useCallback(
    (rowId: string): ChildRowData => {
      const setupError = setupErrors.get(rowId);
      if (setupError) {
        return {
          data: null,
          loading: false,
          error: setupError,
          truncated: false,
        };
      }
      let read = reads.get(rowId);
      if (!read) return NO_ROWS;
      let result = resultOf(read);
      if (!result) return NO_ROWS;
      if (read.batch && result.data) {
        const { rows, truncated } = childEnvelope(read, result.data);
        if (!truncated) {
          const groups = groupChildRows(rows, read.join.childColumns);
          const parentKey = read.batch.parentKeys.get(rowId);
          return {
            data: (parentKey && groups.get(parentKey)) || [],
            loading: false,
            error: null,
            truncated: false,
          };
        }
        read = read.batch.perRow.get(rowId);
        result = read ? resultOf(read) : undefined;
        if (!read || !result) {
          return { data: null, loading: true, error: null, truncated: false };
        }
      }
      if (!result.data) {
        return {
          data: null,
          loading: result.isLoading,
          error: result.error ?? null,
          truncated: false,
        };
      }
      const { rows, truncated } = childEnvelope(read, result.data);
      return {
        data: truncated ? rows.slice(0, read.join.limit) : rows,
        loading: false,
        error: result.error ?? null,
        truncated,
      };
    },
    [setupErrors, reads, resultOf],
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
      const forget = (read: ChildRead) => {
        void queryClient.cancelQueries({
          queryKey: read.queryKey,
          exact: true,
        });
        queryClient.removeQueries({ queryKey: read.queryKey, exact: true });
      };
      for (const read of forgotten) {
        const own =
          rowId === undefined ? undefined : read.batch?.perRow.get(rowId);
        if (own) forget(own);
        if (stillUsed.has(read)) continue;
        forget(read);
        if (rowId === undefined) read.batch?.perRow.forEach(forget);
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
    for (const read of [...distinct, ...fallbacks]) {
      void queryClient.invalidateQueries({
        queryKey: read.queryKey,
        exact: true,
      });
    }
  }, [parentDataUpdatedAt, queryClient, distinct, fallbacks]);

  return {
    expansion: {
      expandedRows,
      toggleExpand,
      expandAll,
      collapseAll,
      getChildData,
      fetchChildData,
      fetchChildDataForRows,
      isChildLoading,
      childError: childErrorFn,
      clearChildCache,
    },
    expandedRows,
  };
}
