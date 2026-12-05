import { useMemo } from 'react';
import { buildGraphqlQuery } from '../../utils/query-builder';
import {
  buildDrillRequest,
  readDrillPage,
  type DrillScope,
} from '../../utils/row-queries';
import { rowKeyColumnList, type RowKeyColumns } from '../../utils/row-identity';
import type { PagedResult, SortOption } from '../../types';
import type { TableServerQuery } from '../use-bifrost-table.types';
import type { ExportPageSource } from './use-table-fetch-all';

export interface UseTableExportSourceOptions {
  table: string;
  /** The drill scope the grid shows, if any (`null`: refused, nothing to export). */
  drill: DrillScope | null | undefined;
  serverQuery: TableServerQuery;
  /** The table's key columns (`[]` when keyless or not known yet). */
  rowKey: RowKeyColumns;
}

/**
 * The sort an export pages in: the table's own, else its key, so offset
 * pages do not overlap or skip rows. A keyless table with no sort pages in
 * the server's order.
 */
export function exportSort(
  sort: readonly SortOption[] | undefined,
  rowKey: RowKeyColumns,
): SortOption[] | undefined {
  if (sort && sort.length > 0) return [...sort];
  const keys = rowKeyColumnList(rowKey);
  if (keys.length === 0) return undefined;
  return keys.map((field) => ({ field, direction: 'asc' as const }));
}

/**
 * How each page of the table's export-all is requested and read: the
 * table's server query with the paging window replaced.
 */
export function useTableExportSource({
  table,
  drill,
  serverQuery,
  rowKey,
}: UseTableExportSourceOptions): ExportPageSource | null {
  return useMemo<ExportPageSource | null>(() => {
    const sort = exportSort(serverQuery.sort, rowKey);
    if (drill === null) return null;
    if (drill !== undefined) {
      // The same drill the grid reads, one paging window at a time: the
      // export never widens past the parent's scope.
      let path: readonly (string | number)[] = [];
      return {
        request: (offset, limit) => {
          const request = buildDrillRequest(table, drill, {
            fields: serverQuery.fields,
            filter: serverQuery.filter,
            sort,
            pagination: { limit, offset },
          });
          path = request.path;
          return request;
        },
        read: (data) => {
          const page = readDrillPage<Record<string, unknown>>(data, { path });
          return { total: page.total, rows: page.data };
        },
      };
    }
    return {
      request: (offset, limit) =>
        buildGraphqlQuery(table, {
          fields: serverQuery.fields,
          filter: serverQuery.filter,
          sort,
          pagination: { limit, offset },
        }),
      read: (data) => {
        const envelope = (data as Record<string, PagedResult> | undefined)?.[
          table
        ];
        return {
          total: envelope?.total,
          rows: (envelope?.data ?? []) as Record<string, unknown>[],
        };
      },
    };
  }, [table, drill, serverQuery, rowKey]);
}
