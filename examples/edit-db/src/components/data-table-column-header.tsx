import { useId, useRef, useState, type PointerEvent as ReactPointerEvent } from 'react';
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
import { ColumnFilterEditor, columnFilterKind, getFkMeta, type FkMeta } from '@/components/filters/column-filter-editor';
import type { Column as ColumnSchema } from '@/types/schema';
import { isNumericScalar } from '@/lib/scalar-types';
import { columnDateKind } from '@/lib/format-value';
import type { DataTableFeatures } from '@/lib/table-features';
import { cycleGridSort } from '@/lib/grid-sort';
import { isPresent } from '@/lib/presence';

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
    if (columnDateKind(col)) return <Calendar className="size-3.5" />;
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
                
                {isPresent(defaultValue) && (
                    <>
                        <dt className="text-muted-foreground">Default</dt>
                        <dd className="text-foreground font-mono text-xs truncate max-w-[150px]">{String(defaultValue)}</dd>
                    </>
                )}
                
                {isPresent(column.maxLength) && (
                    <>
                        <dt className="text-muted-foreground">Max Length</dt>
                        <dd className="text-foreground">{column.maxLength}</dd>
                    </>
                )}
                
                {isPresent(column.min) && (
                    <>
                        <dt className="text-muted-foreground">Min</dt>
                        <dd className="text-foreground">{column.min}</dd>
                    </>
                )}
                
                {isPresent(column.max) && (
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
    // The card is the pointer's: only a pointer that entered the header (or the
    // card) since the menu last opened or closed may open it. Radix also opens a
    // HoverCard on focus, and its trigger is the span around both buttons, so
    // React's bubbling focus (from the menu, which Radix portals but React
    // still nests in the span) reopened it when the menu closed and handed focus
    // back to its button. Open on focus, it stayed after the pointer left and
    // sat topmost: Escape then closed the card instead of the chip's editor, and
    // axe found its content outside every landmark. Keyboard and touch readers
    // get the same metadata at the top of the menu.
    const pointerInside = useRef(false);
    const pointerEnter = (e: ReactPointerEvent) => { if (e.pointerType !== 'touch') pointerInside.current = true; };
    const pointerLeave = () => { pointerInside.current = false; };
    const rankId = useId();
    const filterNoteId = useId();
    // Long titles truncate inside their column instead of painting over the
    // next header ("Parent Category IdImage Url", R1-13); the full title stays
    // the accessible name and shows in the hover card and menu.
    if (!column.getCanSort()) {
        return <span className="block truncate">{title}</span>;
    }

    const sorted = column.getIsSorted();
    const hasFilter = column.getFilterValue() !== undefined;
    const fkMeta = getFkMeta(column);
    // One editor choice, shared with the filter chips (column-filter-editor.tsx).
    const filterKind = columnFilterKind(column);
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
                // gap-1/px-2, not the shared gap-2/px-3: a filtered column that is a
                // later sort key carries a filter mark, an arrow and its rank, and at
                // the default 150 px width the wider spacing left its label "Ti…".
                '-ml-2 h-7 min-w-0 justify-start gap-1 px-2 text-xs',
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
            {/* The markers take no more room than the idle arrow they replace
                (R2-17): the rank rides on the arrow's corner and the filter
                mark is the menu button's icon. A filter mark, an arrow and a
                rank side by side cut "Country" to "Coun…" and "Credit Limit"
                to "Credit Li…" at the default width. */}
            <span className="relative inline-flex shrink-0">
                {sorted === 'desc' ? (
                    <ArrowDown className="size-4" />
                ) : sorted === 'asc' ? (
                    <ArrowUp className="size-4" />
                ) : (
                    <ArrowUpDown className="size-4" />
                )}
                {sortRank !== null && (
                    <span data-testid="sort-rank" aria-hidden="true" className="absolute -right-1.5 -top-1.5 min-w-3.5 rounded-full bg-primary/25 px-0.5 text-center text-[9px] font-semibold leading-3.5 text-foreground">
                        {sortRank}
                    </span>
                )}
            </span>
            {sortRank !== null && (
                <span id={rankId} hidden>{`Sort key ${sortRank}, ${sorted === 'desc' ? 'descending' : 'ascending'}`}</span>
            )}
        </Button>
    );

    const menuButton = (
        <Button
            variant="ghost"
            size="icon-sm"
            // 24 px wide: the WCAG 2.2 minimum target (axe target-size).
            className="h-7 w-6 shrink-0 text-muted-foreground data-[state=open]:bg-accent"
            aria-label={`${title} column actions`}
            aria-describedby={hasFilter ? filterNoteId : undefined}
            title={hasFilter ? 'Filtered. Column actions: sort, filter, hide' : 'Column actions: sort, filter, hide'}
            data-filtered={hasFilter || undefined}
        >
            {hasFilter
                ? <Filter className="size-3.5 text-primary" />
                : <ChevronDown className="size-3.5" />}
        </Button>
    );

    return (
        <HoverCard openDelay={400} closeDelay={200} open={hoverOpen && !menuOpen} onOpenChange={(open) => setHoverOpen(open && pointerInside.current)}>
            {/* Each Radix trigger needs its OWN DOM node. Composing both onto the
                button (DropdownMenuTrigger asChild > HoverCardTrigger asChild > Button)
                collapses two Popper.Anchors onto one element: the outer trigger's ref
                never reaches the node, so the menu's anchor and triggerRef stay null,
                Floating UI never measures, and the menu renders at its unpositioned
                placeholder (translate(0, -200%)) — off-screen top-left, which reads to
                users as "clicking the header does nothing". Anchor the HoverCard to a
                wrapping span and leave the button to the DropdownMenu. */}
            <HoverCardTrigger asChild>
                <span className="flex min-w-0 max-w-full items-center" onPointerEnter={pointerEnter} onPointerLeave={pointerLeave}>
                    {sortButton}
                    {hasFilter && <span id={filterNoteId} hidden>Filtered</span>}
                    <DropdownMenu open={menuOpen} onOpenChange={(open) => { setMenuOpen(open); setHoverOpen(false); pointerInside.current = false; }}>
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
                            {filterKind && (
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
                                            <ColumnFilterEditor column={column} />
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
                // Above the header: below it, the card covered the first rows, and a
                // pointer on its way down to a cell landed on the card instead.
                <HoverCardContent side="top" align="start" className="w-64" onPointerEnter={pointerEnter} onPointerLeave={pointerLeave}>
                    <ColumnMetadataTooltip column={columnSchema} fkMeta={fkMeta} />
                </HoverCardContent>
            )}
        </HoverCard>
    );
}
