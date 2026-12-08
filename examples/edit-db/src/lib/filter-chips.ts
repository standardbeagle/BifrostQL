/**
 * @module lib/filter-chips
 *
 * Pure helpers behind the filter chips above the grid: which filters are active,
 * and what the header quick search and a drill/link scope read as. The chips
 * themselves (and their row-label lookups) live in components/filter-chips.tsx.
 */

import type { ColumnFiltersState } from '@tanstack/react-table';
import type { ColumnFilterValue } from './query-builder';
import { resolveDrillDown } from './query-builder';
import type { Column, SchemaContextValue, Table } from '../types/schema';

/**
 * The column filters that assert something, in their URL order. A filter whose
 * value is still empty (an editor opened, nothing typed) filters nothing — the
 * query skips it (buildColumnFilters) — so it gets no chip either.
 */
export function activeColumnFilters(filters: ColumnFiltersState): ColumnFiltersState {
    return filters.filter((f) => {
        const v = (f.value as ColumnFilterValue | undefined)?.value;
        return v !== undefined && v !== null && v !== '';
    });
}

/** The header quick search, as its `filter` URL param carries it. */
export interface QuickSearch {
    column: string;
    operator: string;
    value: unknown;
    paramType: string;
}

/**
 * Reads the `filter` URL param that quickSearchUrl writes
 * (`[column, operator, value, paramType]`). Null when it is absent or is not
 * that shape: such a value filters nothing, so it gets no chip.
 */
export function parseQuickSearch(param: string | null | undefined): QuickSearch | null {
    if (!param) return null;
    let parsed: unknown;
    try {
        parsed = JSON.parse(param);
    } catch {
        return null;
    }
    if (!Array.isArray(parsed) || parsed.length < 3) return null;
    const [column, operator, value, paramType] = parsed as unknown[];
    if (typeof column !== 'string' || typeof operator !== 'string' || value === undefined || value === null || value === '') return null;
    return { column, operator, value, paramType: typeof paramType === 'string' ? paramType : 'String' };
}

/** What a grid scoped by a route id (a drill-down or an FK link) is scoped to. */
export interface ScopeChipParts {
    /** The chip's column words: the child's FK column, or the scoped table's key. */
    columnLabel: string;
    /** The table whose row `routeId` identifies (the parent, or the table itself). */
    rowTable: Table;
}

/**
 * Names the scope of a grid opened by key. A drill (`/orders/from/customers/8`,
 * or a side column scoped to a parent row) reads as the child's FK column — or
 * the parent table, for a composite FK with no single column — and names a row of
 * the parent. A by-key link (`/customers/8`, an FK cell's link) names a row of
 * the table itself and reads as its key column, or the table for a composite key.
 */
export function scopeChipParts(table: Table, schema: SchemaContextValue, filterTable?: string, filterColumn?: string): ScopeChipParts {
    const drill = (filterTable || filterColumn) ? resolveDrillDown(table, schema, filterTable, filterColumn) : null;
    if (drill) {
        const childColumns = drill.childJoin.destinationColumnNames ?? [];
        const only = childColumns.length === 1 ? table.columns.find((c: Column) => childColumns.includes(c.name)) : undefined;
        return { columnLabel: only?.label ?? drill.parentTable.label, rowTable: drill.parentTable };
    }
    const parent = filterTable ? schema.findTable(filterTable) : undefined;
    if (parent) return { columnLabel: parent.label, rowTable: parent };
    const keys = table.primaryKeys ?? [];
    const key = keys.length === 1 ? table.columns.find((c: Column) => keys.includes(c.name)) : undefined;
    return { columnLabel: key?.label ?? table.label, rowTable: table };
}
