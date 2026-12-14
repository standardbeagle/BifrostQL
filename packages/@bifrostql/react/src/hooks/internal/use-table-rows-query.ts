import { useMemo, useState } from 'react';
import { useBifrost, type UseBifrostOptions } from '../use-bifrost';
import {
  buildGraphqlQuery,
  type GraphqlRequest,
  type TableQueryOptions,
} from '../../utils/query-builder';
import {
  buildDrillRequest,
  readDrillPage,
  type DrillScope,
} from '../../utils/row-queries';
import type { SelectionEntry } from '../../utils/selection';
import type { PagedResult } from '../../types';

export interface UseTableRowsQueryOptions {
  table: string;
  /**
   * The parent scope of a drill grid. `undefined`: the table's own rows.
   * `null`: a drill whose scope is missing, which is refused.
   */
  drill: DrillScope | null | undefined;
  query: TableQueryOptions;
  /**
   * What the columns and client-side operations read: `query.fields` without
   * the row key, which joins the selection once the policy names it.
   */
  columnFields: readonly SelectionEntry[];
  keepPreviousRows: boolean;
  bifrostOptions: UseBifrostOptions;
}

export interface UseTableRowsQueryResult {
  data: Record<string, unknown>[] | undefined;
  total: number | undefined;
  isLoading: boolean;
  isPlaceholderData: boolean;
  error: Error | null;
  refetch: () => void;
  dataUpdatedAt: number;
}

/** A stable text for the rows' scope: the table plus the drill's parent. */
export function rowsScopeKey(
  table: string,
  drill: DrillScope | null | undefined,
): string {
  return JSON.stringify([table, drill ?? null], (_k, v) =>
    typeof v === 'bigint' ? `${v}n` : v,
  );
}

/**
 * The table's page of rows: the root read (`buildGraphqlQuery`), or, with
 * `drill`, one parent row's child rows (`buildDrillRequest`, flat FK or
 * parent traversal) read out with `readDrillPage`.
 *
 * A drill with no scope is refused: nothing is sent and `error` says why,
 * because an unscoped child read would return every row of the table and a
 * select-all over it would reach other parents' rows.
 *
 * With `keepPreviousRows`, the previous answer stays on screen while the
 * next page, sort or filter loads, but only for the same table and the same
 * drill parent, and only when it selected every field the columns now read:
 * another parent's children are never shown under this one, and a column
 * just shown is never drawn over rows read without it.
 */
export function useTableRowsQuery({
  table,
  drill,
  query,
  columnFields,
  keepPreviousRows,
  bifrostOptions,
}: UseTableRowsQueryOptions): UseTableRowsQueryResult {
  const built = useMemo<
    | { request: GraphqlRequest; path: readonly (string | number)[] }
    | { refused: Error }
  >(() => {
    if (drill === undefined) {
      return { request: buildGraphqlQuery(table, query), path: [table] };
    }
    try {
      const request = buildDrillRequest(table, drill, query);
      return { request, path: request.path };
    } catch (error) {
      return {
        refused: error instanceof Error ? error : new Error(String(error)),
      };
    }
  }, [table, drill, query]);

  const scopeKey = rowsScopeKey(table, drill);
  // A placeholder row must carry every field the columns read, or a column
  // just shown would be drawn over rows that lack it.
  const selection = useMemo(
    () => columnFields.map((entry) => JSON.stringify(entry)),
    [columnFields],
  );
  // The scope and selection the last real answer was read for; a placeholder
  // is offered only when the previous answer is that one, the scope is
  // unchanged and its selection covers this one.
  const [answered, setAnswered] = useState<{
    data: unknown;
    scope: string;
    selection: ReadonlySet<string>;
  } | null>(null);

  const refused = 'refused' in built ? built.refused : null;
  const request = 'request' in built ? built.request : null;
  const result = useBifrost<unknown>(
    request ? request.query : '',
    request ? request.variables : undefined,
    {
      ...bifrostOptions,
      enabled: !refused && (bifrostOptions.enabled ?? true),
      keepPreviousData: keepPreviousRows
        ? (previous) =>
            answered !== null &&
            answered.data === previous &&
            answered.scope === scopeKey &&
            selection.every((entry) => answered.selection.has(entry))
        : false,
    },
  );
  // Recorded while rendering (React's derived-state pattern), so the next
  // key change already knows which scope this answer belongs to.
  if (
    result.data !== undefined &&
    !result.isPlaceholderData &&
    answered?.data !== result.data
  ) {
    setAnswered({
      data: result.data,
      scope: scopeKey,
      selection: new Set(selection),
    });
  }

  const page = useMemo(() => {
    if (refused || result.data === undefined) return undefined;
    if (drill === undefined) {
      const envelope = (result.data as Record<string, PagedResult>)[table];
      return envelope
        ? {
            data: envelope.data as Record<string, unknown>[] | undefined,
            total: envelope.total,
          }
        : undefined;
    }
    return readDrillPage<Record<string, unknown>>(result.data, {
      path: 'path' in built ? built.path : [],
    });
  }, [refused, result.data, drill, table, built]);

  return {
    data: page?.data,
    total: page?.total,
    isLoading: refused ? false : result.isLoading,
    isPlaceholderData: result.isPlaceholderData,
    error: refused ?? result.error,
    refetch: () => {
      if (!refused) void result.refetch();
    },
    dataUpdatedAt: result.dataUpdatedAt,
  };
}
