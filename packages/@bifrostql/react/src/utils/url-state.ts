import type { SortOption, TableFilter } from '../types';
import { isGraphqlName } from './graphql-identifiers';

/**
 * Drop filter entries whose field name is not a valid GraphQL name. URL and
 * localStorage state is attacker-controllable; validating here means a hostile
 * field name is filtered out at parse time instead of throwing deep in query
 * construction (assertGraphqlName) and tearing down the component tree.
 */
export function sanitizeFilter(filter: TableFilter): TableFilter {
  const clean: TableFilter = {};
  for (const [field, value] of Object.entries(filter)) {
    if (isGraphqlName(field)) clean[field] = value;
  }
  return clean;
}

/** Table state that can be persisted to and restored from URL search parameters. */
export interface UrlTableState {
  /** Current sort directives. */
  sort?: SortOption[];
  /** Current zero-based page index. */
  page?: number;
  /** Number of rows per page. */
  pageSize?: number;
  /** Active table filters. */
  filter?: TableFilter;
  /**
   * The search term (`<prefix>_search`). Unlike the other keys, leaving it
   * out of {@link writeToUrl} leaves the URL's term alone; `''` removes it.
   */
  search?: string;
  /**
   * The server-grouping column (`useBifrostTable`'s `serverGrouping`).
   * Like `search`, left alone by {@link writeToUrl} unless the key is
   * present; `undefined` then clears it.
   */
  groupBy?: string;
  /** The server-grouping sum column; written like {@link groupBy}. */
  groupSum?: string;
}

/**
 * How table state is stored in the URL's query string. The table hands the
 * codec a copy of the current parameters to read from and write into, so a
 * codec owns only its own parameters and leaves the rest alone.
 *
 * Plug one in through `urlSync: { codec }` to keep an existing URL format
 * (edit-db's `cf` / `filter` / `gb` parameters) so bookmarks keep working.
 * Pass a stable object (a module constant): the table re-subscribes when
 * the codec's identity changes.
 */
export interface UrlStateCodec {
  /**
   * The state the parameters hold. What it returns is still checked: a
   * filter or sort field that is not a GraphQL name is dropped, and a
   * page, page size or search term that is out of range is ignored.
   */
  read(params: URLSearchParams, prefix: string): UrlTableState;
  /**
   * Write each key present in `state` into `params` (a key present with
   * the value `undefined`, or an empty value, clears its parameter); leave
   * the parameters of keys not present alone.
   */
  write(state: UrlTableState, params: URLSearchParams, prefix: string): void;
}

/** Longest search term read back from a URL; a longer one is ignored. */
export const MAX_URL_SEARCH_LENGTH = 500;

/**
 * Serialize an array of sort options into a URL-safe string.
 *
 * @param sort - The sort options to serialize.
 * @returns A comma-separated string like `"name:asc,age:desc"`.
 */
export function serializeSort(sort: SortOption[]): string {
  return sort.map((s) => `${s.field}:${s.direction}`).join(',');
}

/**
 * Parse a serialized sort string back into an array of {@link SortOption}.
 *
 * @param raw - A string like `"name:asc,age:desc"` produced by {@link serializeSort}.
 * @returns Parsed sort options, or an empty array if the input is empty or invalid.
 */
export function parseSort(raw: string): SortOption[] {
  if (!raw) return [];
  return raw
    .split(',')
    .map((part) => {
      const [field, direction] = part.split(':');
      if (
        !field ||
        !isGraphqlName(field) ||
        (direction !== 'asc' && direction !== 'desc')
      )
        return null;
      return { field, direction };
    })
    .filter((s): s is SortOption => s !== null);
}

/**
 * Serialize a {@link TableFilter} to a JSON string for URL storage.
 *
 * @param filter - The filter object to serialize.
 * @returns A JSON string representation.
 */
export function serializeFilter(filter: TableFilter): string {
  return JSON.stringify(filter);
}

/**
 * Parse a JSON string back into a {@link TableFilter}.
 *
 * @param raw - A JSON string produced by {@link serializeFilter}.
 * @returns The parsed filter, or `undefined` if the input is empty or invalid.
 */
export function parseFilter(raw: string): TableFilter | undefined {
  if (!raw) return undefined;
  try {
    const parsed = JSON.parse(raw);
    if (
      typeof parsed !== 'object' ||
      parsed === null ||
      Array.isArray(parsed)
    ) {
      return undefined;
    }
    return sanitizeFilter(parsed as TableFilter);
  } catch {
    return undefined;
  }
}

function has(state: UrlTableState, key: keyof UrlTableState): boolean {
  return Object.prototype.hasOwnProperty.call(state, key);
}

function setOrDelete(
  params: URLSearchParams,
  name: string,
  value: string | undefined,
): void {
  if (value === undefined || value === '') params.delete(name);
  else params.set(name, value);
}

/**
 * react's own URL format: `<prefix>_sort` (`name:asc,age:desc`),
 * `<prefix>_page` (zero-based, left out on the first page), `<prefix>_size`,
 * `<prefix>_filter` (JSON), `<prefix>_search`, and for server grouping
 * `<prefix>_group` / `<prefix>_groupSum`. The default codec.
 */
export const defaultUrlCodec: UrlStateCodec = Object.freeze({
  read(params: URLSearchParams, prefix: string): UrlTableState {
    const state: UrlTableState = {};
    const sortRaw = params.get(`${prefix}_sort`);
    if (sortRaw) state.sort = parseSort(sortRaw);
    const pageRaw = params.get(`${prefix}_page`);
    if (pageRaw) state.page = parseIntegerParam(pageRaw);
    const sizeRaw = params.get(`${prefix}_size`);
    if (sizeRaw) state.pageSize = parseIntegerParam(sizeRaw);
    const filterRaw = params.get(`${prefix}_filter`);
    if (filterRaw) state.filter = parseFilter(filterRaw);
    const searchRaw = params.get(`${prefix}_search`);
    if (searchRaw) state.search = searchRaw;
    const group = params.get(`${prefix}_group`);
    if (group) state.groupBy = group;
    const groupSum = params.get(`${prefix}_groupSum`);
    if (groupSum) state.groupSum = groupSum;
    return state;
  },
  write(state: UrlTableState, params: URLSearchParams, prefix: string): void {
    if (has(state, 'sort')) {
      setOrDelete(
        params,
        `${prefix}_sort`,
        state.sort && state.sort.length > 0
          ? serializeSort(state.sort)
          : undefined,
      );
    }
    if (has(state, 'page')) {
      setOrDelete(
        params,
        `${prefix}_page`,
        state.page !== undefined && state.page > 0
          ? String(state.page)
          : undefined,
      );
    }
    if (has(state, 'pageSize')) {
      setOrDelete(
        params,
        `${prefix}_size`,
        state.pageSize !== undefined ? String(state.pageSize) : undefined,
      );
    }
    if (has(state, 'filter')) {
      setOrDelete(
        params,
        `${prefix}_filter`,
        state.filter && Object.keys(state.filter).length > 0
          ? serializeFilter(state.filter)
          : undefined,
      );
    }
    if (has(state, 'search')) {
      setOrDelete(params, `${prefix}_search`, state.search?.trim());
    }
    if (has(state, 'groupBy')) {
      setOrDelete(params, `${prefix}_group`, state.groupBy);
    }
    if (has(state, 'groupSum')) {
      setOrDelete(params, `${prefix}_groupSum`, state.groupSum);
    }
  },
});

/**
 * What a codec read, checked: names that are not GraphQL names are dropped
 * and out-of-range numbers and terms ignored. URL state is
 * attacker-controllable, whichever codec parsed it.
 */
function checkUrlState(raw: UrlTableState): UrlTableState {
  const state: UrlTableState = {};
  if (Array.isArray(raw.sort)) {
    const sort = raw.sort.filter(
      (s) =>
        s !== null &&
        typeof s === 'object' &&
        typeof s.field === 'string' &&
        isGraphqlName(s.field) &&
        (s.direction === 'asc' || s.direction === 'desc'),
    );
    if (sort.length > 0) state.sort = sort;
  }
  if (Number.isSafeInteger(raw.page) && (raw.page as number) >= 0) {
    state.page = raw.page;
  }
  if (Number.isSafeInteger(raw.pageSize) && (raw.pageSize as number) > 0) {
    state.pageSize = raw.pageSize;
  }
  if (
    raw.filter !== null &&
    typeof raw.filter === 'object' &&
    !Array.isArray(raw.filter)
  ) {
    state.filter = sanitizeFilter(raw.filter);
  }
  const term = typeof raw.search === 'string' ? raw.search.trim() : '';
  if (term && term.length <= MAX_URL_SEARCH_LENGTH) state.search = term;
  if (typeof raw.groupBy === 'string' && isGraphqlName(raw.groupBy)) {
    state.groupBy = raw.groupBy;
  }
  if (typeof raw.groupSum === 'string' && isGraphqlName(raw.groupSum)) {
    state.groupSum = raw.groupSum;
  }
  return state;
}

function replaceUrlParams(
  update: (params: URLSearchParams) => void,
  always = false,
): void {
  const url = new URL(window.location.href);
  const before = url.toString();
  update(url.searchParams);
  const after = url.toString();
  if (always || after !== before) {
    window.history.replaceState(window.history.state, '', after);
  }
}

/**
 * Write table state to the URL search parameters using `history.replaceState`.
 *
 * Parameters are prefixed to avoid collisions when multiple tables share a page.
 * Empty values are removed from the URL. `sort`, `page`, `pageSize` and
 * `filter` are always written (left out means cleared); `search`, `groupBy`
 * and `groupSum` only when present.
 *
 * @param state - The table state to persist.
 * @param prefix - A string prefix for the URL parameter names (e.g. `"users"`).
 * @param codec - The URL format; defaults to {@link defaultUrlCodec}.
 */
export function writeToUrl(
  state: UrlTableState,
  prefix: string,
  codec: UrlStateCodec = defaultUrlCodec,
): void {
  const full: UrlTableState = {
    ...state,
    sort: state.sort,
    page: state.page,
    pageSize: state.pageSize,
    filter: state.filter,
  };
  replaceUrlParams((params) => codec.write(full, params, prefix), true);
}

/**
 * Write only the search term to the URL (`<prefix>_search` in the default
 * format), leaving the other table parameters as they are. An empty term
 * removes it.
 */
export function writeSearchToUrl(
  search: string,
  prefix: string,
  codec: UrlStateCodec = defaultUrlCodec,
): void {
  if (typeof window === 'undefined') return;
  replaceUrlParams((params) => codec.write({ search }, params, prefix));
}

/**
 * Write only the server-grouping columns to the URL, leaving the other
 * table parameters as they are. `null` removes one.
 */
export function writeGroupingToUrl(
  grouping: { groupBy: string | null; groupSum: string | null },
  prefix: string,
  codec: UrlStateCodec = defaultUrlCodec,
): void {
  if (typeof window === 'undefined') return;
  replaceUrlParams((params) =>
    codec.write(
      {
        groupBy: grouping.groupBy ?? undefined,
        groupSum: grouping.groupSum ?? undefined,
      },
      params,
      prefix,
    ),
  );
}

/**
 * Read table state from the current URL search parameters.
 *
 * Returns an empty object when running on the server (no `window`).
 *
 * @param prefix - The parameter prefix used when writing (must match {@link writeToUrl}).
 * @param codec - The URL format; defaults to {@link defaultUrlCodec}.
 * @returns The parsed table state, with only the parameters that were present.
 */
export function readFromUrl(
  prefix: string,
  codec: UrlStateCodec = defaultUrlCodec,
): UrlTableState {
  if (typeof window === 'undefined') return {};
  const params = new URLSearchParams(window.location.search);
  return checkUrlState(codec.read(params, prefix));
}

function parseIntegerParam(raw: string): number | undefined {
  if (!/^-?\d+$/.test(raw)) return undefined;
  const parsed = Number(raw);
  return Number.isSafeInteger(parsed) ? parsed : undefined;
}
