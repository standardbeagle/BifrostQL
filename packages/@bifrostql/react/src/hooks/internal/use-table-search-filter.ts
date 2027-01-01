import { useEffect, useMemo, useRef, useState } from 'react';
import type { AdvancedFilter } from '@bifrostql/types';
import type { RowKeyColumns } from '../../utils/row-identity';
import {
  assertSearchLinks,
  buildTableSearchFilter,
  parseSearchField,
  resolveSearchParentKey,
  type SearchViaConfig,
} from '../../utils/table-search';
import {
  readFromUrl,
  writeSearchToUrl,
  type UrlStateCodec,
} from '../../utils/url-state';
import { canAccessUrl } from '../../utils/dom-env';
import { useSearchTerm, type SearchTerm } from './use-table-search';
import { useTableSearchVia, type SearchViaState } from './use-table-search-via';
import { useTableSearchLinks } from './use-table-search-links';

export interface UseTableSearchFilterOptions {
  /** The table searched; its links decide which dotted fields are allowed. */
  table: string;
  searchDebounceMs: number;
  searchFields: readonly string[] | undefined;
  searchVia: SearchViaConfig | undefined;
  /**
   * The table's key columns: `[]` for a keyless table, `undefined` while
   * the key is still being read (a `searchVia` without `parentKey` waits).
   */
  rowKey: RowKeyColumns | undefined;
  /** Moves the table to a page; a new search starts from the first. */
  setPage: (page: number) => void;
  /**
   * URL sync: the term is read from `<prefix>_search` on mount and written
   * back as it changes. Off when `enabled` is false.
   */
  urlSync?: { enabled: boolean; prefix: string; codec?: UrlStateCodec };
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
 * child keys, and the filter built from both. A dotted search field
 * (`clients.name`) searches through a to-one link; one through a to-many or
 * composite-key link, or through two links, throws at render.
 */
export function useTableSearchFilter({
  table,
  searchDebounceMs,
  searchFields,
  searchVia,
  rowKey,
  setPage,
  urlSync,
}: UseTableSearchFilterOptions): UseTableSearchFilterResult {
  // Resolved before any request: a composite rowKey with no parentKey throws
  // here, at render, instead of filtering by one column of the key.
  const parentKey =
    searchVia && (rowKey !== undefined || searchVia.parentKey)
      ? resolveSearchParentKey(rowKey ?? [], searchVia)
      : undefined;
  // A searchVia whose parent column waits on the schema's key searches
  // nothing until it is known, rather than the own fields alone.
  const parentKeyPending = searchVia !== undefined && parentKey === undefined;
  // Read once, on mount: the URL seeds the term, then follows it.
  const [seed] = useState(() =>
    urlSync?.enabled && canAccessUrl()
      ? (readFromUrl(urlSync.prefix, urlSync.codec).search ?? '')
      : '',
  );
  const term = useSearchTerm(searchDebounceMs, seed);
  const trimmed = term.debouncedSearch.trim();
  const via = useTableSearchVia({ via: searchVia, term: trimmed });
  // With searchVia, the table filters by the last term whose child keys have
  // arrived, so the own-field half and the child half describe the same term.
  const effectiveTerm = searchVia ? via.term : trimmed;
  const fieldsKey = searchFields?.join('\u0000') ?? '';
  const fields = useMemo(
    () => (fieldsKey === '' ? [] : fieldsKey.split('\u0000')),
    [fieldsKey],
  );
  // The shape of every field is checked now, before any request: a path
  // through two links or a non-GraphQL segment throws at render.
  const hasDottedField = fields.some(
    (field) => parseSearchField(field).link !== undefined,
  );
  const searchLinks = useTableSearchLinks(table, hasDottedField);
  // A to-many or composite-key link throws once the table's links are known.
  // When they cannot be read the nested filter goes out and the server,
  // which refuses the same links, has the last word.
  if (searchLinks.links) assertSearchLinks(fields, searchLinks.links);
  const searchFilter = useMemo(
    () =>
      // Until the links are known a dotted field is unchecked, so nothing is
      // searched yet, as a searchVia term waits for its child keys.
      searchLinks.pending || parentKeyPending
        ? undefined
        : buildTableSearchFilter(
            effectiveTerm,
            fields,
            parentKey !== undefined ? { parentKey, keys: via.keys } : undefined,
          ),
    [
      searchLinks.pending,
      parentKeyPending,
      effectiveTerm,
      fields,
      parentKey,
      via.keys,
    ],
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
  const syncCodec = urlSync?.codec;
  const lastWrittenRef = useRef(seed);
  useEffect(() => {
    if (!syncEnabled || lastWrittenRef.current === trimmed) return;
    lastWrittenRef.current = trimmed;
    writeSearchToUrl(trimmed, syncPrefix, syncCodec);
  }, [syncEnabled, syncPrefix, syncCodec, trimmed]);

  return { term, via, effectiveTerm, searchFilter };
}
