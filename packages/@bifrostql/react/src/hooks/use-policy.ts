import { useContext } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { BifrostContext } from '../components/bifrost-provider';
import {
  GRANTS_QUERY,
  fetchTableSchema,
  grantsQueryKey,
  markTableSchemaSourcesStale,
  rulesFromSchema,
  runSchemaQuery,
  tableSchemaQueryKey,
  type GrantsQueryData,
  type TableSchemaQueryData,
} from '../utils/table-schema';
import { useRetryUnlessExpired } from '../utils/auth-retry';
import { bifrostCacheScope } from '../utils/invalidation';
import type { TableRules } from '../utils/validation';

const NO_KEYS: readonly string[] = Object.freeze([]);

/** Options for {@link usePolicy}. */
export interface UsePolicyOptions {
  /**
   * Who the answer is for. The projection is cached per identity, so a
   * signed-out to signed-in transition or a user switch in the same
   * QueryClient fetches again instead of reading the previous identity's
   * grants. Pass the session's stable user id; omit for an anonymous caller.
   */
  identity?: string;
  /** Whether the query should execute. Defaults to `true`. */
  enabled?: boolean;
}

/** Server-resolved policy for the current identity, see {@link usePolicy}. */
export interface UsePolicyResult {
  /** Whether the named table allows `action` (`read`, `create`, `update`, `delete`). */
  can: (action: string) => boolean;
  /**
   * Whether the projection names the column at all. A client-side computed
   * column or an alias is not in `_dbSchema`, so `readable`/`writable`
   * answer `false` for it without policy having said anything.
   */
  hasColumn: (column: string) => boolean;
  /** Whether the named column of the table may be read. */
  readable: (column: string) => boolean;
  /**
   * Whether the named column of the table may be written. `false` for a column
   * the database or the server fills (identity, computed, stamped).
   */
  writable: (column: string) => boolean;
  /**
   * The named table's validation rules per column, as `_dbSchema` publishes
   * them, for `validateRow`. `undefined` while loading, on error, with
   * no table named, and for a table the server does not project.
   */
  rules: TableRules | undefined;
  /**
   * The named table's primary-key columns, in key order, as `_dbSchema`
   * publishes them: `[]` for a table with no key. `undefined` while
   * loading, on error, with no table named, for a table the server does not
   * project, and from a server whose answer leaves the field out.
   */
  primaryKeys: readonly string[] | undefined;
  /** Effective grant names for the current identity (`_grants`). */
  grants: string[];
  isLoading: boolean;
  isError: boolean;
  error: Error | null;
  /** Re-fetch the projection, e.g. after the session changes. */
  refresh: () => void;
}

/**
 * Reads the server-resolved policy projection for the current identity: the
 * caller's `_grants`, and — when a table is named — that table's
 * `allowedActions` and per-column `readable`/`writable` flags from `_dbSchema`.
 *
 * Every answer is the server's. Nothing here is derived from session claims or
 * client-side rules, so an affordance built on it agrees with what the server
 * will enforce. While loading, on error, and for a table the server does not
 * project, every `can`/`readable`/`writable` answer is `false`.
 *
 * The answer is fetched once per identity and never goes stale on its own:
 * a change of `options.identity` and `refresh()` are the only two ways to
 * fetch again. `@bifrostql/app-shell` wraps this hook with the session's
 * identity; other hosts pass their own.
 *
 * When `useDbSchema()` holds the full model for the same identity, the
 * table's answer is taken from it (plus one `_grants` read shared with
 * `usePolicy()`), so a page with both sends one `_dbSchema` request.
 *
 * Must be used within a `BifrostProvider`.
 *
 * @param tableGraphQlName - GraphQL table name as `_dbSchema(graphQlName:)`
 *   accepts it. Omit to load grants only.
 * @param options - The identity the answer is for, and `enabled`.
 */
export function usePolicy(
  tableGraphQlName?: string,
  options: UsePolicyOptions = {},
): UsePolicyResult {
  const config = useContext(BifrostContext);
  if (!config) {
    throw new Error('usePolicy must be used within a BifrostProvider');
  }
  const { identity, enabled = true } = options;
  const queryClient = useQueryClient();
  const queryKey = tableGraphQlName
    ? tableSchemaQueryKey(bifrostCacheScope(config), tableGraphQlName, identity)
    : grantsQueryKey(bifrostCacheScope(config), identity);
  const retry = useRetryUnlessExpired(queryKey);
  const result = useQuery<TableSchemaQueryData | GrantsQueryData>({
    queryKey,
    queryFn: ({ signal }) =>
      tableGraphQlName
        ? fetchTableSchema(
            queryClient,
            config,
            tableGraphQlName,
            identity,
            signal,
          )
        : runSchemaQuery<GrantsQueryData>(
            config,
            GRANTS_QUERY,
            undefined,
            signal,
          ),
    retry,
    staleTime: Infinity,
    enabled,
  });
  const schema = tableGraphQlName
    ? (result.data as TableSchemaQueryData | undefined)
    : undefined;
  const table = schema?._dbSchema?.[0];
  const column = (name: string) =>
    table?.columns.find((item) => item.graphQlName === name);
  return {
    can: (action) => table?.allowedActions.includes(action) ?? false,
    hasColumn: (name) => column(name) !== undefined,
    readable: (name) => column(name)?.readable ?? false,
    writable: (name) =>
      (column(name)?.writable ?? false) && column(name)?.isReadOnly !== true,
    rules: rulesFromSchema(schema),
    primaryKeys:
      table === undefined || table.primaryKeys === undefined
        ? undefined
        : (table.primaryKeys ?? NO_KEYS),
    grants: result.data?._grants ?? [],
    isLoading: result.isLoading,
    isError: result.isError,
    error: result.error,
    refresh: () => {
      if (!tableGraphQlName) {
        void result.refetch();
        return;
      }
      void markTableSchemaSourcesStale(queryClient, config, identity).then(() =>
        result.refetch(),
      );
    },
  };
}
