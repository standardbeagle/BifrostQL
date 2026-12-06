import type {
  QueryOptions,
  SortOption,
  AdvancedFilter,
  CompoundFilter,
} from '../types';
import { assertFilterOperator, assertGraphqlName } from './graphql-identifiers';
import { buildSelection, type SelectionEntry } from './selection';

export { buildSelection, buildSelectionSet } from './selection';
export type {
  SelectionArgument,
  SelectionEntry,
  SelectionField,
  SelectionResult,
  SelectionVariable,
} from './selection';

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
 * (`clients.name` → `clients__name`, sent as `clients__name_asc`), or
 * `<link>__exists` for a to-many link (`pins.exists` → `pins__exists`). Every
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

/**
 * The argument list of a table (or child collection) field: the filter
 * variable, sort enums and integer pagination, in that order. Empty when
 * none is set.
 *
 * @internal Shared by the root and drill builders.
 */
export function tableFieldArguments(options: {
  filterVariable?: string;
  sort?: readonly SortOption[];
  pagination?: { limit?: number; offset?: number };
}): string {
  const args: string[] = [];
  if (options.filterVariable !== undefined) {
    assertGraphqlName(options.filterVariable, 'variable');
    args.push(`filter: $${options.filterVariable}`);
  }
  if (options.sort && options.sort.length > 0) {
    args.push(buildSortArgs(options.sort));
  }
  if (options.pagination) {
    const pag = buildPaginationArgs(
      options.pagination.limit,
      options.pagination.offset,
    );
    if (pag) args.push(pag);
  }
  return args.length > 0 ? `(${args.join(', ')})` : '';
}

/**
 * {@link QueryOptions} whose `fields` may also hold `SelectionField` entries:
 * aliases, field arguments and nested selections (see `buildSelection`).
 */
export interface TableQueryOptions extends Omit<QueryOptions, 'fields'> {
  fields?: readonly SelectionEntry[];
}

/** @internal The `query (...) ` head declaring `definitions`, or nothing. */
export function operationHead(definitions: readonly string[]): string {
  return definitions.length > 0 ? `query (${definitions.join(', ')}) ` : '';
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
  options: TableQueryOptions = {},
): GraphqlRequest {
  const { filter, sort, pagination, fields } = options;
  assertGraphqlName(table, 'table');

  const filterInput = filter ? buildFilterInput(filter) : undefined;
  const hasFilter =
    filterInput !== undefined && Object.keys(filterInput).length > 0;

  const argStr = tableFieldArguments({
    filterVariable: hasFilter ? 'filter' : undefined,
    sort,
    pagination,
  });
  const definitions = hasFilter
    ? [`$filter: ${tableFilterTypeName(table)}`]
    : [];
  const variables: Record<string, unknown> = hasFilter
    ? { filter: filterInput }
    : {};

  if (!fields || fields.length === 0) {
    return {
      query: `${operationHead(definitions)}{
  ${table}${argStr} {
    total
  }
}`,
      variables,
    };
  }

  const selection = buildSelection(fields, '      ', ['filter']);
  definitions.push(...selection.variableDefinitions);
  Object.assign(variables, selection.variables);

  return {
    query: `${operationHead(definitions)}{
  ${table}${argStr} {
    total
    data {
      ${selection.text}
    }
  }
}`,
    variables,
  };
}
