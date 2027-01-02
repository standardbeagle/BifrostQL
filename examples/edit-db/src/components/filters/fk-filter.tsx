import type { Column, RowData } from '@tanstack/react-table';
import type { DataTableFeatures } from '@/lib/table-features';
import { X } from 'lucide-react';
import { Button } from '@/components/ui/button';
import {
    Select,
    SelectContent,
    SelectItem,
    SelectTrigger,
    SelectValue,
} from '@/components/ui/select';
import { FkListStatus, FkSearchBox } from '@/components/fk-list-search';
import { useCompositeTableRef } from '@/hooks/useCompositeTableRef';
import { useFkSearch } from '@/hooks/useFkSearch';
import { storedRefText, useTableRef, useTableRefValue } from '@/hooks/useTableRef';
import { matchesLabel } from '@/lib/label-match';
import { useSchema } from '@/hooks/useSchema';
import { coerceForGql, gqlTypeOf } from '@/lib/fk';
import { FK_TUPLE_OPERATOR, isFkTupleValue, isGraphQlName, type FkTupleValue } from '@/lib/query-builder';
import type { ColumnFilterValue } from '@/hooks/useDataTable';
import type { Column as SchemaColumn } from '@/types/schema';

interface FkFilterProps<TData extends RowData, TValue> {
    column: Column<DataTableFeatures, TData, TValue>;
    joinTable: string;
    joinLabelColumn: string;
    /**
     * The destination column of the join (FK target). Used to project the option values
     * so the filter applies against the same column the FK points at. Do NOT substitute
     * the target table's first primary-key column here — on composite-PK or denormalized-FK
     * targets those are different columns.
     */
    joinFkColumn: string;
}

/**
 * Whether a parent list can be read at all: GraphQL names only, each on the
 * parent table. The list's reads throw on a column that is not there.
 */
export function canListParents(
    joinTable: string,
    joinLabelColumn: string,
    keyColumns: readonly string[],
    columns: readonly Pick<SchemaColumn, 'name'>[] | undefined,
): boolean {
    const names = [joinLabelColumn, ...keyColumns];
    return isGraphQlName(joinTable) && keyColumns.length > 0 && names.every(isGraphQlName)
        && !!columns && names.every((name) => columns.some((c) => c.name === name));
}

export function FkFilter<TData extends RowData, TValue>({ column, joinTable, joinLabelColumn, joinFkColumn }: FkFilterProps<TData, TValue>) {
    const schema = useSchema();
    const joinSchema = schema.findTable(joinTable);
    const listable = canListParents(joinTable, joinLabelColumn, [joinFkColumn], joinSchema?.columns);
    const { search, setSearch, debounced, open, onOpenChange } = useFkSearch();
    // The edit form's parent list: read when opened, searched on the server.
    const parents = useTableRef(schema, listable ? joinTable : '', joinFkColumn, debounced, open);

    // Value coercion below follows the FK target column's declared GraphQL type,
    // not what the string looks like (a string key like "0123" must stay a string;
    // a Boolean FK must be sent as a boolean, not "true").
    const fkGqlType = gqlTypeOf(joinSchema?.columns.find((c) => c.name === joinFkColumn));

    const currentFilter = column.getFilterValue() as ColumnFilterValue | undefined;
    const selectedValue = currentFilter?.operator === '_eq' && currentFilter.value != null
        ? String(currentFilter.value)
        : 'all';

    const term = debounced.trim();
    const options = parents.serverSearch || !term
        ? parents.data
        : parents.data.filter((r) => matchesLabel(r, 'key', term));
    const listed = options.some((r) => String(r.key) === selectedValue);
    // The picked parent keeps an item when the list does not hold it, so the
    // closed Select can name it.
    const lookup = useTableRefValue(schema, listable ? joinTable : '', joinFkColumn, selectedValue === 'all' || listed ? null : selectedValue);

    const handleChange = (value: string) => {
        // Radix emits '' when the selected item unmounts; that is not a pick.
        if (value === '') return;
        if (value === 'all') {
            column.setFilterValue(undefined);
            return;
        }
        column.setFilterValue({ operator: '_eq', value: coerceForGql(value, fkGqlType) } as ColumnFilterValue);
    };

    const handleClear = () => {
        column.setFilterValue(undefined);
    };

    return (
        <div className="flex flex-col gap-2 p-2 min-w-[220px]">
            <Select value={selectedValue} onValueChange={handleChange} onOpenChange={onOpenChange}>
                <SelectTrigger size="sm" className="w-full text-xs" aria-label={`Filter by ${joinTable}`}>
                    <SelectValue />
                </SelectTrigger>
                <SelectContent>
                    <FkSearchBox label={joinSchema?.label ?? joinTable} value={search} onChange={setSearch} />
                    <SelectItem value="all">All</SelectItem>
                    {selectedValue !== 'all' && !listed && (
                        <SelectItem value={selectedValue}>
                            {storedRefText(selectedValue, lookup, joinSchema?.label ?? joinTable, fkGqlType)}
                        </SelectItem>
                    )}
                    {options.map((opt) => (
                        <SelectItem key={String(opt.key)} value={String(opt.key)}>
                            {String(opt.label)}
                        </SelectItem>
                    ))}
                    <FkListStatus loading={parents.loading} error={parents.error} count={options.length} cut={parents.truncated} listed={parents.data.length} searchable={parents.serverSearch} />
                </SelectContent>
            </Select>
            {(currentFilter !== undefined) && (
                <Button
                    variant="ghost"
                    size="sm"
                    className="h-7 text-xs justify-start"
                    onClick={handleClear}
                >
                    <X className="size-3" />
                    Clear filter
                </Button>
            )}
        </div>
    );
}

interface FkTupleFilterProps<TData extends RowData, TValue> {
    /** The FK's anchor column: the tuple filter is stored on it. */
    column: Column<DataTableFeatures, TData, TValue>;
    joinTable: string;
    joinLabelColumn: string;
    /** The FK's source (child) columns, in FK order. */
    sourceColumns: readonly string[];
    /** The FK's destination (parent) columns, paired positionally with sourceColumns. */
    destinationColumns: readonly string[];
}

/**
 * The tuple filter value selecting `parentRow`: one `[sourceColumn, value]`
 * pair per FK column, values as the server sent them. Null when the row lacks a
 * key part or holds NULL in one: an FK tuple with a NULL part references no row,
 * and `_eq null` would not match it anyway.
 */
export function fkTupleFor(parentRow: Record<string, unknown>, sourceColumns: readonly string[]): FkTupleValue | null {
    const pairs: FkTupleValue = [];
    for (let k = 0; k < sourceColumns.length; k++) {
        const part = parentRow[`k${k}`];
        if (typeof part !== 'string' && typeof part !== 'number' && typeof part !== 'boolean') return null;
        pairs.push([sourceColumns[k], part]);
    }
    return pairs;
}

/**
 * Header filter for a composite FK: pick ONE parent row and filter the child on
 * all of its FK columns at once. Filtering a single member column (the old
 * fallback) matched every parent that shared that column's value.
 */
export function FkTupleFilter<TData extends RowData, TValue>({ column, joinTable, joinLabelColumn, sourceColumns, destinationColumns }: FkTupleFilterProps<TData, TValue>) {
    const schema = useSchema();
    const joinSchema = schema.findTable(joinTable);
    const listable = sourceColumns.length === destinationColumns.length
        && canListParents(joinTable, joinLabelColumn, destinationColumns, joinSchema?.columns);
    const { search, setSearch, debounced, open, onOpenChange } = useFkSearch();

    const currentFilter = column.getFilterValue() as ColumnFilterValue | undefined;
    const current = currentFilter?.operator === FK_TUPLE_OPERATOR && isFkTupleValue(currentFilter.value) ? currentFilter.value : null;
    // The picked key by destination column, so its row is looked up and named.
    const currentValues = current && listable
        ? Object.fromEntries(destinationColumns.map((name, k) => [name, current.find(([source]) => source === sourceColumns[k])?.[1]]))
        : null;
    const parents = useCompositeTableRef(schema, listable ? joinTable : '', destinationColumns as string[], {
        search: debounced,
        enabled: open,
        currentValues,
    });

    const tupleOf = (values: Record<string, unknown>) =>
        fkTupleFor(Object.fromEntries(destinationColumns.map((name, k) => [`k${k}`, values[name]])), sourceColumns);
    const term = debounced.trim().toLowerCase();
    const options = parents.data.filter((row) =>
        tupleOf(row.values) !== null && (parents.serverSearch || !term || row.label.toLowerCase().includes(term)));
    const selectedValue = current && parents.currentRoute !== '' ? parents.currentRoute : 'all';

    const handleChange = (value: string) => {
        if (value === '') return;
        if (value === 'all') {
            column.setFilterValue(undefined);
            return;
        }
        const row = parents.data.find((r) => r.route === value);
        const tuple = row && tupleOf(row.values);
        if (tuple) column.setFilterValue({ operator: FK_TUPLE_OPERATOR, value: tuple } as ColumnFilterValue);
    };

    if (!listable) {
        return <p role="note" className="p-2 text-xs text-muted-foreground">This foreign key can't be filtered: its columns don't resolve on {joinTable}.</p>;
    }

    return (
        <div className="flex flex-col gap-2 p-2 min-w-[220px]">
            <Select value={selectedValue} onValueChange={handleChange} onOpenChange={onOpenChange}>
                <SelectTrigger size="sm" className="w-full text-xs" aria-label={`Filter by ${joinTable}`}>
                    <SelectValue />
                </SelectTrigger>
                <SelectContent>
                    <FkSearchBox label={joinSchema?.label ?? joinTable} value={search} onChange={setSearch} />
                    <SelectItem value="all">All</SelectItem>
                    {current && selectedValue !== 'all' && !options.some((o) => o.route === selectedValue) && (
                        // Not in the list, and its row not (yet) looked up: the key.
                        <SelectItem value={selectedValue}>{current.map(([, part]) => String(part)).join(' · ')}</SelectItem>
                    )}
                    {options.map((opt) => (
                        <SelectItem key={opt.route} value={opt.route}>
                            {opt.label}
                        </SelectItem>
                    ))}
                    <FkListStatus loading={parents.loading} error={parents.error} count={options.length} cut={parents.truncated} listed={parents.data.length} searchable={parents.serverSearch} />
                </SelectContent>
            </Select>
            {currentFilter !== undefined && (
                <Button
                    variant="ghost"
                    size="sm"
                    className="h-7 text-xs justify-start"
                    onClick={() => column.setFilterValue(undefined)}
                >
                    <X className="size-3" />
                    Clear filter
                </Button>
            )}
        </div>
    );
}
