import { useContext, useMemo, useRef } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { BifrostContext } from '../components/bifrost-provider';
import { executeWithConfig, isGraphQLAnswer } from '../utils/graphql-client';
import {
  bifrostCacheScope,
  invalidateBifrostQueries,
} from '../utils/invalidation';
import { randomUuid } from '../utils/random-uuid';

/** Options for {@link BifrostClient.query}. */
export interface BifrostClientQueryOptions {
  /** Aborts the request. */
  signal?: AbortSignal;
}

/** Options for {@link BifrostClient.mutate}. */
export interface BifrostClientMutateOptions {
  /**
   * Cache entries to invalidate after the write succeeds, with the write
   * hooks' rules (a table name, or a full query string); see
   * `useBifrostMutation`'s `invalidateQueries`.
   */
  invalidateQueries?: readonly string[];
  /** Aborts the request. The server may have made the write already. */
  signal?: AbortSignal;
  /**
   * Forgets the key of a call its `signal` aborted, so the next call with the
   * same text and variables is a new write and not a retry of this one. For a
   * write that may be made twice, such as asking for an upload target.
   */
  forgetWhenAborted?: boolean;
}

/**
 * Imperative GraphQL calls on the provider's config, for code that builds its
 * own documents and does not want a hook per request.
 */
export interface BifrostClient {
  /**
   * The provider's endpoint. `uploadDirect` resolves an address the server
   * gave as a path against it; without one, against the page.
   */
  readonly endpoint?: string;
  /**
   * Send a document and resolve with its `data`. Not cached: wrap it in
   * `useQuery` for caching.
   */
  query<T = unknown>(
    text: string,
    variables?: Record<string, unknown>,
    options?: BifrostClientQueryOptions,
  ): Promise<T>;
  /**
   * Send a write and resolve with its `data`. Every call carries an
   * `Idempotency-Key`. A call that ended with no GraphQL answer (the request
   * failed, or the status was not 2xx) leaves its key behind, and the next
   * call with the same text and variables (the retry) sends it again, so a
   * server that records operation ids applies the write once. A GraphQL
   * answer to the retry forgets the key, and `forgetWhenAborted` that of a
   * call its caller aborted.
   */
  mutate<T = unknown>(
    text: string,
    variables?: Record<string, unknown>,
    options?: BifrostClientMutateOptions,
  ): Promise<T>;
}

/** The retry identity of a write: same text and same variables. */
function writeIdentity(
  text: string,
  variables: Record<string, unknown> | undefined,
): string | undefined {
  try {
    return JSON.stringify([text, variables ?? {}]);
  } catch {
    // Unserializable variables (a BigInt): no retry memory, a fresh key.
    return undefined;
  }
}

/**
 * Imperative `query` and `mutate` over the provider's config: the same
 * transport, headers, token, refresh flow and error types as the hooks.
 *
 * The returned object is stable while the provider's config is.
 *
 * Must be used within a `BifrostProvider`.
 *
 * @example
 * ```tsx
 * const client = useBifrostClient();
 * const data = await client.query<{ users: PagedResult }>(text, vars, { signal });
 * await client.mutate(buildUpdateMutation('users'), { detail }, {
 *   invalidateQueries: ['users'],
 * });
 * ```
 */
export function useBifrostClient(): BifrostClient {
  const config = useContext(BifrostContext);
  if (!config) {
    throw new Error('useBifrostClient must be used within a BifrostProvider');
  }
  const queryClient = useQueryClient();
  // Write identity -> the key of its last call while that call is unanswered.
  const unanswered = useRef(new Map<string, string>());

  return useMemo<BifrostClient>(
    () => ({
      endpoint: config.endpoint,
      query: <T>(
        text: string,
        variables?: Record<string, unknown>,
        options: BifrostClientQueryOptions = {},
      ) =>
        executeWithConfig<T>(config, text, variables, {
          signal: options.signal,
        }),
      mutate: async <T>(
        text: string,
        variables?: Record<string, unknown>,
        options: BifrostClientMutateOptions = {},
      ) => {
        const identity = writeIdentity(text, variables);
        const key =
          (identity !== undefined && unanswered.current.get(identity)) ||
          randomUuid();
        try {
          const data = await executeWithConfig<T>(config, text, variables, {
            signal: options.signal,
            extraHeaders: { 'Idempotency-Key': key },
          });
          if (identity !== undefined) unanswered.current.delete(identity);
          if (options.invalidateQueries) {
            invalidateBifrostQueries(
              queryClient,
              bifrostCacheScope(config),
              options.invalidateQueries,
            );
          }
          return data;
        } catch (error) {
          if (identity !== undefined) {
            const forget =
              isGraphQLAnswer(error) ||
              (options.forgetWhenAborted && options.signal?.aborted);
            if (forget) unanswered.current.delete(identity);
            else unanswered.current.set(identity, key);
          }
          throw error;
        }
      },
    }),
    [config, queryClient],
  );
}
