import { rowKeyFilter } from '@bifrostql/react';

/** What a column takes in a filter or a mutation. */
export type ColumnValue = string | number | boolean | null | undefined;

/** A row as GraphQL returns it. */
export type Row = Record<string, unknown>;

/**
 * One table as the server describes it to the signed-in caller: what it is
 * called, which columns key it, and what this caller may do with it.
 */
export interface ServedTable {
  /** The GraphQL root field. */
  name: string;
  /** The primary-key columns, in key order. */
  keys: readonly string[];
  /** Whether the table allows `action` (`read`, `create`, `update`, `delete`). */
  can: (action: string) => boolean;
  readable: (column: string) => boolean;
  writable: (column: string) => boolean;
  /** `raw` (a form or route value) as the column's GraphQL type takes it. */
  value: (column: string, raw: unknown) => ColumnValue;
}

/**
 * Convert an input's value to what a column of `paramType` accepts: the server
 * takes an `Int` only as a number, and inputs and route params are strings.
 * An emptied input is `null`.
 */
export function toColumnValue(
  paramType: string | undefined,
  raw: unknown,
): ColumnValue {
  if (raw === '') {
    return null;
  }
  if (raw === null || raw === undefined || !/^Int!?$/.test(paramType ?? '')) {
    return raw as ColumnValue;
  }
  const number = Number(raw);
  return Number.isSafeInteger(number) ? number : (raw as ColumnValue);
}

/** The key columns of `row` with their values: what a mutation names the row by. */
export function keyOf(table: ServedTable, row: Row): Row {
  return Object.fromEntries(table.keys.map((column) => [column, row[column]]));
}

/**
 * One string per row, for React keys, routes and matching a foreign-key value:
 * the key itself, or every part of a composite key.
 */
export function rowId(table: ServedTable, row: Row): string {
  const values = table.keys.map((column) => row[column]);
  return values.length === 1 ? String(values) : JSON.stringify(values);
}

/** The path segment that names `row`. */
export function rowPath(table: ServedTable, row: Row): string {
  return encodeURIComponent(rowId(table, row));
}

/**
 * The filter matching the row a route segment names, or `undefined` without a
 * segment or a key.
 */
export function routeFilter(table: ServedTable, segment: string | undefined) {
  if (!segment || table.keys.length === 0) {
    return undefined;
  }
  const parts: unknown[] =
    table.keys.length === 1
      ? [segment]
      : (JSON.parse(decodeURIComponent(segment)) as unknown[]);
  return rowKeyFilter(
    table.name,
    table.keys,
    Object.fromEntries(
      table.keys.map((column, i) => [column, table.value(column, parts[i])]),
    ),
  );
}

/**
 * The filter matching the rows whose keys are `ids`, such as the values of a
 * foreign key. A composite key cannot be named by one value, so it throws.
 */
export function rowsFilter(
  table: ServedTable,
  ids: ReadonlyArray<string | number>,
) {
  if (ids.length === 0 || table.keys.length === 0) {
    return undefined;
  }
  const filters = ids.map((id) => rowKeyFilter(table.name, table.keys, id));
  return filters.length === 1 ? filters[0] : { _or: filters };
}

/**
 * The `detail` of an insert: the entered values, and the caller's tenant where
 * the table takes one. An empty input is left to the column's default.
 */
export function insertDetail(
  table: ServedTable,
  values: Row,
  tenantId: string | undefined,
): Row {
  const detail: Row = {};
  if (tenantId && table.writable('tenant_id')) {
    detail.tenant_id = table.value('tenant_id', tenantId);
  }
  for (const [column, raw] of Object.entries(values)) {
    if (raw !== undefined && raw !== null && raw !== '') {
      detail[column] = table.value(column, raw);
    }
  }
  return detail;
}

/**
 * The columns among `columns` whose entered value differs from the loaded one.
 * Sending an unchanged value back is still a write the server judges.
 */
export function changedValues(
  table: ServedTable,
  columns: readonly string[],
  values: Row,
  loaded: Row,
): Row {
  return Object.fromEntries(
    columns
      .filter((column) => values[column] !== loaded[column])
      .map((column) => [column, table.value(column, values[column])]),
  );
}
