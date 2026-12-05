import { useCallback, useContext, useMemo } from 'react';
import type { MutateOptions } from '@tanstack/react-query';
import { BifrostContext } from '../components/bifrost-provider';
import {
  buildDeltaMutation,
  buildDeltaVariables,
  type DeltaDocument,
} from '../utils/mutation-builder';
import { useBifrostMutation } from './use-bifrost-mutation';

/** Options for the {@link useBifrostDelta} hook. */
export interface UseBifrostDeltaOptions {
  /**
   * The table's primary-key columns, every one for a composite key. Each
   * updated and deleted row must carry them all; pass `[]` for a keyless
   * table, which takes only inserted rows.
   */
  primaryKeys: readonly string[];
  /**
   * Queries to invalidate on success, on this provider's endpoint only, with
   * the matching rules of `useBifrostMutation`. Defaults to `[table]`.
   */
  invalidateQueries?: string[];
  /** Callback invoked when the save succeeds. */
  onSuccess?: (data: unknown) => void;
  /** Callback invoked when the save fails. */
  onError?: (error: Error) => void;
}

type DeltaVariables = { delta: DeltaDocument };

/**
 * Hook for saving a collection diff to one table: inserted, updated and
 * deleted rows in one `<table>(delta:)` mutation. The server applies them in
 * that order in one transaction, so a failure anywhere applies nothing. At or
 * above the table's `bulk-batch-threshold` the server runs the delta as
 * set-based statements, which `useBifrostBatch` (`<table>_batch`) does not.
 *
 * It is `useBifrostMutation` over {@link buildDeltaMutation}: the same
 * `Idempotency-Key` per call (repeated on a retry of an unanswered call),
 * the same typed errors (`BifrostGraphQLError` with the server's `code`), and
 * the same invalidation. `mutate` and `mutateAsync` take a
 * {@link DeltaDocument} and build the variables with
 * {@link buildDeltaVariables}: a row it refuses (a missing key column, no
 * columns) is never sent, and `mutate` throws while `mutateAsync` rejects.
 *
 * Must be used within a `BifrostProvider`.
 *
 * @typeParam TData - The reply: `{ [table]: affectedRowCount }`.
 * @param table - The table's GraphQL name.
 * @param options - The primary key, invalidation and callbacks.
 *
 * @example
 * ```tsx
 * const { mutateAsync } = useBifrostDelta('order_lines', {
 *   primaryKeys: ['order_id', 'line_no'],
 * });
 * await mutateAsync({
 *   inserted: [{ order_id: '9007199254740993', line_no: 4, qty: 1 }],
 *   updated: [{ order_id: '9007199254740993', line_no: 0, qty: 2 }],
 *   deleted: [{ order_id: '9007199254740993', line_no: 1 }],
 * });
 * ```
 */
export function useBifrostDelta<TData = Record<string, number>>(
  table: string,
  options: UseBifrostDeltaOptions,
) {
  if (!useContext(BifrostContext)) {
    throw new Error('useBifrostDelta must be used within a BifrostProvider');
  }
  const mutation = useMemo(() => buildDeltaMutation(table), [table]);
  const result = useBifrostMutation<TData, DeltaVariables>(mutation, {
    invalidateQueries: options.invalidateQueries ?? [table],
    onSuccess: options.onSuccess,
    onError: options.onError,
  });

  const { primaryKeys } = options;
  const { mutate: send, mutateAsync: sendAsync } = result;
  const mutate = useCallback(
    (
      delta: DeltaDocument,
      callOptions?: MutateOptions<TData, Error, DeltaVariables>,
    ) => send(buildDeltaVariables(delta, primaryKeys), callOptions),
    [send, primaryKeys],
  );
  const mutateAsync = useCallback(
    async (
      delta: DeltaDocument,
      callOptions?: MutateOptions<TData, Error, DeltaVariables>,
    ) => sendAsync(buildDeltaVariables(delta, primaryKeys), callOptions),
    [sendAsync, primaryKeys],
  );

  return { ...result, mutate, mutateAsync };
}
