import { useEffect, useMemo, useRef, useState } from 'react';
import type { AdvancedFilter } from '@bifrostql/types';
import type { RowKeyColumns } from '../../utils/row-identity';
import {
  buildTableSearchFilter,
  resolveSearchParentKey,
  type SearchViaConfig,
} from '../../utils/table-search';
import { readFromUrl, writeSearchToUrl } from '../../utils/url-state';
import { useSearchTerm, type SearchTerm } from './use-table-search';
import { useTableSearchVia, type SearchViaState } from './use-table-search-via';

export interface UseTableSearchFilterOptions {
  searchDebounceMs: number;
  searchFields: readonly string[] | undefined;
  searchVia: SearchViaConfig | undefined;
  rowKey: RowKeyColumns;
  /** Moves the table to a page; a new search starts from the first. */
  setPage: (page: number) => void;
  /**
   * URL sync: the term is read from `<prefix>_search` on mount and written
   * back as it changes. Off when `enabled` is false.
   */
  urlSync?: { enabled: boolean; prefix: string };
}

export interface UseTableSearchFilterResult {
  term: SearchTerm;
  via: SearchViaState;
  /** The term the filter describes (the last settled one with `searchVia`). */
  effectiveTerm: string;
  /** The search half of the table's server filter, if any. */
  searchFilter: AdvancedFilter | undefined;
}

/**
 * Owns the table's server-side search: the debounced term, the `searchVia`
 * child keys, and the filter built from both.
 */
export function useTableSearchFilter({
  searchDebounceMs,
  searchFields,
  searchVia,
  rowKey,
  setPage,
  urlSync,
}: UseTableSearchFilterOptions): UseTableSearchFilterResult {
  // Resolved before any request: a composite rowKey with no parentKey throws
  // here, at render, instead of filtering by one column of the key.
  const parentKey = searchVia
    ? resolveSearchParentKey(rowKey, searchVia)
    : undefined;
  // Read once, on mount: the URL seeds the term, then follows it.
  const [seed] = useState(() =>
    urlSync?.enabled && typeof window !== 'undefined'
      ? (readFromUrl(urlSync.prefix).search ?? '')
      : '',
  );
  const term = useSearchTerm(searchDebounceMs, seed);
  const trimmed = term.debouncedSearch.trim();
  const via = useTableSearchVia({ via: searchVia, term: trimmed });
  // With searchVia, the table filters by the last term whose child keys have
  // arrived, so the own-field half and the child half describe the same term.
  const effectiveTerm = searchVia ? via.term : trimmed;
  const fieldsKey = searchFields?.join('\u0000') ?? '';
  const searchFilter = useMemo(
    () =>
      buildTableSearchFilter(
        effectiveTerm,
        fieldsKey === '' ? [] : fieldsKey.split('\u0000'),
        parentKey !== undefined ? { parentKey, keys: via.keys } : undefined,
      ),
    [effectiveTerm, fieldsKey, parentKey, via.keys],
  );

  // A term restored from the URL keeps the page restored with it.
  const lastTermRef = useRef(seed);
  useEffect(() => {
    if (lastTermRef.current === effectiveTerm) return;
    // With searchVia, the effective term lags at '' until the restored
    // term's child keys arrive; that lag is not a new search.
    if (
      effectiveTerm === '' &&
      via.pending &&
      trimmed === lastTermRef.current
    ) {
      return;
    }
    lastTermRef.current = effectiveTerm;
    setPage(0);
  }, [effectiveTerm, setPage, via.pending, trimmed]);

  const syncEnabled = urlSync?.enabled === true;
  const syncPrefix = urlSync?.prefix ?? '';
  const lastWrittenRef = useRef(seed);
  useEffect(() => {
    if (!syncEnabled || lastWrittenRef.current === trimmed) return;
    lastWrittenRef.current = trimmed;
    writeSearchToUrl(trimmed, syncPrefix);
  }, [syncEnabled, syncPrefix, trimmed]);

  return { term, via, effectiveTerm, searchFilter };
}
