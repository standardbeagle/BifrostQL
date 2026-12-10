import { useCallback } from 'react';
import { cellCopyText } from '@bifrostql/react';
import { copyText } from '../lib/clipboard';
import { isCopyableColumn, ROW_COPY_LABELS, type RowCopyFormat } from '../lib/grid-copy';
import type { Column } from '../types/schema';
import { ROW_ACTIONS_COLUMN_ID } from '../components/row-actions';

interface GridCopySource {
    /** The row's data by grid row id (`data-row-id` on its `<tr>`), or undefined. */
    rowOf: (rowId: string) => Record<string, unknown> | undefined;
    /** The schema column behind a grid column id; undefined for synthetic columns. */
    schemaColumnOf: (columnId: string) => Column | undefined;
    /** Reports the outcome ("Copied") through the grid's live region. */
    announce: (text: string) => void;
    /** Text for a row copy (the caller may re-read the row first). */
    rowText?: (row: Record<string, unknown>, format: RowCopyFormat) => Promise<string>;
}

/**
 * Copying from the grid (G-10): the focused cell on Ctrl+C, and a whole row
 * from its row actions. A cell copies its stored value (an FK cell its key,
 * not the label shown); a column with no schema column behind it (a child-row
 * count) copies the text shown. Binary values are never copied.
 */
export function useGridCopy({ rowOf, schemaColumnOf, announce, rowText }: GridCopySource) {
    const copyCell = useCallback(async (cell: HTMLTableCellElement) => {
        const columnId = cell.dataset.colId;
        const rowId = (cell.parentElement as HTMLElement | null)?.dataset.rowId;
        const row = rowId !== undefined ? rowOf(rowId) : undefined;
        if (!columnId || columnId === '_select' || columnId === ROW_ACTIONS_COLUMN_ID || !row) return;
        const column = schemaColumnOf(columnId);
        if (column && !isCopyableColumn(column)) {
            announce('Binary values are not copied.');
            return;
        }
        const text = column && Object.prototype.hasOwnProperty.call(row, columnId)
            ? cellCopyText(row[columnId])
            : (cell.innerText || cell.textContent || '').trim();
        try {
            await copyText(text);
            announce('Copied');
        } catch (e) {
            announce(`Copy failed: ${(e as Error).message}`);
        }
    }, [rowOf, schemaColumnOf, announce]);

    const copyRow = useCallback(async (rowId: string, format: RowCopyFormat) => {
        const row = rowOf(rowId);
        if (!row || !rowText) return;
        // The write starts now, inside the click, and fills when the text
        // arrives (see copyText). The text's own failure ("the row no longer
        // exists") is the one reported.
        const pending = rowText(row, format);
        const writing = copyText(pending);
        try {
            await pending;
        } catch (e) {
            writing.catch(() => undefined);
            announce(`Copy failed: ${(e as Error).message}`);
            return;
        }
        try {
            await writing;
            announce(`Copied row as ${ROW_COPY_LABELS[format]}`);
        } catch (e) {
            announce(`Copy failed: ${(e as Error).message}`);
        }
    }, [rowOf, rowText, announce]);

    return { copyCell, copyRow };
}
