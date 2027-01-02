import { useCallback, useEffect, useId, useMemo, useRef, useState, type ReactNode } from 'react';
import type { Column as TanstackColumn, ColumnFiltersState, RowData } from '@tanstack/react-table';
import { FilterX, X } from 'lucide-react';
import type { DataTableFeatures } from '@/lib/table-features';
import { Button } from '@/components/ui/button';
import { Popover, PopoverContent, PopoverTrigger } from '@/components/ui/popover';
import { ColumnFilterEditor, columnFilterKind, getFkMeta } from '@/components/filters/column-filter-editor';
import { useSchema } from '@/hooks/useSchema';
import { useTableRefValue } from '@/hooks/useTableRef';
import { useCompositeTableRef } from '@/hooks/useCompositeTableRef';
import { UnmatchedKey } from '@/components/empty-value';
import { activeColumnFilters } from '@/lib/filter-chips';
import { operatorPhrase } from '@/lib/filter-operators';
import { columnFormatter, columnDateKind, DISPLAY_FORMAT_KEY } from '@/lib/format-value';
import { FK_TUPLE_OPERATOR, isFkTupleValue, type ColumnFilterValue } from '@/lib/query-builder';
import type { Column } from '@/types/schema';

/**
 * A filter chip for a filter the grid does not own as a column filter: the
 * header quick search, or the drill/link scope a grid was opened with. The
 * grid's own column filters get their chips from DataTable itself.
 */
export interface FilterChip {
    /** Stable identity, so focus can move to the next chip after a removal. */
    key: string;
    /** The column's display label (never the raw column name). */
    columnLabel: string;
    /** The operator in words ("contains", "is"). */
    operator: string;
    /** The value, formatted as the grid shows it (an FK as its row's label). */
    value: ReactNode;
    /** Removes this one filter. */
    onRemove: () => void;
    /** Opens the filter's editor. Without it the chip's text is not a button. */
    onOpen?: () => void;
    /** Left alone by "Clear all": a drill or link scope is where the grid is, not a filter on it. */
    keepOnClearAll?: boolean;
}

interface ChipViewProps {
    chipKey: string;
    columnLabel: string;
    operator: string;
    value: ReactNode;
    onRemove: () => void;
    /** The chip's text as a control: a button, or a popover trigger. */
    renderOpen?: (text: ReactNode, labelledBy: string) => ReactNode;
}

/**
 * One chip: "<column> <operator> <value>" and a remove button. The remove
 * button is named "Remove filter: <column> <operator> <value>" from the chip's
 * own text (aria-labelledby), so the name carries the value exactly as shown,
 * formatting included.
 */
function ChipView({ chipKey, columnLabel, operator, value, onRemove, renderOpen }: ChipViewProps) {
    const id = useId();
    const textId = `${id}-text`;
    const removeId = `${id}-remove`;
    const editId = `${id}-edit`;
    const text = (
        <span id={textId}>
            <span className="font-medium">{columnLabel}</span>
            {' '}
            <span className="text-muted-foreground">{operator}</span>
            {value !== null && value !== undefined && value !== '' && <>{' '}<span>{value}</span></>}
        </span>
    );
    return (
        <li
            data-filter-chip={chipKey}
            className="inline-flex max-w-full items-center rounded-full border border-border bg-muted/50 text-xs"
        >
            <span id={removeId} hidden>Remove filter:</span>
            <span id={editId} hidden>Edit filter:</span>
            {renderOpen
                ? renderOpen(text, `${editId} ${textId}`)
                : <span className="truncate py-0.5 pl-2.5 pr-1">{text}</span>}
            {/* 24 px: the WCAG 2.2 minimum target (axe target-size). */}
            <button
                type="button"
                data-chip-remove
                data-print="hide"
                aria-labelledby={`${removeId} ${textId}`}
                onClick={onRemove}
                className="mr-0.5 inline-flex size-6 shrink-0 items-center justify-center rounded-full text-muted-foreground hover:bg-background hover:text-foreground focus-visible:outline-2 focus-visible:outline-ring"
            >
                <X className="size-3" aria-hidden="true" />
            </button>
        </li>
    );
}

// min-h-6: 24 px tall, the WCAG 2.2 minimum target (axe target-size), like the
// remove button beside it.
const OPEN_CLASS = 'min-h-6 truncate rounded-l-full py-0.5 pl-2.5 pr-1 text-left hover:underline focus-visible:outline-2 focus-visible:outline-ring';

const DATE_ONLY = /^\d{4}-\d{2}-\d{2}$/;
const dateOnlyColumns = new WeakMap<Column, Column>();

/**
 * The formatter a filter value of `column` reads with: the grid's own, except
 * that a date-only bound on a timestamp column (the date filter's picker sends
 * "2026-05-11") reads as the day, not as midnight of it.
 */
function formatFilterValue(column: Column | undefined, value: unknown): ReactNode {
    if (!column) return String(value);
    if (typeof value === 'string' && DATE_ONLY.test(value) && columnDateKind(column) === 'datetime') {
        let dateColumn = dateOnlyColumns.get(column);
        if (!dateColumn) {
            dateColumn = { ...column, metadata: { ...column.metadata, [DISPLAY_FORMAT_KEY]: 'date' } };
            dateOnlyColumns.set(column, dateColumn);
        }
        return columnFormatter(dateColumn)(value);
    }
    return columnFormatter(column)(value);
}

/** A filter value as the grid shows it: a range reads "a and b", `_null` reads nothing. */
export function filterValueNode(column: Column | undefined, filter: ColumnFilterValue): ReactNode {
    if (filter.operator === '_null') return null;
    if (filter.operator === '_between' && Array.isArray(filter.value)) {
        const [lo, hi] = filter.value as unknown[];
        return <>{formatFilterValue(column, lo)} and {formatFilterValue(column, hi)}</>;
    }
    return formatFilterValue(column, filter.value);
}

/** An FK filter's value as the parent row's label; the key itself until (or unless) the label arrives. */
function FkValue({ joinTable, joinFkColumn, value, column }: { joinTable: string; joinFkColumn: string; value: unknown; column: Column | undefined }) {
    const schema = useSchema();
    const lookup = useTableRefValue(schema, joinTable, joinFkColumn, value);
    const label = lookup.value?.label;
    if (label !== null && label !== undefined && String(label) !== '') return <>{String(label)}</>;
    // A key with no linked row (T-07) says so rather than passing for a row.
    if (lookup.unmatched) return <UnmatchedKey value={value} paramType={column?.paramType} tableLabel={schema.findTable(joinTable)?.label ?? joinTable}>{formatFilterValue(column, value)}</UnmatchedKey>;
    return <>{formatFilterValue(column, value)}</>;
}

/** A composite-FK tuple filter's value as the parent row's label; its key parts until then. */
function FkTupleValue({ joinTable, sourceColumns, destinationColumns, tuple }: {
    joinTable: string;
    sourceColumns: string[];
    destinationColumns: string[];
    tuple: [string, string | number | boolean][];
}) {
    const schema = useSchema();
    const currentValues = useMemo(() => {
        const values: Record<string, unknown> = {};
        for (const [source, part] of tuple) {
            const at = sourceColumns.indexOf(source);
            if (at >= 0 && at < destinationColumns.length) values[destinationColumns[at]] = part;
        }
        return values;
    }, [tuple, sourceColumns, destinationColumns]);
    const ref = useCompositeTableRef(schema, joinTable, destinationColumns, { enabled: false, currentValues });
    const label = ref.data.at(0)?.label;
    if (label !== undefined) return <>{label}</>;
    const parts = tuple.map(([, part]) => String(part)).join(' · ');
    return ref.unmatched
        ? <UnmatchedKey value={undefined} paramType={undefined} tableLabel={schema.findTable(joinTable)?.label ?? joinTable}>{parts}</UnmatchedKey>
        : <>{parts}</>;
}

interface ColumnChipProps<TData extends RowData> {
    filterId: string;
    filter: ColumnFilterValue;
    column: TanstackColumn<DataTableFeatures, TData, unknown> | undefined;
    onRemove: () => void;
}

/** The chip of one column filter; its text opens the column's filter editor. */
function ColumnChip<TData extends RowData>({ filterId, filter, column, onRemove }: ColumnChipProps<TData>) {
    const meta = column?.columnDef.meta as { column?: Column; paramType?: string } | undefined;
    const schemaColumn = meta?.column;
    const fk = column ? getFkMeta(column) : null;
    const kind = column ? columnFilterKind(column) : null;
    const columnLabel = schemaColumn
        ? (fk?.isSelfReference ? `Parent ${schemaColumn.label}` : schemaColumn.label)
        : filterId;
    // A date column reads with the date words whatever scalar it travels as.
    const scalar = schemaColumn && columnDateKind(schemaColumn) ? 'DateTime' : meta?.paramType ?? schemaColumn?.paramType ?? 'String';
    const operator = operatorPhrase(filter.operator, scalar, {
        fk: kind === 'fk' || kind === 'fk-tuple',
        value: filter.value,
    });
    let value: ReactNode;
    if (kind === 'fk' && fk?.joinFkColumn && filter.operator === '_eq') {
        value = <FkValue joinTable={fk.joinTable} joinFkColumn={fk.joinFkColumn} value={filter.value} column={schemaColumn} />;
    } else if (kind === 'fk-tuple' && fk?.tuple && filter.operator === FK_TUPLE_OPERATOR && isFkTupleValue(filter.value)) {
        value = <FkTupleValue joinTable={fk.joinTable} sourceColumns={fk.tuple.sourceColumns} destinationColumns={fk.tuple.destinationColumns} tuple={filter.value} />;
    } else {
        value = filterValueNode(schemaColumn, filter);
    }
    const [open, setOpen] = useState(false);
    return (
        <ChipView
            chipKey={`cf:${filterId}`}
            columnLabel={columnLabel}
            operator={operator}
            value={value}
            onRemove={onRemove}
            renderOpen={column && kind ? (text, labelledBy) => (
                <Popover open={open} onOpenChange={setOpen}>
                    <PopoverTrigger asChild>
                        <button type="button" aria-labelledby={labelledBy} className={OPEN_CLASS}>{text}</button>
                    </PopoverTrigger>
                    <PopoverContent aria-label={`Filter ${columnLabel}`}>
                        <ColumnFilterEditor column={column} />
                    </PopoverContent>
                </Popover>
            ) : undefined}
        />
    );
}

export interface FilterChipRowProps<TData extends RowData> {
    /** The grid's column filters (URL-owned for a main grid). */
    columnFilters: ColumnFiltersState;
    /** Looks a grid column up by id; undefined for a filter naming no column. */
    getColumn: (id: string) => TanstackColumn<DataTableFeatures, TData, unknown> | undefined;
    onColumnFiltersChange: (filters: ColumnFiltersState) => void;
    /** Chips for the quick search and the drill/link scope, shown after the column chips. */
    extraChips?: readonly FilterChip[];
    /** "Clear all" in one step; defaults to clearing the column filters. */
    onClearAll?: () => void;
    /** Rows matching the filters, announced after a removal. */
    totalRows?: number;
    /** The grid's rows; a new array after a removal means the new count has landed. */
    rows: unknown;
    /** A read is in flight. */
    busy: boolean;
    /** Puts focus in the grid when the last chip goes. */
    focusGrid: () => void;
    /** Reads text out through the grid's polite live region (useGridNotice). */
    announce: (text: string) => void;
}

function rowCountText(n: number): string {
    return `${n.toLocaleString()} ${n === 1 ? 'row' : 'rows'}`;
}

/**
 * The active filters above the grid, as a labelled list of chips: one per
 * column filter, then the quick search and the drill/link scope. Each chip's ×
 * removes that filter alone; its text opens the filter's editor. "Clear all"
 * removes every filter but the scope. Removing a chip moves focus to the next
 * chip (or into the grid when none follows) and announces the new row count
 * through the grid's live region once the new rows arrive.
 */
export function FilterChipRow<TData extends RowData>({
    columnFilters,
    getColumn,
    onColumnFiltersChange,
    extraChips = [],
    onClearAll,
    totalRows,
    rows,
    busy,
    focusGrid,
    announce,
}: FilterChipRowProps<TData>) {
    const listRef = useRef<HTMLUListElement>(null);
    const active = activeColumnFilters(columnFilters);
    const keys = [...active.map((f) => `cf:${f.id}`), ...extraChips.map((c) => c.key)];
    const keySignature = keys.join('\u0000');

    // Set on a removal: the chip that went, the chip to focus next, and the rows
    // on screen then, so the count is announced only once the new rows land.
    const pending = useRef<{ removed: string | null; next: string | null; rows: unknown; text: string } | null>(null);

    const beginRemoval = useCallback((removed: string | null, next: string | null, text: string) => {
        pending.current = { removed, next, rows, text };
    }, [rows]);

    // Focus follows the removal once the chip is gone.
    const focusDone = useRef(true);
    useEffect(() => {
        const p = pending.current;
        if (!p || focusDone.current) return;
        if (p.removed !== null && keys.includes(p.removed)) return;
        focusDone.current = true;
        const chip = p.next ? [...(listRef.current?.children ?? [])].find((el) => (el as HTMLElement).dataset.filterChip === p.next) : undefined;
        const next = chip?.querySelector<HTMLElement>('[data-chip-remove]');
        if (next) next.focus();
        else focusGrid();
        // eslint-disable-next-line react-hooks/exhaustive-deps -- keys is derived from keySignature
    }, [keySignature, focusGrid]);

    // The row count is read out once the filtered rows have landed.
    useEffect(() => {
        const p = pending.current;
        if (!p || busy || rows === p.rows) return;
        pending.current = null;
        announce(`${p.text} ${rowCountText(totalRows ?? 0)}.`);
    }, [rows, busy, totalRows, announce]);

    const removeAt = (index: number, remove: () => void) => {
        focusDone.current = false;
        beginRemoval(keys[index], keys[index + 1] ?? null, 'Filter removed.');
        remove();
    };

    const clearable = active.length > 0 || extraChips.some((c) => !c.keepOnClearAll);
    const clearAll = () => {
        focusDone.current = false;
        const kept = extraChips.find((c) => c.keepOnClearAll)?.key ?? null;
        beginRemoval(null, kept, 'Filters cleared.');
        if (onClearAll) onClearAll();
        else onColumnFiltersChange([]);
    };

    return (
        <>
            {keys.length > 0 && (
                <div className="flex flex-wrap items-center gap-1.5 px-2 pb-1">
                    <ul ref={listRef} aria-label="Active filters" className="flex flex-wrap items-center gap-1.5">
                        {active.map((f, i) => (
                            <ColumnChip<TData>
                                key={`cf:${f.id}`}
                                filterId={f.id}
                                filter={f.value as ColumnFilterValue}
                                column={getColumn(f.id)}
                                onRemove={() => removeAt(i, () => onColumnFiltersChange(columnFilters.filter((c) => c.id !== f.id)))}
                            />
                        ))}
                        {extraChips.map((chip, j) => (
                            <ChipView
                                key={chip.key}
                                chipKey={chip.key}
                                columnLabel={chip.columnLabel}
                                operator={chip.operator}
                                value={chip.value}
                                onRemove={() => removeAt(active.length + j, chip.onRemove)}
                                renderOpen={chip.onOpen ? (text, labelledBy) => (
                                    <button type="button" aria-labelledby={labelledBy} onClick={chip.onOpen} className={OPEN_CLASS}>{text}</button>
                                ) : undefined}
                            />
                        ))}
                    </ul>
                    {clearable && (
                        <Button data-print="hide" variant="ghost" size="sm" className="h-6 px-2 text-xs" onClick={clearAll} title="Remove every filter">
                            <FilterX className="size-3.5" />
                            Clear all
                        </Button>
                    )}
                </div>
            )}
        </>
    );
}
