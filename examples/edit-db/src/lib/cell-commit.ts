import type { Column } from '../types/schema';
import { isBinaryDbType, isLargeValueColumn } from './content-detect';

/**
 * Whether an inline-editor commit leaves a cell at its stored value, so the
 * grid un-stages it instead of marking the row dirty.
 *
 * The inline editor seeds a NULL cell with '' (a text input cannot hold null)
 * and commits on blur, so tabbing through a NULL cell commits ''. That is the
 * NULL it was shown, not an edit: counting it as one staged '' for every
 * nullable column the user only looked at, and "Save all" wrote it.
 */
export function isUnchangedCellValue(originalValue: unknown, value: unknown): boolean {
    if (originalValue == null) return value == null || value === '';
    if (value == null) return false;
    return String(originalValue) === String(value);
}

/**
 * Whether the grid edits a column in its cell: a writable column, not a key and
 * not the row's version, whose value fits a one-line editor. Binary values and large values (MySQL TEXT,
 * blobs) are edited in the row form or the content panel instead. A SQL Server
 * nvarchar(max) is not a large value (`isLargeValue` false): schemas declare
 * ordinary short text that way, and its cells stay editable.
 */
export function isInlineEditableColumn(column: Column): boolean {
    return !column.isReadOnly && !column.isIdentity && !column.isPrimaryKey && !column.isConcurrencyToken
        && !isBinaryDbType(column.dbType) && !isLargeValueColumn(column);
}
