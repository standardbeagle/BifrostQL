import type { SortingState } from '@tanstack/react-table';
import { cycleSort, labelSortTokens, parseSort, serializeSort, type LabelSortLink, type SortOption } from '@bifrostql/react';
import type { SchemaContextValue, Table } from '../types/schema';
import { isJsonColumn, isLargeValueColumn } from './content-detect';
import { hasOwnLabel, labelColumnOf } from './row-label';
import { anchorJoinFor } from './fk';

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
 * The linked-row label a foreign-key column shows, as a sort: the column
 * anchors a to-one join (it is the join's first source column) and the linked
 * table has a label of its own. Null for any other column, and for a link
 * whose table is labelled by its key, where the key order already is the
 * order the cells read.
 */
export function gridLabelSortLink(table: Table | null, schema: Pick<SchemaContextValue, 'findTable'>, columnId: string): LabelSortLink | null {
    const join = anchorJoinFor(table?.singleJoins, columnId);
    if (!join?.fieldName) return null;
    const destination = schema.findTable(join.destinationTable);
    if (!destination || !hasOwnLabel(destination)) return null;
    const labelColumn = labelColumnOf(destination);
    return labelColumn ? { link: join.fieldName, labelColumn, keyColumns: join.sourceColumnNames } : null;
}

/** How the grid sorts its foreign-key columns by the label they show. */
export interface GridLabelSort {
    /** The label link of a column ({@link gridLabelSortLink}), or null for a plain column. */
    linkFor: (columnId: string) => LabelSortLink | null;
    /** The server's sort-enum members; null when unread, so FK columns sort by key. */
    members: ReadonlySet<string> | null;
}

/**
 * The `sort` variable for the grid query: one `<column>_<dir>` token per key,
 * in priority order, so the server emits one ORDER BY key each. A foreign-key
 * column that shows its linked row's label sorts by that label, then by its
 * key ({@link labelSortTokens}). Keys that name no sortable column are
 * skipped; with none left, `fallbackColumn` ascending. A token already sent
 * is not repeated.
 */
export function gridSortTokens(sorting: SortingState, table: Table | null, fallbackColumn: string, labelSort?: GridLabelSort): string[] {
    if (!table) return [];
    const tokens = sorting
        .filter((s) => {
            const column = table.columns.find((c) => c.name === s.id);
            return !!column && isSortableColumn(column);
        })
        .flatMap((s) => {
            const direction = s.desc ? 'desc' : 'asc';
            const link = labelSort?.linkFor(s.id);
            return link ? labelSortTokens(link, direction, labelSort!.members) : [`${s.id}_${direction}`];
        });
    const seen = new Set<string>();
    const kept = tokens.filter((token) => {
        const stem = token.replace(/_(asc|desc)$/, '');
        if (seen.has(stem)) return false;
        seen.add(stem);
        return true;
    });
    return kept.length > 0 ? kept : [`${fallbackColumn}_asc`];
}
