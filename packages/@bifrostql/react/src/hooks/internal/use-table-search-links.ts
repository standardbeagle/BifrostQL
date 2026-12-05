import { useMemo } from 'react';
import { useBifrost } from '../use-bifrost';
import { isGraphqlName } from '../../utils/graphql-identifiers';
import {
  searchLinksFromSchema,
  type SearchLinks,
  type SearchLinksSchema,
} from '../../utils/table-search';

/**
 * The table's links from `_dbSchema`: each to-one link's filter field and key
 * columns, and each to-many link's field. The table name travels as a
 * variable.
 */
export const SEARCH_LINKS_QUERY =
  'query SearchLinks($table: String!) { _dbSchema(graphQlName: $table) { singleJoins { fieldName sourceColumnNames } multiJoins { fieldName } } }';

interface SearchLinksAnswer {
  _dbSchema?: SearchLinksSchema[] | null;
}

export interface SearchLinksState {
  /**
   * The table's links, or `null` when there is nothing to check against: no
   * dotted search field, the read failed, or the table is not projected to
   * the caller. With `null` the server is the only check.
   */
  links: SearchLinks | null;
  /** A dotted search field waits on this read. */
  pending: boolean;
}

/**
 * Reads the table's links when a search field goes through one
 * (`clients.name`), so a path through a to-many link is refused before any
 * search is sent. `_dbSchema` is the schema's own statement of which links
 * are to-one, published to every caller who can see both tables; the sort
 * enum's `<link>__<column>` members would also tell, but only for sortable
 * columns and only while introspection is on.
 */
export function useTableSearchLinks(
  table: string,
  hasDottedField: boolean,
): SearchLinksState {
  const active = hasDottedField && isGraphqlName(table);
  const result = useBifrost<SearchLinksAnswer>(
    SEARCH_LINKS_QUERY,
    { table },
    { enabled: active, retry: false, staleTime: Infinity },
  );
  const schema = active ? result.data?._dbSchema?.[0] : undefined;
  const links = useMemo(
    () => (schema ? searchLinksFromSchema(schema) : null),
    [schema],
  );
  return {
    links,
    pending: active && result.data === undefined && result.error == null,
  };
}
