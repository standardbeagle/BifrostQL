import type { QueryClient } from '@tanstack/react-query';
import {
  executeWithConfig,
  type BifrostTransport,
} from '../utils/graphql-client';
import { bifrostCacheScope, bifrostQueryKey } from '../utils/invalidation';
import { buildGraphqlQuery } from '../utils/query-builder';
import type { PagedResult, QueryOptions } from '../types';

export interface FetchBifrostQueryOptions extends QueryOptions {
  endpoint: string;
  headers?: Record<string, string>;
  /** Sends the request instead of an HTTP POST to `endpoint`, as `BifrostConfig.transport`. */
  transport?: BifrostTransport;
  /** The cache scope the client's provider uses, as `BifrostConfig.cacheScope`. Defaults to `endpoint`. */
  cacheScope?: string;
  table: string;
  staleTime?: number;
}

/**
 * Prefetch a BifrostQL query into a QueryClient for server-side rendering.
 *
 * The data is stored under the same query key that `useBifrost` uses on the
 * client, so hydration picks it up automatically with no flash of loading state.
 *
 * Works with both Next.js App Router (server components) and Pages Router
 * (`getServerSideProps` / `getStaticProps`).
 */
export async function fetchBifrostQuery<T = unknown>(
  queryClient: QueryClient,
  options: FetchBifrostQueryOptions,
): Promise<T> {
  const {
    endpoint,
    headers = {},
    transport,
    cacheScope,
    table,
    staleTime,
    ...queryOptions
  } = options;
  const { query, variables } = buildGraphqlQuery(table, queryOptions);
  const queryKey = bifrostQueryKey(
    bifrostCacheScope({ endpoint, cacheScope }),
    query,
    variables,
  );

  // The cache stores the raw enveloped response — the same shape useBifrost
  // hydrates from — while the convenience return value is the unwrapped rows.
  await queryClient.prefetchQuery({
    queryKey,
    queryFn: () =>
      executeWithConfig<{ [key: string]: PagedResult }>(
        { endpoint, headers, transport },
        query,
        variables,
      ),
    staleTime,
  });

  return queryClient.getQueryData<{ [key: string]: PagedResult }>(queryKey)?.[
    table
  ]?.data as T;
}
