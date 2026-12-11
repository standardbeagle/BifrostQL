import type { Column } from '../types/schema';
import { isStringScalar } from './scalar-types';

/** Column names that hold a stored file's own name (`fileName`, `file_name`, `original_filename`, …). */
const FILE_NAME_COLUMN = /^(?:original_?)?file_?name$/i;

/**
 * The column of a table that names the file a binary column holds, or
 * undefined when it has none: a text column called `fileName`, `file_name`,
 * `filename` or `original_filename`.
 */
export function fileNameColumnOf(columns: readonly Pick<Column, 'name' | 'dbName' | 'paramType'>[]): string | undefined {
    return columns.find((c) => isStringScalar(c.paramType) && (FILE_NAME_COLUMN.test(c.name) || FILE_NAME_COLUMN.test(c.dbName)))?.name;
}

/** A name safe on every file system: no path separators, reserved or control characters. */
function safeFileName(text: string): string {
    // eslint-disable-next-line no-control-regex
    return text.replace(/[\\/:*?"<>|\u0000-\u001f]/g, '_').replace(/\s+/g, ' ').trim().slice(0, 120);
}

/**
 * The name a downloaded binary value is saved under. The row's own file name
 * when the table stores one (`invoice.pdf`, given the sniffed extension when it
 * has none); otherwise the row's label and the column (`Invoice 42-content.pdf`).
 * It was always `<column>.<ext>`, so every file of a table saved as
 * `content.pdf` (H-39).
 */
export function contentDownloadName(options: {
    fileName?: unknown;
    rowLabel?: string;
    columnName: string;
    extension: string;
}): string {
    const stored = typeof options.fileName === 'string' ? safeFileName(options.fileName) : '';
    if (stored !== '' && stored.replace(/^\.+/, '') !== '') {
        return /\.[A-Za-z0-9]{1,8}$/.test(stored) ? stored : `${stored}${options.extension}`;
    }
    const label = safeFileName(options.rowLabel ?? '');
    const column = safeFileName(options.columnName) || 'value';
    return `${label ? `${label}-` : ''}${column}${options.extension}`;
}
