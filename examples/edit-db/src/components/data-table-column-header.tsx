import { useId, useState } from 'react';
import type { Column, RowData, SortingState, Table } from '@tanstack/react-table';
import { ArrowDown, ArrowUp, ArrowUpDown, ChevronDown, EyeOff, Filter, RotateCcw, Key, Link2, Hash, Type, Calendar, ToggleLeft } from 'lucide-react';
import { cn } from '@/lib/utils';
import { Button } from '@/components/ui/button';
import {
    DropdownMenu,
    DropdownMenuContent,
    DropdownMenuItem,
    DropdownMenuLabel,
    DropdownMenuSeparator,
    DropdownMenuSub,
    DropdownMenuSubContent,
    DropdownMenuSubTrigger,
    DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu';
import { HoverCard, HoverCardTrigger, HoverCardContent } from '@/components/ui/hover-card';
import { TextFilter } from '@/components/filters/text-filter';
import { NumberFilter } from '@/components/filters/number-filter';
import { DateFilter } from '@/components/filters/date-filter';
import { BooleanFilter } from '@/components/filters/boolean-filter';
import { FkFilter, FkTupleFilter } from '@/components/filters/fk-filter';
import type { Column as ColumnSchema } from '@/types/schema';
import { isNumericScalar, isTimestampScalar } from '@/lib/scalar-types';
import type { DataTableFeatures } from '@/lib/table-features';
import { cycleGridSort } from '@/lib/grid-sort';

function getBaseParamType<TData extends RowData, TValue>(column: Column<DataTableFeatures, TData, TValue>): string {
    const paramType = (column.columnDef.meta as { paramType?: string })?.paramType ?? '';
    return paramType.replace('!', '');
}

// Every scalar a type mapper can produce must be claimed by exactly one of these
// predicates, or its column shows NO Filter submenu at all — the failure is silent,
// because the header still renders and the sort commands still work. smallint
// (Short), tinyint (Byte), bigint (BigInt), decimal/numeric (Decimal) and
// datetimeoffset (DateTimeOffset) were all unclaimed. The classification lives in
// lib/scalar-types.ts, shared with the forms, the write path and quick search.
function isStringColumn<TData extends RowData, TValue>(column: Column<DataTableFeatures, TData, TValue>): boolean {
    return getBaseParamType(column) === 'String';
}

function isNumericColumn<TData extends RowData, TValue>(column: Column<DataTableFeatures, TData, TValue>): boolean {
    return isNumericScalar(getBaseParamType(column));
}

function isDateColumn<TData extends RowData, TValue>(column: Column<DataTableFeatures, TData, TValue>): boolean {
    return isTimestampScalar(getBaseParamType(column));
}

function isBooleanColumn<TData extends RowData, TValue>(column: Column<DataTableFeatures, TData, TValue>): boolean {
    return getBaseParamType(column) === 'Boolean';
}

interface FkMeta {
    joinTable: string;
    joinLabelColumn: string;
    /**
     * The join's destination column for THIS column. Null when the pairing could
     * not be resolved (a composite-FK member whose positional partner is absent).
     * Null must disable the FK filter, never fall back to a guessed column — the
     * FK lookup projects `id: ${joinFkColumn}`, so a guess filters the wrong
     * column while looking entirely correct (see FkFilterProps.joinFkColumn).
     */
    joinFkColumn: string | null;
    isSelfReference: boolean;
    /**
     * Set on a composite FK's ANCHOR column only: every source/destination column
     * pair, so the header offers a tuple filter (pick one parent row, filter the
     * child on all FK columns). Member columns keep their type-based filter.
     */
    tuple: { sourceColumns: string[]; destinationColumns: string[] } | null;
}

function getFkMeta<TData extends RowData, TValue>(column: Column<DataTableFeatures, TData, TValue>): FkMeta | null {
    const meta = column.columnDef.meta as {
        joinTable?: string;
        joinLabelColumn?: string;
        joinFkColumn?: string;
        isSelfReference?: boolean;
        fkSourceColumns?: string[];
        fkDestinationColumns?: string[];
    } | undefined;
    if (meta?.joinTable) return {
        joinTable: meta.joinTable,
        // No guessed 'id': an empty name makes the FK lookups refuse to build a query.
        joinLabelColumn: meta.joinLabelColumn ?? '',
        joinFkColumn: meta.joinFkColumn ?? null,
        isSelfReference: meta.isSelfReference === true,
        tuple: meta.fkSourceColumns && meta.fkDestinationColumns
            ? { sourceColumns: meta.fkSourceColumns, destinationColumns: meta.fkDestinationColumns }
            : null,
    };
    return null;
}

function getColumnSchema<TData extends RowData, TValue>(column: Column<DataTableFeatures, TData, TValue>): ColumnSchema | undefined {
    return (column.columnDef.meta as { column?: ColumnSchema })?.column;
}

function formatDataType(col: ColumnSchema): string {
    const baseType = col.paramType.replace('!', '');
    
    // Show dbType with length/precision if available
    if (col.dbType) {
        const dbTypeUpper = col.dbType.toUpperCase();
        
        // For string types with maxLength
        if (col.maxLength && (dbTypeUpper.includes('VARCHAR') || dbTypeUpper.includes('CHAR'))) {
            return `${dbTypeUpper}(${col.maxLength})`;
        }
        
        // For DECIMAL/NUMERIC with precision/scale (if we had that data)
        if (dbTypeUpper.includes('DECIMAL') || dbTypeUpper.includes('NUMERIC')) {
            return dbTypeUpper;
        }
        
        return dbTypeUpper;
    }
    
    return baseType;
}

function getTypeIcon(col: ColumnSchema) {
    const baseType = col.paramType.replace('!', '');
    
    if (col.isPrimaryKey) return <Key className="size-3.5" />;
    if (isNumericScalar(baseType)) return <Hash className="size-3.5" />;
    if (isTimestampScalar(baseType)) return <Calendar className="size-3.5" />;
    if (baseType === 'Boolean') return <ToggleLeft className="size-3.5" />;
    return <Type className="size-3.5" />;
}

interface ColumnMetadataTooltipProps {
    column: ColumnSchema;
    fkMeta: FkMeta | null;
}

function ColumnMetadataTooltip({ column, fkMeta }: ColumnMetadataTooltipProps) {
    const dataType = formatDataType(column);
    const isNullable = column.isNullable;
    const isPrimaryKey = column.isPrimaryKey;
    const isIdentity = column.isIdentity;
    const defaultValue = column.defaultValue;
    
    return (
        <div className="space-y-2">
            <div className="flex items-center gap-2 border-b pb-2">
                {getTypeIcon(column)}
                <span className="font-semibold text-foreground">{column.label}</span>
            </div>
            
            <dl className="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1 text-xs">
                <dt className="text-muted-foreground">Type</dt>
                <dd className="text-foreground font-medium">{dataType}</dd>
                
                <dt className="text-muted-foreground">Nullable</dt>
                <dd className="text-foreground">{isNullable ? 'Yes' : 'No'}</dd>
                
                {isPrimaryKey && (
                    <>
                        <dt className="text-muted-foreground">Primary Key</dt>
                        <dd className="text-foreground text-primary flex items-center gap-1">
                            <Key className="size-3" />
                            Yes
                        </dd>
                    </>
                )}
                
                {isIdentity && (
                    <>
                        <dt className="text-muted-foreground">Auto Increment</dt>
                        <dd className="text-foreground">Yes</dd>
                    </>
                )}
                
                {fkMeta && (
                    <>
                        <dt className="text-muted-foreground">Foreign Key</dt>
                        <dd className="text-foreground text-primary flex items-center gap-1">
                            <Link2 className="size-3" />
                            {fkMeta.joinTable}
                            {fkMeta.isSelfReference && (
                                <span className="ml-1 px-1 rounded bg-primary/10 text-[10px] font-medium">self-ref</span>
                            )}
                        </dd>
                    </>
                )}
                
                {defaultValue !== undefined && defaultValue !== null && (
                    <>
                        <dt className="text-muted-foreground">Default</dt>
                        <dd className="text-foreground font-mono text-xs truncate max-w-[150px]">{String(defaultValue)}</dd>
                    </>
                )}
                
                {column.maxLength !== undefined && (
                    <>
                        <dt className="text-muted-foreground">Max Length</dt>
                        <dd className="text-foreground">{column.maxLength}</dd>
                    </>
                )}
                
                {column.min !== undefined && (
                    <>
                        <dt className="text-muted-foreground">Min</dt>
                        <dd className="text-foreground">{column.min}</dd>
                    </>
                )}
                
                {column.max !== undefined && (
                    <>
                        <dt className="text-muted-foreground">Max</dt>
                        <dd className="text-foreground">{column.max}</dd>
                    </>
                )}
            </dl>
        </div>
    );
}

interface DataTableColumnHeaderProps<TData extends RowData, TValue> {
    column: Column<DataTableFeatures, TData, TValue>;
    table: Table<DataTableFeatures, TData>;
    title: string;
}

export function DataTableColumnHeader<TData extends RowData, TValue>({
    column,
    table: tableInstance,
    title,
}: DataTableColumnHeaderProps<TData, TValue>) {
    const onResetColumnWidths = (tableInstance.options.meta as { onResetColumnWidths?: () => void } | undefined)?.onResetColumnWidths;
    // The hover card stays shut while the menu is open. The menu is non-modal
    // (it no longer hides the page from assistive tech), so the pointer still
    // over the header opened the card on top of it, and Escape closed the card
    // (the topmost layer) instead of the menu.
    const [menuOpen, setMenuOpen] = useState(false);
    const [hoverOpen, setHoverOpen] = useState(false);
    const rankId = useId();
    // Long titles truncate inside their column instead of painting over the
    // next header ("Parent Category IdImage Url", R1-13); the full title stays
    // the accessible name and shows in the hover card and menu.
    if (!column.getCanSort()) {
        return <span className="block truncate">{title}</span>;
    }

    const sorted = column.getIsSorted();
    const hasFilter = column.getFilterValue() !== undefined;
    const fkMeta = getFkMeta(column);
    // The FK dropdown needs a resolved destination column to project its options
    // against. Without one the column keeps its FK context in the tooltip but
    // falls back to the ordinary type-based filter — a working filter on the right
    // column beats an FK dropdown silently pointed at the wrong one.
    const fkFilterColumn = fkMeta?.joinFkColumn ?? null;
    // A composite FK's anchor filters on the whole tuple instead.
    const fkTuple = fkMeta?.tuple ?? null;
    const typeFilter = !fkFilterColumn && !fkTuple;
    const showTextFilter = typeFilter && isStringColumn(column);
    const showNumericFilter = typeFilter && isNumericColumn(column);
    const showDateFilter = typeFilter && isDateColumn(column);
    const showBooleanFilter = typeFilter && isBooleanColumn(column);
    const columnSchema = getColumnSchema(column);

    // The whole sort, so a header can show its place in a multi-column sort
    // and a click can cycle it (G-20). The grid hands it over in the table's
    // meta, beside its setter, so a Shift+click keeps the other keys.
    const sortMeta = tableInstance.options.meta as { sorting?: SortingState; onSortingChange?: (sorting: SortingState) => void } | undefined;
    const sorting: SortingState = sortMeta?.sorting ?? [];
    const sortIndex = sorting.findIndex((s) => s.id === column.id);
    // Numbered only when more than one column sorts: "1" alone says nothing.
    const sortRank = sorting.length > 1 && sortIndex >= 0 ? sortIndex + 1 : null;
    const applySort = (additive: boolean) => sortMeta?.onSortingChange?.(cycleGridSort(sorting, column.id, additive));

    // A click on the label sorts: ascending, descending, then off. Shift adds
    // the column as a further sort key. The column's other actions are on the
    // menu button beside it.
    const sortButton = (
        <Button
            variant="ghost"
            size="sm"
            className={cn(
                '-ml-2 h-7 min-w-0 justify-start text-xs',
                sorted && 'text-foreground'
            )}
            // The name is the visible label (axe label-content-name-mismatch);
            // a later key's place and direction are its description.
            aria-describedby={sortRank !== null ? rankId : undefined}
            title={`Sort by ${title}. Shift+click adds it as another sort key.`}
            aria-keyshortcuts="Shift+Enter"
            onClick={(e) => applySort(e.shiftKey)}
            onKeyDown={(e) => {
                // A keyboard click carries no reliable shiftKey; Shift+Enter
                // and Shift+Space add the key here instead.
                if ((e.key === 'Enter' || e.key === ' ') && e.shiftKey) {
                    e.preventDefault();
                    applySort(true);
                }
            }}
        >
            <span className="min-w-0 truncate">{title}</span>
            {hasFilter && (
                <Filter className="size-3 text-primary" />
            )}
            {sorted === 'desc' ? (
                <ArrowDown className="size-4" />
            ) : sorted === 'asc' ? (
                <ArrowUp className="size-4" />
            ) : (
                <ArrowUpDown className="size-4" />
            )}
            {sortRank !== null && (
                <>
                    <span data-testid="sort-rank" aria-hidden="true" className="min-w-4 rounded-full bg-primary/15 px-1 text-[10px] font-semibold leading-4 text-foreground">
                        {sortRank}
                    </span>
                    <span id={rankId} hidden>{`Sort key ${sortRank}, ${sorted === 'desc' ? 'descending' : 'ascending'}`}</span>
                </>
            )}
        </Button>
    );

    const menuButton = (
        <Button
            variant="ghost"
            size="icon-sm"
            className="h-7 w-5 shrink-0 text-muted-foreground data-[state=open]:bg-accent"
            aria-label={`${title} column actions`}
            title="Column actions: sort, filter, hide"
        >
            <ChevronDown className="size-3.5" />
        </Button>
    );

    return (
        <HoverCard openDelay={400} closeDelay={200} open={hoverOpen && !menuOpen} onOpenChange={setHoverOpen}>
            {/* Each Radix trigger needs its OWN DOM node. Composing both onto the
                button (DropdownMenuTrigger asChild > HoverCardTrigger asChild > Button)
                collapses two Popper.Anchors onto one element: the outer trigger's ref
                never reaches the node, so the menu's anchor and triggerRef stay null,
                Floating UI never measures, and the menu renders at its unpositioned
                placeholder (translate(0, -200%)) — off-screen top-left, which reads to
                users as "clicking the header does nothing". Anchor the HoverCard to a
                wrapping span and leave the button to the DropdownMenu. */}
            <HoverCardTrigger asChild>
                <span className="flex min-w-0 max-w-full items-center">
                    {sortButton}
                    <DropdownMenu open={menuOpen} onOpenChange={(open) => { setMenuOpen(open); if (open) setHoverOpen(false); }}>
                        <DropdownMenuTrigger asChild>
                            {menuButton}
                        </DropdownMenuTrigger>
                        <DropdownMenuContent align="start">
                            {/* Column metadata, also surfaced here (not only in the pointer-only
                                HoverCard) so keyboard and touch users can read type/nullability/FK. */}
                            {columnSchema && (
                                <>
                                    <DropdownMenuLabel className="text-xs font-normal text-muted-foreground">
                                        {formatDataType(columnSchema)}
                                        {columnSchema.isNullable ? ' · nullable' : ' · required'}
                                        {columnSchema.isPrimaryKey ? ' · PK' : ''}
                                        {fkMeta ? ` · FK → ${fkMeta.joinTable}` : ''}
                                    </DropdownMenuLabel>
                                    <DropdownMenuSeparator />
                                </>
                            )}
                            <DropdownMenuItem onClick={() => column.toggleSorting(false)}>
                                <ArrowUp className="size-3.5 text-muted-foreground" />
                                Asc
                            </DropdownMenuItem>
                            <DropdownMenuItem onClick={() => column.toggleSorting(true)}>
                                <ArrowDown className="size-3.5 text-muted-foreground" />
                                Desc
                            </DropdownMenuItem>
                            {sorted && (
                                <DropdownMenuItem onClick={() => column.clearSorting()}>
                                    <ArrowUpDown className="size-3.5 text-muted-foreground" />
                                    Clear
                                </DropdownMenuItem>
                            )}
                            {showTextFilter && (
                                <>
                                    <DropdownMenuSeparator />
                                    <DropdownMenuSub>
                                        <DropdownMenuSubTrigger>
                                            <Filter className={cn(
                                                'size-3.5',
                                                hasFilter ? 'text-primary' : 'text-muted-foreground'
                                            )} />
                                            Filter
                                        </DropdownMenuSubTrigger>
                                        <DropdownMenuSubContent>
                                            <TextFilter column={column} />
                                        </DropdownMenuSubContent>
                                    </DropdownMenuSub>
                                </>
                            )}
                            {showNumericFilter && (
                                <>
                                    <DropdownMenuSeparator />
                                    <DropdownMenuSub>
                                        <DropdownMenuSubTrigger>
                                            <Filter className={cn(
                                                'size-3.5',
                                                hasFilter ? 'text-primary' : 'text-muted-foreground'
                                            )} />
                                            Filter
                                        </DropdownMenuSubTrigger>
                                        <DropdownMenuSubContent>
                                            <NumberFilter column={column} />
                                        </DropdownMenuSubContent>
                                    </DropdownMenuSub>
                                </>
                            )}
                            {showDateFilter && (
                                <>
                                    <DropdownMenuSeparator />
                                    <DropdownMenuSub>
                                        <DropdownMenuSubTrigger>
                                            <Filter className={cn(
                                                'size-3.5',
                                                hasFilter ? 'text-primary' : 'text-muted-foreground'
                                            )} />
                                            Filter
                                        </DropdownMenuSubTrigger>
                                        <DropdownMenuSubContent>
                                            <DateFilter column={column} />
                                        </DropdownMenuSubContent>
                                    </DropdownMenuSub>
                                </>
                            )}
                            {showBooleanFilter && (
                                <>
                                    <DropdownMenuSeparator />
                                    <DropdownMenuSub>
                                        <DropdownMenuSubTrigger>
                                            <Filter className={cn(
                                                'size-3.5',
                                                hasFilter ? 'text-primary' : 'text-muted-foreground'
                                            )} />
                                            Filter
                                        </DropdownMenuSubTrigger>
                                        <DropdownMenuSubContent>
                                            <BooleanFilter column={column} />
                                        </DropdownMenuSubContent>
                                    </DropdownMenuSub>
                                </>
                            )}
                            {fkMeta && fkFilterColumn && (
                                <>
                                    <DropdownMenuSeparator />
                                    <DropdownMenuSub>
                                        <DropdownMenuSubTrigger>
                                            <Filter className={cn(
                                                'size-3.5',
                                                hasFilter ? 'text-primary' : 'text-muted-foreground'
                                            )} />
                                            Filter
                                        </DropdownMenuSubTrigger>
                                        <DropdownMenuSubContent>
                                            <FkFilter column={column} joinTable={fkMeta.joinTable} joinLabelColumn={fkMeta.joinLabelColumn} joinFkColumn={fkFilterColumn} />
                                        </DropdownMenuSubContent>
                                    </DropdownMenuSub>
                                </>
                            )}
                            {fkMeta && fkTuple && (
                                <>
                                    <DropdownMenuSeparator />
                                    <DropdownMenuSub>
                                        <DropdownMenuSubTrigger>
                                            <Filter className={cn(
                                                'size-3.5',
                                                hasFilter ? 'text-primary' : 'text-muted-foreground'
                                            )} />
                                            Filter
                                        </DropdownMenuSubTrigger>
                                        <DropdownMenuSubContent>
                                            <FkTupleFilter column={column} joinTable={fkMeta.joinTable} joinLabelColumn={fkMeta.joinLabelColumn} sourceColumns={fkTuple.sourceColumns} destinationColumns={fkTuple.destinationColumns} />
                                        </DropdownMenuSubContent>
                                    </DropdownMenuSub>
                                </>
                            )}
                            {column.getCanHide() && (
                                <>
                                    <DropdownMenuSeparator />
                                    <DropdownMenuItem onClick={() => column.toggleVisibility(false)}>
                                        <EyeOff className="size-3.5 text-muted-foreground" />
                                        Hide
                                    </DropdownMenuItem>
                                </>
                            )}
                            {onResetColumnWidths && (
                                <>
                                    <DropdownMenuSeparator />
                                    <DropdownMenuItem onClick={onResetColumnWidths}>
                                        <RotateCcw className="size-3.5 text-muted-foreground" />
                                        Reset column widths
                                    </DropdownMenuItem>
                                </>
                            )}
                        </DropdownMenuContent>
                    </DropdownMenu>
                </span>
            </HoverCardTrigger>
            {columnSchema && (
                <HoverCardContent align="start" className="w-64">
                    <ColumnMetadataTooltip column={columnSchema} fkMeta={fkMeta} />
                </HoverCardContent>
            )}
        </HoverCard>
    );
}
