import { rowsToTsv, rowToInsert, rowToJson, type CopyColumn, type SqlDialectName } from '@bifrostql/react';
import type { Column, Table } from '../types/schema';
import { isBinaryDbType } from './content-detect';
import { isBooleanScalar, isNumericScalar } from './scalar-types';

/** The formats a grid row copies as. */
export type RowCopyFormat = 'tsv' | 'json' | 'insert';

/** Menu text per format; also the "Copied row as …" announcement. */
export const ROW_COPY_LABELS: Record<RowCopyFormat, string> = {
    tsv: 'TSV',
    json: 'JSON',
    insert: 'SQL INSERT',
};

/**
 * Whether a column's value is ever copied. Binary values (blob, bytea,
 * varbinary, image) are not: their bytes are no use as clipboard text and
 * may be megabytes long.
 */
export function isCopyableColumn(column: Pick<Column, 'dbType'>): boolean {
    return !isBinaryDbType(column.dbType);
}

/**
 * The columns a row copy carries: the table's own columns that are in `row`,
 * in table order, binary ones left out. A link field (an FK label block, a
 * child-row preview) is not a column and is never copied.
 */
export function rowCopyColumns(table: Pick<Table, 'columns'>, row: Record<string, unknown>): CopyColumn[] {
    return table.columns
        .filter((c) => isCopyableColumn(c) && Object.prototype.hasOwnProperty.call(row, c.name))
        .map((c) => ({
            name: c.name,
            dbName: c.dbName,
            label: c.label,
            kind: isNumericScalar(c.paramType) ? 'number' : isBooleanScalar(c.paramType) ? 'boolean' : 'text',
        }));
}

/** A row as clipboard text in `format`, the INSERT quoted for `dialect`. */
export function rowCopyText(
    table: Pick<Table, 'columns' | 'dbName' | 'schema'>,
    row: Record<string, unknown>,
    format: RowCopyFormat,
    dialect?: SqlDialectName,
): string {
    const columns = rowCopyColumns(table, row);
    if (format === 'tsv') return rowsToTsv(columns, [row]);
    if (format === 'json') return rowToJson(columns, row);
    return rowToInsert({ table: table.dbName, schema: table.schema, columns, row, dialect });
}
