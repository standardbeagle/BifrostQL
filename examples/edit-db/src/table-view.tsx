import { useState, useCallback, useEffect, useId, useLayoutEffect, useMemo, useRef } from 'react';
import { useDataTable } from './hooks/useDataTable';
import { useFilterChipSources } from './hooks/useFilterChipSources';
import { useDeleteMutation } from './hooks/useDeleteMutation';
import { useDeltaMutation } from './hooks/useDeltaMutation';
import { useTableMutation } from './hooks/useTableMutation';
import { useToast } from './hooks/useToast';
import { useRowCopyText } from './hooks/useRowCopyText';
import { tableSegmentOf, useNavigate, useNavigationBlocker, useSearchParams } from './lib/router';
import { useGoToRecordShortcut } from './hooks/useGoToRecordShortcut';
import { GoToRecordDialog } from './components/go-to-record-dialog';
import { useReportUnsavedEdits } from './hooks/useUnsavedEdits';
import { DataEditDialog } from './data-edit';
import { DataTable } from './components/data-table';
import { TableAccessNotice } from './components/table-access-notice';
import { tableWriteAccess } from './lib/table-access';
import { ConfirmDialog } from './components/confirm-dialog';
import { isInlineEditableColumn, isUnchangedCellValue } from './lib/cell-commit';
import { BulkEditDialog } from './components/bulk-edit-dialog';
import { blankMeansNull, buildStagedUpdatePayloads, isFieldRequired, offersExplicitNull } from './lib/mutation-payload';
import { labelFieldMessage, validateFieldValue } from './lib/field-validation';
import { ContentPanel, type ContentPanelTarget } from './components/content-panel';
import { imageAddressOf } from './lib/image-address';
import { Alert, AlertDescription } from '@/components/ui/alert';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { refreshTableData, rereadShownRows } from './lib/invalidate';
import { isStaleRowError, sameVersion, tokenInput, tokenSelection, type ReadRow } from './lib/concurrency-token';
import { isJsonColumn, isLargeValueColumn } from './lib/content-detect';
import { fileNameColumnOf } from './lib/content-download';
import { ownRowLabel } from './lib/row-label';
import { describeRecordKey } from './lib/record-key';

import { Table, Column } from './types/schema';
import type { DrillFrame } from './lib/drill-stack';
import { encodePkRoute, parsePkRoute, pkColumnsOf, pkFilterFor, rowIdOf, buildPkEqFilter, type PkFilter } from './lib/row-id';
import { buildSingleRowQuery, buildRowsByPkQuery, buildDependentCountsQuery } from './lib/query-builder';
import { useSchema } from './hooks/useSchema';
import { describeDeleteRows, dependentEffect, dependentEffectText, DELETE_RULES_QUERY } from './lib/delete-summary';
import { summableColumns } from './lib/grid-grouping';
import { gridFilterInput, scopeFilterInput, tableFilterTypeName } from './lib/query-builder';
import { useFetcher } from './common/fetcher';
import { useEditorCacheScope, useEditorQueryKey } from './lib/query-keys';
import type { ColumnFiltersState } from '@tanstack/react-table';

function textOrUndefined(value: unknown): string | undefined {
    return value === null || value === undefined || value === '' ? undefined : String(value);
}

interface TableViewParams {
    table: Table;
    id?: string;
    filterTable?: string;
    filterColumn?: string;
    selectedRowId?: string | null;
    onRowSelect?: (rowId: string | null) => void;
    onOpenColumn?: (panel: DrillFrame) => void;
    /** Current stacking (parent/child drill-down) mode state. */
    stackingEnabled?: boolean;
    /** Toggle stacking mode. When supplied, the grid renders the mode toggle. */
    onToggleStacking?: (next: boolean) => void;
    /**
     * Offer "Go to record" (toolbar button and Ctrl+G) on this grid. Only the
     * page's main grid sets it, so one Ctrl+G opens one dialog.
     */
    goToRecord?: boolean;
    /** The grid the route opened: the header's quick search narrows it. */
    routeGrid?: boolean;
}

type DeleteTarget =
    | { type: 'single'; pk: PkFilter }
    | { type: 'batch'; pks: PkFilter[] };

/**
 * The grid's column filters as the chart's `filter` variable: the same
 * TableFilter<T>Input value the grid's own query sends (gridFilterInput), so
 * the chart counts the rows the grid shows, day-widened and scalar-coerced
 * alike. Filters the grid could not apply are left out, as the grid refuses
 * them. No identifier text is accepted from the UI.
 */
export function chartFilter(filters: ColumnFiltersState, table: Table, quickSearch = '', scope?: Record<string, unknown>): Record<string, unknown> | undefined {
    // The header quick search and a drill or by-key scope narrow the grid too;
    // a chart that dropped one charted rows the grid was not showing (UI-018).
    const own = gridFilterInput(table, quickSearch, filters).filter;
    return scope && own ? { and: [scope, own] } : scope ?? own;
}

/**
 * Content-panel target. The row is snapshotted by PRIMARY KEY at open time,
 * not by grid index: a background refetch (mutation invalidation, window-focus
 * refetch) can reorder or remove rows, and an index captured at open time would
 * silently re-point the panel — display AND save — at whatever row now sits at
 * that position.
 */
interface PanelState {
    columnName: string;
    /** PK snapshot of the opened row; null when the table has no usable PK. */
    pk: PkFilter | null;
    /** Grid index at open time — prev/next seed and PK-less-table fallback. */
    rowIndex: number;
    /**
     * Table the panel was opened on. The component instance is reused across
     * table switches, so without this a stale panel would match the NEW
     * table's rows by index (PK-less fallback) or fire the row-gone error
     * toast on routine navigation.
     */
    tableName: string;
}

/** TableView's grid fits its page size to its height before the first read (UI-028). */
const WAIT_FOR_PAGE_SIZE = { waitForPageSize: true } as const;
const ROUTE_GRID_OPTIONS = { waitForPageSize: true, routeGrid: true } as const;

/**
 * The grid row to mark: the row the content panel shows while it is open
 * (Next row moved the panel with no sign in the grid of which row it now
 * showed, H-41), else the row the caller selected. Exported for its test.
 */
export function markedRowId(
    panelRow: Record<string, unknown> | undefined,
    table: Pick<Table, 'primaryKeys'>,
    panelRowIndex: number,
    selectedRowId: string | null | undefined,
): string | null | undefined {
    return panelRow ? rowIdOf(panelRow, table, panelRowIndex) : selectedRowId;
}

export function TableView({ table, id, filterTable, filterColumn, selectedRowId, onRowSelect, onOpenColumn, stackingEnabled, onToggleStacking, goToRecord = false, routeGrid = false }: TableViewParams): JSX.Element {
    const deleteMutation = useDeleteMutation(table);

    const [deleteTarget, setDeleteTarget] = useState<DeleteTarget | null>(null);
    // Encoded PK route of the row being edited, or null when the dialog is closed.
    // Editing in place (local state) instead of routing keeps the surrounding drill
    // context — parent → child → grandchild, side columns — mounted while the dialog
    // is open, so saved changes refetch in place rather than yanking the view to the
    // edited table's root.
    const [editTarget, setEditTarget] = useState<string | null>(null);

    // Content panel state — see PanelState for why the row is keyed by PK.
    const [panel, setPanel] = useState<PanelState | null>(null);

    // Rows mirror for openPanelAt. A ref (not a dep) keeps the expand callback
    // referentially stable so the grid columns don't rebuild on every fetch.
    const rowsRef = useRef<readonly Record<string, unknown>[]>([]);

    const handleEditRow = useCallback((pk: PkFilter) => {
        setEditTarget(encodePkRoute(pk, table));
    }, [table]);

    const handleDeleteRow = useCallback((pk: PkFilter) => {
        setDeleteTarget({ type: 'single', pk });
    }, []);

    const handleDeleteSelected = useCallback((pks: PkFilter[]) => {
        if (pks.length === 0) return;
        setDeleteTarget({ type: 'batch', pks });
    }, []);

    // Bulk edit of selected rows — the shared change set saves as one delta document.
    const [bulkEdit, setBulkEdit] = useState<{ pks: PkFilter[]; shownRows: ReadonlyMap<string, ReadRow> } | null>(null);
    const handleBulkEditSelected = useCallback((pks: PkFilter[]) => {
        if (pks.length === 0) return;
        setBulkEdit({ pks, shownRows: new Map(rowsRef.current.map((row) => [rowIdOf(row, table, -1), row])) });
    }, [table]);

    // Inline cell edits, STAGED: nothing hits the server until Save all sends the
    // whole set as one delta transaction. Keyed by PK-derived row id (the grid's
    // own row key space), so edits survive background refetches and page turns —
    // rows edited on another page still save. Held here, not in the grid: the
    // grid resets its own state on data changes. `read` is the row as the first
    // edit found it: a refetch may bring another writer's change, and the save
    // must send the version the user was looking at.
    const [stagedEdits, setStagedEdits] = useState<Map<string, { pk: PkFilter; changes: Record<string, unknown>; read?: ReadRow }>>(new Map());
    const stagedEditsRef = useRef(stagedEdits);
    useLayoutEffect(() => {
        stagedEditsRef.current = stagedEdits;
    }, [stagedEdits]);
    const [savingEdits, setSavingEdits] = useState(false);
    // The last save was refused because another writer changed an edited row.
    const [stagedStale, setStagedStale] = useState(false);
    const [loadingCurrent, setLoadingCurrent] = useState(false);
    const deltaMutation = useDeltaMutation(table);

    const handleExpandContent = useCallback((rowIndex: number, columnName: string) => {
        const row = rowsRef.current[rowIndex];
        setPanel({ columnName, pk: row ? pkFilterFor(row, table) : null, rowIndex, tableName: table.name });
    }, [table]);

    const {
        columns,
        sorting,
        columnFilters,
        pageIndex,
        pageSize,
        pageCount,
        rows,
        totalRows,
        grouping,
        exportRows,
        loading,
        fetching,
        error,
        onSortingChange,
        onColumnFiltersChange,
        onPageIndexChange,
        onPageSizeChange,
        onGroupingChange,
        onGroupingSumChange,
        onClearQuickSearch,
        onClearAllFilters,
    } = useDataTable(table, id, filterTable, filterColumn, handleExpandContent, onOpenColumn, routeGrid ? ROUTE_GRID_OPTIONS : WAIT_FOR_PAGE_SIZE);

    const handleConfirmDelete = useCallback(async () => {
        if (!deleteTarget) return;
        try {
            if (deleteTarget.type === 'single') {
                await deleteMutation.deleteRow(deleteTarget.pk);
            } else {
                await deleteMutation.deleteRows(deleteTarget.pks);
            }
            setDeleteTarget(null);
        } catch {
            // error is surfaced via deleteMutation.error
        }
    }, [deleteTarget, deleteMutation]);

    const deleteCount = deleteTarget?.type === 'batch' ? deleteTarget.pks.length : 1;

    // Name the rows in the confirmation. "Delete 1 row?" asks the reader to
    // trust that the row they meant is the row that was selected, which is the
    // one thing a confirmation exists to check.
    const deleteSummary = useMemo(() => {
        if (!deleteTarget) return null;
        const pks = deleteTarget.type === 'batch' ? deleteTarget.pks : [deleteTarget.pk];
        return describeDeleteRows(pks, rows as readonly Record<string, unknown>[]);
    }, [deleteTarget, rows]);

    // Keep the expand callback's row mirror current (see rowsRef above). Synced
    // after commit, before any handler can read it, rather than during render.
    useLayoutEffect(() => {
        rowsRef.current = rows as readonly Record<string, unknown>[];
    }, [rows]);

    const { toast } = useToast();
    const fetcher = useFetcher();
    const editorKey = useEditorQueryKey();

    // What else the delete reaches (UI-007): the rows in every table that links
    // to the ones being deleted. The confirm said only "Delete 1 row" while the
    // database cascaded order items away or unlinked products.
    const schema = useSchema();
    const dependentRequest = useMemo(() => {
        if (!deleteTarget) return null;
        const pks = deleteTarget.type === 'batch' ? deleteTarget.pks : [deleteTarget.pk];
        // Every incoming link, a table the host does not list included: the database deletes
        // or refuses through it all the same.
        return buildDependentCountsQuery({ ...table, multiJoins: table.dependentJoins ?? table.multiJoins }, pks);
    }, [deleteTarget, table]);
    const dependents = useQuery({
        queryKey: editorKey('deleteDependents', dependentRequest?.query ?? '', dependentRequest?.variables ?? {}),
        queryFn: () => fetcher.query<{ value: { data: Record<string, { total?: number } | null>[] } }>(
            dependentRequest!.query, dependentRequest!.variables),
        enabled: dependentRequest !== null,
        gcTime: 0,
        staleTime: 0,
    });
    // What each link's foreign key does on delete (R1-22): the confirm said only
    // "deleted too, unlinked, or refused" for every link, though the database's
    // key decides one of them. Its own read, so a server without `onDelete`
    // fails only this and the counts keep the neutral sentence.
    const deleteRules = useQuery({
        queryKey: editorKey('deleteRules', DELETE_RULES_QUERY, { table: table.name }),
        queryFn: () => fetcher.query<{ _dbSchema?: { multiJoins?: { fieldName?: string | null; onDelete?: string | null }[] }[] | null }>(
            DELETE_RULES_QUERY, { table: table.name }),
        enabled: dependentRequest !== null,
        retry: false,
    });
    const dependentCounts = useMemo(() => {
        if (!dependentRequest || !dependents.data) return [];
        const rowsRead = dependents.data.value?.data ?? [];
        const rules = new Map<string, string | null | undefined>();
        for (const join of deleteRules.data?._dbSchema?.at(0)?.multiJoins ?? []) {
            if (join.fieldName) rules.set(join.fieldName, join.onDelete);
        }
        return dependentRequest.links
            .map((link, i) => ({
                label: schema.findTable(link.destinationTable)?.label ?? link.destinationTable,
                count: rowsRead.reduce((sum, r) => sum + (r?.[`link${i}`]?.total ?? 0), 0),
                effect: dependentEffect(rules.get(link.fieldName ?? link.destinationTable)),
            }))
            .filter((d) => d.count > 0);
    }, [dependentRequest, dependents.data, deleteRules.data, schema]);

    const deleteRefused = dependentCounts.some((d) => d.effect === 'refused');
    const deleteRefusedId = useId();

    // What the caller's login may write here (`allowedActions`); each write gates its own controls.
    const access = useMemo(() => tableWriteAccess(table), [table]);

    const panelPkRoute = useMemo(
        () => (panel?.pk ? encodePkRoute(panel.pk, table) : null),
        [panel, table],
    );
    // Locate the panel's row by its snapshotted PK — never by stored grid index,
    // which a background refetch can silently re-point at a different row. The
    // open-time index is only trusted for PK-less tables (view-only there).
    const panelRowIndex = useMemo(() => {
        if (!panel) return -1;
        // Stale panel from a previous table (closed below during this render):
        // never resolve it against the new table's rows.
        if (panel.tableName !== table.name) return -1;
        if (panelPkRoute === null) return panel.rowIndex < rows.length ? panel.rowIndex : -1;
        return rows.findIndex((r) => {
            const pk = pkFilterFor(r as Record<string, unknown>, table);
            return pk !== null && encodePkRoute(pk, table) === panelPkRoute;
        });
    }, [panel, panelPkRoute, rows, table]);
    const panelRow = panelRowIndex >= 0 ? (rows[panelRowIndex] as Record<string, unknown>) : undefined;

    // PK-equality filter for the snapshotted panel row. Defined before the panel
    // target because it also drives the deferred-value fetch below (and the save
    // path further down).
    const panelPkEq = useMemo(() => (panel?.pk ? buildPkEqFilter(panel.pk, table) : null), [panel, table]);

    // Large-value columns are excluded from the grid SELECT, so the grid row cannot
    // supply the panel's value — fetch it on demand by the snapshotted PK. Without
    // this the panel opened with '' for real content, and saving wrote the empty
    // editor text over the column (silent data loss on SQL Server/MySQL LOBs).
    const panelColumn = panel ? table.columns.find((c: Column) => c.name === panel.columnName) : undefined;
    const panelNeedsFetch = !!panel && !!panelColumn && !!panelPkEq
        && isLargeValueColumn(panelColumn)
        && panelRow !== undefined && !(panelColumn.name in panelRow);
    const panelValueQuery = panelNeedsFetch ? buildSingleRowQuery(table, panelPkEq!, [panelColumn!.name, ...tokenSelection(table)]) : null;
    const { data: panelFetchedRow, isLoading: panelValueLoading, error: panelValueError } = useQuery({
        queryKey: editorKey('contentPanelValue', panelValueQuery, panelPkEq?.variables),
        queryFn: async () => {
            const res = await fetcher.query<{ value: { data: Record<string, unknown>[] } }>(panelValueQuery!, panelPkEq!.variables);
            const row = res?.value?.data?.at(0);
            if (!row) throw new Error('Row no longer exists.');
            return row;
        },
        enabled: panelNeedsFetch,
    });

    // Close a panel that can no longer be shown, while rendering so the invalid
    // panel is never committed. The toast is a side effect, so the reason is
    // recorded here and announced by the effect below.
    const [panelNotice, setPanelNotice] = useState<{ message: string } | null>(null);
    if (panel !== null) {
        if (panel.tableName !== table.name) {
            // Table switched under a reused component instance: drop the stale
            // panel silently — it belongs to the previous table, so neither the
            // row-gone error toast nor the PK-less index fallback should see the
            // new rows.
            setPanel(null);
        } else if (panelNeedsFetch && panelValueError) {
            // Deferred fetch failed: close rather than show an empty editor that
            // would save '' over real content.
            setPanel(null);
            setPanelNotice({ message: `Could not load content: ${(panelValueError as Error).message}` });
        } else if (!loading && panelRowIndex === -1) {
            // Row gone: the snapshotted row left the current page (deleted, or
            // filtered/paged away by a refetch). Close the panel rather than
            // showing — or worse, saving — some other row's data.
            setPanel(null);
            setPanelNotice({ message: 'Row is no longer in the current view; panel closed.' });
        }
    }
    // Each notice is a fresh object, so it is announced exactly once even if
    // `toast` changes identity.
    const announcedPanelNoticeRef = useRef<{ message: string } | null>(null);
    useEffect(() => {
        if (!panelNotice || announcedPanelNoticeRef.current === panelNotice) return;
        announcedPanelNoticeRef.current = panelNotice;
        toast(panelNotice.message, 'error');
    }, [panelNotice, toast]);

    // Memoized: JSON columns re-stringify the raw value, which for multi-MB
    // payloads would otherwise run on every grid render while the panel is open.
    const panelTarget: ContentPanelTarget | null = useMemo(() => {
        if (!panel || !panelRow) return null;
        const col = table.columns.find((c: Column) => c.name === panel.columnName);
        if (!col) return null;
        // Deferred (large-value) columns: while the on-demand fetch runs the panel
        // opens in its loading state, which shows no value and offers no edit —
        // an editor here would present real content as ''.
        if (panelNeedsFetch && panelValueError) return null;
        const valueLoading = panelNeedsFetch && panelValueLoading;
        const read = panelNeedsFetch ? panelFetchedRow : panelRow;
        const rawValue = read?.[panel.columnName];
        // Native JSON columns come back parsed (object/array/number/string) — always
        // serialize so the panel edits canonical JSON text (a stored JSON string
        // "123" shows as "123", round-tripping losslessly) rather than "[object
        // Object]" or a bare unquoted primitive.
        const isJsonCol = isJsonColumn(col);
        const stringValue = rawValue === null || rawValue === undefined
            ? ''
            : isJsonCol
                ? JSON.stringify(rawValue, null, 2)
                : typeof rawValue === 'object'
                    ? JSON.stringify(rawValue, null, 2)
                    : String(rawValue);
        const fileNameColumn = fileNameColumnOf(table.columns);
        return {
            value: stringValue,
            imageAddress: valueLoading ? null : imageAddressOf(rawValue, col),
            columnName: col.name,
            columnLabel: col.label,
            dbType: col.dbType,
            rowKey: panelPkRoute ?? `row-${panel.rowIndex}`,
            isReadOnly: col.isReadOnly || col.isPrimaryKey || col.isIdentity || !!col.isConcurrencyToken,
            isNull: !valueLoading && (rawValue === null || rawValue === undefined),
            loading: valueLoading,
            jsonOnly: isJsonCol,
            rowLabel: (fileNameColumn ? textOrUndefined(panelRow[fileNameColumn]) : undefined)
                ?? ownRowLabel(panelRow, table)
                ?? (panel.pk ? describeRecordKey(table, panel.pk) : `Row ${panel.rowIndex + 1}`),
            fileName: fileNameColumn ? panelRow[fileNameColumn] : undefined,
            read,
        };
    }, [panel, panelRow, panelPkRoute, table, panelNeedsFetch, panelFetchedRow, panelValueLoading, panelValueError]);

    // Single-field save from the content expand panel. Reuses the row update
    // mutation, keyed by the PK snapshotted when the panel opened — immune to
    // grid reorder. (panelPkEq is defined above, next to the deferred-value
    // fetch it also drives.) The payload is the edited column and the key,
    // nothing else: `Update_<t>` requires only the key, and echoing the row's
    // other columns wrote back what a read could not carry exactly (a jsonb
    // 'null' read as NULL went back as SQL NULL, H-34) and reverted a
    // concurrent writer's change to them.
    const panelWriteColumns = useMemo(
        () => table.columns.filter((c: Column) => !c.isReadOnly && !c.isIdentity && c.name === panel?.columnName),
        [table, panel?.columnName],
    );
    const contentEditColumns = useMemo(() => panelWriteColumns.map((column: Column) => ({ column })), [panelWriteColumns]);
    const contentIdColumns = useMemo(() => pkColumnsOf(table), [table]);
    const contentMutation = useTableMutation(table, contentEditColumns, contentIdColumns, panelPkRoute ?? '');

    // Save is only possible when the table is editable and the row has a real PK
    // (every key column present); otherwise ContentPanel hides Edit (no silent drop).
    // Also block while a save is pending. Grid staleness no longer gates saving —
    // the write re-reads the row fresh below — but a concurrent save still must not
    // overlap.
    const canSaveContent = access.canUpdate && panelPkEq !== null && !contentMutation.isPending;
    const handlePanelSave = useCallback(async (value: string, read?: ReadRow) => {
        if (!panel || !panelPkEq) return;
        try {
            // A JSON column takes the JSON text as typed: parsing it here turned a
            // JSON string "123" into a number.
            await contentMutation.update({ [panel.columnName]: value }, read);
        } catch (e: unknown) {
            // The panel says so itself, with the way to load the current row.
            if (!isStaleRowError(e)) toast(`Save failed: ${(e as Error).message}`, 'error');
            // Rethrow so ContentPanel keeps the editor open on failure.
            throw e;
        }
    }, [panel, panelPkEq, contentMutation, toast]);

    const handlePanelClose = useCallback(() => {
        setPanel(null);
    }, []);

    const handlePanelNavigate = useCallback((direction: 'prev' | 'next') => {
        if (!panel || panelRowIndex < 0) return;
        const next = direction === 'prev'
            ? Math.max(0, panelRowIndex - 1)
            : Math.min(rows.length - 1, panelRowIndex + 1);
        handleExpandContent(next, panel.columnName);
    }, [panel, panelRowIndex, rows.length, handleExpandContent]);

    const inlineEditableColumns = useMemo(
        () => new Set(table.columns.filter(isInlineEditableColumn).map((c: Column) => c.name)),
        [table],
    );
    const inlineNullableColumns = useMemo(
        () => new Set(table.columns
            .filter((c: Column) => inlineEditableColumns.has(c.name) && (offersExplicitNull(c) || blankMeansNull(c)))
            .map((c: Column) => c.name)),
        [table, inlineEditableColumns],
    );
    const inlineBooleanColumns = useMemo(
        () => new Set(table.columns.filter((c: Column) => c.paramType.startsWith('Boolean')).map((c: Column) => c.name)),
        [table],
    );

    // The refusal the server would give an inline edit, checked before it is
    // staged (UI-004). A value equal to the stored one is never refused: it
    // un-stages the cell, and tabbing through a cell must not trip on it.
    const validateCell = useCallback((rowId: string, columnId: string, value: unknown) => {
        const column = table.columns.find((c: Column) => c.name === columnId);
        if (!column) return undefined;
        const original = rowsRef.current.find((r) => rowIdOf(r, table, -1) === rowId);
        if (original !== undefined && isUnchangedCellValue(original[columnId], value)) return undefined;
        const message = validateFieldValue(column, value, isFieldRequired(column, false));
        return message && labelFieldMessage(column.name, column.label, message);
    }, [table]);

    const handleCellCommit = useCallback((rowId: string, columnId: string, committed: unknown) => {
        const pk = parsePkRoute(rowId, table);
        if (!pk) return;
        // A cleared number or date is NULL, never '' (which a date or number
        // column refuses on Save all).
        const column = table.columns.find((c: Column) => c.name === columnId);
        const value = committed === '' && column && blankMeansNull(column) ? null : committed;
        // Committing a value equal to the row's CURRENT stored value un-stages the
        // cell (an edit-then-undo leaves the row clean, not dirty-with-no-diff).
        const original = rowsRef.current.find((r) => rowIdOf(r, table, -1) === rowId);
        setStagedEdits((prev) => {
            const next = new Map(prev);
            const entry = next.get(rowId);
            const changes: Record<string, unknown> = { ...(entry?.changes ?? {}) };
            const unchanged = original !== undefined && isUnchangedCellValue(original[columnId], value);
            if (unchanged) delete changes[columnId];
            else changes[columnId] = value;
            if (Object.keys(changes).length === 0) next.delete(rowId);
            else next.set(rowId, { pk, changes, read: entry?.read ?? original });
            return next;
        });
    }, [table]);

    const handleDiscardAllEdits = useCallback(() => setStagedEdits(new Map()), []);

    const handleSaveAllEdits = useCallback(async () => {
        const entries = [...stagedEditsRef.current.entries()];
        if (entries.length === 0) return;
        setSavingEdits(true);
        try {
            const editableColumns = table.columns.filter((c: Column) => inlineEditableColumns.has(c.name));
            const idColumns = pkColumnsOf(table);
            // Every edited row's key re-read in ONE query, so a row deleted
            // meanwhile refuses the save. Each payload is that row's own
            // changes and its key: an update is sparse, and echoing other
            // columns wrote back what the grid could not read exactly (H-34).
            const fetchFields = [...(table.primaryKeys ?? [])];
            const rowsQuery = buildRowsByPkQuery(table, entries.map(([, e]) => e.pk), fetchFields);
            if (!rowsQuery) throw new Error('The edited rows have no resolvable primary keys.');
            const res = await fetcher.query<{ value: { data: Record<string, unknown>[] } }>(
                rowsQuery.query, rowsQuery.variables);
            const freshRows = res?.value?.data ?? [];
            if (freshRows.length !== entries.length)
                throw new Error(`Only ${freshRows.length} of ${entries.length} edited rows still exist. Refresh and retry.`);

            const stagedFor = (row: ReadRow) => stagedEditsRef.current.get(rowIdOf(row, table, -1));
            const updated = buildStagedUpdatePayloads(
                table, editableColumns, idColumns, freshRows,
                (row) => stagedFor(row)?.changes,
                (row) => tokenInput(table, stagedFor(row)?.read));
            await deltaMutation.saveDelta({ updated });
            setStagedEdits(new Map());
        } catch (e: unknown) {
            // Staged edits survive a failed save (the delta is one transaction —
            // nothing was written) so the user can fix and retry.
            if (isStaleRowError(e)) setStagedStale(true);
            else toast(`Save failed: ${(e as Error).message}`, 'error');
        } finally {
            setSavingEdits(false);
        }
    }, [table, inlineEditableColumns, deltaMutation, fetcher, toast]);

    // Drops the edits of the rows that changed and keeps the others.
    const queryClient = useQueryClient();
    const cacheScope = useEditorCacheScope();
    const handleLoadCurrentRows = async () => {
        const entries = [...stagedEdits.entries()];
        setLoadingCurrent(true);
        try {
            const rowsQuery = buildRowsByPkQuery(table, entries.map(([, e]) => e.pk), [...(table.primaryKeys ?? []), ...tokenSelection(table)]);
            if (!rowsQuery) throw new Error('The edited rows have no resolvable primary keys.');
            const res = await fetcher.query<{ value: { data: ReadRow[] } }>(rowsQuery.query, rowsQuery.variables);
            const current = new Map((res?.value?.data ?? []).map((row) => [rowIdOf(row, table, -1), row]));
            await rereadShownRows(queryClient, cacheScope);
            setStagedEdits(new Map(entries.filter(([rowId, e]) => current.has(rowId) && sameVersion(table, e.read, current.get(rowId)))));
            setStagedStale(false);
        } catch (e: unknown) {
            toast(`Could not load the current rows: ${(e as Error).message}`, 'error');
        } finally {
            setLoadingCurrent(false);
        }
    };

    // Leaving the table asks first while edits are staged (UI-003): the
    // sidebar switch used to drop them. A move within the table (a filter, the
    // edit dialog's route) keeps this view and its staged set.
    const stagedCount = stagedEdits.size;
    const blockLeavingWithEdits = useCallback((next: string, current: string) => {
        const count = stagedEditsRef.current.size;
        if (count === 0 || tableSegmentOf(next) === tableSegmentOf(current)) return null;
        return `${count} ${count === 1 ? 'row has' : 'rows have'} unsaved cell edits in ${table.label ?? table.name}. Leaving discards them.`;
    }, [table]);
    useNavigationBlocker(blockLeavingWithEdits);
    // The host's moves (disconnect, a transport switch) drop the whole editor.
    useReportUnsavedEdits(stagedCount > 0);
    useEffect(() => {
        if (stagedCount === 0) return;
        // Closing or reloading the window loses them too.
        const onBeforeUnload = (e: BeforeUnloadEvent) => { e.preventDefault(); e.returnValue = ''; };
        window.addEventListener('beforeunload', onBeforeUnload);
        return () => window.removeEventListener('beforeunload', onBeforeUnload);
    }, [stagedCount]);

    // Switching tables discards the staged set — VISIBLY, never silently.
    const prevTableNameRef = useRef(table.name);
    useEffect(() => {
        if (prevTableNameRef.current === table.name) return;
        prevTableNameRef.current = table.name;
        if (stagedEditsRef.current.size > 0) {
            setStagedEdits(new Map());
            toast('Unsaved cell edits were discarded on table switch', 'error');
        }
    }, [table.name, toast]);

    const pendingEdits = useMemo(
        () => new Map([...stagedEdits].map(([rowId, entry]) => [rowId, entry.changes] as const)),
        [stagedEdits],
    );

    const copyRowText = useRowCopyText(table);

    // Go to record (N-04): a keyed table only; the found row opens in the
    // by-key view (`/<table>/<key>`), the route a row link uses.
    const canGoToRecord = goToRecord && (table.primaryKeys?.length ?? 0) > 0;
    const [goToOpen, setGoToOpen] = useState(false);
    const openGoTo = useCallback(() => setGoToOpen(true), []);
    useGoToRecordShortcut(canGoToRecord, openGoTo);
    const navigate = useNavigate();
    const handleRecordFound = useCallback(
        (pk: PkFilter) => navigate(`/${table.name}/${encodePkRoute(pk, table)}`),
        [navigate, table],
    );

    const handleRefresh = useCallback(
        () => refreshTableData(queryClient, cacheScope, table.name),
        [queryClient, cacheScope, table.name],
    );

    const { search: routeSearch } = useSearchParams();
    // The URL's quick search is the unscoped grid's, or the route grid's (useDataTable).
    const quickSearch = id && !routeGrid ? '' : routeSearch.get('filter') ?? '';
    // Chips for the quick search and the drill/link scope; DataTable adds the column filters'.
    const filterChips = useFilterChipSources({ table, id, filterTable, filterColumn, quickSearch, onClearQuickSearch });
    const scope = useMemo(() => scopeFilterInput(table, schema, id, filterTable, filterColumn), [table, schema, id, filterTable, filterColumn]);
    const handleVisualize = useCallback(() => {
        const filter = chartFilter(columnFilters, table, quickSearch, scope ?? undefined);
        window.dispatchEvent(new CustomEvent('bifrostql:visualize', {
            detail: {
                table: table.graphQlName,
                filter,
                // Named by the one producer in query-builder; the earlier
                // "<table>Filter" guess made every FILTERED Visualize fail
                // server-side with an unknown-type error while the unfiltered
                // path kept working.
                filterType: tableFilterTypeName(table),
            },
        }));
    }, [columnFilters, table, quickSearch, scope]);

    if (error) return (
        <Alert variant="destructive" className="m-2">
            <AlertDescription>Error: {error.message}</AlertDescription>
        </Alert>
    );

    return (
        <>
            <DataTable
                columns={columns}
                data={rows}
                tableName={table.name}
                label={table.label}
                pageCount={pageCount}
                pageIndex={pageIndex}
                pageSize={pageSize}
                sorting={sorting}
                columnFilters={columnFilters}
                loading={loading}
                fetching={fetching}
                primaryKeys={table.primaryKeys ?? []}
                selectable={(access.canUpdate || access.canDelete) && !grouping}
                // The row the content panel shows is the marked row while the
                // panel is open: Next row moved the panel with no sign in the
                // grid of which row it now showed (H-41).
                selectedRowId={markedRowId(panelRow, table, panelRowIndex, selectedRowId)}
                onRowSelect={onRowSelect}
                onSortingChange={onSortingChange}
                onColumnFiltersChange={onColumnFiltersChange}
                onPageIndexChange={onPageIndexChange}
                onPageSizeChange={onPageSizeChange}
                onEditRow={access.canUpdate && !grouping ? handleEditRow : undefined}
                onDeleteRow={access.canDelete && !grouping ? handleDeleteRow : undefined}
                onDeleteSelected={access.canDelete && !grouping ? handleDeleteSelected : undefined}
                onBulkEditSelected={access.canUpdate && !grouping ? handleBulkEditSelected : undefined}
                inlineEditableColumns={inlineEditableColumns}
                inlineBooleanColumns={inlineBooleanColumns}
                inlineNullableColumns={inlineNullableColumns}
                pendingEdits={pendingEdits}
                onCellCommit={access.canUpdate && !grouping ? handleCellCommit : undefined}
                validateCell={validateCell}
                onSaveAllEdits={handleSaveAllEdits}
                onDiscardAllEdits={handleDiscardAllEdits}
                savingEdits={savingEdits}
                stackingEnabled={stackingEnabled}
                onToggleStacking={onToggleStacking}
                exportRows={exportRows}
                totalRows={totalRows}
                // A drill or by-key grid is scoped by `id`; grouping counts the
                // whole table, so it is offered on unscoped grids only.
                groupableColumns={id ? undefined : table.columns}
                sumColumns={id ? undefined : summableColumns(table)}
                grouping={grouping}
                onGroupingChange={onGroupingChange}
                onGroupingSumChange={onGroupingSumChange}
                // A scope a chart's filter cannot express would chart the whole table.
                onVisualize={scope === null ? undefined : handleVisualize}
                onRefresh={handleRefresh}
                onCopyRow={copyRowText}
                rowCeiling={schema.maxQueryRows}
                onGoToRecord={canGoToRecord ? openGoTo : undefined}
                filterChips={filterChips}
                onClearAllFilters={onClearAllFilters}
                accessNotice={<TableAccessNotice access={access} />}
            />
            <ConfirmDialog
                open={deleteTarget !== null}
                onOpenChange={(open) => { if (!open) setDeleteTarget(null); }}
                title={`Delete ${deleteCount} ${deleteCount === 1 ? 'row' : 'rows'}?`}
                description={
                    <>
                        {deleteSummary && deleteSummary.labels.length > 0 && (
                            <ul className="mb-2 list-none space-y-0.5 text-sm font-medium">
                                {deleteSummary.labels.map((label) => (
                                    <li key={label} className="truncate">{label}</li>
                                ))}
                                {deleteSummary.remaining > 0 && (
                                    <li className="text-muted-foreground">and {deleteSummary.remaining} more</li>
                                )}
                            </ul>
                        )}
                        {/* The related-row counts arrive after the confirm opens; a polite live
                            region reads them (and a failed check) to a screen reader. */}
                        <div role="status" aria-live="polite">
                            {dependentRequest && dependents.isLoading && (
                                <p className="mb-2 text-sm text-muted-foreground">Checking related rows…</p>
                            )}
                            {dependentCounts.length > 0 && (
                                <div className="mb-2 text-sm" data-testid="delete-dependents">
                                    <p className="font-medium">Other rows link to {deleteCount === 1 ? 'this row' : 'these rows'}:</p>
                                    <ul className="list-disc pl-5">
                                        {dependentCounts.map((d) => (
                                            <li key={d.label} data-effect={d.effect}>
                                                {d.count} {d.label}{d.effect === 'unknown' ? '' : ` ${dependentEffectText(d.effect)}`}
                                            </li>
                                        ))}
                                    </ul>
                                    {deleteRefused && (
                                        <p id={deleteRefusedId} className="font-medium text-destructive">Delete or reassign them first.</p>
                                    )}
                                    {dependentCounts.some((d) => d.effect === 'unknown') && (
                                        <p className="text-muted-foreground">
                                            The database&apos;s foreign keys decide what happens to them: they are deleted too
                                            (ON DELETE CASCADE), unlinked (SET NULL), or the delete is refused.
                                        </p>
                                    )}
                                </div>
                            )}
                            {dependents.isError && (
                                <p className="mb-2 text-sm text-destructive">Could not check for rows that link to {deleteCount === 1 ? 'this row' : 'these rows'}.</p>
                            )}
                        </div>
                        <p>This action cannot be undone.</p>
                        {deleteMutation.error && (
                            <p role="alert" className="mt-2 text-sm text-destructive">{deleteMutation.error.message}</p>
                        )}
                    </>
                }
                confirmLabel={`Delete ${deleteCount === 1 ? 'row' : `${deleteCount} rows`}`}
                variant="destructive"
                isPending={deleteMutation.isPending}
                // A foreign key that restricts, with rows still linked: the
                // database will refuse, so the confirm does not offer it (R2-05).
                blockedReasonId={deleteRefused ? deleteRefusedId : undefined}
                cancelLabel={deleteRefused ? 'Close' : undefined}
                onConfirm={handleConfirmDelete}
            />
            <ContentPanel
                target={panelTarget}
                onClose={handlePanelClose}
                onNavigate={handlePanelNavigate}
                onSave={canSaveContent ? handlePanelSave : undefined}
                onReload={() => rereadShownRows(queryClient, cacheScope)}
                canNavigatePrev={panelRowIndex > 0}
                canNavigateNext={panelRowIndex >= 0 && panelRowIndex < rows.length - 1}
            />
            <ConfirmDialog
                open={stagedStale}
                onOpenChange={setStagedStale}
                title="These rows have changed"
                description={
                    <p>
                        Someone else changed at least one of the rows you edited, so nothing was saved. Your edits are
                        still in the table. Loading the current rows drops your edits on the rows that changed and keeps
                        the others.
                    </p>
                }
                confirmLabel="Load current rows"
                cancelLabel="Keep my edits"
                isPending={loadingCurrent}
                onConfirm={() => void handleLoadCurrentRows()}
            />
            {bulkEdit !== null && (
                <BulkEditDialog
                    table={table}
                    pks={bulkEdit.pks}
                    shownRows={bulkEdit.shownRows}
                    onClose={() => setBulkEdit(null)}
                />
            )}
            {canGoToRecord && (
                <GoToRecordDialog table={table} open={goToOpen} onOpenChange={setGoToOpen} onFound={handleRecordFound} />
            )}
            {editTarget !== null && (
                <DataEditDialog
                    table={table.graphQlName}
                    editId={editTarget}
                    onClose={() => setEditTarget(null)}
                />
            )}
        </>
    );
}
