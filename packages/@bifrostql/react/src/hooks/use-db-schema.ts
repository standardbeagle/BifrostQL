import { useCallback, useContext, useMemo } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import type { DbSchemaTable } from '@bifrostql/types';
import { BifrostContext } from '../components/bifrost-provider';
import { useBifrost } from './use-bifrost';
import {
  DB_SCHEMA_QUERY,
  TABLE_SCHEMA_QUERY,
  type DbSchemaQueryData,
} from '../utils/table-schema';
import { bifrostCacheScope } from '../utils/invalidation';

/** Options for {@link useDbSchema}. */
export interface UseDbSchemaOptions {
  /**
   * Who the answer is for, as `usePolicy`'s `identity`. The model is cached
   * per identity, and `usePolicy(table)` shares it only for the same one.
   */
  identity?: string;
  /** Whether the query should execute. Defaults to `true`. */
  enabled?: boolean;
}

/** The caller's full schema model, see {@link useDbSchema}. */
export interface UseDbSchemaResult {
  /**
   * Every table the caller may read, as the server lists them. Empty while
   * loading, on error and while disabled.
   */
  tables: DbSchemaTable[];
  /**
   * The server's row ceiling for one read (`_maxQueryRows`), or `undefined`
   * while loading, on error, or when the server's answer does not carry it.
   */
  maxQueryRows: number | undefined;
  /** The table with this GraphQL name, or `undefined`. */
  findTable: (graphQlName: string) => DbSchemaTable | undefined;
  isLoading: boolean;
  isError: boolean;
  error: Error | null;
  /**
   * Read the model again, and refresh the `usePolicy(table)` answers taken
   * from it for this identity.
   */
  refresh: () => void;
}

const NO_TABLES: DbSchemaTable[] = [];

/**
 * Reads the caller's full schema model from `_dbSchema` in one request:
 * every table with its columns (types, nullability, key and identity flags,
 * validation rules, `readable`/`writable`), to-one and to-many links with
 * their source and destination columns, many-to-many links, indexes,
 * metadata, `labelColumn`, `schema` and `allowedActions`, plus
 * `_maxQueryRows`.
 *
 * The answer is the server's projection for the caller: a table or column
 * the caller may not read is absent, and non-admin callers get only the
 * public display metadata. It is read once per identity and never goes stale
 * on its own.
 *
 * `usePolicy(table)` and the write hooks' `validate` read from this model
 * when it is in the cache for the same identity, so a page that uses them
 * together sends one `_dbSchema` request.
 *
 * Must be used within a `BifrostProvider`.
 *
 * @example
 * ```tsx
 * const { tables, maxQueryRows, findTable, isLoading } = useDbSchema({ identity: userId });
 * const orders = findTable('orders');
 * ```
 */
export function useDbSchema(
  options: UseDbSchemaOptions = {},
): UseDbSchemaResult {
  const { identity, enabled } = options;
  const config = useContext(BifrostContext);
  const queryClient = useQueryClient();
  const scope = config ? bifrostCacheScope(config) : undefined;
  const result = useBifrost<DbSchemaQueryData>(DB_SCHEMA_QUERY, undefined, {
    queryKeySuffix: identity ?? '',
    staleTime: Infinity,
    enabled,
  });
  const tables = result.data?._dbSchema ?? NO_TABLES;
  const maxQueryRows = result.data?._maxQueryRows ?? undefined;
  const findTable = useCallback(
    (graphQlName: string) =>
      tables.find((table) => table.graphQlName === graphQlName),
    [tables],
  );
  const { refetch } = result;
  const refresh = useCallback(() => {
    void refetch().then(() =>
      // A usePolicy(table) answer for this identity may have been taken from
      // the model just replaced; read it again (from the fresh model).
      queryClient.invalidateQueries({
        queryKey: ['bifrost', scope, TABLE_SCHEMA_QUERY],
        predicate: (query) => query.queryKey[4] === (identity ?? ''),
      }),
    );
  }, [refetch, queryClient, scope, identity]);
  return useMemo(
    () => ({
      tables,
      maxQueryRows,
      findTable,
      isLoading: result.isLoading,
      isError: result.isError,
      error: result.error,
      refresh,
    }),
    [
      tables,
      maxQueryRows,
      findTable,
      result.isLoading,
      result.isError,
      result.error,
      refresh,
    ],
  );
}
