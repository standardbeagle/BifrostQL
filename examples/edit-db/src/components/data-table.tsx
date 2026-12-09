import { forwardRef, memo, useId, type ReactNode, useState, useCallback, useEffect, useMemo, useRef } from 'react';
import {
    flexRender,
    useTable,
    type ColumnDef,
    type ColumnFiltersState,
    type Row,
    type RowData,
    type RowSelectionState,
    type SortingState,
} from '@tanstack/react-table';
import { dataTableFeatures, type DataTableFeatures } from '@/lib/table-features';
import {
    Table,
    TableBody,
    TableCell,
    TableHead,
    TableHeader,
    TableRow,
} from '@/components/ui/table';
import { Button } from '@/components/ui/button';
import { Checkbox } from '@/components/ui/checkbox';
import {
    Select,
    SelectContent,
    SelectItem,
    SelectTrigger,
    SelectValue,
} from '@/components/ui/select';
import {
    DropdownMenu,
    DropdownMenuCheckboxItem,
    DropdownMenuContent,
    DropdownMenuItem,
    DropdownMenuSeparator,
    DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu';
import {
    ChevronDown,
    ChevronLeft,
    ChevronRight,
    ChevronsLeft,
    ChevronsRight,
    ChartColumn,
    Columns3,
    LocateFixed,
    PanelRight,
    RefreshCw,
    Rows3,
    Pencil,
    Trash2,
} from 'lucide-react';
import { RowActions, ROW_ACTIONS_COLUMN_ID, rowActionsColumnWidth } from './row-actions';
import { PageJump } from './page-jump';
import { pageSizesUnderCeiling } from '@bifrostql/react';
import { FilterChipRow, type FilterChip } from './filter-chips';
import { ExportButton } from './export-button';
import type { ExportRunner } from '@/lib/export';
import { rowIdOf, pkFilterFor, type PkFilter } from '@/lib/row-id';
import {
    useColumnSizingPersistence,
    COL_MIN_WIDTH,
    COL_MAX_AUTO_WIDTH,
    COL_DEFAULT_WIDTH,
} from '@/hooks/useColumnSizingPersistence';
import {
    useColumnVisibilityPersistence,
    visibilityFromDefaults,
} from '@/hooks/useColumnVisibilityPersistence';
import { useRowHoverActions } from '@/hooks/useRowHoverActions';
import { useGridKeyboard } from '@/hooks/useGridKeyboard';
import { useRowWindow } from '@/hooks/useRowWindow';
import { useRovingToolbar } from '@/hooks/useRovingToolbar';
import { GRID_BODY_MIN_HEIGHT, TABLE_ROW_HEIGHT } from '@/components/ui/table';
import { useGridNotice } from '@/hooks/useGridNotice';
import { useGridCopy } from '@/hooks/useGridCopy';
import type { RowCopyFormat } from '@/lib/grid-copy';
import { useFitMode, FIT_SENTINEL } from '@/hooks/useFitMode';
import { useEditorConfig } from '@/hooks/useEditorConfig';
import { useToastClearance } from '@/hooks/useToast';
import { orderColumns } from '@/lib/column-order';
import { GroupedGridSummary } from './grouped-grid-summary';
import { EmptyValue } from './empty-value';
import type { Column } from '@/types/schema';
import { type GridGroupMemberRequest, type GroupingRow, type GroupingSort } from '@/lib/grid-grouping';

/**
 * Props for the DataTable component.
 * @interface DataTableProps
 * @template TData - The type of data rows displayed in the table
 */
interface DataTableProps<TData extends RowData> {
    /** Column definitions for the table */
    columns: ColumnDef<DataTableFeatures, TData, unknown>[];
    /** Data rows to display */
    data: TData[];
    /** Table name for persisting column sizing to localStorage */
    tableName?: string;
    /**
     * The grid's accessible name (the table's display label): a screen reader
     * announces "Customers, grid" on entry instead of an unnamed grid.
     */
    label?: string;
    /** Total number of pages */
    pageCount: number;
    /** Current page index (0-based) */
    pageIndex: number;
    /** Number of rows per page */
    pageSize: number;
    /** Current sorting state */
    sorting: SortingState;
    /** Active column filters */
    columnFilters: ColumnFiltersState;
    /** Whether data is currently loading (no rows to show yet) */
    loading?: boolean;
    /**
     * Whether a page/sort/filter refresh is in flight while the previous rows
     * stay on screen. `loading` covers only the no-rows-yet case; without this
     * flag a slow page turn gives zero feedback and reads as a dead click.
     */
    fetching?: boolean;
    /** Enable row selection checkboxes */
    selectable?: boolean;
    /**
     * Primary key column names in declaration order.
     * - Single-column PK: `['id']` (or whichever column).
     * - Composite PK: multiple entries — the row id becomes a composite-encoded string.
     * - Empty / omitted: synthetic `row-${index}` ids; edit/delete actions are disabled.
     */
    primaryKeys?: string[];
    /** Currently selected row ID — must be a value produced by `rowIdOf` (composite-encoded). */
    selectedRowId?: string | null;
    /** Callback when a row is selected */
    onRowSelect?: (rowId: string | null) => void;
    /** Callback when sorting changes */
    onSortingChange: (sorting: SortingState) => void;
    /** Callback when column filters change */
    onColumnFiltersChange: (filters: ColumnFiltersState) => void;
    /** Callback when page index changes */
    onPageIndexChange: (pageIndex: number) => void;
    /** Callback when page size changes */
    onPageSizeChange: (pageSize: number) => void;
    /** Callback when edit action is triggered for a row */
    onEditRow?: (pk: PkFilter) => void;
    /** Callback when delete action is triggered for a row */
    onDeleteRow?: (pk: PkFilter) => void;
    /** Callback when deleting multiple selected rows */
    onDeleteSelected?: (pks: PkFilter[]) => void;
    /** Bulk edit of the selected rows — one shared change set, one delta transaction. */
    onBulkEditSelected?: (pks: PkFilter[]) => void;
    /** Column ids editable INLINE: double-click a cell to edit; Enter/blur commits into the staged set, Escape cancels. */
    inlineEditableColumns?: ReadonlySet<string>;
    /** Column ids whose inline editor is a boolean toggle instead of a text input. */
    inlineBooleanColumns?: ReadonlySet<string>;
    /** Inline-editable columns whose editor offers "Set NULL" (nullable text, numbers, dates: offersExplicitNull / blankMeansNull). */
    inlineNullableColumns?: ReadonlySet<string>;
    /** Staged (unsaved) cell edits keyed by row id; rendered dirty and shown in place of the stored value. */
    pendingEdits?: ReadonlyMap<string, Record<string, unknown>>;
    /** Commits one edited cell into the staged set (owned by the caller so edits survive refetches). */
    onCellCommit?: (rowId: string, columnId: string, value: unknown) => void;
    /**
     * Checks an inline edit before it is staged: the refusal the server would
     * give (`price must be a number.`), or undefined. A refused value keeps the
     * editor open with the message instead of staging a row Save all would fail.
     */
    validateCell?: (rowId: string, columnId: string, value: unknown) => string | undefined;
    /** Save/discard the whole staged set — rendered in the toolbar with the unsaved count. */
    onSaveAllEdits?: () => void;
    onDiscardAllEdits?: () => void;
    /** True while the staged set is being saved; locks the toolbar buttons. */
    savingEdits?: boolean;
    /**
     * Whether parent/child drill-down ("stacking") mode is active. When the
     * companion `onToggleStacking` is supplied, a graphical toggle renders next
     * to the Columns selector so the user can switch between stacked drill-down
     * and a flat standard grid.
     */
    stackingEnabled?: boolean;
    /** Toggle stacking mode on/off. When omitted, the toggle is not rendered. */
    onToggleStacking?: (next: boolean) => void;
    /**
     * Full-result-set export runner (pages every matching row for the current
     * filters/sort). When supplied, an Export control renders in the toolbar.
     */
    exportRows?: ExportRunner;
    /** Total matching rows — drives the export's above-cap confirmation. */
    totalRows?: number;
    /** Opens a chart prefilled from this table and its schema-aware filters. */
    onVisualize?: () => void;
    /**
     * Re-reads the grid's rows from the server. Changes made outside this editor
     * (another window, another client) reach the grid only through this: nothing
     * pushes them, and cached rows stay fresh for minutes.
     */
    onRefresh?: () => void;
    /** Schema columns offered by the URL-backed server grouping selector. */
    groupableColumns?: readonly Column[];
    /** Columns the grouped grid offers to sum (amounts, not keys); see summableColumns. */
    sumColumns?: readonly Column[];
    grouping?: { column: Column; sumColumn: Column | null; rows: GroupingRow[]; truncated: boolean; loading: boolean; error: Error | null; sort: GroupingSort; onSortChange: (sort: GroupingSort) => void; memberRequest: (value: unknown) => GridGroupMemberRequest } | null;
    onGroupingChange?: (columnName: string | null) => void;
    onGroupingSumChange?: (columnName: string | null) => void;
    /**
     * Text for a row's "Copy as TSV / JSON / SQL INSERT" (the row actions'
     * Copy menu). When omitted the menu is not offered; Ctrl+C on a cell
     * copies its value either way.
     */
    onCopyRow?: (row: Record<string, unknown>, format: RowCopyFormat) => Promise<string>;
    /**
     * The server's row ceiling (`_maxQueryRows`). Page sizes above it are not
     * offered; the ceiling is, marked as the server's limit.
     */
    rowCeiling?: number;
    /** Opens "Go to record" (also Ctrl+G); renders the toolbar button when supplied. */
    onGoToRecord?: () => void;
    /**
     * Chips for filters the grid does not hold as column filters (the quick
     * search, a drill or link scope), shown after the column-filter chips.
     */
    filterChips?: readonly FilterChip[];
    /** "Clear all" in one step (column filters and quick search together); defaults to clearing the column filters. */
    onClearAllFilters?: () => void;
    /** A table-level notice shown first in the toolbar (the "Read-only" access notice). */
    accessNotice?: ReactNode;
}

/** Page sizes offered, before the server's row ceiling trims them (G-08). */
export const PAGE_SIZE_OPTIONS = [10, 20, 30, 50, 100, 250, 500, 1000];

/**
 * DataTable component - A comprehensive data table with sorting, filtering,
 * pagination, and column resizing capabilities.
 * 
 * Built on top of TanStack Table (@tanstack/react-table) with a Tailwind CSS
 * interface. Supports row selection, inline actions, and persistent column sizing.
 * 
 * @example
 * ```tsx
 * <DataTable
 *   columns={columns}
 *   data={rows}
 *   pageCount={10}
 *   pageIndex={0}
 *   pageSize={20}
 *   sorting={[{ id: 'name', desc: false }]}
 *   columnFilters={[]}
 *   onSortingChange={setSorting}
 *   onColumnFiltersChange={setFilters}
 *   onPageIndexChange={setPageIndex}
 *   onPageSizeChange={setPageSize}
 * />
 * ```
 * 
 * @template TData - The type of data rows
 * @param props - DataTable configuration props
 * @returns React element containing the data table interface
 */
/**
 * The line a printed grid opens with: which rows the paper holds. Print covers
 * the page on screen (the rows the grid has loaded), so the reader of a
 * printout can tell it is "rows 17-32 of 252" and not the whole table.
 */
export function printScopeText(pageIndex: number, pageSize: number, rowCount: number, totalRows: number | undefined, pageCount: number): string {
    if (rowCount === 0) return 'Printed rows: none (the grid is empty).';
    const first = pageIndex * pageSize + 1;
    const last = first + rowCount - 1;
    const of = totalRows !== undefined ? ` of ${totalRows.toLocaleString()}` : '';
    const page = pageCount > 1 ? `, page ${pageIndex + 1} of ${pageCount}` : '';
    return `Printed rows ${first.toLocaleString()}\u2013${last.toLocaleString()}${of}${page}, with the grid's sort and filters.`;
}

export function DataTable<TData extends RowData>({
    columns,
    data,
    tableName,
    label,
    pageCount,
    pageIndex,
    pageSize,
    sorting,
    columnFilters,
    loading,
    fetching = false,
    selectable = false,
    primaryKeys = [],
    selectedRowId,
    onRowSelect,
    onSortingChange,
    onColumnFiltersChange,
    onPageIndexChange,
    onPageSizeChange,
    accessNotice,
    onEditRow,
    onDeleteRow,
    onDeleteSelected,
    onBulkEditSelected,
    inlineEditableColumns,
    inlineBooleanColumns,
    inlineNullableColumns,
    pendingEdits,
    onCellCommit,
    validateCell,
    onSaveAllEdits,
    onDiscardAllEdits,
    savingEdits = false,
    stackingEnabled,
    onToggleStacking,
    exportRows,
    totalRows,
    onVisualize,
    onRefresh,
    groupableColumns,
    sumColumns,
    grouping,
    onGroupingChange,
    onGroupingSumChange,
    onCopyRow,
    rowCeiling,
    onGoToRecord,
    filterChips,
    onClearAllFilters,
}: DataTableProps<TData>) {
    const {
        hoveredRow,
        hoverRow,
        scheduleDismiss,
        cancelDismiss,
        consumeSuppressedClick,
        startPress,
        onPressMove,
        cancelPress,
    } = useRowHoverActions();
    const { defaultColumns, trailingColumns } = useEditorConfig();
    const [rowSelection, setRowSelection] = useState<RowSelectionState>({});
    // Which single cell is in edit mode. Keyed by PK-derived row id, so an in-flight
    // edit survives a background refetch reordering the page.
    const [editingCell, setEditingCell] = useState<{ rowId: string; columnId: string } | null>(null);
    const { columnSizing, setColumnSizing } = useColumnSizingPersistence(tableName);
    const scrollRef = useRef<HTMLDivElement>(null);
    // Toasts stack above the pager instead of covering it (R2-18).
    const pagerRef = useRef<HTMLDivElement>(null);
    useToastClearance(pagerRef);
    const { fitMode, setFitMode, computeFitSize } = useFitMode(scrollRef, onPageSizeChange);
    // Focus lands on the grid's one Tab stop (its active cell) when the last filter chip goes.
    const focusGrid = useCallback(() => {
        const gridEl = scrollRef.current?.querySelector<HTMLElement>('table[role="grid"]');
        (gridEl?.querySelector<HTMLElement>('[tabindex="0"]') ?? gridEl)?.focus();
    }, []);

    const handleAutoSizeColumn = useCallback((columnId: string) => {
        const container = scrollRef.current;
        if (!container) return;
        const cells = container.querySelectorAll(
            `[data-col-id="${columnId}"]`,
        );
        let maxWidth = COL_MIN_WIDTH;
        cells.forEach((cell) => {
            const width = cell.scrollWidth + 4;
            if (width > maxWidth) maxWidth = width;
        });
        const clamped = Math.min(maxWidth, COL_MAX_AUTO_WIDTH);
        setColumnSizing((prev) => ({ ...prev, [columnId]: clamped }));
    }, [setColumnSizing]);

    // The keyboard path for column resize (the drag handle was mouse-only). UI-057.
    const handleColumnResizeKey = useCallback((columnId: string, current: number, e: React.KeyboardEvent) => {
        const step = e.shiftKey ? 50 : 10;
        let next: number | null = null;
        if (e.key === 'ArrowRight') next = current + step;
        else if (e.key === 'ArrowLeft') next = current - step;
        else if (e.key === 'Home') next = COL_MIN_WIDTH;
        else if (e.key === 'Enter') { e.preventDefault(); handleAutoSizeColumn(columnId); return; }
        if (next == null) return;
        e.preventDefault();
        setColumnSizing((prev) => ({ ...prev, [columnId]: Math.max(COL_MIN_WIDTH, next) }));
    }, [setColumnSizing, handleAutoSizeColumn]);

    const handleResetColumnWidths = useCallback(() => {
        setColumnSizing({});
    }, [setColumnSizing]);

    // Clear selection when data/page changes. Adjusted during render (not in
    // an effect) so a stale selection never paints against the new rows.
    const [selectionScope, setSelectionScope] = useState({ data, pageIndex });
    if (selectionScope.data !== data || selectionScope.pageIndex !== pageIndex) {
        setSelectionScope({ data, pageIndex });
        setRowSelection({});
    }

    // A count, not the callbacks: a host passing inline handlers must not
    // rebuild the column set on every render.
    const rowActionCount = (onCopyRow ? 1 : 0) + (onEditRow ? 1 : 0) + (onDeleteRow ? 1 : 0);
    const rowActionsWidth = useMemo(() => rowActionsColumnWidth(rowActionCount), [rowActionCount]);
    // Build columns with optional select column. Memoized so the table doesn't
    // see a fresh `columns` identity every render (which forces it to re-derive
    // its column models) — matters once hover/resize churn is in play.
    const allColumns = useMemo<ColumnDef<DataTableFeatures, TData, unknown>[]>(() => {
        const cols: ColumnDef<DataTableFeatures, TData, unknown>[] = [];
        if (selectable) {
            cols.push({
                id: '_select',
                header: ({ table: t }) => (
                    <Checkbox
                        checked={t.getIsAllPageRowsSelected() || (t.getIsSomePageRowsSelected() && 'indeterminate')}
                        onCheckedChange={(value) => t.toggleAllPageRowsSelected(!!value)}
                        aria-label="Select all"
                    />
                ),
                cell: ({ row }) => (
                    <Checkbox
                        checked={row.getIsSelected()}
                        onCheckedChange={(value) => row.toggleSelected(!!value)}
                        onClick={(e) => e.stopPropagation()}
                        aria-label="Select row"
                    />
                ),
                enableSorting: false,
                enableHiding: false,
                enableResizing: false,
                size: 32,
            });
        }
        // The host's default column list doubles as the order for those columns:
        // they were named in the order they read best.
        cols.push(...orderColumns(columns, {
            leading: tableName ? defaultColumns?.[tableName] : undefined,
            trailing: trailingColumns,
        }));
        // The hovered row's Copy/Edit/Delete sit in a column of their own
        // (row-actions.tsx), so they never cover a data cell's controls (T-01).
        if (rowActionsWidth > 0) {
            const width = rowActionsWidth;
            cols.push({
                id: ROW_ACTIONS_COLUMN_ID,
                header: () => <span className="sr-only">Row actions</span>,
                cell: () => null,
                enableSorting: false,
                enableHiding: false,
                enableResizing: false,
                size: width,
                minSize: width,
                maxSize: width,
            });
        }
        return cols;
    }, [columns, selectable, defaultColumns, tableName, trailingColumns, rowActionsWidth]);

    // Host defaults for this table, expanded against the columns it actually has.
    // Only consulted while the viewer has no stored selection.
    const defaultVisibility = useMemo(
        () => visibilityFromDefaults(
            allColumns
                // Columns that can't be hidden (the selection checkbox) are left out
                // of the map entirely rather than defaulted to hidden.
                .filter((c) => c.enableHiding !== false)
                .map((c) => c.id)
                .filter((id): id is string => id !== undefined),
            tableName ? defaultColumns?.[tableName] : undefined,
        ),
        [allColumns, defaultColumns, tableName],
    );
    const { columnVisibility, setColumnVisibility, resetColumnVisibility } =
        useColumnVisibilityPersistence(tableName, defaultVisibility);

    const table = useTable({
        features: dataTableFeatures,
        data,
        columns: allColumns,
        pageCount,
        getRowId: (row, index) => rowIdOf(row as Record<string, unknown>, { primaryKeys }, index),
        state: {
            sorting,
            columnFilters,
            pagination: { pageIndex, pageSize },
            columnVisibility,
            rowSelection,
            columnSizing,
        },
        defaultColumn: {
            minSize: COL_MIN_WIDTH,
            size: COL_DEFAULT_WIDTH,
        },
        // 'onChange' keeps live drag feedback. Cheap now that body rows are
        // memoized and read width from <colgroup> (a resize re-renders only the
        // table shell/header/colgroup, not every cell); the localStorage write is
        // debounced below so it doesn't fire per pixel.
        columnResizeMode: 'onChange',
        enableColumnResizing: true,
        onColumnSizingChange: setColumnSizing,
        // The header reads the whole sort here to number multi-sort keys and
        // cycle one on a click (G-20).
        meta: { onResetColumnWidths: handleResetColumnWidths, sorting, onSortingChange },
        onSortingChange: (updater) => {
            const next = typeof updater === 'function' ? updater(sorting) : updater;
            onSortingChange(next);
        },
        onPaginationChange: (updater) => {
            const prev = { pageIndex, pageSize };
            const next = typeof updater === 'function' ? updater(prev) : updater;
            if (next.pageSize !== pageSize) {
                onPageSizeChange(next.pageSize);
                onPageIndexChange(0);
            } else {
                onPageIndexChange(next.pageIndex);
            }
        },
        onColumnFiltersChange: (updater) => {
            const next = typeof updater === 'function' ? updater(columnFilters) : updater;
            onColumnFiltersChange(next);
        },
        onColumnVisibilityChange: setColumnVisibility,
        onRowSelectionChange: setRowSelection,
        enableRowSelection: selectable,
        manualSorting: true,
        manualFiltering: true,
        manualPagination: true,
    });

    // Copy (G-10): Ctrl+C on a cell, and the row actions' Copy menu, reported
    // through the grid's live region.
    const { notice, announce } = useGridNotice();
    const rowOf = useCallback((rowId: string) => {
        try { return table.getRow(rowId)?.original as Record<string, unknown> | undefined; } catch { return undefined; }
    }, [table]);
    const schemaColumnOf = useCallback(
        (columnId: string) => (table.getColumn(columnId)?.columnDef.meta as { column?: Column } | undefined)?.column,
        [table],
    );
    const { copyCell, copyRow } = useGridCopy({ rowOf, schemaColumnOf, announce, rowText: onCopyRow });
    // A long page renders only the rows near the scroll box (R2-20); spacer
    // rows hold the height of the rest. The body's first element marks row 0.
    const bodyRows = table.getRowModel().rows;
    const bodyStartRef = useRef<HTMLTableSectionElement>(null);
    const rowWindow = useRowWindow(bodyStartRef, loading ? 0 : bodyRows.length);
    // One Tab stop for the whole grid; arrows move between cells, and reach
    // rows outside the window. UI-053.
    const grid = useGridKeyboard(scrollRef, {
        onCopy: copyCell,
        rowCount: rowWindow.windowed ? bodyRows.length : undefined,
        revealRow: rowWindow.windowed ? rowWindow.revealRow : undefined,
    });
    // Rows announce their place in the whole result ("row 52 of 1,251"). A
    // windowed page needs it even without a total: the DOM holds a slice.
    const ariaRowCount = totalRows != null
        ? totalRows + 1
        : rowWindow.windowed ? (pageCount > 1 ? -1 : bodyRows.length + 1) : undefined;
    const pageSizes = useMemo(() => pageSizesUnderCeiling(PAGE_SIZE_OPTIONS, rowCeiling), [rowCeiling]);
    // The toolbar is one Tab stop; arrows move along it (R2-22).
    const { ref: toolbarRef, toolbarProps } = useRovingToolbar<HTMLDivElement>();

    const selectedCount = Object.keys(rowSelection).length;

    // Signature of the currently-visible columns. Passed to each memoized row so
    // toggling column visibility re-renders the body (otherwise rows keep their
    // old cell set and drift out of alignment with the header under fixed layout).
    const visibleColumnKey = table.getVisibleLeafColumns().map((c) => c.id).join('|');

    const selectedPkFilters = useCallback((): PkFilter[] => {
        const filters: PkFilter[] = [];
        for (const r of table.getSelectedRowModel().rows) {
            const f = pkFilterFor(r.original as Record<string, unknown>, { primaryKeys });
            if (f) filters.push(f);
        }
        return filters;
    }, [table, primaryKeys]);

    const handleDeleteSelected = useCallback(() => {
        if (!onDeleteSelected) return;
        const filters = selectedPkFilters();
        if (filters.length > 0) onDeleteSelected(filters);
    }, [selectedPkFilters, onDeleteSelected]);

    const handleBulkEditSelected = useCallback(() => {
        if (!onBulkEditSelected) return;
        const filters = selectedPkFilters();
        if (filters.length > 0) onBulkEditSelected(filters);
    }, [selectedPkFilters, onBulkEditSelected]);

    const startEditCell = useCallback((rowId: string, columnId: string) => {
        setEditingCell({ rowId, columnId });
    }, []);
    const commitCell = useCallback((rowId: string, columnId: string, value: unknown) => {
        setEditingCell(null);
        // A save-all in flight snapshots and then resets the staged set; a
        // commit landing mid-save would be dropped without a toast, so refuse it.
        if (savingEdits) return;
        onCellCommit?.(rowId, columnId, value);
    }, [onCellCommit, savingEdits]);
    const cancelEditCell = useCallback(() => setEditingCell(null), []);

    const buildRowPkFilter = useCallback((rowId: string): PkFilter | null => {
        const row = table.getRow(rowId);
        return row ? pkFilterFor(row.original as Record<string, unknown>, { primaryKeys }) : null;
    }, [table, primaryKeys]);

    // Edit/delete by row id — used by keyboard handling on the focused row
    // ('e' edits, Delete/Backspace deletes) so the actions aren't mouse/touch only.
    const editRowById = useCallback((rowId: string) => {
        if (!onEditRow) return;
        const filter = buildRowPkFilter(rowId);
        if (filter) onEditRow(filter);
    }, [onEditRow, buildRowPkFilter]);

    const deleteRowById = useCallback((rowId: string) => {
        if (!onDeleteRow) return;
        const filter = buildRowPkFilter(rowId);
        if (filter) onDeleteRow(filter);
    }, [onDeleteRow, buildRowPkFilter]);

    // Hover-toolbar actions: the same operations pre-bound to the hovered row.
    // The overlay's Edit/Delete buttons unmount once the pointer or focus
    // leaves the row, so the dialog they open would return focus to <body>.
    // Focus the row first: the dialog captures it and returns focus there
    // (or to the editor's main region if the row is deleted). UI-055.
    const handleHoverEdit = useCallback(() => {
        if (!hoveredRow) return;
        grid.focusRow(hoveredRow.el as HTMLTableRowElement);
        editRowById(hoveredRow.rowId);
    }, [hoveredRow, editRowById, grid]);

    const handleHoverDelete = useCallback(() => {
        if (!hoveredRow) return;
        grid.focusRow(hoveredRow.el as HTMLTableRowElement);
        deleteRowById(hoveredRow.rowId);
    }, [hoveredRow, deleteRowById, grid]);

    const handleHoverCopy = useCallback((format: RowCopyFormat) => {
        if (hoveredRow) void copyRow(hoveredRow.rowId, format);
    }, [hoveredRow, copyRow]);

    return (
        // No min-h-0: the grid's least height is its chrome plus the body's
        // band below, and the region holding it scrolls past that.
        <div className="flex flex-col w-full flex-1">
            {/* Toolbar: both groups wrap, so a narrow viewport moves controls to a new
                line instead of pushing them past the right edge (where they were clipped).
                ml-auto keeps the right group right-aligned when it drops to its own line. */}
            <div
                ref={toolbarRef}
                {...toolbarProps}
                role="toolbar"
                aria-label="Grid tools"
                data-print="hide"
                className="flex flex-wrap items-center justify-between gap-x-2 gap-y-1 py-1 px-2"
            >
                <div className="flex flex-wrap items-center gap-2">
                    {accessNotice}
                    {/* Always mounted, so a screen reader announces what lands in it. */}
                    <span role="status" aria-live="polite" data-testid="grid-notice" className="text-xs text-muted-foreground">
                        {notice && <span key={notice.id}>{notice.text}</span>}
                    </span>
                    {selectedCount > 0 && (onDeleteSelected || onBulkEditSelected) && (
                        <>
                            <span className="text-xs text-muted-foreground">
                                {selectedCount} selected
                            </span>
                            {onBulkEditSelected && (
                                <Button
                                    variant="outline"
                                    size="sm"
                                    onClick={handleBulkEditSelected}
                                    title="Apply one set of field changes to every selected row in one transaction"
                                >
                                    <Pencil className="size-3.5" />
                                    Edit
                                </Button>
                            )}
                            {onDeleteSelected && (
                                <Button
                                    variant="outline"
                                    size="sm"
                                    onClick={handleDeleteSelected}
                                    className="text-destructive hover:text-destructive"
                                >
                                    <Trash2 className="size-3.5" />
                                    Delete
                                </Button>
                            )}
                        </>
                    )}
                    {(pendingEdits?.size ?? 0) > 0 && onSaveAllEdits && (
                        <>
                            <span className="text-xs text-amber-800 dark:text-amber-400">
                                {pendingEdits!.size} unsaved {pendingEdits!.size === 1 ? 'row' : 'rows'}
                            </span>
                            <Button size="sm" onClick={onSaveAllEdits} disabled={savingEdits}>
                                {savingEdits ? 'Saving…' : 'Save all'}
                            </Button>
                            {onDiscardAllEdits && (
                                <Button variant="outline" size="sm" onClick={onDiscardAllEdits} disabled={savingEdits}>
                                    Discard
                                </Button>
                            )}
                        </>
                    )}
                </div>
                <div className="ml-auto flex flex-wrap items-center justify-end gap-2">
                {onGoToRecord && (
                    <Button
                        variant="outline"
                        size="sm"
                        onClick={onGoToRecord}
                        aria-keyshortcuts="Control+G"
                        title="Open a row by its key (Ctrl+G)"
                    >
                        <LocateFixed className="size-3.5" aria-hidden="true" />
                        <span className="max-sm:sr-only">Go to record</span>
                    </Button>
                )}
                {onRefresh && (
                    <Button
                        variant="outline"
                        size="icon-sm"
                        onClick={onRefresh}
                        aria-label="Refresh rows"
                        title="Reload the rows from the database, including changes made elsewhere"
                    >
                        <RefreshCw className={fetching ? 'size-3.5 animate-spin' : 'size-3.5'} aria-hidden="true" />
                    </Button>
                )}
                {onVisualize && <Button
                    variant="outline"
                    size="sm"
                    onClick={onVisualize}
                    title="Open a chart using this table and its active filters"
                >
                    <ChartColumn className="size-3.5 sm:hidden" aria-hidden="true" />
                    <span className="max-sm:sr-only">Visualize</span>
                </Button>}
                {exportRows && (
                    <ExportButton
                        exportRows={exportRows}
                        total={totalRows ?? 0}
                        tableName={tableName ?? 'export'}
                    />
                )}
                {onToggleStacking && (
                    <Button
                        variant={stackingEnabled ? 'secondary' : 'outline'}
                        size="sm"
                        role="switch"
                        aria-checked={!!stackingEnabled}
                        onClick={() => onToggleStacking(!stackingEnabled)}
                        title={stackingEnabled
                            ? 'Stacked drill-down active — click for flat grid'
                            : 'Flat grid active — click for stacked drill-down'}
                    >
                        {stackingEnabled
                            ? <PanelRight className="size-3.5" />
                            : <Rows3 className="size-3.5" />}
                        <span className="max-sm:sr-only">{stackingEnabled ? 'Stacked' : 'Grid'}</span>
                    </Button>
                )}
                {onGroupingChange && groupableColumns && (
                    <Select
                        // '' (not '__none') while ungrouped, so the trigger shows its
                        // "Group by" placeholder; "No grouping" stays the way to clear.
                        value={grouping?.column.name ?? ''}
                        onValueChange={(value) => onGroupingChange(value === '__none' || value === '' ? null : value)}
                    >
                        <SelectTrigger size="sm" className="w-40 max-sm:w-28" aria-label="Group grid by column">
                            <SelectValue placeholder="Group by" />
                        </SelectTrigger>
                        <SelectContent>
                            <SelectItem value="__none">No grouping</SelectItem>
                            {groupableColumns.map((column) => (
                                <SelectItem key={column.name} value={column.name}>{column.label}</SelectItem>
                            ))}
                        </SelectContent>
                    </Select>
                )}
                {grouping && onGroupingSumChange && sumColumns && sumColumns.length > 0 && (
                    <Select value={grouping.sumColumn?.name ?? '__none'} onValueChange={(value) => onGroupingSumChange(value === '__none' ? null : value)}>
                        <SelectTrigger size="sm" className="w-40" aria-label="Group sum column"><SelectValue /></SelectTrigger>
                        <SelectContent>
                            <SelectItem value="__none">Count only</SelectItem>
                            {sumColumns.map((column) => (
                                <SelectItem key={column.name} value={column.name}>Sum {column.label}</SelectItem>
                            ))}
                        </SelectContent>
                    </Select>
                )}
                <DropdownMenu>
                    <DropdownMenuTrigger asChild>
                        <Button variant="outline" size="sm">
                            <Columns3 className="size-3.5" />
                            <span className="max-sm:sr-only">Columns</span>
                            <ChevronDown className="size-3.5" />
                        </Button>
                    </DropdownMenuTrigger>
                    <DropdownMenuContent align="end">
                        {table.getAllColumns()
                            .filter((column) => column.getCanHide())
                            .map((column) => {
                                // Prefer the humanized column label (matches every
                                // other surface) over the raw db column id.
                                const meta = column.columnDef.meta as { column?: { label?: string } } | undefined;
                                const label = meta?.column?.label
                                    ?? (typeof column.columnDef.header === 'string' ? column.columnDef.header : column.id);
                                return (
                                    <DropdownMenuCheckboxItem
                                        key={column.id}
                                        checked={column.getIsVisible()}
                                        onCheckedChange={(value) => column.toggleVisibility(!!value)}
                                    >
                                        {label}
                                    </DropdownMenuCheckboxItem>
                                );
                            })}
                        <DropdownMenuSeparator />
                        <DropdownMenuItem onClick={resetColumnVisibility}>
                            Reset to default columns
                        </DropdownMenuItem>
                    </DropdownMenuContent>
                </DropdownMenu>
                </div>
            </div>
            <FilterChipRow<TData>
                columnFilters={columnFilters}
                getColumn={(id) => table.getAllLeafColumns().find((c) => c.id === id)}
                onColumnFiltersChange={onColumnFiltersChange}
                extraChips={filterChips}
                onClearAll={onClearAllFilters}
                totalRows={totalRows}
                rows={data}
                busy={fetching || !!loading}
                focusGrid={focusGrid}
                announce={announce}
            />
            {grouping ? <>
                <GroupedGridSummary
                    label={grouping.column.label}
                    rows={grouping.rows}
                    truncated={grouping.truncated}
                    loading={grouping.loading}
                    error={grouping.error}
                    sumLabel={grouping.sumColumn?.label}
                    sumColumn={grouping.sumColumn}
                    pageSize={pageSize}
                    sort={grouping.sort}
                    onSortChange={grouping.onSortChange}
                    memberRequest={grouping.memberRequest}
                />
                <p className="border-b px-2 py-1 text-xs text-muted-foreground" role="note">Inline editing is disabled while grouping is active; expand a group to inspect its server-filtered members.</p>
            </> : <>
            {/* Zero-height wrapper OUTSIDE the scroll container: the bar overlays the
                grid's top edge without adding to the scrollable content height — a
                sticky bar inside the container contributed its 2px and summoned a
                vertical scrollbar on grids that otherwise fit exactly. */}
            {fetching && (
                <div className="relative h-0 z-20">
                    <div
                        data-testid="fetch-indicator"
                        role="progressbar"
                        aria-label="Loading page"
                        className="absolute inset-x-0 top-0 h-0.5 overflow-hidden bg-primary/20"
                    >
                        <div className="h-full w-1/3 bg-primary" style={{ animation: 'edit-db-indeterminate 1.2s ease-in-out infinite' }} />
                        <style>{'@keyframes edit-db-indeterminate { 0% { transform: translateX(-100%); } 100% { transform: translateX(300%); } }'}</style>
                    </div>
                </div>
            )}
            {/* Print only: which rows the printout covers (the grid prints the page
                on screen, not every matching row; R1-10). */}
            <p data-print="only" className="px-2 py-1 text-xs">
                {printScopeText(pageIndex, pageSize, table.getRowModel().rows.length, totalRows, pageCount)}
            </p>
            {/* At least GRID_BODY_MIN_HEIGHT (header and three rows), never less.
                contain: size keeps the rows' own height out of the box's
                intrinsic size, so the grid still fills and scrolls its space
                rather than growing to every row on the page. */}
            <div ref={scrollRef} data-grid-body="" className="relative flex-1 overflow-auto [contain:size]" style={{ minHeight: GRID_BODY_MIN_HEIGHT }} aria-busy={fetching || loading}>
                {/* aria-rowcount/aria-rowindex: a screen reader reports "row 52 of
                    1,251" on a paged grid, not "row 2 of 51". UI-053. */}
                <Table
                    {...grid.gridProps}
                    aria-label={label}
                    data-print="grid"
                    style={{ tableLayout: 'fixed', width: table.getTotalSize() }}
                    // A cell scrolled into view (keyboard focus, a scrolled-to
                    // control) stops short of the pinned actions column, not under it.
                    containerStyle={rowActionsWidth > 0 ? { scrollPaddingRight: rowActionsWidth } : undefined}
                    aria-rowcount={ariaRowCount}
                >
                    {/* Column widths live on <colgroup> under table-layout:fixed so
                        body cells don't each carry a width style — that keeps the
                        memoized rows independent of column sizing, and a resize only
                        re-renders the colgroup, not every cell. */}
                    <colgroup>
                        {table.getVisibleLeafColumns().map((col) => (
                            <col key={col.id} style={{ width: col.getSize() }} />
                        ))}
                    </colgroup>
                    <TableHeader>
                        {table.getHeaderGroups().map((headerGroup) => (
                            <TableRow key={headerGroup.id} aria-rowindex={ariaRowCount != null ? 1 : undefined}>
                                {headerGroup.headers.map((header) => (
                                    <TableHead
                                        key={header.id}
                                        data-col-id={header.column.id}
                                        // The actions column stays at the grid's right edge (sticky)
                                        // over the columns scrolled under it.
                                        className={header.column.id === ROW_ACTIONS_COLUMN_ID ? 'sticky right-0 bg-background' : 'relative'}
                                        // On the primary sort column only (APG grid): later
                                        // keys of a multi-sort show their number instead.
                                        aria-sort={headerAriaSort(sorting, header.column.id, header.column.getCanSort())}
                                    >
                                        {header.isPlaceholder
                                            ? null
                                            : flexRender(header.column.columnDef.header, header.getContext())}
                                        {header.column.getCanResize() && (
                                            <div
                                                role="separator"
                                                aria-orientation="vertical"
                                                aria-label={`Resize column ${header.column.id}`}
                                                aria-valuenow={Math.round(header.getSize())}
                                                aria-valuemin={COL_MIN_WIDTH}
                                                tabIndex={0}
                                                onKeyDown={(e) => handleColumnResizeKey(header.column.id, header.getSize(), e)}
                                                onMouseDown={header.getResizeHandler()}
                                                onTouchStart={header.getResizeHandler()}
                                                onDoubleClick={() => handleAutoSizeColumn(header.column.id)}
                                                className={`absolute top-0 right-0 w-1 h-full cursor-col-resize select-none touch-none opacity-0 hover:opacity-100 focus-visible:opacity-100 focus-visible:outline-2 focus-visible:outline-primary transition-opacity ${
                                                    header.column.getIsResizing()
                                                        ? 'bg-primary opacity-100'
                                                        : 'bg-border hover:bg-muted-foreground'
                                                }`}
                                            />
                                        )}
                                    </TableHead>
                                ))}
                            </TableRow>
                        ))}
                    </TableHeader>
                    {rowWindow.windowed && rowWindow.window.start > 0 && (
                        <GridSpacer ref={bodyStartRef} rows={rowWindow.window.start} colSpan={allColumns.length} />
                    )}
                    <TableBody ref={rowWindow.windowed && rowWindow.window.start > 0 ? undefined : bodyStartRef}>
                        {loading ? (
                            <TableRow>
                                <TableCell colSpan={allColumns.length} className="h-24 text-center">
                                    Loading...
                                </TableCell>
                            </TableRow>
                        ) : bodyRows.length === 0 ? (
                            <TableRow>
                                <TableCell colSpan={allColumns.length} className="h-24 text-center">
                                    No results.
                                </TableCell>
                            </TableRow>
                        ) : (
                            bodyRows.slice(rowWindow.window.start, rowWindow.window.end).map((row, k) => (
                                <DataTableRow
                                    key={row.id}
                                    row={row}
                                    pageRow={rowWindow.window.start + k}
                                    rowIndex={ariaRowCount != null ? pageIndex * pageSize + rowWindow.window.start + k + 2 : undefined}
                                    isSelected={selectedRowId != null && row.id === selectedRowId}
                                    checked={row.getIsSelected()}
                                    visibleKey={visibleColumnKey}
                                    pending={pendingEdits?.get(row.id)}
                                    editingColumnId={editingCell?.rowId === row.id ? editingCell.columnId : null}
                                    inlineEditableColumns={onCellCommit && !savingEdits ? inlineEditableColumns : undefined}
                                    inlineBooleanColumns={inlineBooleanColumns}
                                    inlineNullableColumns={inlineNullableColumns}
                                    onStartEditCell={onCellCommit && !savingEdits ? startEditCell : undefined}
                                    onCommitCell={commitCell}
                                    validateCell={validateCell}
                                    onCancelEditCell={cancelEditCell}
                                    onRowSelect={onRowSelect}
                                    onEditRow={onEditRow ? editRowById : undefined}
                                    onDeleteRow={onDeleteRow ? deleteRowById : undefined}
                                    consumeSuppressedClick={consumeSuppressedClick}
                                    hoverRow={hoverRow}
                                    scheduleDismiss={scheduleDismiss}
                                    startPress={startPress}
                                    onPressMove={onPressMove}
                                    cancelPress={cancelPress}
                                />
                            ))
                        )}
                        {/* Portalled into the hovered row's actions cell; rendered here so
                            the grid's keyboard handlers see keys from its buttons. */}
                        {hoveredRow && rowActionCount > 0 && (
                            <RowActions
                                anchorEl={hoveredRow.el}
                                onEdit={onEditRow ? handleHoverEdit : undefined}
                                onDelete={onDeleteRow ? handleHoverDelete : undefined}
                                onCopy={onCopyRow ? handleHoverCopy : undefined}
                                onMouseEnter={cancelDismiss}
                                onDismiss={scheduleDismiss}
                            />
                        )}
                    </TableBody>
                    {rowWindow.windowed && rowWindow.window.end < bodyRows.length && (
                        <GridSpacer rows={bodyRows.length - rowWindow.window.end} colSpan={allColumns.length} />
                    )}
                </Table>
            </div>
            <div ref={pagerRef} data-print="hide" className="flex flex-wrap items-center justify-between gap-x-2 gap-y-1 px-2 py-1.5 border-t border-border mt-auto shrink-0">
                <div className="flex flex-wrap items-center gap-2 text-xs text-muted-foreground">
                    <span>Rows per page</span>
                    <Select
                        value={fitMode ? String(FIT_SENTINEL) : String(pageSize)}
                        onValueChange={(val) => {
                            const n = Number(val);
                            if (n === FIT_SENTINEL) {
                                setFitMode(true);
                                onPageSizeChange(computeFitSize());
                            } else {
                                setFitMode(false);
                                onPageSizeChange(n);
                            }
                        }}
                    >
                        <SelectTrigger size="sm" className="w-auto h-7 text-xs" aria-label="Rows per page">
                            <SelectValue>{fitMode ? 'Fit' : pageSize}</SelectValue>
                        </SelectTrigger>
                        <SelectContent>
                            <SelectItem value={String(FIT_SENTINEL)}>Fit</SelectItem>
                            {pageSizes.sizes.map((size) => (
                                <SelectItem key={size} value={String(size)}>
                                    {pageSizes.capped && size === rowCeiling ? `${size} (server limit)` : size}
                                </SelectItem>
                            ))}
                        </SelectContent>
                    </Select>
                    {pageSizes.capped && <span data-testid="row-ceiling">Server limit: {rowCeiling!.toLocaleString()} rows per page</span>}
                </div>
                <div className="ml-auto flex flex-wrap items-center justify-end gap-1.5">
                    {pageCount > 1 && (
                        <PageJump pageIndex={pageIndex} pageCount={pageCount} onPageIndexChange={onPageIndexChange} announce={announce} />
                    )}
                    <span className="text-xs text-muted-foreground mr-2">
                        Page {pageIndex + 1} of {pageCount || 1}
                        {/* The row count, not only pages (UI-023). */}
                        {totalRows !== undefined && (
                            <> · {totalRows.toLocaleString()} {totalRows === 1 ? 'row' : 'rows'}</>
                        )}
                    </span>
                    <Button
                        variant="outline"
                        size="icon-sm"
                        onClick={() => onPageIndexChange(0)}
                        disabled={pageIndex === 0}
                        aria-label="First page"
                        title="First page"
                    >
                        <ChevronsLeft className="size-4" />
                    </Button>
                    <Button
                        variant="outline"
                        size="icon-sm"
                        onClick={() => onPageIndexChange(pageIndex - 1)}
                        disabled={!table.getCanPreviousPage()}
                        aria-label="Previous page"
                        title="Previous page"
                    >
                        <ChevronLeft className="size-4" />
                    </Button>
                    <Button
                        variant="outline"
                        size="icon-sm"
                        onClick={() => onPageIndexChange(pageIndex + 1)}
                        disabled={!table.getCanNextPage()}
                        aria-label="Next page"
                        title="Next page"
                    >
                        <ChevronRight className="size-4" />
                    </Button>
                    <Button
                        variant="outline"
                        size="icon-sm"
                        onClick={() => onPageIndexChange(pageCount - 1)}
                        disabled={pageIndex >= pageCount - 1}
                        aria-label="Last page"
                        title="Last page"
                    >
                        <ChevronsRight className="size-4" />
                    </Button>
                </div>
            </div>
            </>}
        </div>
    );
}

/**
 * The height of the rows a windowed grid body leaves out (R2-20), in a body
 * of its own so the data rows' zebra stripes (nth-child) are not shifted, and
 * hidden from assistive technology: aria-rowcount/aria-rowindex say where the
 * rendered rows sit. The grid keyboard skips it (`data-grid-spacer`).
 */
const GridSpacer = forwardRef<HTMLTableSectionElement, { rows: number; colSpan: number }>(function GridSpacer({ rows, colSpan }, ref) {
    return (
        <tbody ref={ref} aria-hidden="true" data-grid-spacer="">
            <tr data-grid-spacer="" style={{ height: rows * TABLE_ROW_HEIGHT }}>
                <td colSpan={colSpan} style={{ padding: 0, border: 0 }} />
            </tr>
        </tbody>
    );
});

interface DataTableRowProps<TData extends RowData> {
    row: Row<DataTableFeatures, TData>;
    /** The row's index in the page (0-based), so the grid keyboard can address it when windowed. */
    pageRow: number;
    /** 1-based aria-rowindex across all pages (the header row is 1). */
    rowIndex?: number;
    isSelected: boolean;
    /** Checkbox selection state, passed explicitly so the memoized row re-renders
     *  when it toggles (row.getIsSelected() alone wouldn't invalidate the memo). */
    checked: boolean;
    /** This row's staged cell edits (undefined when clean). A new object per commit,
     *  so the memoized row re-renders exactly when ITS pending set changes. */
    pending?: Record<string, unknown>;
    /** Column id being edited inline in THIS row, or null. */
    editingColumnId?: string | null;
    inlineEditableColumns?: ReadonlySet<string>;
    inlineBooleanColumns?: ReadonlySet<string>;
    /** Inline-editable columns whose editor offers "Set NULL" (nullable text, numbers, dates: offersExplicitNull / blankMeansNull). */
    inlineNullableColumns?: ReadonlySet<string>;
    onStartEditCell?: (rowId: string, columnId: string) => void;
    onCommitCell?: (rowId: string, columnId: string, value: unknown) => void;
    validateCell?: (rowId: string, columnId: string, value: unknown) => string | undefined;
    onCancelEditCell?: () => void;
    /** Visible-column signature; a change invalidates the memo so the row's cell
     *  set stays in sync with the header when column visibility toggles. */
    visibleKey: string;
    onRowSelect?: (rowId: string | null) => void;
    onEditRow?: (rowId: string) => void;
    onDeleteRow?: (rowId: string) => void;
    consumeSuppressedClick: () => boolean;
    hoverRow: (rowId: string, el: HTMLElement) => void;
    scheduleDismiss: () => void;
    startPress: (rowId: string, el: HTMLElement, e: React.PointerEvent) => void;
    onPressMove: () => void;
    cancelPress: () => void;
}

/**
 * One data row, memoized so table-level state that doesn't affect a row (mouse
 * hover tracking, column resize) doesn't re-render every row's cells. Keyboard
 * users can act on a focused row: Enter/Space selects, `e` edits, Delete removes
 * — so edit/delete aren't hover/long-press only.
 */
function DataTableRowInner<TData extends RowData>({
    row,
    pageRow,
    rowIndex,
    isSelected,
    checked,
    pending,
    editingColumnId,
    inlineEditableColumns,
    inlineBooleanColumns,
    inlineNullableColumns,
    onStartEditCell,
    onCommitCell,
    validateCell,
    onCancelEditCell,
    onRowSelect,
    onEditRow,
    onDeleteRow,
    consumeSuppressedClick,
    hoverRow,
    scheduleDismiss,
    startPress,
    onPressMove,
    cancelPress,
}: DataTableRowProps<TData>) {
    const firstEditableColumn = onStartEditCell && inlineEditableColumns
        ? row.getVisibleCells().map((c) => c.column.id).find((id) => inlineEditableColumns.has(id))
        : undefined;
    const actionable = !!(onRowSelect || onEditRow || onDeleteRow || firstEditableColumn);
    // When an inline edit ends (Enter, Escape, blur-commit) the editor input
    // unmounts and focus fell to <body>; put it back on the edited cell. UI-054.
    const rowRef = useRef<HTMLTableRowElement>(null);
    const editedColumn = useRef<string | null>(null);
    useEffect(() => {
        if (editingColumnId) { editedColumn.current = editingColumnId; return; }
        const column = editedColumn.current;
        if (column == null) return;
        editedColumn.current = null;
        const active = document.activeElement;
        if (active && active !== document.body) return;
        const cells = rowRef.current ? [...rowRef.current.cells] : [];
        (cells.find((c) => c.dataset.colId === column) ?? cells[0])?.focus({ preventScroll: true });
    }, [editingColumnId]);
    // The grid's focus is on a cell (useGridKeyboard); row keys come from this row's own cells.
    const shortcuts = actionable ? rowShortcuts(!!onRowSelect, !!onEditRow, !!onDeleteRow, !!firstEditableColumn) : undefined;
    const ownCell = (e: React.SyntheticEvent<HTMLTableRowElement>) =>
        e.target instanceof HTMLTableCellElement && e.target.parentElement === e.currentTarget;
    return (
        <TableRow
            ref={rowRef}
            data-row-id={row.id}
            data-row-index={pageRow}
            aria-rowindex={rowIndex}
            aria-selected={onRowSelect ? isSelected || checked : undefined}
            data-state={isSelected || checked ? 'selected' : undefined}
            className={onRowSelect ? 'cursor-pointer group/row' : 'group/row'}
            onClick={onRowSelect ? () => {
                // A long-press just opened the actions overlay — swallow the
                // click that follows the finger lift so it doesn't also select.
                if (consumeSuppressedClick()) return;
                // Don't hijack a text-selection drag as a row click — lets users
                // select/copy cell text without navigating.
                if (window.getSelection()?.toString()) return;
                onRowSelect(isSelected ? null : row.id);
            } : undefined}
            onKeyDown={actionable ? (e) => {
                // Ignore keys originating from an interactive child (link, button,
                // checkbox) so their own handling isn't hijacked.
                if (!ownCell(e)) return;
                if ((e.key === 'Enter' || e.key === ' ') && onRowSelect) {
                    e.preventDefault();
                    onRowSelect(isSelected ? null : row.id);
                } else if ((e.key === 'e' || e.key === 'E') && onEditRow) {
                    e.preventDefault();
                    onEditRow(row.id);
                } else if ((e.key === 'Delete' || e.key === 'Backspace') && onDeleteRow) {
                    e.preventDefault();
                    onDeleteRow(row.id);
                } else if (e.key === 'F2' && firstEditableColumn) {
                    // The keyboard path to inline edit (double-click is mouse-only):
                    // the focused cell when it is editable, else the row's first.
                    e.preventDefault();
                    const focused = (e.target as HTMLElement).dataset.colId;
                    onStartEditCell!(row.id, focused && inlineEditableColumns?.has(focused) ? focused : firstEditableColumn);
                }
            } : undefined}
            onFocus={(e) => { if (ownCell(e)) hoverRow(row.id, e.currentTarget); }}
            onBlur={(e) => { if (!e.currentTarget.contains(e.relatedTarget as Node | null)) scheduleDismiss(); }}
            onPointerEnter={(e) => { if (e.pointerType === 'mouse') hoverRow(row.id, e.currentTarget); }}
            onPointerLeave={(e) => { if (e.pointerType === 'mouse') scheduleDismiss(); }}
            onPointerDown={(e) => startPress(row.id, e.currentTarget, e)}
            onPointerMove={onPressMove}
            onPointerUp={cancelPress}
            onPointerCancel={cancelPress}
        >
            {row.getVisibleCells().map((cell) => {
                const columnId = cell.column.id;
                const editable = !!onStartEditCell && !!inlineEditableColumns?.has(columnId);
                const isEditing = editingColumnId === columnId;
                const hasPending = !!pending && columnId in pending;
                if (columnId === ROW_ACTIONS_COLUMN_ID) {
                    // Holds the hovered row's toolbar (RowActions portals into it).
                    // Sticky at the grid's right edge, opaque so the columns scrolled
                    // under it neither show nor take its clicks; the inner layer
                    // repeats the row's own tint (stripe, hover, selection).
                    return (
                        <TableCell key={cell.id} data-col-id={columnId} data-print="hide" className="sticky right-0 bg-background p-0">
                            <span aria-hidden="true" className="pointer-events-none absolute inset-0 [tr:nth-child(even)_&]:bg-muted/25 group-hover/row:bg-muted/50 group-data-[state=selected]/row:bg-muted" />
                        </TableCell>
                    );
                }
                return (
                    <TableCell
                        key={cell.id}
                        data-col-id={columnId}
                        data-dirty={hasPending ? 'true' : undefined}
                        data-inline-edit={editable ? 'true' : undefined}
                        // The row's keyboard actions, announced with each cell (the
                        // cell holds focus). UI-053.
                        aria-keyshortcuts={shortcuts}
                        className={hasPending ? 'bg-amber-500/10 border-l-2 border-l-amber-500' : undefined}
                        title={editable && !isEditing ? 'Double-click or press F2 to edit' : undefined}
                        onDoubleClick={editable && !isEditing ? () => onStartEditCell!(row.id, columnId) : undefined}
                    >
                        {isEditing && onCommitCell && onCancelEditCell ? (
                            <InlineCellEditor
                                initialValue={hasPending ? pending![columnId] : (row.original as Record<string, unknown>)[columnId]}
                                boolean={!!inlineBooleanColumns?.has(columnId)}
                                nullable={!!inlineNullableColumns?.has(columnId)}
                                onCommit={(value) => onCommitCell(row.id, columnId, value)}
                                validate={validateCell ? (value) => validateCell(row.id, columnId, value) : undefined}
                                onCancel={onCancelEditCell}
                            />
                        ) : hasPending ? (
                            <span title="Unsaved change">{pending![columnId] == null ? <EmptyValue kind="null" /> : pending![columnId] === '' ? <EmptyValue kind="empty" /> : String(pending![columnId])}</span>
                        ) : (
                            flexRender(cell.column.columnDef.cell, cell.getContext())
                        )}
                    </TableCell>
                );
            })}
        </TableRow>
    );
}

const DataTableRow = memo(DataTableRowInner) as typeof DataTableRowInner;

/**
 * A header cell's aria-sort: the direction on the primary sort column, `none`
 * on an unsorted sortable column, absent on a secondary sort key (its order is
 * not "none") and on a column that cannot sort. A grid
 * announces one sort direction (APG); the secondary keys of a multi-column
 * sort carry their order in the header button instead.
 */
export function headerAriaSort(sorting: SortingState, columnId: string, canSort: boolean): 'ascending' | 'descending' | 'none' | undefined {
    if (!canSort) return undefined;
    const index = sorting.findIndex((s) => s.id === columnId);
    if (index < 0) return 'none';
    if (index > 0) return undefined;
    return sorting[0].desc ? 'descending' : 'ascending';
}

/** The aria-keyshortcuts value for a data row: only the keys it handles. */
export function rowShortcuts(select: boolean, edit: boolean, del: boolean, inlineEdit: boolean): string {
    return [select && 'Enter Space', edit && 'E', del && 'Delete', inlineEdit && 'F2'].filter(Boolean).join(' ');
}

interface InlineCellEditorProps {
    initialValue: unknown;
    boolean: boolean;
    /** Offer a "Set NULL" button: clearing the text commits '', a real value. */
    nullable: boolean;
    onCommit: (value: unknown) => void;
    /** The refusal for a value, or undefined when it may be staged. */
    validate?: (value: unknown) => string | undefined;
    onCancel: () => void;
}

/**
 * The in-cell editor: a bare autofocused input sized to the cell. Enter or blur
 * commits (into the STAGED set — nothing hits the server until Save all),
 * Escape cancels. Booleans toggle-and-commit in one click.
 */
/** Characters past which an inline cell edit opens as a multi-line box. */
const LONG_CELL_TEXT = 60;

function InlineCellEditor({ initialValue, boolean, nullable, onCommit, validate, onCancel }: InlineCellEditorProps) {
    const [value, setValue] = useState(initialValue == null ? '' : String(initialValue));
    const [error, setError] = useState<string | undefined>(undefined);
    // A long or multi-line value opens in a box that shows it from the start:
    // a one-line input scrolled to its end hid all but the tail (UI-021).
    // Enter saves as before; Shift+Enter adds a line.
    const [multiline] = useState(() => value.length > LONG_CELL_TEXT || value.includes('\n'));
    const errorId = useId();
    // A value the column cannot take is not staged (UI-004: "12,50abc" in a
    // decimal was staged and failed every row's Save all). The editor stays
    // open with the reason; Escape still cancels.
    const commitText = (text: string): boolean => {
        const refusal = validate?.(text);
        if (refusal) {
            setError(refusal);
            return false;
        }
        onCommit(text);
        return true;
    };
    if (boolean) {
        return (
            <input
                type="checkbox"
                autoFocus
                defaultChecked={initialValue === true || initialValue === 'true'}
                onChange={(e) => onCommit(e.target.checked)}
                onKeyDown={(e) => { if (e.key === 'Escape') onCancel(); }}
                onBlur={onCancel}
                aria-label="Edit cell value"
            />
        );
    }
    const shared = {
        autoFocus: true,
        className: 'w-full bg-background border border-primary aria-[invalid=true]:border-destructive rounded px-1 py-0.5 text-sm outline-none',
        value,
        onChange: (e: React.ChangeEvent<HTMLInputElement | HTMLTextAreaElement>) => { setValue(e.target.value); setError(undefined); },
        onKeyDown: (e: React.KeyboardEvent<HTMLInputElement | HTMLTextAreaElement>) => {
            if (e.key === 'Enter' && !(multiline && e.shiftKey)) { e.preventDefault(); commitText(value); }
            else if (e.key === 'Escape') { e.preventDefault(); onCancel(); }
            e.stopPropagation();
        },
        onBlur: (e: React.FocusEvent<HTMLInputElement | HTMLTextAreaElement>) => {
            // Focus moving to the NULL button is not a commit of the text.
            if (nullable && (e.relatedTarget as HTMLElement | null)?.dataset.cellNull === 'true') return;
            commitText(value);
        },
        'aria-invalid': error ? true : undefined,
        'aria-describedby': error ? errorId : undefined,
        onClick: (e: React.MouseEvent) => e.stopPropagation(),
        onDoubleClick: (e: React.MouseEvent) => e.stopPropagation(),
        'aria-label': 'Edit cell value',
    };
    const input = multiline ? (
        <textarea
            {...shared}
            rows={Math.min(8, Math.max(3, value.split('\n').length))}
            className={`${shared.className} min-w-[16rem] resize-y`}
            onFocus={(e) => { e.currentTarget.setSelectionRange(0, 0); e.currentTarget.scrollTop = 0; }}
        />
    ) : (
        <input {...shared} />
    );
    const message = error ? (
        <span id={errorId} role="alert" className="block text-[11px] leading-4 text-destructive">{error}</span>
    ) : null;
    // One wrapper whether or not a message shows, so the input is never
    // remounted (and never loses focus or its text) when a refusal appears.
    if (!nullable) return <span className="block">{input}{message}</span>;
    return (
        <span className="block">
        <span className="flex items-center gap-1">
            {input}
            <button
                type="button"
                data-cell-null="true"
                className="shrink-0 rounded border border-border px-1 text-[10px] leading-4 text-muted-foreground hover:bg-accent"
                // Keep the input focused through the press so its blur does not
                // commit the text first; the click then commits NULL alone.
                onMouseDown={(e) => e.preventDefault()}
                onClick={(e) => { e.stopPropagation(); onCommit(null); }}
                onKeyDown={(e) => { if (e.key === 'Escape') { e.preventDefault(); onCancel(); } e.stopPropagation(); }}
                onBlur={onCancel}
                onDoubleClick={(e) => e.stopPropagation()}
                aria-label="Set cell to NULL"
                title="Set to NULL"
            >
                NULL
            </button>
        </span>
        {message}
        </span>
    );
}
