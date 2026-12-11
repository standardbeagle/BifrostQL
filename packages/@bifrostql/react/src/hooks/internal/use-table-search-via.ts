import { useMemo, useState } from 'react';
import { useBifrost } from '../use-bifrost';
import {
  DEFAULT_SEARCH_VIA_LIMIT,
  buildSearchViaRequest,
  collectSearchKeys,
  isSearchViaTruncated,
  type SearchViaConfig,
} from '../../utils/table-search';

export interface UseTableSearchViaOptions {
  via: SearchViaConfig | undefined;
  /** The debounced search term. */
  term: string;
}

/** The child keys for the last term whose child read has answered. */
export interface SearchViaState {
  /** The term `keys` belong to. Lags `term` while its child read is in flight. */
  term: string;
  keys: unknown[];
  truncated: boolean;
  error: Error | null;
  /** A child read for the current term is in flight. */
  pending: boolean;
}

interface Settled {
  term: string;
  keys: unknown[];
  truncated: boolean;
  error: Error | null;
  /** The answer the keys came from, so a refetch of the same term is taken too. */
  source: unknown;
}

const NO_REQUEST = '{ __typename }';
const IDLE: Settled = {
  term: '',
  keys: [],
  truncated: false,
  error: null,
  source: null,
};

type ChildAnswer = Record<
  string,
  { total?: number; data?: Record<string, unknown>[] } | undefined
>;

/**
 * Reads the child keys matching the search term for `searchVia`. Each term is
 * its own query-cache entry, so a slower answer for an older term never
 * stands for a newer one: only the answer for the current term settles, and
 * the table keeps filtering by the last settled term until it does. A read
 * whose term is no longer current loses its last observer and is aborted
 * through its `signal`.
 */
export function useTableSearchVia({
  via,
  term,
}: UseTableSearchViaOptions): SearchViaState {
  const active = via !== undefined && term !== '';
  const viaSignature = via
    ? [via.table, via.key, via.limit ?? '', ...via.fields].join('\u0000')
    : '';
  const request = useMemo(
    () => (active ? buildSearchViaRequest(via, term) : null),
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [active, viaSignature, term],
  );
  const result = useBifrost<ChildAnswer>(
    request?.query ?? NO_REQUEST,
    request?.variables,
    { enabled: active, retry: false },
  );

  const [settled, setSettled] = useState<Settled>(IDLE);

  // Settle during render (no effect round-trip), and only from an answer for
  // the CURRENT term: react-query keys each term separately, so `result`
  // never carries an older term's rows. A refetch that fails keeps the earlier
  // answer in `result.data` beside `result.error`, so the error wins whenever
  // the current read has one and the data is taken only when it has none:
  // taking whichever of the two was not taken last flips between them on
  // every render ("Too many re-renders").
  if (!active) {
    if (settled.term !== term || settled.source !== null) {
      setSettled({ ...IDLE, term });
    }
  } else if (result.error) {
    if (result.error !== settled.source) {
      // A failed child read searches the table's own fields only, and says so.
      setSettled({
        term,
        keys: [],
        truncated: false,
        error: result.error,
        source: result.error,
      });
    }
  } else if (result.data && result.data !== settled.source) {
    const envelope = result.data[via.table];
    const rows = envelope?.data ?? [];
    setSettled({
      term,
      keys: collectSearchKeys(rows, via.key),
      truncated: isSearchViaTruncated(
        rows.length,
        envelope?.total,
        via.limit ?? DEFAULT_SEARCH_VIA_LIMIT,
      ),
      error: null,
      source: result.data,
    });
  }

  return {
    term: settled.term,
    keys: settled.keys,
    truncated: settled.truncated,
    error: settled.error,
    pending: active && settled.term !== term,
  };
}
