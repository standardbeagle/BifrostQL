import { useCallback, useContext } from 'react';
import { BifrostContext } from '../../components/bifrost-provider';
import { executeGraphQL } from '../../utils/graphql-client';
import { buildGraphqlQuery } from '../../utils/query-builder';
import { clientFilterRows, clientSortRows } from '../../utils/table-client-ops';
import type {
  CompoundFilter,
  PagedResult,
  SortOption,
  TableFilter,
} from '../../types';
import type {
  ColumnConfig,
  FetchAllResult,
  TableServerQuery,
} from '../use-bifrost-table.types';

/** Rows an export-all reads when `export.maxRows` is not set. */
export const DEFAULT_EXPORT_MAX_ROWS = 10_000;

export interface UseTableFetchAllOptions {
  table: string;
  serverQuery: TableServerQuery;
  columns: ColumnConfig[];
  maxRows: number | undefined;
  /** The client-side half of the list's query, applied after the read. */
  clientFilter: {
    filters: TableFilter;
    compound: CompoundFilter | null;
  } | null;
  clientSort: SortOption[] | null;
}

/**
 * Reads every row the table's current query matches, unpaged, in one
 * request capped one row past `maxRows`. A result that reaches the cap, or
 * whose `total` the server reports larger than what it returned (its own
 * row ceiling), comes back `truncated` with the first `maxRows` rows: rows
 * are never dropped silently.
 */
export function useTableFetchAll({
  table,
  serverQuery,
  columns,
  maxRows,
  clientFilter,
  clientSort,
}: UseTableFetchAllOptions): (signal?: AbortSignal) => Promise<FetchAllResult> {
  const config = useContext(BifrostContext);
  return useCallback(
    async (signal?: AbortSignal): Promise<FetchAllResult> => {
      if (!config) {
        throw new Error(
          'useBifrostTable must be used within a BifrostProvider',
        );
      }
      const cap = maxRows ?? DEFAULT_EXPORT_MAX_ROWS;
      if (!Number.isSafeInteger(cap) || cap < 1) {
        throw new Error('export.maxRows must be a positive integer.');
      }
      const { query, variables } = buildGraphqlQuery(table, {
        fields: serverQuery.fields,
        filter: serverQuery.filter,
        sort: serverQuery.sort,
        pagination: { limit: cap + 1 },
      });
      const answer = await executeGraphQL<Record<string, PagedResult>>(
        config.endpoint,
        config.headers ?? {},
        query,
        variables,
        signal,
        config.getToken,
        {
          refreshToken: config.refreshToken,
          onSessionExpired: config.onSessionExpired,
        },
      );
      const envelope = answer[table];
      const fetched = (envelope?.data ?? []) as Record<string, unknown>[];
      const total = envelope?.total;
      const truncated =
        fetched.length > cap || (total !== undefined && total > fetched.length);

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
    [config, table, serverQuery, columns, maxRows, clientFilter, clientSort],
  );
}
