import { useCallback } from 'react';
import { useFetcher } from '../common/fetcher';
import { buildPkEqFilter } from '../lib/row-id';
import { buildSingleRowQuery, exportableColumns } from '../lib/query-builder';
import { rowCopyText, type RowCopyFormat } from '../lib/grid-copy';
import { useEditorConfig } from './useEditorConfig';
import type { Table } from '../types/schema';

/**
 * Text for "Copy row as …". A keyed row is read again by its key with every
 * non-binary column, so a long value the grid shows truncated, or a column
 * the viewer hid, is copied whole and current. A keyless row is copied from
 * the values the grid holds. The INSERT is quoted for the host's `sqlDialect`.
 */
export function useRowCopyText(table: Table): (row: Record<string, unknown>, format: RowCopyFormat) => Promise<string> {
    const fetcher = useFetcher();
    const { sqlDialect } = useEditorConfig();
    return useCallback(async (row, format) => {
        const pkEq = buildPkEqFilter(row, table);
        let source = row;
        if (pkEq) {
            const query = buildSingleRowQuery(table, pkEq, exportableColumns(table).map((c) => c.name));
            const res = await fetcher.query<{ value: { data: Record<string, unknown>[] } }>(query, pkEq.variables);
            const fresh = res?.value?.data?.at(0);
            if (!fresh) throw new Error('The row no longer exists.');
            source = fresh;
        }
        return rowCopyText(table, source, format, sqlDialect);
    }, [fetcher, table, sqlDialect]);
}
