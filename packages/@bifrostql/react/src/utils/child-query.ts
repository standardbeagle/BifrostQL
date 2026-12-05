import type { AdvancedFilter } from '@bifrostql/types';
import { buildGraphqlQuery, type GraphqlRequest } from './query-builder';
import {
  keyEqualityFilter,
  rowKeyColumnList,
  type RowKeyColumns,
} from './row-identity';

/** Child rows read per expanded row, or per batch, when `limit` is not set. */
export const DEFAULT_CHILD_LIMIT = 1000;

/** The join a `childQuery` describes, with its defaults resolved. */
export interface ChildJoin {
  table: string;
  /** Parent columns, in key order. */
  parentColumns: readonly string[];
  /** Child columns paired with `parentColumns` by position. */
  childColumns: readonly string[];
  /** What the read selects: `fields` plus every child key column. */
  fields: string[];
  limit: number;
}

export function resolveChildJoin(
  childQuery: {
    table: string;
    parentKeyField?: RowKeyColumns;
    childFilterField?: RowKeyColumns;
    fields?: string[];
    limit?: number;
  },
  rowKey: RowKeyColumns,
): ChildJoin {
  const parentKeyField = childQuery.parentKeyField ?? rowKey;
  const childFilterField = childQuery.childFilterField ?? parentKeyField;
  const childColumns = rowKeyColumnList(childFilterField);
  const fields = [...(childQuery.fields ?? [])];
  // The key columns are always read: a batch read is split by them.
  for (const column of childColumns) {
    if (!fields.includes(column)) fields.push(column);
  }
  const limit = childQuery.limit ?? DEFAULT_CHILD_LIMIT;
  if (!Number.isSafeInteger(limit) || limit < 1) {
    throw new Error(
      `childQuery on "${childQuery.table}": limit must be a positive integer.`,
    );
  }
  return {
    table: childQuery.table,
    parentColumns: rowKeyColumnList(parentKeyField),
    childColumns,
    fields,
    limit,
  };
}

/**
 * One string per key tuple, so a parent's key and its children's foreign
 * key compare equal. Values are compared as strings: the server sends a
 * BigInt or Decimal key as a decimal string on both sides.
 */
export function keyTupleId(
  row: Record<string, unknown>,
  columns: readonly string[],
): string {
  return JSON.stringify(columns.map((column) => String(row[column])));
}

/**
 * The read of one parent's children: an AND of equalities over every key
 * column, at most `limit + 1` rows. Throws when the key columns do not pair
 * up or the parent lacks one, rather than joining on fewer columns.
 */
export function buildChildRowRequest(
  join: ChildJoin,
  parentRow: Record<string, unknown>,
): GraphqlRequest {
  const filter = keyEqualityFilter(
    parentRow,
    join.parentColumns,
    join.childColumns,
  ) as AdvancedFilter;
  return buildGraphqlQuery(join.table, {
    fields: join.fields,
    filter,
    pagination: { limit: join.limit + 1 },
  });
}

/**
 * The read of many parents' children in one request: `childColumn: { _in }`
 * for a single-column key, an OR of per-parent equalities for a composite
 * one. At most `limit + 1` rows across every parent.
 */
export function buildChildBatchRequest(
  join: ChildJoin,
  parentRows: readonly Record<string, unknown>[],
): GraphqlRequest {
  let filter: AdvancedFilter;
  if (join.childColumns.length === 1) {
    if (join.parentColumns.length !== 1) {
      // Reading one parent column of a composite key would match children
      // of other parents; the single-row read refuses the same pairing.
      throw new Error(
        `Cannot join on key columns: parent key (${join.parentColumns.join(', ')}) and child key (${join.childColumns.join(', ')}) must name the same number of columns.`,
      );
    }
    const values = new Set<unknown>();
    for (const row of parentRows) {
      const value = row[join.parentColumns[0]];
      // A null key matches no child row; an `_in` never carries it.
      if (value !== null && value !== undefined) values.add(value);
    }
    filter = { [join.childColumns[0]]: { _in: [...values] } } as AdvancedFilter;
  } else {
    filter = {
      _or: parentRows.map(
        (row) =>
          keyEqualityFilter(
            row,
            join.parentColumns,
            join.childColumns,
          ) as AdvancedFilter,
      ),
    } as AdvancedFilter;
  }
  return buildGraphqlQuery(join.table, {
    fields: join.fields,
    filter,
    pagination: { limit: join.limit + 1 },
  });
}

/**
 * Whether a child read hit its cap: the extra row came back, or the server
 * counted more matches than it returned (its own row ceiling clamped it).
 */
export function isChildReadTruncated(
  returned: number,
  total: number | undefined,
  limit: number,
): boolean {
  return returned > limit || (total !== undefined && total > returned);
}

/** Child rows grouped by the parent key tuple their foreign key names. */
export function groupChildRows(
  rows: readonly Record<string, unknown>[],
  childColumns: readonly string[],
): Map<string, Record<string, unknown>[]> {
  const groups = new Map<string, Record<string, unknown>[]>();
  for (const row of rows) {
    const id = keyTupleId(row, childColumns);
    const group = groups.get(id);
    if (group) group.push(row);
    else groups.set(id, [row]);
  }
  return groups;
}
