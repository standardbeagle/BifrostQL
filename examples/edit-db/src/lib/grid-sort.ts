import type { SortingState } from '@tanstack/react-table';
import { cycleSort, parseSort, serializeSort, type SortOption } from '@bifrostql/react';
import type { Table } from '../types/schema';
import { isJsonColumn, isLargeValueColumn } from './content-detect';

/** The URL parameter that holds the main grid's sort: `title:desc,id:asc`, primary key first. */
export const GRID_SORT_PARAM = 'sort';

function toOptions(sorting: SortingState): SortOption[] {
    return sorting.map((s) => ({ field: s.id, direction: s.desc ? 'desc' : 'asc' }));
}

function fromOptions(sort: readonly SortOption[]): SortingState {
    return sort.map((s) => ({ id: s.field, desc: s.direction === 'desc' }));
}

/**
 * The grid sort after one header click (react's `cycleSort`): a plain click
 * makes the column the only key and cycles it asc, desc, none; Shift+click
 * adds it as the next key, or flips or removes it in place.
 */
export function cycleGridSort(sorting: SortingState, columnId: string, additive: boolean): SortingState {
    return fromOptions(cycleSort(toOptions(sorting), columnId, additive));
}

/** The `sort` URL value for a grid sort (react's `serializeSort` format). */
export function serializeGridSort(sorting: SortingState): string {
    return serializeSort(toOptions(sorting));
}

/** Whether the database can ORDER BY this column (blob, long text and JSON cannot). */
export function isSortableColumn(column: Table['columns'][number]): boolean {
    return !isLargeValueColumn(column) && !isJsonColumn(column);
}

/**
 * A `sort` URL value read back for `table`. The URL is user input: a key that
 * names no column of this table, one the database cannot order by, or a
 * repeated column is dropped, so a hand-edited or stale link never errors
 * the grid's query.
 */
export function parseGridSort(raw: string, table: Table | null): SortingState {
    if (!table) return [];
    const seen = new Set<string>();
    const kept = parseSort(raw).filter((s) => {
        const column = table.columns.find((c) => c.name === s.field);
        if (!column || !isSortableColumn(column) || seen.has(s.field)) return false;
        seen.add(s.field);
        return true;
    });
    return fromOptions(kept);
}

/**
 * The `sort` variable for the grid query: one `<column>_<dir>` token per key,
 * in priority order, so the server emits one ORDER BY key each. Keys that
 * name no sortable column are skipped; with none left, `fallbackColumn`
 * ascending.
 */
export function gridSortTokens(sorting: SortingState, table: Table | null, fallbackColumn: string): string[] {
    if (!table) return [];
    const tokens = sorting
        .filter((s) => {
            const column = table.columns.find((c) => c.name === s.id);
            return !!column && isSortableColumn(column);
        })
        .map((s) => `${s.id}_${s.desc ? 'desc' : 'asc'}`);
    return tokens.length > 0 ? tokens : [`${fallbackColumn}_asc`];
}
