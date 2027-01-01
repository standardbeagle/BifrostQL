import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useContext, useCallback } from 'react';
import { BifrostContext } from '../components/bifrost-provider';
import { useRetryUnlessExpired } from '../utils/auth-retry';
import { executeWithConfig, defaultRetryDelay } from '../utils/graphql-client';
import { bifrostCacheScope, bifrostQueryKey } from '../utils/invalidation';

/** Options for the {@link useBifrost} hook, forwarded to TanStack Query. */
export interface UseBifrostOptions {
  /** Whether the query should execute. Defaults to `true`. */
  enabled?: boolean;
  /** Duration in milliseconds that cached data is considered fresh. */
  staleTime?: number;
  /** Duration in milliseconds before unused cached data is garbage-collected. */
  gcTime?: number;
  /** Interval in milliseconds for automatic refetching, or `false` to disable. */
  refetchInterval?: number | false;
  /** Whether to refetch when the window regains focus. */
  refetchOnWindowFocus?: boolean | 'always';
  /**
   * Number of retry attempts, or `false` to disable. When omitted, the
   * QueryClient's own setting applies (TanStack Query's default is 3). An
   * expired session (`BifrostAuthError`) is never retried.
   */
  retry?: number | false;
  /**
   * Base delay in milliseconds between retries (exponential backoff). When
   * omitted, the QueryClient's own setting applies.
   */
  retryDelay?: number;
  /**
   * Extra query-key element for session-sensitive caches (e.g. the caller's
   * identity). Appended only when supplied, so an unsuffixed key stays the
   * key `fetchBifrostQuery` prefetches under for SSR hydration.
   */
  queryKeySuffix?: string;
  /**
   * Keep showing the previous answer while a query whose key changed (a new
   * page, sort or filter) loads, instead of `data` going `undefined`. The
   * result's `isPlaceholderData` is `true` while the old answer stands in.
   * A function decides per previous answer: return `false` to drop it (for
   * example when it belongs to another table). Defaults to `false`.
   */
  keepPreviousData?: boolean | ((previousData: unknown) => boolean);
}

/**
 * Low-level hook for executing raw GraphQL queries against a BifrostQL endpoint.
 *
 * All other query hooks (`useBifrostQuery`, `useBifrostInfinite`, etc.) build
 * on this hook. Returns standard TanStack Query result fields plus an
 * `invalidate` function for manually invalidating the query cache.
 *
 * Must be used within a {@link BifrostProvider}.
 *
 * @typeParam T - The expected response data type.
 * @param query - A raw GraphQL query string.
 * @param variables - Optional GraphQL variables.
 * @param options - TanStack Query options (enabled, staleTime, retry, etc.).
 * @returns TanStack Query result with an additional `invalidate` method.
 *
 * @example
 * ```tsx
 * const { data, isLoading, error, invalidate } = useBifrost<{ users: User[] }>(
 *   '{ users { id name } }',
 *   undefined,
 *   { staleTime: 5000 },
 * );
 * ```
 */
export function useBifrost<T = unknown>(
  query: string,
  variables?: Record<string, unknown>,
  options: UseBifrostOptions = {},
) {
  const config = useContext(BifrostContext);
  if (!config) {
    throw new Error('useBifrost must be used within a BifrostProvider');
  }

  const {
    enabled = true,
    retry,
    retryDelay,
    staleTime,
    gcTime,
    refetchInterval,
    refetchOnWindowFocus,
    queryKeySuffix,
    keepPreviousData,
  } = options;

  const queryClient = useQueryClient();
  const scope = bifrostCacheScope(config);
  const queryKey = bifrostQueryKey(scope, query, variables, queryKeySuffix);

  const invalidate = useCallback(
    () =>
      queryClient.invalidateQueries({
        queryKey: ['bifrost', scope, query],
      }),
    [queryClient, scope, query],
  );

  const placeholderData = keepPreviousData
    ? <D>(previousData: D | undefined): D | undefined =>
        previousData !== undefined &&
        (keepPreviousData === true || keepPreviousData(previousData))
          ? previousData
          : undefined
    : undefined;

  const retryRead = useRetryUnlessExpired(queryKey, retry);
  const result = useQuery<T>({
    queryKey,
    queryFn: ({ signal }) =>
      executeWithConfig<T>(config, query, variables, { signal }),
    enabled,
    retry: retryRead,
    // Only forward these when the caller set them. Passing a value
    // unconditionally — even `undefined` — overrides whatever the host
    // configured on its QueryClient, such as the `staleTime` that keeps
    // server-prefetched data from refetching on hydration.
    ...(retryDelay !== undefined
      ? {
          retryDelay: (attempt: number) =>
            defaultRetryDelay(attempt, retryDelay),
        }
      : {}),
    ...(staleTime !== undefined ? { staleTime } : {}),
    ...(gcTime !== undefined ? { gcTime } : {}),
    ...(refetchInterval !== undefined ? { refetchInterval } : {}),
    ...(refetchOnWindowFocus !== undefined ? { refetchOnWindowFocus } : {}),
    ...(placeholderData ? { placeholderData } : {}),
  });

  return { ...result, invalidate };
}
