/**
 * @module lib/row-label
 *
 * The one place a row's display label is resolved. Every surface that names a
 * row of a linked table reads it through here: the grid's foreign-key cell, the
 * record dialog's and form runner's foreign-key fields (through table-ref's
 * reference queries), and the drill breadcrumb. Before, each read the table's
 * `labelColumn` its own way, so a form showed a customer as `8` where the grid
 * showed its name, and the breadcrumb said `Customer #8`.
 *
 * The label column is the table's `labelColumn` (the `label` metadata, or the
 * column the server detects); a table with none falls back to its first key
 * column, then its first column, never a guessed literal like `id`.
 */
import type { Table } from '../types/schema';
import { pkColumnsOf } from './row-id';
import { isNumericScalar } from './scalar-types';

type LabelTable = Pick<Table, 'labelColumn' | 'primaryKeys' | 'columns'>;

/**
 * The column whose value names a row of `table`, or undefined when the table
 * has no columns at all. (Taking the first key column is a display fallback,
 * not a composite-key shortcut: one column is all a label can show.) `||`, not
 * `??`, so an empty-string labelColumn falls through.
 */
export function labelColumnOf(table: LabelTable): string | undefined {
    return table.labelColumn || pkColumnsOf(table).at(0)?.name || table.columns.at(0)?.name || undefined;
}

/**
 * Whether `table` has a label of its own: a label column that is not one of its
 * key columns. A table labelled by its key (or with no label metadata, so the
 * server named the key) is identified by `#key` instead.
 */
export function hasOwnLabel(table: LabelTable | undefined): boolean {
    if (!table) return false;
    const label = labelColumnOf(table);
    return !!label && !(table.primaryKeys ?? []).includes(label);
}

function text(value: unknown): string {
    return value === null || value === undefined ? '' : String(value);
}

/**
 * The text a foreign-key cell shows for its joined row, as the grid query
 * selects it: the label column as `label` when it is not a key column, and
 * otherwise from the key itself, the `id` alias for a single-column key or
 * verbatim for a composite one. "" when neither is there.
 */
export function joinedRowLabel(row: Record<string, unknown> | undefined, joinSchema: LabelTable | undefined): string {
    if (!row) return '';
    if (row.label !== null && row.label !== undefined) return String(row.label);
    if (!joinSchema) return '';
    const labelColumn = labelColumnOf(joinSchema);
    const keys = joinSchema.primaryKeys ?? [];
    if (!labelColumn || !keys.includes(labelColumn)) return '';
    return text(keys.length === 1 ? row.id : row[labelColumn]);
}

/**
 * The label of a row of `table` read with its own columns (a grid row), or
 * undefined when the table has no label of its own or the row leaves it empty,
 * so the caller shows the row's key (`#8`).
 */
export function ownRowLabel(row: Record<string, unknown> | undefined, table: LabelTable | undefined): string | undefined {
    if (!row || !table || !hasOwnLabel(table)) return undefined;
    const value = text(row[labelColumnOf(table)!]);
    return value === '' ? undefined : value;
}

/**
 * The text a foreign key shows when its value names no row of the linked
 * table (an orphan: a legacy table with no constraint, a link inferred from
 * column names, a constraint created NOCHECK): the stored key, then that
 * nothing matched, so it never reads as NULL or as a linked row's label.
 * `tableLabel` is the linked table's display label, `keyType` the GraphQL type
 * of the column that holds the key (isNoLinkKey). Every surface that names
 * a linked row (grid cell, record dialog, form runner, subform, filter chip,
 * grouped-grid bucket, the desktop UI's pivot, charts and reports) says it
 * through here.
 */
export function unmatchedKeyText(key: unknown, tableLabel: string, keyType?: string): string {
    return `${text(key)} (${isNoLinkKey(key, keyType) ? 'none' : unmatchedRowPhrase(tableLabel)})`;
}

/**
 * Whether a foreign key that names no row says "none" rather than points at a
 * lost row: a database without constraints often stores 0 for no link, as
 * WordPress does for a post with no parent and a comment with no user. Only a
 * numeric column says so (a BigInt or Decimal value arrives as a string); the
 * text '0' in a varchar column is a key like any other. `keyType` is the
 * column's GraphQL type; unknown, the key keeps its mark. Ask only for a key
 * already known to match nothing: a row may have the key 0.
 */
export function isNoLinkKey(key: unknown, keyType: string | undefined): boolean {
    return (key === 0 || key === '0') && isNumericScalar(keyType);
}

/** "no matching Products row": the marker {@link unmatchedKeyText} appends. */
export function unmatchedRowPhrase(tableLabel: string): string {
    return `no matching ${tableLabel} row`;
}
