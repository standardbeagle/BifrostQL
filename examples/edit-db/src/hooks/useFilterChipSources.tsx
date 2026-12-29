import { useMemo } from 'react';
import type { FilterChip } from '../components/filter-chips';
import { columnFormatter } from '../lib/format-value';
import { operatorPhrase } from '../lib/filter-operators';
import { parseQuickSearch, scopeChipParts } from '../lib/filter-chips';
import { rowIdentityText } from '../lib/drill-stack';
import type { Table } from '../types/schema';
import { useNavigate } from '../lib/router';
import { useRowLabel } from './useRowLabel';
import { useSchema } from './useSchema';

/** Marks the header quick-search box, so its chip can put focus back in it. */
export const QUICK_SEARCH_INPUT_ATTR = 'data-quick-search-input';

export interface FilterChipSourcesOptions {
    table: Table;
    /** The route id a drill or link scoped the grid by. */
    id?: string;
    filterTable?: string;
    filterColumn?: string;
    /** The URL `filter` param (header quick search); empty for a grid scoped by id. */
    quickSearch: string;
    onClearQuickSearch: () => void;
}

/**
 * The filter chips a grid shows besides its column filters: the header quick
 * search, and the scope of a grid opened by key — a drill-down from a parent row
 * or an FK link to one row — so the user can see why rows are hidden. The scope
 * names its row by label (the same lookup the detail panel uses), or `#key`
 * when the table has no label of its own; removing it opens the whole table.
 */
export function useFilterChipSources({ table, id, filterTable, filterColumn, quickSearch, onClearQuickSearch }: FilterChipSourcesOptions): FilterChip[] {
    const schema = useSchema();
    const navigate = useNavigate();
    const scope = useMemo(
        () => (id ? scopeChipParts(table, schema, filterTable, filterColumn) : null),
        [id, table, schema, filterTable, filterColumn],
    );
    const scopeLabel = useRowLabel(schema, scope?.rowTable, id);

    return useMemo(() => {
        const chips: FilterChip[] = [];
        const search = parseQuickSearch(quickSearch);
        if (search) {
            const column = table.columns.find((c) => c.name === search.column);
            chips.push({
                key: 'search',
                columnLabel: column?.label ?? search.column,
                operator: operatorPhrase(search.operator, search.paramType),
                value: column ? columnFormatter(column)(search.value) : String(search.value),
                onRemove: onClearQuickSearch,
                onOpen: () => {
                    const input = document.querySelector<HTMLInputElement>(`[${QUICK_SEARCH_INPUT_ATTR}]`);
                    input?.focus();
                    input?.select();
                },
            });
        }
        if (id && scope) {
            chips.push({
                key: 'scope',
                columnLabel: scope.columnLabel,
                operator: 'is',
                value: scopeLabel ?? rowIdentityText(id, scope.rowTable),
                onRemove: () => navigate(`/${table.name}`),
                keepOnClearAll: true,
            });
        }
        return chips;
    }, [quickSearch, table, id, scope, scopeLabel, onClearQuickSearch, navigate]);
}
