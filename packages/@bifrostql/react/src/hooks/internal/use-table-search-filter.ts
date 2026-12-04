import { useEffect, useMemo, useRef } from 'react';
import type { AdvancedFilter } from '@bifrostql/types';
import type { RowKeyColumns } from '../../utils/row-identity';
import {
  buildTableSearchFilter,
  resolveSearchParentKey,
  type SearchViaConfig,
} from '../../utils/table-search';
import { useSearchTerm, type SearchTerm } from './use-table-search';
import { useTableSearchVia, type SearchViaState } from './use-table-search-via';

export interface UseTableSearchFilterOptions {
  searchDebounceMs: number;
  searchFields: readonly string[] | undefined;
  searchVia: SearchViaConfig | undefined;
  rowKey: RowKeyColumns;
  /** Moves the table to a page; a new search starts from the first. */
  setPage: (page: number) => void;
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
}: UseTableSearchFilterOptions): UseTableSearchFilterResult {
  // Resolved before any request: a composite rowKey with no parentKey throws
  // here, at render, instead of filtering by one column of the key.
  const parentKey = searchVia
    ? resolveSearchParentKey(rowKey, searchVia)
    : undefined;
  const term = useSearchTerm(searchDebounceMs);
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

  const lastTermRef = useRef(effectiveTerm);
  useEffect(() => {
    if (lastTermRef.current === effectiveTerm) return;
    lastTermRef.current = effectiveTerm;
    setPage(0);
  }, [effectiveTerm, setPage]);

  return { term, via, effectiveTerm, searchFilter };
}
