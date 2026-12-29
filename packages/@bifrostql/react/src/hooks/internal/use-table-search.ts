import { useCallback, useEffect, useRef, useState } from 'react';
import type { SearchState } from '../use-bifrost-table.types';

export interface SearchTerm {
  debouncedSearch: string;
  setSearch: (value: string) => void;
  isSearchPending: boolean;
}

/**
 * Owns the debounced search input. Runs before the data query, which filters
 * by the debounced term.
 */
export function useSearchTerm(
  searchDebounceMs: number,
  initialTerm = '',
): SearchTerm {
  const [debouncedSearch, setDebouncedSearch] = useState(initialTerm);
  const [isSearchPending, setIsSearchPending] = useState(false);
  const searchDebounceTimerRef = useRef<
    ReturnType<typeof setTimeout> | undefined
  >(undefined);

  const setSearch = useCallback(
    (value: string) => {
      setIsSearchPending(true);

      if (searchDebounceTimerRef.current) {
        clearTimeout(searchDebounceTimerRef.current);
      }

      searchDebounceTimerRef.current = setTimeout(() => {
        setDebouncedSearch(value);
        setIsSearchPending(false);
      }, searchDebounceMs);
    },
    [searchDebounceMs],
  );

  useEffect(() => {
    return () => {
      if (searchDebounceTimerRef.current) {
        clearTimeout(searchDebounceTimerRef.current);
      }
    };
  }, []);

  return { debouncedSearch, setSearch, isSearchPending };
}

export interface UseTableSearchOptions {
  term: SearchTerm;
  isLoading: boolean;
  dataLength: number;
  truncated: boolean;
  viaError: Error | null;
}

/**
 * Assembles the search state: the debounced term, plus request metrics
 * (count, last request time, staleness) for the table's data fetching and
 * what `searchVia` reported.
 */
export function useTableSearch({
  term,
  isLoading,
  dataLength,
  truncated,
  viaError,
}: UseTableSearchOptions): SearchState {
  // Request metrics, derived while rendering from the loading flag's previous
  // value: each false -> true transition is one request.
  const [requestMetrics, setRequestMetrics] = useState<{
    wasLoading: boolean;
    count: number;
    lastTime: number | null;
  }>({ wasLoading: false, count: 0, lastTime: null });
  if (isLoading !== requestMetrics.wasLoading) {
    setRequestMetrics((prev) =>
      isLoading
        ? { wasLoading: true, count: prev.count + 1, lastTime: Date.now() }
        : { ...prev, wasLoading: false },
    );
  }

  const isStale = isLoading && dataLength > 0;

  return {
    ...term,
    requestCount: requestMetrics.count,
    lastRequestTime: requestMetrics.lastTime,
    isStale,
    truncated,
    viaError,
  };
}
