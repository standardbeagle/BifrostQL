import { useCallback, useContext } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { BifrostContext } from '../../components/bifrost-provider';
import { executeWithConfig } from '../../utils/graphql-client';
import { clientFilterRows, clientSortRows } from '../../utils/table-client-ops';
import { bifrostCacheScope } from '../../utils/invalidation';
import {
  dbSchemaQueryKey,
  type DbSchemaQueryData,
} from '../../utils/table-schema';
import type { CompoundFilter, SortOption, TableFilter } from '../../types';
import type {
  ColumnConfig,
  FetchAllOptions,
  FetchAllResult,
} from '../use-bifrost-table.types';
import type { GraphqlRequest } from '../../utils/query-builder';

/** Rows an export-all reads when `export.maxRows` is not set (edit-db's confirm threshold). */
export const DEFAULT_EXPORT_MAX_ROWS = 100_000;

/** Rows one export page asks for, below the server's row ceiling. */
export const DEFAULT_EXPORT_PAGE_SIZE = 500;

/**
 * One page of the export: the request for `limit` rows from `offset`, and
 * how to read its `{ total, data }` envelope out of the answer.
 */
export interface ExportPageSource {
  request: (offset: number, limit: number) => GraphqlRequest;
  read: (data: unknown) => {
    total: number | undefined;
    rows: Record<string, unknown>[];
  };
}

export interface UseTableFetchAllOptions {
  /** Builds each page's request; `null` while there is nothing to read. */
  source: ExportPageSource | null;
  columns: ColumnConfig[];
  maxRows: number | undefined;
  pageSize: number | undefined;
  /** Whose cached schema model may hold `_maxQueryRows` (as `useDbSchema`). */
  identity: string | undefined;
  /** The client-side half of the list's query, applied after the read. */
  clientFilter: {
    filters: TableFilter;
    compound: CompoundFilter | null;
  } | null;
  clientSort: SortOption[] | null;
}

function assertPositive(value: number, name: string): void {
  if (!Number.isSafeInteger(value) || value < 1) {
    throw new Error(`${name} must be a positive integer.`);
  }
}

/**
 * Reads every row the table's current query matches, page by page, as
 * edit-db's export does: each request asks for at most one page (at most
 * `export.pageSize`, and below the server's `_maxQueryRows` when the schema
 * model is cached), the next offset advances by the rows actually returned
 * (so a server that clamps a page to its row ceiling loses nothing), and
 * paging stops at the envelope's `total`, on an empty or short page, or at
 * `export.maxRows`. Reaching the cap with rows left reports `truncated` with
 * the first `maxRows` rows: rows are never dropped silently.
 */
export function useTableFetchAll({
  source,
  columns,
  maxRows,
  pageSize,
  identity,
  clientFilter,
  clientSort,
}: UseTableFetchAllOptions): (
  signal?: AbortSignal,
  options?: FetchAllOptions,
) => Promise<FetchAllResult> {
  const config = useContext(BifrostContext);
  const queryClient = useQueryClient();
  return useCallback(
    async (
      signal?: AbortSignal,
      options?: FetchAllOptions,
    ): Promise<FetchAllResult> => {
      if (!config) {
        throw new Error(
          'useBifrostTable must be used within a BifrostProvider',
        );
      }
      const cap = maxRows ?? DEFAULT_EXPORT_MAX_ROWS;
      assertPositive(cap, 'export.maxRows');
      let page = pageSize ?? DEFAULT_EXPORT_PAGE_SIZE;
      assertPositive(page, 'export.pageSize');
      const ceiling = queryClient.getQueryData<DbSchemaQueryData>(
        dbSchemaQueryKey(bifrostCacheScope(config), identity),
      )?._maxQueryRows;
      if (typeof ceiling === 'number' && Number.isSafeInteger(ceiling)) {
        page = Math.max(1, Math.min(page, ceiling));
      }
      if (!source) return { rows: [], truncated: false, total: undefined };

      const fetched: Record<string, unknown>[] = [];
      let total: number | undefined;
      let truncated = false;
      let offset = 0;
      for (;;) {
        if (signal?.aborted) {
          throw new DOMException('Export cancelled', 'AbortError');
        }
        // Ask for one row past the cap on the last page, so a cut is seen
        // even when the server sends no total.
        const limit = Math.min(page, cap + 1 - fetched.length);
        const { query, variables } = source.request(offset, limit);
        const answer = await executeWithConfig<unknown>(
          config,
          query,
          variables,
          { signal },
        );
        const read = source.read(answer);
        if (read.total !== undefined) total = read.total;
        fetched.push(...read.rows);
        offset += read.rows.length;
        options?.onProgress?.(Math.min(fetched.length, cap), total);
        if (fetched.length > cap) {
          truncated = true;
          break;
        }
        if (read.rows.length === 0) break;
        if (total !== undefined && offset >= total) break;
        // A short page with no total is the end; with a total, the server
        // clamped the page to its ceiling, so read on from the new offset.
        if (total === undefined && read.rows.length < limit) break;
        if (fetched.length === cap && total !== undefined && total > cap) {
          truncated = true;
          break;
        }
      }
      if (total !== undefined && total > Math.min(fetched.length, cap)) {
        truncated = true;
      }

      const computed = columns.filter((c) => c.computed);
      let rows = fetched.slice(0, cap);
      if (computed.length > 0) {
        rows = rows.map((row) => {
          const extended = { ...row };
          for (const col of computed)
            extended[col.field] = col.computed!(extended);
          return extended;
        });
      }
      if (clientFilter) {
        rows = clientFilterRows(
          rows,
          clientFilter.filters,
          clientFilter.compound,
        );
      }
      if (clientSort && clientSort.length > 0) {
        rows = clientSortRows(rows, clientSort, columns);
      }
      return { rows, truncated, total };
    },
    [
      config,
      queryClient,
      source,
      columns,
      maxRows,
      pageSize,
      identity,
      clientFilter,
      clientSort,
    ],
  );
}
