import type {
  QueryOptions,
  SortOption,
  AdvancedFilter,
  CompoundFilter,
} from '../types';
import { assertFilterOperator, assertGraphqlName } from './graphql-identifiers';

function isCompoundFilter(filter: AdvancedFilter): filter is CompoundFilter {
  return '_and' in filter || '_or' in filter;
}

/**
 * A field's value is a relationship sub-filter (the related table's own
 * filter) rather than an operator object when it is an object none of whose
 * keys is an operator-shaped `_name`. Every operator starts with `_`, so a
 * misspelt operator (`{ _contans: 'a' }`) still fails as an operator.
 */
function isRelationshipFilter(value: object): boolean {
  if (Array.isArray(value)) return false;
  const keys = Object.keys(value);
  return keys.length > 0 && keys.every((key) => !key.startsWith('_'));
}

/**
 * Translate a client filter into the server's `TableFilter<Name>Input` value.
 * The result travels as the `$filter` variable, never as GraphQL text, so a
 * filter value cannot change the document and every distinct value reuses
 * one parsed document. Field names and operators are still validated: a bad
 * name is a programming error worth failing on here, not a server round-trip.
 */
export function buildFilterInput(
  filter: AdvancedFilter,
): Record<string, unknown> {
  if (isCompoundFilter(filter)) {
    const input: Record<string, unknown> = {};
    if (filter._and) input.and = filter._and.map(buildFilterInput);
    if (filter._or) input.or = filter._or.map(buildFilterInput);
    return input;
  }

  const input: Record<string, unknown> = {};
  for (const [field, value] of Object.entries(filter)) {
    assertGraphqlName(field, 'filter field');
    if (value === null) {
      input[field] = { _null: true };
      continue;
    }
    if (typeof value !== 'object') {
      input[field] = { _eq: value };
      continue;
    }
    if (isRelationshipFilter(value)) {
      // `{ clients: { name: { _contains: 'a' } } }`: the field is a to-one
      // link and the value is the parent table's filter. The server decides
      // whether the link can be filtered through.
      input[field] = buildFilterInput(value as AdvancedFilter);
      continue;
    }
    const ops: Record<string, unknown> = {};
    for (const [op, val] of Object.entries(value as Record<string, unknown>)) {
      assertFilterOperator(op);
      if (op === '_between' && Array.isArray(val) && val.length === 2) {
        ops._gte = val[0];
        ops._lte = val[1];
      } else if (op === '_nnull') {
        // The schema exposes only `_null: Boolean`; map the client-side
        // `_nnull` convenience onto it instead of sending an operator the
        // server rejects.
        ops._null = !val;
      } else {
        ops[op] = val;
      }
    }
    input[field] = ops;
  }
  return input;
}

/** The server's filter input type for a table: `TableFilter<GraphQlName>Input`. */
export function tableFilterTypeName(table: string): string {
  assertGraphqlName(table, 'table');
  return `TableFilter${table}Input`;
}

/**
 * The server's sort-enum member stem for a sort field: the column's own name,
 * or `<link>__<column>` for a one-level dotted path through a to-one link
 * (`clients.name` → `clients__name`, sent as `clients__name_asc`). Every
 * segment is validated as a GraphQL name; a deeper path throws, because the
 * server sorts through one to-one link only. Whether the link is to-one and
 * the column sortable is the server's sort enum to say; see
 * `useBifrostTable`'s `sorting.canSort`.
 */
export function sortMemberStem(field: string): string {
  const segments = field.split('.');
  if (segments.length > 2) {
    throw new Error(
      `Invalid GraphQL sort field: ${field} (the server sorts through one to-one relation at most)`,
    );
  }
  for (const segment of segments) assertGraphqlName(segment, 'sort field');
  return segments.join('__');
}

function buildSortArgs(sort: readonly SortOption[]): string {
  if (sort.length === 0) return '';
  const parts = sort.map((s) => {
    const stem = sortMemberStem(s.field);
    if (s.direction !== 'asc' && s.direction !== 'desc') {
      throw new Error(`Invalid GraphQL sort direction: ${String(s.direction)}`);
    }
    return `${stem}_${s.direction}`;
  });
  return `sort: [${parts.join(', ')}]`;
}

function assertPaginationValue(value: number, kind: string): void {
  if (!Number.isSafeInteger(value) || value < 0) {
    throw new Error(`Invalid GraphQL pagination ${kind}: ${String(value)}`);
  }
}

function buildPaginationArgs(limit?: number, offset?: number): string {
  const parts: string[] = [];
  if (limit !== undefined) {
    assertPaginationValue(limit, 'limit');
    parts.push(`limit: ${limit}`);
  }
  if (offset !== undefined) {
    assertPaginationValue(offset, 'offset');
    parts.push(`offset: ${offset}`);
  }
  return parts.join(', ');
}

type SelectionTree = Map<string, SelectionTree | null>;

/**
 * Turn field paths into a selection set. A plain name selects a column; a
 * dotted path (`client.name`, `_can.update`) selects through a related
 * object, so `['id', 'client.name', 'client.city']` becomes
 * `id client { name city }`. Every segment must be a GraphQL name, so a
 * path can never add text of its own to the document.
 */
export function buildSelectionSet(
  fields: readonly string[],
  indent = '      ',
): string {
  const root: SelectionTree = new Map();
  for (const path of fields) {
    const segments = path.split('.');
    let node = root;
    segments.forEach((segment, i) => {
      assertGraphqlName(segment, 'selection field');
      const leaf = i === segments.length - 1;
      const existing = node.get(segment);
      if (leaf) {
        if (existing) {
          throw new Error(
            `Invalid GraphQL selection: "${segments.slice(0, i + 1).join('.')}" is selected both as a field and as a nested selection.`,
          );
        }
        if (existing === undefined) node.set(segment, null);
        return;
      }
      if (existing === null) {
        throw new Error(
          `Invalid GraphQL selection: "${segments.slice(0, i + 1).join('.')}" is selected both as a field and as a nested selection.`,
        );
      }
      let child = existing;
      if (!child) {
        child = new Map();
        node.set(segment, child);
      }
      node = child;
    });
  }
  const emit = (tree: SelectionTree): string[] =>
    [...tree].map(([name, sub]) =>
      sub ? `${name} { ${emit(sub).join(' ')} }` : name,
    );
  return emit(root).join(`\n${indent}`);
}

/** A GraphQL document plus the variables it declares. */
export interface GraphqlRequest {
  query: string;
  variables: Record<string, unknown>;
}

/**
 * Build the GraphQL request for a BifrostQL table: document text plus
 * variables.
 *
 * The filter travels as a `$filter: TableFilter<table>Input` variable (see
 * {@link buildFilterInput}); only validated names, sort enums and integer
 * pagination appear in the text. Pass both halves to {@link executeGraphQL} or
 * {@link useBifrost}.
 *
 * BifrostQL wraps every top-level table query in a paged envelope — the
 * table field's type carries `data`/`total`/`offset`/`limit`, not the row
 * columns — so the row selection is emitted under `data {}` alongside
 * `total`. A flat selection would be rejected by the server's schema.
 *
 * @param table - The GraphQL table name to query.
 * @param options - Filter, sort, pagination, and field-selection options.
 * @returns The document selecting `total` and `data { <fields> }`, and its
 *   variables (`{ filter }` when a filter is set, else `{}`).
 *
 * @example
 * ```ts
 * const { query, variables } = buildGraphqlQuery('users', {
 *   filter: { active: true },
 *   sort: [{ field: 'name', direction: 'asc' }],
 *   pagination: { limit: 25 },
 *   fields: ['id', 'name', 'email'],
 * });
 * // query: query ($filter: TableFilterusersInput) {
 * //   users(filter: $filter, sort: [name_asc], limit: 25) { total data { id name email } } }
 * // variables: { filter: { active: { _eq: true } } }
 * ```
 */
export function buildGraphqlQuery(
  table: string,
  options: QueryOptions = {},
): GraphqlRequest {
  const { filter, sort, pagination, fields } = options;
  assertGraphqlName(table, 'table');

  const filterInput = filter ? buildFilterInput(filter) : undefined;
  const hasFilter =
    filterInput !== undefined && Object.keys(filterInput).length > 0;

  const args: string[] = [];
  if (hasFilter) args.push('filter: $filter');
  if (sort && sort.length > 0) args.push(buildSortArgs(sort));
  if (pagination) {
    const pag = buildPaginationArgs(pagination.limit, pagination.offset);
    if (pag) args.push(pag);
  }

  const argStr = args.length > 0 ? `(${args.join(', ')})` : '';
  const head = hasFilter
    ? `query ($filter: ${tableFilterTypeName(table)}) `
    : '';
  const variables: Record<string, unknown> = hasFilter
    ? { filter: filterInput }
    : {};

  if (!fields || fields.length === 0) {
    return {
      query: `${head}{
  ${table}${argStr} {
    total
  }
}`,
      variables,
    };
  }

  const fieldStr = buildSelectionSet(fields);

  return {
    query: `${head}{
  ${table}${argStr} {
    total
    data {
      ${fieldStr}
    }
  }
}`,
    variables,
  };
}
