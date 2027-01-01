import {
  isServer,
  useQueryClient,
  type QueryClient,
} from '@tanstack/react-query';
import { BifrostAuthError } from './graphql-client';

type Retry =
  | boolean
  | number
  | ((failureCount: number, error: Error) => boolean)
  | undefined;

/**
 * `retry` for a read of this package: an expired session is never sent again
 * (the request already had its one refresh), and every other failure is
 * retried as `own` says, else as the host set it on its `QueryClient`, else
 * as TanStack Query does.
 */
export function retryUnlessExpired(
  queryClient: QueryClient,
  queryKey: readonly unknown[],
  own?: number | false,
): (failureCount: number, error: Error) => boolean {
  return (failureCount, error) => {
    if (error instanceof BifrostAuthError) return false;
    const retry: Retry =
      own ??
      (queryClient.defaultQueryOptions({ queryKey }).retry as Retry) ??
      (isServer ? 0 : 3);
    if (typeof retry === 'function') return retry(failureCount, error);
    return typeof retry === 'number' ? failureCount < retry : retry;
  };
}

/** {@link retryUnlessExpired} for a read a component makes. */
export function useRetryUnlessExpired(
  queryKey: readonly unknown[],
  own?: number | false,
): (failureCount: number, error: Error) => boolean {
  return retryUnlessExpired(useQueryClient(), queryKey, own);
}
