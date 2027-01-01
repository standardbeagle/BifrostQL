import { useState, useMemo, useCallback, useEffect, useRef, type ReactNode } from 'react';
import { TableView } from './table-view';
import { DetailPanel } from './components/detail-panel';
import { Link, useParams } from './lib/router';
import { useSchema } from './hooks/useSchema';
import { useColumnNavRegister } from './hooks/useColumnNav';
import { Table } from './types/schema';
import { Loader2, X, ChevronRight, ChevronDown, Home } from 'lucide-react';
import { Alert, AlertDescription } from '@/components/ui/alert';
import { Button } from '@/components/ui/button';
import { cn } from '@/lib/utils';
import {
    pushDrillFrame,
    popDrillFramesTo,
    buildDrillCrumbs,
    frameRowText,
    selectedRowAtLevel,
    type DrillFrame,
} from './lib/drill-stack';
import { detailTabs } from './lib/m2m';
import { usePanelSize } from './hooks/usePanelSize';
import { decodeRouteParts, parsePkRoute } from './lib/row-id';
import { describeRecordKey } from './lib/record-key';

/**
 * The detail region's flex basis: the split height when expanded, the
 * header's own height when collapsed (a fixed basis kept the collapsed body's
 * height as blank space below the header).
 */
export function detailRegionFlex(collapsed: boolean, size: number): string {
    return collapsed ? '0 0 auto' : `0 0 ${size}px`;
}

/** A selected grid row, with the table whose row it is. */
export interface RowSelection {
    table: string;
    rowId: string;
}

/**
 * The selected row id for the table on screen, or null. A selection belongs
 * to the table it was made in: navigating to another table (an FK cell, the
 * table list) must not open that table's detail panel on the old table's key.
 */
export function selectedRowIn(selection: RowSelection | null, tableName: string): string | null {
    return selection !== null && selection.table === tableName ? selection.rowId : null;
}

/** A parent's route key as a person reads it: `3`, or `7, 2` for a composite key. */
function parentKeyText(id: string, parent: Table | undefined): string {
    try {
        return decodeRouteParts(id, parent?.primaryKeys?.length ?? 1).join(', ');
    } catch {
        return id;
    }
}

/** A by-key route as a person reads it: `Post Id 42`, or the raw id when it does not parse. */
function recordKeyText(id: string, table: Table): string {
    const pk = parsePkRoute(id, table);
    return pk ? describeRecordKey(table, pk) : `#${id}`;
}

function getTable(data: Table[], tableName: string): Table | undefined {
    return data.find((x) => x.name === tableName);
}

export function DataPanel() {
    const params = useParams();
    const { table: tableName, id, filterTable } = params as { table: string; id: string; filterTable: string };
    const { loading, error, data } = useSchema();
    const [selection, setSelection] = useState<RowSelection | null>(null);
    const selectedRowId = selectedRowIn(selection, tableName);
    const selectRow = useCallback(
        (rowId: string | null) => setSelection(rowId === null ? null : { table: tableName, rowId }),
        [tableName],
    );
    // A collapsed detail panel is its header alone; its region then sizes to
    // the header instead of keeping the split height as blank space.
    const [detailCollapsed, setDetailCollapsed] = useState(false);
    // Detail split height in px; the handle sits ABOVE the panel, so dragging
    // up must grow it (invert). Clamped so neither the grid nor the detail
    // can be collapsed to nothing.
    const detailSplit = usePanelSize({ key: 'detail-height', initial: 300, min: 120, max: 800, axis: 'y', invert: true });
    const [openColumns, setOpenColumns] = useState<DrillFrame[]>([]);
    // Parent/child drill-down ("stacking") mode. When off, FK/multi-join cells
    // render as flat values and the grid behaves as a standard single-table view.
    const [stackingEnabled, setStackingEnabled] = useState(true);
    // Levels the user manually re-expanded. By default every ancestor (a level
    // with a deeper level below it) auto-collapses to its selected row; the
    // deepest/active level is always full. Keyed by level: -1 = main grid,
    // 0..n = drill columns.
    const [expandedLevels, setExpandedLevels] = useState<Set<number>>(new Set());

    // Reset the drill stack whenever the root table changes so we don't carry
    // ghost breadcrumbs across unrelated navigations.
    const [lastTable, setLastTable] = useState(tableName);
    if (tableName !== lastTable) {
        setLastTable(tableName);
        if (openColumns.length > 0) setOpenColumns([]);
        if (expandedLevels.size > 0) setExpandedLevels(new Set());
    }

    const toggleLevel = useCallback((key: number) => {
        setExpandedLevels((prev) => {
            const next = new Set(prev);
            if (next.has(key)) next.delete(key);
            else next.add(key);
            return next;
        });
    }, []);

    const { register, unregister } = useColumnNavRegister();
    const mainRef = useRef<HTMLDivElement | null>(null);
    const columnRefsMap = useRef<Map<number, HTMLElement | null>>(new Map());

    const table = useMemo(() => data ? getTable(data, tableName) : undefined, [data, tableName]);
    const hasMultiJoins = table ? detailTabs(table).length > 0 : false;

    const handleOpenColumn = useCallback((panel: DrillFrame) => {
        setOpenColumns((prev) => pushDrillFrame(prev, panel));
    }, []);

    // Switching to flat grid mode collapses any open drill columns so the view
    // doesn't strand side panels the user can no longer extend.
    const handleToggleStacking = useCallback((next: boolean) => {
        setStackingEnabled(next);
        if (!next) setOpenColumns([]);
    }, []);

    // Gating the open-column handler at the source removes the per-cell drill
    // buttons in flat mode (the grid only renders them when a handler exists).
    const drillHandler = stackingEnabled ? handleOpenColumn : undefined;

    const handleCloseColumn = useCallback((index: number) => {
        setOpenColumns((prev) => prev.filter((_, i) => i !== index));
    }, []);

    // Truncate the stack back to (not including) `index`. Pass -1 to return
    // to the main table view (empties the stack entirely).
    const handleCrumbClick = useCallback((index: number) => {
        setOpenColumns((prev) => popDrillFramesTo(prev, index + 1));
    }, []);

    const crumbs = useMemo(
        () => buildDrillCrumbs(tableName ?? '', openColumns, (name) => {
            if (!data) return undefined;
            return getTable(data, name);
        }),
        [tableName, openColumns, data]
    );

    useEffect(() => {
        const refs = columnRefsMap.current;
        refs.set(0, mainRef.current);
        for (const key of refs.keys()) {
            if (key > openColumns.length) refs.delete(key);
        }
        register({
            mainTable: tableName,
            columns: openColumns,
            columnRefs: refs,
            onClose: handleCloseColumn,
        });
        return () => unregister();
    }, [tableName, openColumns, register, unregister, handleCloseColumn]);

    if (!tableName) return <div className="p-5 text-center text-muted-foreground">Table missing</div>;
    if (loading) return (
        <div className="flex items-center justify-center gap-2 p-5">
            <Loader2 className="size-4 animate-spin text-muted-foreground" />
            <span className="text-sm text-muted-foreground">Loading...</span>
        </div>
    );
    if (error) return (
        <Alert variant="destructive" className="m-2">
            <AlertDescription>Error: {error.message}</AlertDescription>
        </Alert>
    );
    // An unknown table name in the URL is a not-found state, not a humanized
    // heading over an empty grid (UI-022).
    if (!table) return (
        <div role="status" className="p-5 text-center text-sm text-muted-foreground">
            <p className="font-medium text-foreground">There is no table named &quot;{tableName}&quot; in this database.</p>
            <Link to="/" className="text-primary underline underline-offset-2">Back to the table list</Link>
        </div>
    );

    // A drill (a tag chip, a child-count badge) shows only the rows linked to one
    // parent row; say so, with a way back to the whole table (UI-014).
    const parentTable = filterTable ? getTable(data ?? [], filterTable) : undefined;
    const drillScope = filterTable && id ? (
        <div role="status" data-testid="drill-scope" className="flex items-center gap-2 border-b border-border bg-muted/40 px-3 py-1 text-xs text-muted-foreground">
            <span>
                {table.label} linked to {parentTable?.label ?? filterTable} #{parentKeyText(id, parentTable)}
            </span>
            <Link to={`/${table.name}`} className="text-primary underline underline-offset-2">Show all {table.label}</Link>
        </div>
    ) : id ? (
        // The by-key view (Go to record, a row link) shows one row: say which,
        // with the way back to the whole table.
        <div role="status" data-testid="record-scope" className="flex items-center gap-2 border-b border-border bg-muted/40 px-3 py-1 text-xs text-muted-foreground">
            <span>{table.label} row {recordKeyText(id, table)}</span>
            <Link to={`/${table.name}`} className="text-primary underline underline-offset-2">Show all {table.label}</Link>
        </div>
    ) : null;

    const mainGrid = (
        <TableView
            table={table}
            id={id}
            filterTable={filterTable}
            selectedRowId={hasMultiJoins ? selectedRowId : undefined}
            onRowSelect={hasMultiJoins ? selectRow : undefined}
            onOpenColumn={drillHandler}
            stackingEnabled={stackingEnabled}
            onToggleStacking={handleToggleStacking}
            goToRecord
            routeGrid
        />
    );

    // No drill stack open: keep the standard single-table view (with the m2m
    // detail panel below when applicable). Unchanged behavior.
    if (openColumns.length === 0) {
        const detailOpen = hasMultiJoins && selectedRowId;
        return (
            // Scrolls when the grid and an open detail panel (fixed height, the
            // user's to size) don't both fit: each keeps its least height (the
            // grid's chrome and GRID_BODY_MIN_HEIGHT), so the grid above a
            // detail panel is never squeezed to one row, or none.
            <div data-testid="table-region" className="flex flex-col flex-1 min-h-0 overflow-y-auto">
                <div ref={mainRef} className="flex flex-col flex-1 min-w-0">
                    <div className="flex-1 min-w-0 flex flex-col">
                        {drillScope}
                        {mainGrid}
                    </div>
                    {detailOpen && (
                        <>
                            {!detailCollapsed && (
                                <div
                                    {...detailSplit.separatorProps}
                                    aria-label="Resize detail panel"
                                    data-testid="detail-resize-handle"
                                    className="h-1.5 shrink-0 cursor-row-resize select-none touch-none hover:bg-primary/40 focus-visible:bg-primary/60 focus-visible:outline-none"
                                />
                            )}
                            <div
                                // Scrolls (not clips): nested detail levels each keep a
                                // usable minimum height, so a deep chain overflows this
                                // fixed-height region instead of halving into slivers.
                                data-testid="detail-region"
                                className="min-h-0 overflow-y-auto flex flex-col"
                                style={{ flex: detailRegionFlex(detailCollapsed, detailSplit.size) }}
                            >
                                <DetailPanel
                                    parentTable={table}
                                    selectedRowId={selectedRowId}
                                    collapsed={detailCollapsed}
                                    onCollapsedChange={setDetailCollapsed}
                                    onClose={() => { setSelection(null); setDetailCollapsed(false); }}
                                    onOpenColumn={drillHandler}
                                />
                            </div>
                        </>
                    )}
                </div>
            </div>
        );
    }

    // Multi-generational drill stack: every generation stacks vertically and the
    // whole stack shares one scrollbar. Each generation keeps a min-height when
    // expanded; ancestors auto-collapse to their selected row (the row that was
    // drilled into the next generation) unless the user re-expands them.
    const lastIndex = openColumns.length - 1;
    const isExpanded = (key: number, active: boolean) => active || expandedLevels.has(key);
    // The chip of a collapsed level names that level's own row, decoded against
    // that level's own key columns (#91).
    const selectedRowText = (level: number): string | undefined => {
        const rowId = selectedRowAtLevel(tableName, openColumns, level);
        if (!rowId) return undefined;
        const levelTable = level < 0 ? table : getTable(data!, openColumns[level].tableName);
        return frameRowText(openColumns[level + 1], levelTable);
    };

    return (
        <div className="flex flex-col flex-1 min-h-0">
            <DrillBreadcrumb
                crumbs={crumbs}
                onCrumbClick={handleCrumbClick}
                activeIndex={openColumns.length - 1}
            />
            <div className="flex-1 min-h-0 overflow-y-auto flex flex-col gap-0.5 p-0.5">
                <StackLevel
                    title={table.label}
                    selectedRow={selectedRowText(-1)}
                    expanded={isExpanded(-1, false)}
                    active={false}
                    onToggle={() => toggleLevel(-1)}
                    onRef={(el) => { mainRef.current = el; columnRefsMap.current.set(0, el); }}
                >
                    {drillScope}
                    {mainGrid}
                </StackLevel>
                {openColumns.map((col, index) => {
                    const active = index === lastIndex;
                    return (
                        <StackLevel
                            // Key by frame content (unique within a stack — pushDrillFrame
                            // dedups equal frames) rather than array index, so closing a
                            // middle frame doesn't remount/refetch every deeper frame.
                            key={`${col.tableName}|${col.filterTable ?? ''}|${col.filterId ?? ''}|${col.filterColumn ?? ''}`}
                            title={getTable(data!, col.tableName)?.label ?? col.tableName}
                            selectedRow={selectedRowText(index)}
                            expanded={isExpanded(index, active)}
                            active={active}
                            onToggle={() => toggleLevel(index)}
                            onClose={() => handleCloseColumn(index)}
                            onRef={(el) => { columnRefsMap.current.set(index + 1, el); }}
                        >
                            <TableView
                                table={getTable(data!, col.tableName)!}
                                id={col.filterId}
                                filterTable={col.filterTable}
                                filterColumn={col.filterColumn}
                                onOpenColumn={handleOpenColumn}
                            />
                        </StackLevel>
                    );
                })}
            </div>
        </div>
    );
}

interface DrillBreadcrumbProps {
    crumbs: ReturnType<typeof buildDrillCrumbs>;
    onCrumbClick: (index: number) => void;
    activeIndex: number;
}

function DrillBreadcrumb({ crumbs, onCrumbClick, activeIndex }: DrillBreadcrumbProps) {
    return (
        <nav
            aria-label="Drill-down breadcrumb"
            className="flex items-center gap-1 px-2 py-1 bg-muted/20 border-b border-border shrink-0 overflow-x-auto"
        >
            {crumbs.map((crumb, i) => {
                const isActive = crumb.index === activeIndex;
                const isFirst = i === 0;
                return (
                    <span key={`${crumb.index}-${crumb.label}`} className="inline-flex items-center gap-1 shrink-0">
                        {!isFirst && <ChevronRight className="size-3 text-muted-foreground shrink-0" />}
                        <Button
                            variant={isActive ? 'secondary' : 'ghost'}
                            size="sm"
                            className={cn('h-6 px-2 text-xs gap-1', isActive && 'font-semibold')}
                            onClick={() => onCrumbClick(crumb.index)}
                            aria-current={isActive ? 'page' : undefined}
                            title={crumb.detail ? `${crumb.label} (${crumb.detail})` : crumb.label}
                        >
                            {isFirst && <Home className="size-3" />}
                            <span className="truncate max-w-[12rem]">{crumb.label}</span>
                            {crumb.detail && (
                                <span className="text-muted-foreground font-normal truncate max-w-[10rem]">
                                    {crumb.detail}
                                </span>
                            )}
                        </Button>
                    </span>
                );
            })}
        </nav>
    );
}

interface StackLevelProps {
    /** Table label shown in the level header. */
    title: string;
    /** This level's selected row (the row drilled into the next level) as
     *  display text; shown as a chip when collapsed. */
    selectedRow?: string;
    /** Expanded → full grid; collapsed → header-only summary. */
    expanded: boolean;
    /** The deepest level — always expanded, badged "active". */
    active: boolean;
    onToggle: () => void;
    /** Close (only for drill columns, not the main level). */
    onClose?: () => void;
    onRef?: (el: HTMLDivElement | null) => void;
    children: ReactNode;
}

/**
 * One generation in the vertical drill stack: a header (expand/collapse, label,
 * selected-row chip, close) plus the grid when expanded. Collapsed it shrinks to
 * the header so deep stacks stay navigable under one outer scrollbar.
 */
function StackLevel({ title, selectedRow, expanded, active, onToggle, onClose, onRef, children }: StackLevelProps) {
    return (
        <div ref={onRef} className="shrink-0 flex flex-col border border-border rounded-sm overflow-hidden">
            <div className="flex items-center gap-1 px-2 py-1 bg-muted/30 border-b border-border shrink-0">
                <button
                    type="button"
                    onClick={onToggle}
                    className="inline-flex items-center justify-center size-5 shrink-0 text-muted-foreground hover:text-foreground"
                    aria-expanded={expanded}
                    aria-label={expanded ? 'Collapse table' : 'Expand table'}
                    title={expanded ? 'Collapse' : 'Expand'}
                >
                    {expanded ? <ChevronDown className="size-3.5" /> : <ChevronRight className="size-3.5" />}
                </button>
                <span className="text-xs font-medium truncate">{title}</span>
                {active && (
                    <span className="text-[10px] uppercase tracking-wide text-primary/70 shrink-0">active</span>
                )}
                {!expanded && selectedRow && (
                    <span className="text-xs text-muted-foreground truncate">{selectedRow}</span>
                )}
                <div className="flex-1" />
                {onClose && (
                    <Button
                        variant="ghost"
                        size="icon-sm"
                        className="shrink-0"
                        onClick={onClose}
                        aria-label="Close column"
                        title="Close column"
                    >
                        <X className="size-3.5" />
                    </Button>
                )}
            </div>
            {expanded && (
                <div className="flex flex-col min-h-[18rem] max-h-[34rem]">
                    {children}
                </div>
            )}
        </div>
    );
}
