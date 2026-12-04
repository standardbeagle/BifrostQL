import type { AdvancedFilter, TableFilter } from '@bifrostql/types';
import { buildGraphqlQuery, type GraphqlRequest } from './query-builder';
import type { RowKeyColumns } from './row-identity';

/**
 * Search a table by a related (child) table's columns as well as its own: the
 * term is matched against the child's `fields`, the matching child rows' `key`
 * values are collected, and the table keeps the rows whose key is one of them.
 *
 * @example
 * // Find a client by its own name or by any of its contacts' names or emails.
 * { table: 'contacts', fields: ['name', 'email'], key: 'client_id' }
 */
export interface SearchViaConfig {
  /** The child table the term also searches. */
  table: string;
  /** Child columns the term is matched against (`_contains`). */
  fields: readonly string[];
  /** Child column holding the parent's key (the foreign key). */
  key: string;
  /**
   * Parent column the child's `key` refers to. Defaults to the table's
   * `rowKey`, which must then be a single column.
   */
  parentKey?: string;
  /**
   * Most child rows read per search. Defaults to 1000. The read asks for one
   * more, so a search with more matches than this reports itself truncated
   * instead of quietly dropping them. The server's row ceiling
   * (`max-query-rows`) also caps it.
   */
  limit?: number;
}

/** Child rows read per search when `limit` is not set. */
export const DEFAULT_SEARCH_VIA_LIMIT = 1000;

/**
 * The parent column `searchVia` filters on: `parentKey`, else the table's
 * single-column `rowKey`. A composite `rowKey` with no `parentKey` cannot be
 * matched by one child column, so it is refused here rather than guessed at
 * by taking its first column.
 */
export function resolveSearchParentKey(
  rowKey: RowKeyColumns,
  via: SearchViaConfig,
): string {
  if (via.parentKey) return via.parentKey;
  if (typeof rowKey === 'string') return rowKey;
  if (rowKey.length === 1) return rowKey[0];
  throw new Error(
    `searchVia on "${via.table}" needs \`parentKey\`: the table's rowKey (${rowKey.join(', ')}) is composite, ` +
      `and one child column (\`${via.key}\`) cannot match a composite key.`,
  );
}

function containsAny(fields: readonly string[], term: string): AdvancedFilter {
  const branches: TableFilter[] = fields.map((field) => ({
    [field]: { _contains: term },
  }));
  return branches.length === 1 ? branches[0] : { _or: branches };
}

/**
 * The child read for one term: the `key` of every child row matching the term
 * on any of `fields`, at most `limit + 1` rows, with the unpaged `total`.
 */
export function buildSearchViaRequest(
  via: SearchViaConfig,
  term: string,
): GraphqlRequest {
  if (via.fields.length === 0) {
    throw new Error(`searchVia on "${via.table}" needs at least one field.`);
  }
  const limit = via.limit ?? DEFAULT_SEARCH_VIA_LIMIT;
  return buildGraphqlQuery(via.table, {
    filter: containsAny(via.fields, term),
    fields: [via.key],
    pagination: { limit: limit + 1 },
  });
}

/** The distinct, non-null `key` values of the child rows, in first-seen order. */
export function collectSearchKeys(
  rows: readonly Record<string, unknown>[],
  key: string,
): unknown[] {
  const seen = new Set<unknown>();
  for (const row of rows) {
    const value = row[key];
    if (value !== null && value !== undefined) seen.add(value);
  }
  return [...seen];
}

/**
 * Whether the child read may have missed matches: more rows came back than
 * the limit (the read asks for one extra), or the server counted more
 * matches than it returned (its own row ceiling clamped the read).
 */
export function isSearchViaTruncated(
  returned: number,
  total: number | undefined,
  limit: number,
): boolean {
  return returned > limit || (total !== undefined && total > returned);
}

/**
 * The table's search filter for one term: any own field contains it, or the
 * row's key is one of the child keys. With no child keys the `_in` branch is
 * left out (an empty `_in` is never sent). With no branch at all, the filter
 * matches nothing (`parentKey` is a key, so never null) rather than
 * everything.
 */
export function buildTableSearchFilter(
  term: string,
  ownFields: readonly string[],
  via?: { parentKey: string; keys: readonly unknown[] },
): AdvancedFilter | undefined {
  if (term === '') return undefined;
  const branches: TableFilter[] = ownFields.map((field) => ({
    [field]: { _contains: term },
  }));
  if (via && via.keys.length > 0) {
    branches.push({ [via.parentKey]: { _in: [...via.keys] } } as TableFilter);
  }
  if (branches.length === 0) {
    return via ? { [via.parentKey]: { _null: true } } : undefined;
  }
  return branches.length === 1 ? branches[0] : { _or: branches };
}

/** `a AND b`, leaving out whichever is absent. */
export function andFilters(
  a: AdvancedFilter | undefined,
  b: AdvancedFilter | undefined,
): AdvancedFilter | undefined {
  if (!a) return b;
  if (!b) return a;
  return { _and: [a, b] };
}
