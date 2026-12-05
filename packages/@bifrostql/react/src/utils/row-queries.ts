import type { AdvancedFilter } from '@bifrostql/types';
import {
  buildFilterInput,
  buildGraphqlQuery,
  operationHead,
  tableFieldArguments,
  tableFilterTypeName,
  type GraphqlRequest,
  type TableQueryOptions,
} from './query-builder';
import { buildSelection, type SelectionEntry } from './selection';
import { assertGraphqlName } from './graphql-identifiers';
import {
  keyEqualityFilter,
  resolveRowKey,
  rowKeyColumnList,
  type RowKeyColumns,
  type RowKeyValue,
} from './row-identity';

function assertKeyPart(table: string, column: string, value: unknown): void {
  if (value === null || value === undefined) {
    throw new Error(
      `Cannot identify a row in "${table}": key column ${column} has no value.`,
    );
  }
}

/**
 * The filter matching one row by its key: `{ col: { _eq: v } }` for a
 * single-column key, an `_and` of one equality per column for a composite
 * key. Values are sent as given, so a BigInt or Decimal key passed as a
 * decimal string stays exact, and a key value of `0` is a key like any
 * other. A scalar for a composite key, a missing column or a null part
 * throws instead of matching on fewer columns.
 */
export function rowKeyFilter(
  table: string,
  keyColumns: RowKeyColumns,
  key: RowKeyValue,
): AdvancedFilter {
  const resolved = resolveRowKey(table, keyColumns, key);
  const terms = Object.entries(resolved).map(([column, value]) => {
    assertGraphqlName(column, 'key column');
    assertKeyPart(table, column, value);
    return { [column]: { _eq: value } } as AdvancedFilter;
  });
  return terms.length === 1 ? terms[0] : { _and: terms };
}

function andFilter(
  scope: AdvancedFilter,
  own: AdvancedFilter | undefined,
): AdvancedFilter {
  return own ? { _and: [scope, own] } : scope;
}

/**
 * The paged read of one row by its key, with the caller's own filter, sort
 * and selection on top: `<table>(filter: $filter) { total data { … } }`,
 * where `$filter` is the key filter (ANDed with `options.filter`).
 */
export function buildByIdRequest(
  table: string,
  keyColumns: RowKeyColumns,
  key: RowKeyValue,
  options: TableQueryOptions = {},
): GraphqlRequest {
  return buildGraphqlQuery(table, {
    ...options,
    filter: andFilter(rowKeyFilter(table, keyColumns, key), options.filter),
  });
}

function valueQuery(
  table: string,
  filter: AdvancedFilter,
  fields: readonly SelectionEntry[],
  limit?: number,
): GraphqlRequest {
  assertGraphqlName(table, 'table');
  if (fields.length === 0) {
    throw new Error(
      `Cannot read rows of "${table}": select at least one field.`,
    );
  }
  const selection = buildSelection(fields, '', ['filter']);
  const definitions = [
    `$filter: ${tableFilterTypeName(table)}`,
    ...selection.variableDefinitions,
  ];
  const args = tableFieldArguments({
    filterVariable: 'filter',
    pagination: limit === undefined ? undefined : { limit },
  });
  return {
    query: `${operationHead(definitions)}{ value: ${table}${args} { data { ${selection.text.replace(/\n/g, ' ')} } } }`,
    variables: { filter: buildFilterInput(filter), ...selection.variables },
  };
}

/**
 * A fresh read of one row by its key, as edit-db's content panel does
 * before echoing a row back in an update. The row comes back under the
 * `value` alias: `{ value: { data: [row] } }`.
 */
export function buildSingleRowRequest(
  table: string,
  keyColumns: RowKeyColumns,
  key: RowKeyValue,
  fields: readonly SelectionEntry[],
): GraphqlRequest {
  return valueQuery(table, rowKeyFilter(table, keyColumns, key), fields);
}

/**
 * One read of several rows by key (`or` of one key filter per row, at most
 * `keys.length` rows), so a bulk edit can re-read every selected row in one
 * round trip. Rows come back under the `value` alias. Every key column of
 * every row takes part. Returns `null` when `keys` is empty: there is
 * nothing to read.
 */
export function buildRowsByPkRequest(
  table: string,
  keyColumns: RowKeyColumns,
  keys: readonly RowKeyValue[],
  fields: readonly SelectionEntry[],
): GraphqlRequest | null {
  if (rowKeyColumnList(keyColumns).length === 0) {
    throw new Error(
      `Cannot read rows of "${table}" by key: no key columns are configured.`,
    );
  }
  if (keys.length === 0) return null;
  const filters = keys.map((key) => rowKeyFilter(table, keyColumns, key));
  const filter = filters.length === 1 ? filters[0] : { _or: filters };
  return valueQuery(table, filter, fields, keys.length);
}

/**
 * How a drill (the child rows of one parent row) is scoped.
 *
 * - `foreignKey`: query the child table directly, filtered on its FK
 *   columns equal to the parent row's referenced columns, paired by
 *   position. Composite FKs pair every column.
 * - `parent`: traverse the parent row (found by its key) and read its child
 *   collection field. The server scopes the children, including any
 *   polymorphic discriminator, so a polymorphic join must use this form.
 */
export type DrillScope =
  | {
      kind: 'foreignKey';
      /** FK columns on the child table, in the FK's order. */
      childColumns: RowKeyColumns;
      /** The parent columns the FK references, paired by position. */
      parentColumns: RowKeyColumns;
      parentRow: Record<string, unknown>;
    }
  | {
      kind: 'parent';
      parentTable: string;
      parentKeyColumns: RowKeyColumns;
      parentKey: RowKeyValue;
      /** The child collection field on the parent type. */
      childField: string;
    };

/** A drill request, plus where its paged child envelope sits in the answer. */
export interface DrillRequest extends GraphqlRequest {
  /**
   * Path from `data` to the `{ total, data }` envelope of child rows:
   * `[child]` for a `foreignKey` drill, `[parent, 'data', 0, childField]`
   * for a `parent` drill. See {@link readDrillPage}.
   */
  path: readonly (string | number)[];
}

/**
 * The read of one parent row's child rows, as a pageable grid: the caller's
 * own filter, sort and pagination apply to the child rows inside the
 * parent's scope.
 *
 * A drill with no scope is refused: an unscoped query would return every
 * row of the child table, and a select-all + delete over it would hit rows
 * of other parents. So is a scope whose key cannot be matched in full.
 */
export function buildDrillRequest(
  childTable: string,
  scope: DrillScope | null | undefined,
  options: TableQueryOptions = {},
): DrillRequest {
  if (!scope) {
    throw new Error(
      `Refusing an unscoped drill into "${childTable}": without a parent scope it would read every row of the table.`,
    );
  }
  if (scope.kind === 'foreignKey') {
    const parents = rowKeyColumnList(scope.parentColumns);
    for (const column of parents) {
      assertKeyPart(childTable, column, scope.parentRow[column]);
    }
    const fkFilter = keyEqualityFilter(
      scope.parentRow,
      scope.parentColumns,
      scope.childColumns,
    ) as AdvancedFilter;
    return {
      ...buildGraphqlQuery(childTable, {
        ...options,
        filter: andFilter(fkFilter, options.filter),
      }),
      path: [childTable],
    };
  }
  if (scope.kind !== 'parent') {
    throw new Error(
      `Refusing a drill into "${childTable}" with an unknown scope kind.`,
    );
  }
  const { parentTable, childField } = scope;
  assertGraphqlName(childTable, 'table');
  assertGraphqlName(parentTable, 'table');
  assertGraphqlName(childField, 'child field');
  const parentFilter = rowKeyFilter(
    parentTable,
    scope.parentKeyColumns,
    scope.parentKey,
  );
  const reserved = ['filter', 'childFilter'];
  const definitions = [`$filter: ${tableFilterTypeName(parentTable)}`];
  const variables: Record<string, unknown> = {
    filter: buildFilterInput(parentFilter),
  };
  const childInput = options.filter
    ? buildFilterInput(options.filter)
    : undefined;
  const hasChildFilter =
    childInput !== undefined && Object.keys(childInput).length > 0;
  if (hasChildFilter) {
    definitions.push(`$childFilter: ${tableFilterTypeName(childTable)}`);
    variables.childFilter = childInput;
  }
  const childArgs = tableFieldArguments({
    filterVariable: hasChildFilter ? 'childFilter' : undefined,
    sort: options.sort,
    pagination: options.pagination,
  });
  let inner = 'total';
  if (options.fields && options.fields.length > 0) {
    const selection = buildSelection(options.fields, '', reserved);
    definitions.push(...selection.variableDefinitions);
    Object.assign(variables, selection.variables);
    inner = `total data { ${selection.text.replace(/\n/g, ' ')} }`;
  }
  return {
    query: `${operationHead(definitions)}{ ${parentTable}(filter: $filter) { data { ${childField}${childArgs} { ${inner} } } } }`,
    variables,
    path: [parentTable, 'data', 0, childField],
  };
}

/**
 * The `{ total, data }` envelope of child rows out of a drill answer, or an
 * empty page when the parent row is gone (a `parent` drill whose parent no
 * longer matches its key).
 */
export function readDrillPage<Row = Record<string, unknown>>(
  data: unknown,
  request: Pick<DrillRequest, 'path'>,
): { total: number; data: Row[] } {
  let node: unknown = data;
  for (const step of request.path) {
    if (node === null || typeof node !== 'object') {
      return { total: 0, data: [] };
    }
    node = (node as Record<string | number, unknown>)[step];
  }
  if (node === null || typeof node !== 'object') return { total: 0, data: [] };
  const page = node as { total?: number; data?: Row[] };
  return { total: page.total ?? 0, data: page.data ?? [] };
}
