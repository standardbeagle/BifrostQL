import type { SelectionEntry, SelectionField } from './selection';
import { rowKeyColumnList, type RowKeyColumns } from './row-identity';

/**
 * Rows a grid's multi-join preview reads per parent row: ten labels to show
 * plus one that proves there are more. The badge's count comes from the
 * paged `total`, so the cap never makes it wrong.
 */
export const MULTI_JOIN_PREVIEW_LIMIT = 11;

function keyList(table: string, keyColumns: RowKeyColumns): readonly string[] {
  const columns = rowKeyColumnList(keyColumns);
  if (columns.length === 0) {
    // Guessing a column called `id` would select a field the table may not
    // have and fail the whole grid query.
    throw new Error(
      `Cannot select "${table}": its key columns are unknown, so its rows cannot be identified.`,
    );
  }
  return columns;
}

/**
 * The selection of a to-one foreign-key cell: the FK column itself, and the
 * linked row's key plus label through the relationship field.
 *
 * A single-column destination key is aliased `id`, so a cell reads
 * `row[link].id` whatever the key column is called; a composite key selects
 * every key column under its own name, so a cell can rebuild the full key.
 * The label is aliased `label` unless it is itself a key column.
 *
 * `fkLabelFields('client_id', 'client', ['client_id'], 'name')` selects
 * `client_id client { id: client_id label: name }`.
 *
 * @param column - The FK column on the grid's table (for a composite FK, the
 *   one column the cell is anchored on; the other FK columns are selected as
 *   plain columns by the caller).
 * @param link - The relationship field: the join's `fieldName`, which differs
 *   from the destination table's name when two FKs point at one table.
 * @param destinationKeyColumns - The linked table's primary key, in order.
 * @param labelColumn - The linked table's label column, if it has one.
 */
export function fkLabelFields(
  column: string,
  link: string,
  destinationKeyColumns: RowKeyColumns,
  labelColumn?: string,
): SelectionEntry[] {
  const keys = keyList(link, destinationKeyColumns);
  const fields: SelectionEntry[] =
    keys.length === 1
      ? keys.map((key) => ({ alias: 'id', name: key }))
      : [...keys];
  if (labelColumn !== undefined && !keys.includes(labelColumn)) {
    fields.push({ alias: 'label', name: labelColumn });
  }
  return [column, { name: link, fields }];
}

/**
 * The selection of a grid's multi-join (one-to-many) cell: a preview of at
 * most `limit` linked rows (their key and label) plus the true `total`, as
 * `orders(limit: 11) { total data { id title } }`.
 *
 * @param link - The child collection field on the parent type.
 * @param keyColumns - The child table's primary key, in order.
 * @param labelColumn - The child table's label column, if it has one.
 * @param limit - Rows read per parent; defaults to
 *   {@link MULTI_JOIN_PREVIEW_LIMIT}.
 */
export function multiJoinPreviewField(
  link: string,
  keyColumns: RowKeyColumns,
  labelColumn?: string,
  limit: number = MULTI_JOIN_PREVIEW_LIMIT,
): SelectionField {
  if (!Number.isSafeInteger(limit) || limit < 1) {
    throw new Error(
      `Invalid multi-join preview limit for "${link}": ${String(limit)}`,
    );
  }
  const data = [...keyList(link, keyColumns)];
  if (labelColumn !== undefined && !data.includes(labelColumn)) {
    data.push(labelColumn);
  }
  return {
    name: link,
    args: { limit },
    fields: ['total', { name: 'data', fields: data }],
  };
}

/** What {@link gridColumnNames} needs to know about a column. */
export interface GridColumnInfo {
  name: string;
  isPrimaryKey?: boolean;
  /**
   * The server's `isLargeValue` flag: the dialect says the column holds a
   * large value (a LOB, `varchar(max)`). PostgreSQL `text` and SQLite `TEXT`
   * are ordinary strings and are not flagged.
   */
  isLargeValue?: boolean;
}

/**
 * The columns a grid page selects. With `omitLargeValues`, large-value
 * columns are left out: a grid shows a badge for them, and reading every
 * row's full payload is a page's largest cost. Key columns are always kept,
 * because they carry row identity.
 */
export function gridColumnNames(
  columns: readonly GridColumnInfo[],
  options: { omitLargeValues?: boolean } = {},
): string[] {
  return columns
    .filter(
      (column) =>
        !options.omitLargeValues ||
        column.isPrimaryKey === true ||
        column.isLargeValue !== true,
    )
    .map((column) => column.name);
}
