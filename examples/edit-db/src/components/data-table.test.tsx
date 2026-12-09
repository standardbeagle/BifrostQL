import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { act, render, screen, fireEvent, waitFor } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import type { ColumnDef } from '@tanstack/react-table';
import { DataTable, headerAriaSort, rowShortcuts } from './data-table';
import { GRID_BODY_MIN_HEIGHT, TABLE_ROW_HEIGHT } from './ui/table';
import type { DataTableFeatures } from '@/lib/table-features';
import type { PkFilter } from '@/lib/row-id';

vi.mock('./grouped-grid-summary', () => ({
    GroupedGridSummary: ({ label }: { label: string }) => <div data-testid="grouped-grid">Grouped by {label}</div>,
}));

// Jsdom shims: DataTable uses `ResizeObserver` for fit-to-height sizing and the Popover API
// for the hover action toolbar. Neither is implemented in jsdom by default.
if (typeof HTMLElement !== 'undefined') {
    const proto = HTMLElement.prototype as unknown as {
        showPopover?: () => void;
        hidePopover?: () => void;
    };
    if (!proto.showPopover) proto.showPopover = () => { /* no-op */ };
    if (!proto.hidePopover) proto.hidePopover = () => { /* no-op */ };
}
class NoopResizeObserver {
    observe() { /* noop */ }
    unobserve() { /* noop */ }
    disconnect() { /* noop */ }
}
(globalThis as unknown as { ResizeObserver: typeof NoopResizeObserver }).ResizeObserver = NoopResizeObserver;

interface EnrollmentRow {
    student_id: number;
    course_id: string;
    grade: string;
    [key: string]: unknown;
}

function makeColumns(): ColumnDef<DataTableFeatures, EnrollmentRow, unknown>[] {
    return [
        {
            id: 'student_id',
            accessorKey: 'student_id',
            header: 'Student',
            cell: ({ row }) => <span>{row.original.student_id}</span>,
        },
        {
            id: 'course_id',
            accessorKey: 'course_id',
            header: 'Course',
            cell: ({ row }) => <span>{row.original.course_id}</span>,
        },
        {
            id: 'grade',
            accessorKey: 'grade',
            header: 'Grade',
            cell: ({ row }) => <span data-testid={`grade-${row.original.student_id}-${row.original.course_id}`}>{row.original.grade}</span>,
        },
    ];
}

// Junction table: student_id=1 appears on two rows; single-column keying would collide.
const enrollmentRows: EnrollmentRow[] = [
    { student_id: 1, course_id: 'cs-101', grade: 'A' },
    { student_id: 1, course_id: 'cs-202', grade: 'B+' },
    { student_id: 2, course_id: 'cs-101', grade: 'A-' },
];

interface RenderOverrides {
    primaryKeys?: string[];
    fetching?: boolean;
    totalRows?: number;
    pageCount?: number;
    label?: string;
    rowCeiling?: number;
}

function renderDataTable(overrides: RenderOverrides = {}) {
    return render(
        <DataTable<EnrollmentRow>
            columns={makeColumns()}
            data={enrollmentRows}
            pageCount={overrides.pageCount ?? 1}
            pageIndex={0}
            pageSize={50}
            sorting={[]}
            columnFilters={[]}
            primaryKeys={overrides.primaryKeys ?? ['student_id', 'course_id']}
            fetching={overrides.fetching}
            totalRows={overrides.totalRows}
            label={overrides.label}
            rowCeiling={overrides.rowCeiling}
            onSortingChange={() => { /* noop */ }}
            onColumnFiltersChange={() => { /* noop */ }}
            onPageIndexChange={() => { /* noop */ }}
            onPageSizeChange={() => { /* noop */ }}
        />,
    );
}

// Nested detail levels collapsed to a ~20px grid between toolbar and pager
// (desktop-UI film): the least height was given to the whole box, not the
// rows. jsdom has no layout, so this pins the mechanism; detail-drill.spec.ts
// measures it.
describe('DataTable body band', () => {
    it('keeps the header and three rows, without growing to every row', () => {
        const { container } = renderDataTable();
        const body = container.querySelector<HTMLElement>('[data-grid-body]')!;
        expect(body.style.minHeight).toBe(`${GRID_BODY_MIN_HEIGHT}px`);
        expect(GRID_BODY_MIN_HEIGHT).toBe(4 * TABLE_ROW_HEIGHT);
        expect(body.className.split(/\s+/)).toContain('[contain:size]');
        // No min-h-0 between the band and the region that scrolls.
        expect(body.className.split(/\s+/)).not.toContain('min-h-0');
        expect(body.parentElement!.className.split(/\s+/)).not.toContain('min-h-0');
    });
});

describe('DataTable composite primary key rendering', () => {
    let errorSpy: ReturnType<typeof vi.spyOn>;

    beforeEach(() => {
        errorSpy = vi.spyOn(console, 'error').mockImplementation(() => { /* capture */ });
    });

    afterEach(() => {
        errorSpy.mockRestore();
    });

    it('renders a junction table with no React duplicate-key warnings', () => {
        renderDataTable();

        const duplicateKeyWarnings = errorSpy.mock.calls.filter((call: unknown[]) =>
            call.some((arg: unknown) => typeof arg === 'string' && arg.includes('same key')),
        );
        expect(duplicateKeyWarnings).toEqual([]);
    });

    it('renders every composite-PK row in the fixture', () => {
        renderDataTable();

        expect(screen.getByTestId('grade-1-cs-101')).toHaveTextContent('A');
        expect(screen.getByTestId('grade-1-cs-202')).toHaveTextContent('B+');
        expect(screen.getByTestId('grade-2-cs-101')).toHaveTextContent('A-');
    });

    it('renders rows without crashing when the table has no primary keys (fallback row-${index})', () => {
        renderDataTable({ primaryKeys: [] });

        const duplicateKeyWarnings = errorSpy.mock.calls.filter((call: unknown[]) =>
            call.some((arg: unknown) => typeof arg === 'string' && arg.includes('same key')),
        );
        expect(duplicateKeyWarnings).toEqual([]);
        expect(screen.getByTestId('grade-1-cs-101')).toBeInTheDocument();
        expect(screen.getByTestId('grade-1-cs-202')).toBeInTheDocument();
    });
});

// R1-17: the grid had no accessible name, so a screen reader entered an
// unnamed "grid" with nothing saying which table it holds.
describe('DataTable accessible name', () => {
    it('names the grid with the table label it is given', () => {
        renderDataTable({ label: 'Enrollments' });
        expect(screen.getByRole('grid', { name: 'Enrollments' })).toBeInTheDocument();
    });
});

// UI-023: the footer said "Page 1 of 32" and never how many rows matched.
describe('DataTable footer row count', () => {
    it('says how many rows match beside the page', () => {
        renderDataTable({ totalRows: 1583, pageCount: 32 });
        expect(screen.getByText(/Page 1 of 32/)).toHaveTextContent(`Page 1 of 32 · ${(1583).toLocaleString()} rows`);
    });

    it('says one row in the singular', () => {
        renderDataTable({ totalRows: 1 });
        expect(screen.getByText(/Page 1 of 1/)).toHaveTextContent('Page 1 of 1 · 1 row');
    });
});

describe('DataTable stacking-mode toggle', () => {
    function renderWithToggle(stackingEnabled: boolean, onToggle = vi.fn()) {
        render(
            <DataTable<EnrollmentRow>
                columns={makeColumns()}
                data={enrollmentRows}
                pageCount={1}
                pageIndex={0}
                pageSize={50}
                sorting={[]}
                columnFilters={[]}
                primaryKeys={['student_id', 'course_id']}
                stackingEnabled={stackingEnabled}
                onToggleStacking={onToggle}
                onSortingChange={() => { /* noop */ }}
                onColumnFiltersChange={() => { /* noop */ }}
                onPageIndexChange={() => { /* noop */ }}
                onPageSizeChange={() => { /* noop */ }}
            />,
        );
        return onToggle;
    }

    it('does not render the toggle when onToggleStacking is omitted', () => {
        renderDataTable();
        expect(screen.queryByRole('switch')).not.toBeInTheDocument();
    });

    it('renders the toggle as checked and labelled "Stacked" when stacking is enabled', () => {
        renderWithToggle(true);
        const toggle = screen.getByRole('switch');
        expect(toggle).toHaveAttribute('aria-checked', 'true');
        expect(toggle).toHaveTextContent('Stacked');
    });

    it('renders the toggle as unchecked and labelled "Grid" when stacking is disabled', () => {
        renderWithToggle(false);
        const toggle = screen.getByRole('switch');
        expect(toggle).toHaveAttribute('aria-checked', 'false');
        expect(toggle).toHaveTextContent('Grid');
    });

    it('requests the opposite mode when clicked', () => {
        const onToggle = renderWithToggle(true);
        fireEvent.click(screen.getByRole('switch'));
        expect(onToggle).toHaveBeenCalledWith(false);
    });
});

describe('DataTable action callback payloads', () => {
    it('dispatches PkFilter[] to onDeleteSelected after selecting all rows via the select-all checkbox', async () => {
        const deleteSpy = vi.fn((_pks: PkFilter[]) => { /* noop */ });
        render(
            <DataTable<EnrollmentRow>
                columns={makeColumns()}
                data={enrollmentRows}
                pageCount={1}
                pageIndex={0}
                pageSize={50}
                sorting={[]}
                columnFilters={[]}
                primaryKeys={['student_id', 'course_id']}
                selectable
                onDeleteSelected={deleteSpy}
                onSortingChange={() => { /* noop */ }}
                onColumnFiltersChange={() => { /* noop */ }}
                onPageIndexChange={() => { /* noop */ }}
                onPageSizeChange={() => { /* noop */ }}
            />,
        );

        // Radix Checkbox renders as role=checkbox (not a native input). Click the header one to select all rows.
        const selectAll = screen.getByRole('checkbox', { name: /select all/i });
        fireEvent.click(selectAll);

        // With every row selected the header reads as checked, not
        // indeterminate (TanStack Table 9 reports "some selected" as true
        // at full selection too, so the all-selected check must win).
        expect(selectAll).toHaveAttribute('aria-checked', 'true');

        // Delete button appears only when something is selected.
        const deleteButton = await screen.findByRole('button', { name: /delete$/i });
        fireEvent.click(deleteButton);

        expect(deleteSpy).toHaveBeenCalledTimes(1);
        const [filters] = deleteSpy.mock.calls[0];
        expect(filters).toEqual([
            { student_id: 1, course_id: 'cs-101' },
            { student_id: 1, course_id: 'cs-202' },
            { student_id: 2, course_id: 'cs-101' },
        ]);
    });
});

// T-01: the hovered row's toolbar floated over the row's last cell, and its
// Delete sat on that cell's "Open in side column" button. It now renders in
// the row's own actions cell, which no data cell shares.
describe('DataTable row actions column', () => {
    function renderWithActions(actions: { edit?: boolean; del?: boolean; copy?: boolean }) {
        return render(
            <DataTable<EnrollmentRow>
                columns={makeColumns()}
                data={enrollmentRows}
                pageCount={1}
                pageIndex={0}
                pageSize={50}
                sorting={[]}
                columnFilters={[]}
                primaryKeys={['student_id', 'course_id']}
                onEditRow={actions.edit ? () => { /* noop */ } : undefined}
                onDeleteRow={actions.del ? () => { /* noop */ } : undefined}
                onCopyRow={actions.copy ? async () => '' : undefined}
                onSortingChange={() => { /* noop */ }}
                onColumnFiltersChange={() => { /* noop */ }}
                onPageIndexChange={() => { /* noop */ }}
                onPageSizeChange={() => { /* noop */ }}
            />,
        );
    }

    it("renders the hovered row's toolbar inside that row's last cell, the actions cell", () => {
        const { container } = renderWithActions({ edit: true, del: true, copy: true });
        const rows = container.querySelectorAll<HTMLTableRowElement>('tbody tr[data-row-id]');
        fireEvent.pointerEnter(rows[1], { pointerType: 'mouse' });
        const del = screen.getByRole('button', { name: 'Delete row' });
        const cell = del.closest('td');
        expect(cell).not.toBeNull();
        expect(cell!.dataset.colId).toBe('_actions');
        expect(cell!.parentElement).toBe(rows[1]);
        expect(rows[1].cells[rows[1].cells.length - 1]).toBe(cell);
        // The data cells hold no toolbar.
        for (const td of rows[1].querySelectorAll('td[data-col-id]:not([data-col-id="_actions"])')) {
            expect(td.querySelector('[aria-label="Delete row"]')).toBeNull();
        }
        // Inside the grid's keyboard model (one Tab stop, UI-053): reached by
        // End and Enter on the row, not by Tab.
        for (const name of ['Copy row', 'Edit row', 'Delete row']) {
            expect(screen.getByRole('button', { name })).toHaveAttribute('tabindex', '-1');
        }
        // One header for the column, named for screen readers.
        expect(container.querySelector('th[data-col-id="_actions"]')).toHaveTextContent('Row actions');
    });

    // A mouse click in the hovered row (double-click to edit, a click to select)
    // dismissed the toolbar, and with the pointer still on the row nothing
    // brought it back (read-only-login.spec: Copy row gone after a dblclick).
    it('keeps the toolbar up across a mouse click in the hovered row, and drops it on a click elsewhere', () => {
        vi.useFakeTimers();
        try {
            const { container } = renderWithActions({ copy: true });
            const rows = container.querySelectorAll<HTMLTableRowElement>('tbody tr[data-row-id]');
            fireEvent.pointerEnter(rows[0], { pointerType: 'mouse' });
            fireEvent.pointerDown(rows[0].cells[1], { pointerType: 'mouse' });
            act(() => { vi.advanceTimersByTime(500); });
            expect(screen.queryByRole('button', { name: 'Copy row' })).not.toBeNull();
            // Control: a click outside the row still dismisses it.
            fireEvent.pointerDown(document.body, { pointerType: 'mouse' });
            act(() => { vi.advanceTimersByTime(500); });
            expect(screen.queryByRole('button', { name: 'Copy row' })).toBeNull();
        } finally {
            vi.useRealTimers();
        }
    });

    it('has no actions column when the grid has no row actions', () => {
        // Control: a read-only grid keeps only its data columns.
        const { container } = renderWithActions({});
        expect(container.querySelector('[data-col-id="_actions"]')).toBeNull();
    });
});

describe('DataTable server grouping mode', () => {
    it('shows the "Group by" placeholder while the grid is ungrouped', () => {
        render(
            <DataTable<EnrollmentRow>
                columns={makeColumns()}
                data={enrollmentRows}
                pageCount={1}
                pageIndex={0}
                pageSize={50}
                sorting={[]}
                columnFilters={[]}
                primaryKeys={['student_id', 'course_id']}
                groupableColumns={[{ name: 'grade', graphQlName: 'grade', label: 'Grade', paramType: 'String' } as never]}
                onGroupingChange={() => { /* noop */ }}
                onSortingChange={() => { /* noop */ }}
                onColumnFiltersChange={() => { /* noop */ }}
                onPageIndexChange={() => { /* noop */ }}
                onPageSizeChange={() => { /* noop */ }}
            />,
        );

        expect(screen.getByRole('combobox', { name: 'Group grid by column' })).toHaveTextContent('Group by');
    });

    it('replaces the flat result table and its row pager with the grouped surface', () => {
        render(
            <DataTable<EnrollmentRow>
                columns={makeColumns()}
                data={enrollmentRows}
                pageCount={3}
                pageIndex={1}
                pageSize={50}
                sorting={[]}
                columnFilters={[]}
                primaryKeys={['student_id', 'course_id']}
                grouping={{
                    column: { name: 'grade', graphQlName: 'grade', label: 'Grade', paramType: 'String' } as never,
                    sumColumn: null,
                    rows: [{ value: 'A', count: 2, sum: undefined }],
                    truncated: false,
                    loading: false,
                    error: null,
                    sort: { field: 'key', desc: false },
                    onSortChange: () => { /* noop */ },
                    memberRequest: () => ({ query: '', variables: {}, responseKey: 'enrollments' }),
                }}
                onSortingChange={() => { /* noop */ }}
                onColumnFiltersChange={() => { /* noop */ }}
                onPageIndexChange={() => { /* noop */ }}
                onPageSizeChange={() => { /* noop */ }}
            />,
        );

        expect(screen.getByTestId('grouped-grid')).toHaveTextContent('Grouped by Grade');
        expect(screen.queryByText('Rows per page')).not.toBeInTheDocument();
        expect(screen.queryByText('cs-101')).not.toBeInTheDocument();
        expect(screen.queryByRole('grid')).not.toBeInTheDocument();
        expect(screen.getByRole('note')).toHaveTextContent('Inline editing is disabled');
    });
});

describe('DataTable column-sizing persistence', () => {
    const STORAGE_KEY = 'bifrost-col-sizes:enrollments';

    function renderWithTableName(tableName = 'enrollments') {
        return render(
            <DataTable<EnrollmentRow>
                columns={makeColumns()}
                data={enrollmentRows}
                tableName={tableName}
                pageCount={1}
                pageIndex={0}
                pageSize={50}
                sorting={[]}
                columnFilters={[]}
                primaryKeys={['student_id', 'course_id']}
                onSortingChange={() => { /* noop */ }}
                onColumnFiltersChange={() => { /* noop */ }}
                onPageIndexChange={() => { /* noop */ }}
                onPageSizeChange={() => { /* noop */ }}
            />,
        );
    }

    /** The header resize handles; double-click triggers auto-size (a sizing change). */
    function resizeHandle(container: HTMLElement): Element {
        const handle = container.querySelector('.cursor-col-resize');
        expect(handle).not.toBeNull();
        return handle!;
    }

    beforeEach(() => {
        localStorage.clear();
        vi.useFakeTimers();
    });

    afterEach(() => {
        vi.useRealTimers();
        localStorage.clear();
    });

    it('does not write back the just-loaded sizing on mount', () => {
        localStorage.setItem(STORAGE_KEY, JSON.stringify({ grade: 120 }));
        const setItemSpy = vi.spyOn(Storage.prototype, 'setItem');

        renderWithTableName();
        vi.advanceTimersByTime(400);

        expect(setItemSpy).not.toHaveBeenCalled();
        setItemSpy.mockRestore();
    });

    it('sanitizes malformed persisted sizing on mount', () => {
        localStorage.setItem(
            STORAGE_KEY,
            JSON.stringify({
                student_id: 12,
                course_id: 900,
                grade: 120,
                ignored: 'wide',
                infinite: Infinity,
                missing: null,
            }),
        );
        const setItemSpy = vi.spyOn(Storage.prototype, 'setItem');

        const { container } = renderWithTableName();
        vi.advanceTimersByTime(400);

        const columns = container.querySelectorAll('col');
        expect(columns[0]).toHaveStyle({ width: '60px' });
        expect(columns[1]).toHaveStyle({ width: '450px' });
        expect(columns[2]).toHaveStyle({ width: '120px' });
        expect(setItemSpy).not.toHaveBeenCalled();
        setItemSpy.mockRestore();
    });

    // UI-057: the resize handle was mouse-only (no role, no focus, no keys).
    it('resizes a column from the keyboard', () => {
        renderWithTableName();
        const [handle] = screen.getAllByRole('separator', { name: /^Resize column / });
        // Reached through its header cell (Enter), not as a Tab stop of its own (UI-053).
        expect(handle).toHaveAttribute('tabindex', '-1');
        const before = Number(handle.getAttribute('aria-valuenow'));
        fireEvent.keyDown(handle, { key: 'ArrowRight' });
        expect(Number(screen.getAllByRole('separator', { name: /^Resize column / })[0].getAttribute('aria-valuenow'))).toBe(before + 10);
        fireEvent.keyDown(screen.getAllByRole('separator', { name: /^Resize column / })[0], { key: 'ArrowLeft', shiftKey: true });
        expect(Number(screen.getAllByRole('separator', { name: /^Resize column / })[0].getAttribute('aria-valuenow'))).toBe(Math.max(60, before - 40));
        fireEvent.keyDown(screen.getAllByRole('separator', { name: /^Resize column / })[0], { key: 'Home' });
        expect(screen.getAllByRole('separator', { name: /^Resize column / })[0]).toHaveAttribute('aria-valuenow', '60');
    });

    it('persists a resize after the debounce window', () => {
        const { container } = renderWithTableName();

        fireEvent.doubleClick(resizeHandle(container));
        expect(localStorage.getItem(STORAGE_KEY)).toBeNull();

        vi.advanceTimersByTime(300);
        const stored = JSON.parse(localStorage.getItem(STORAGE_KEY) ?? '{}');
        expect(stored.student_id).toEqual(expect.any(Number));
    });

    it('flushes a pending resize on unmount instead of dropping it', () => {
        const { container, unmount } = renderWithTableName();

        fireEvent.doubleClick(resizeHandle(container));
        // Unmount before the 300ms debounce elapses — the resize must still land.
        unmount();

        const stored = JSON.parse(localStorage.getItem(STORAGE_KEY) ?? '{}');
        expect(stored.student_id).toEqual(expect.any(Number));
    });

    it('flushes a pending resize when the table changes before the debounce elapses', () => {
        const { container, rerender } = renderWithTableName();

        fireEvent.doubleClick(resizeHandle(container));

        rerender(
            <DataTable<EnrollmentRow>
                columns={makeColumns()}
                data={enrollmentRows}
                tableName="other_table"
                pageCount={1}
                pageIndex={0}
                pageSize={50}
                sorting={[]}
                columnFilters={[]}
                primaryKeys={['student_id', 'course_id']}
                onSortingChange={() => { /* noop */ }}
                onColumnFiltersChange={() => { /* noop */ }}
                onPageIndexChange={() => { /* noop */ }}
                onPageSizeChange={() => { /* noop */ }}
            />,
        );

        const stored = JSON.parse(localStorage.getItem(STORAGE_KEY) ?? '{}');
        expect(stored.student_id).toEqual(expect.any(Number));
        // And the new table must not immediately write back its just-loaded sizing.
        vi.advanceTimersByTime(400);
        expect(localStorage.getItem('bifrost-col-sizes:other_table')).toBeNull();
    });
});

/**
 * A slow page turn keeps the previous rows on screen (placeholderData), so
 * without a distinct in-flight signal the click reads as dead — on a 13M-row
 * table each page took ~10s with zero feedback. The indicator must show
 * WITHOUT hiding the stale rows; blanking them is what placeholderData exists
 * to prevent.
 */
describe('DataTable in-flight page indicator', () => {
    it('shows the progress bar while fetching, keeping previous rows visible', () => {
        renderDataTable({ fetching: true });

        expect(screen.getByTestId('fetch-indicator')).toBeInTheDocument();
        expect(screen.getByTestId('grade-1-cs-101')).toBeInTheDocument();
    });

    it('hides the progress bar when idle', () => {
        renderDataTable();

        expect(screen.queryByTestId('fetch-indicator')).toBeNull();
    });
});

describe('DataTable inline cell editing', () => {
    function renderEditable(overrides: {
        pendingEdits?: ReadonlyMap<string, Record<string, unknown>>;
        onCellCommit?: (rowId: string, columnId: string, value: unknown) => void;
        onSaveAllEdits?: () => void;
        onDiscardAllEdits?: () => void;
        savingEdits?: boolean;
        inlineNullableColumns?: ReadonlySet<string>;
        validateCell?: (rowId: string, columnId: string, value: unknown) => string | undefined;
        rows?: EnrollmentRow[];
    } = {}) {
        return render(
            <DataTable<EnrollmentRow>
                columns={makeColumns()}
                data={overrides.rows ?? enrollmentRows}
                pageCount={1}
                pageIndex={0}
                pageSize={50}
                sorting={[]}
                columnFilters={[]}
                primaryKeys={['student_id', 'course_id']}
                onSortingChange={() => { /* noop */ }}
                onColumnFiltersChange={() => { /* noop */ }}
                onPageIndexChange={() => { /* noop */ }}
                onPageSizeChange={() => { /* noop */ }}
                inlineEditableColumns={new Set(['grade'])}
                inlineNullableColumns={overrides.inlineNullableColumns}
                onCellCommit={overrides.onCellCommit ?? (() => { /* noop */ })}
                pendingEdits={overrides.pendingEdits}
                onSaveAllEdits={overrides.onSaveAllEdits}
                onDiscardAllEdits={overrides.onDiscardAllEdits}
                savingEdits={overrides.savingEdits}
                validateCell={overrides.validateCell}
            />,
        );
    }

    // UI-004: "12,50abc" in a decimal and "3.7" in an integer were staged, and
    // Save all then failed for every staged row. A refused value stays in the
    // editor with the reason.
    it('does not stage a value the column refuses, and says why', () => {
        const onCellCommit = vi.fn();
        const validateCell = vi.fn((_row: string, _col: string, value: unknown) =>
            value === 'abc' ? 'grade must be a number.' : undefined);
        renderEditable({ onCellCommit, validateCell });

        fireEvent.doubleClick(screen.getByTestId('grade-1-cs-101').closest('td')!);
        const editor = screen.getByLabelText('Edit cell value') as HTMLInputElement;
        fireEvent.change(editor, { target: { value: 'abc' } });
        fireEvent.keyDown(editor, { key: 'Enter' });
        fireEvent.blur(editor);

        expect(onCellCommit).not.toHaveBeenCalled();
        expect(validateCell).toHaveBeenCalledWith('1::cs-101', 'grade', 'abc');
        expect(screen.getByRole('alert')).toHaveTextContent('grade must be a number.');
        expect(screen.getByLabelText('Edit cell value')).toHaveAttribute('aria-invalid', 'true');

        fireEvent.change(editor, { target: { value: 'B' } });
        expect(screen.queryByRole('alert')).toBeNull();
        fireEvent.keyDown(editor, { key: 'Enter' });
        expect(onCellCommit).toHaveBeenCalledWith('1::cs-101', 'grade', 'B');
    });

    // UI-021: a long note opened in a one-line input scrolled to its end.
    it('opens a long value in a multi-line box from its start; Shift+Enter adds a line, Enter saves', () => {
        const note = 'Prefers email. Called twice about the renewal; will decide after the board meeting in March.';
        const onCellCommit = vi.fn();
        renderEditable({ onCellCommit, rows: [{ student_id: 1, course_id: 'cs-101', grade: note }] });

        fireEvent.doubleClick(screen.getByTestId('grade-1-cs-101').closest('td')!);
        const editor = screen.getByLabelText('Edit cell value') as HTMLTextAreaElement;
        expect(editor.tagName).toBe('TEXTAREA');
        expect(editor.value).toBe(note);
        expect(editor.selectionStart).toBe(0);

        fireEvent.keyDown(editor, { key: 'Enter', shiftKey: true });
        expect(onCellCommit).not.toHaveBeenCalled();
        fireEvent.keyDown(editor, { key: 'Enter' });
        expect(onCellCommit).toHaveBeenCalledWith('1::cs-101', 'grade', note);
    });

    it('keeps a short value in a one-line input', () => {
        renderEditable();
        fireEvent.doubleClick(screen.getByTestId('grade-1-cs-101').closest('td')!);
        expect(screen.getByLabelText('Edit cell value').tagName).toBe('INPUT');
    });

    it('double-click opens an editor, Enter commits the value into the staged set', () => {
        const onCellCommit = vi.fn();
        renderEditable({ onCellCommit });

        const cell = screen.getByTestId('grade-1-cs-101').closest('td')!;
        fireEvent.doubleClick(cell);
        const editor = screen.getByLabelText('Edit cell value') as HTMLInputElement;
        expect(editor.value).toBe('A');

        fireEvent.change(editor, { target: { value: 'C-' } });
        fireEvent.keyDown(editor, { key: 'Enter' });

        // Composite row id: BOTH key parts, so the edit targets the exact row.
        expect(onCellCommit).toHaveBeenCalledWith('1::cs-101', 'grade', 'C-');
    });

    it('a nullable text cell offers Set NULL, which commits null rather than the text', () => {
        // Clearing the text commits '' (a real value); NULL needs its own control.
        const onCellCommit = vi.fn();
        renderEditable({ onCellCommit, inlineNullableColumns: new Set(['grade']) });

        fireEvent.doubleClick(screen.getByTestId('grade-1-cs-101').closest('td')!);
        const editor = screen.getByLabelText('Edit cell value');
        fireEvent.change(editor, { target: { value: '' } });
        const setNull = screen.getByRole('button', { name: 'Set cell to NULL' });
        fireEvent.mouseDown(setNull);
        fireEvent.click(setNull);

        expect(onCellCommit).toHaveBeenCalledTimes(1);
        expect(onCellCommit).toHaveBeenCalledWith('1::cs-101', 'grade', null);
    });

    it('clearing a nullable text cell still commits the empty string', () => {
        const onCellCommit = vi.fn();
        renderEditable({ onCellCommit, inlineNullableColumns: new Set(['grade']) });

        fireEvent.doubleClick(screen.getByTestId('grade-1-cs-101').closest('td')!);
        const editor = screen.getByLabelText('Edit cell value');
        fireEvent.change(editor, { target: { value: '' } });
        fireEvent.keyDown(editor, { key: 'Enter' });

        expect(onCellCommit).toHaveBeenCalledWith('1::cs-101', 'grade', '');
    });

    it('a cell without the nullable flag offers no Set NULL control', () => {
        renderEditable();
        fireEvent.doubleClick(screen.getByTestId('grade-1-cs-101').closest('td')!);
        expect(screen.queryByRole('button', { name: 'Set cell to NULL' })).toBeNull();
    });

    it('Escape cancels without committing', () => {
        const onCellCommit = vi.fn();
        renderEditable({ onCellCommit });

        fireEvent.doubleClick(screen.getByTestId('grade-1-cs-202').closest('td')!);
        const editor = screen.getByLabelText('Edit cell value');
        fireEvent.change(editor, { target: { value: 'F' } });
        fireEvent.keyDown(editor, { key: 'Escape' });

        expect(onCellCommit).not.toHaveBeenCalled();
        expect(screen.queryByLabelText('Edit cell value')).toBeNull();
    });

    // UI-054: inline edit was double-click only, and closing the editor dropped
    // focus to <body>.
    it('F2 on a focused cell opens the row\'s first editable cell; Escape returns focus to that cell', () => {
        const onCellCommit = vi.fn();
        renderEditable({ onCellCommit });
        const row = screen.getByTestId('grade-1-cs-202').closest('tr')!;
        const first = row.cells[0];
        first.focus();
        fireEvent.keyDown(first, { key: 'F2' });
        const editor = screen.getByLabelText('Edit cell value') as HTMLInputElement;
        const editedCell = editor.closest('td')!;
        expect(row.contains(editor)).toBe(true);
        expect(document.activeElement).toBe(editor);
        fireEvent.keyDown(editor, { key: 'Escape' });
        expect(screen.queryByLabelText('Edit cell value')).toBeNull();
        expect(document.activeElement).toBe(editedCell);
        expect(onCellCommit).not.toHaveBeenCalled();
    });

    it('Enter in the F2 editor commits and returns focus to the cell', () => {
        const onCellCommit = vi.fn();
        renderEditable({ onCellCommit });
        const cell = screen.getByTestId('grade-1-cs-101').closest('td')!;
        cell.focus();
        fireEvent.keyDown(cell, { key: 'F2' });
        const editor = screen.getByLabelText('Edit cell value');
        fireEvent.change(editor, { target: { value: 'B+' } });
        fireEvent.keyDown(editor, { key: 'Enter' });
        expect(onCellCommit).toHaveBeenCalledWith('1::cs-101', 'grade', 'B+');
        expect(document.activeElement).toBe(cell);
    });

    it('a non-editable cell never opens an editor', () => {
        renderEditable();
        // course_id is not in inlineEditableColumns.
        const cell = screen.getAllByText('cs-101')[0].closest('td')!;
        fireEvent.doubleClick(cell);
        expect(screen.queryByLabelText('Edit cell value')).toBeNull();
    });

    it('inline editing is disabled while a save-all is in flight', () => {
        // Save-all snapshots the staged set, awaits, then resets; a cell
        // committed mid-save would be dropped by that reset without a toast.
        // While savingEdits is true no editor may open and no commit may fire.
        const onCellCommit = vi.fn();
        renderEditable({ onCellCommit, savingEdits: true });

        fireEvent.doubleClick(screen.getByTestId('grade-1-cs-101').closest('td')!);
        expect(screen.queryByLabelText('Edit cell value')).toBeNull();
        expect(onCellCommit).not.toHaveBeenCalled();
    });

    it('a pending cell renders the staged value dirty, and the toolbar offers Save all / Discard', () => {
        const onSaveAllEdits = vi.fn();
        const onDiscardAllEdits = vi.fn();
        renderEditable({
            pendingEdits: new Map([['1::cs-101', { grade: 'D' }]]),
            onSaveAllEdits,
            onDiscardAllEdits,
        });

        // The staged value shows in place of the stored one, marked dirty.
        expect(screen.getByText('D')).toBeInTheDocument();
        expect(screen.getByText('D').closest('td')!).toHaveAttribute('data-dirty', 'true');
        expect(screen.getByText('1 unsaved row')).toBeInTheDocument();

        fireEvent.click(screen.getByRole('button', { name: 'Save all' }));
        expect(onSaveAllEdits).toHaveBeenCalledTimes(1);
        fireEvent.click(screen.getByRole('button', { name: 'Discard' }));
        expect(onDiscardAllEdits).toHaveBeenCalledTimes(1);
    });
});

// jsdom has no layout, so it cannot see a control clipped past the right edge. These pin
// the mechanism instead: each toolbar row and both of its groups wrap, and the right-hand
// group keeps to the right when it drops to its own line. The rows are found from real
// controls (Refresh rows, Rows per page, First page), not by index.
describe('DataTable toolbars wrap instead of clipping controls', () => {
    function renderFullToolbar() {
        render(
            <DataTable<EnrollmentRow>
                columns={makeColumns()}
                data={enrollmentRows}
                pageCount={3}
                pageIndex={0}
                pageSize={50}
                sorting={[]}
                columnFilters={[{ id: 'grade', value: 'A' }]}
                primaryKeys={['student_id', 'course_id']}
                onSortingChange={() => { /* noop */ }}
                onColumnFiltersChange={() => { /* noop */ }}
                onPageIndexChange={() => { /* noop */ }}
                onPageSizeChange={() => { /* noop */ }}
                onRefresh={() => { /* noop */ }}
                onVisualize={() => { /* noop */ }}
                stackingEnabled={false}
                onToggleStacking={() => { /* noop */ }}
            />,
        );
    }

    function classesOf(element: Element | null): string[] {
        expect(element).not.toBeNull();
        return (element!.getAttribute('class') ?? '').split(/\s+/);
    }

    it('the toolbar above the grid wraps, with the action group right-aligned', () => {
        renderFullToolbar();

        const rightGroup = screen.getByRole('button', { name: 'Refresh rows' }).parentElement;
        const row = rightGroup!.parentElement;
        // The left group (row selection actions) is the row's other child.
        const leftGroup = row!.firstElementChild;
        expect(leftGroup).not.toBe(rightGroup);
        // The right group is the one holding the controls that were clipped.
        expect(rightGroup).toContainElement(screen.getByRole('switch'));
        expect(rightGroup).toContainElement(screen.getByRole('button', { name: 'Visualize' }));

        expect(classesOf(row)).toEqual(expect.arrayContaining(['flex', 'flex-wrap', 'justify-between']));
        expect(classesOf(leftGroup)).toContain('flex-wrap');
        expect(classesOf(rightGroup)).toEqual(expect.arrayContaining(['flex-wrap', 'ml-auto', 'justify-end']));
    });

    it('the pagination footer wraps, with the page buttons right-aligned', () => {
        renderFullToolbar();

        const rightGroup = screen.getByRole('button', { name: 'First page' }).parentElement;
        const leftGroup = screen.getByRole('combobox', { name: 'Rows per page' }).parentElement;
        const row = rightGroup!.parentElement;
        expect(leftGroup!.parentElement).toBe(row);

        expect(classesOf(row)).toEqual(expect.arrayContaining(['flex', 'flex-wrap', 'justify-between']));
        expect(classesOf(leftGroup)).toContain('flex-wrap');
        expect(classesOf(rightGroup)).toEqual(expect.arrayContaining(['flex-wrap', 'ml-auto', 'justify-end']));
    });
});

// UI-053: a paged grid read "row 2 of 4" on page 3, the selected row was only
// a colour, and the row shortcuts (Enter, E, Delete) were undiscoverable.
describe('DataTable grid semantics', () => {
    function renderPage(onRowSelect?: (id: string | null) => void, selectedRowId?: string) {
        return render(
            <DataTable<EnrollmentRow>
                columns={makeColumns()}
                data={enrollmentRows}
                pageCount={34}
                pageIndex={2}
                pageSize={50}
                totalRows={1660}
                sorting={[]}
                columnFilters={[]}
                primaryKeys={['student_id', 'course_id']}
                onSortingChange={() => { /* noop */ }}
                onColumnFiltersChange={() => { /* noop */ }}
                onPageIndexChange={() => { /* noop */ }}
                onPageSizeChange={() => { /* noop */ }}
                onRowSelect={onRowSelect}
                selectedRowId={selectedRowId}
                onEditRow={() => { /* noop */ }}
                onDeleteRow={() => { /* noop */ }}
            />,
        );
    }

    it('counts rows across pages', () => {
        renderPage();
        expect(screen.getByRole('grid')).toHaveAttribute('aria-rowcount', '1661');
        const row = screen.getByTestId('grade-1-cs-202').closest('tr')!;
        // Page 3 (index 2) of 50, second row; the header row is 1.
        expect(row).toHaveAttribute('aria-rowindex', String(2 * 50 + 1 + 2));
    });

    it('marks the selected row and names the row keys', () => {
        renderPage(() => { /* noop */ }, '1::cs-202');
        const selected = screen.getByTestId('grade-1-cs-202').closest('tr')!;
        const other = screen.getByTestId('grade-1-cs-101').closest('tr')!;
        expect(selected).toHaveAttribute('aria-selected', 'true');
        expect(other).toHaveAttribute('aria-selected', 'false');
        // The cell holds focus in the grid, so the row's keys are announced with it.
        expect(selected.cells[0]).toHaveAttribute('aria-keyshortcuts', 'Enter Space E Delete');
    });

    it('lists only the shortcuts the row handles', () => {
        expect(rowShortcuts(false, false, true, true)).toBe('Delete F2');
    });
});

// G-20: a grid announces one sort direction, on its primary key (APG grid).
describe('headerAriaSort', () => {
    const sorting = [{ id: 'title', desc: true }, { id: 'id', desc: false }];
    it('puts the direction on the primary sort column only', () => {
        expect(headerAriaSort(sorting, 'title', true)).toBe('descending');
        expect(headerAriaSort([{ id: 'id', desc: false }], 'id', true)).toBe('ascending');
    });
    it('leaves a secondary key without aria-sort, and marks unsorted columns none', () => {
        expect(headerAriaSort(sorting, 'id', true)).toBeUndefined();
        expect(headerAriaSort(sorting, 'body', true)).toBe('none');
        expect(headerAriaSort(sorting, 'body', false)).toBeUndefined();
    });
});

// G-08: page sizes above 100, trimmed to the server's row ceiling; jump to page.
describe('DataTable page sizes and page jump', () => {
    it('names the server limit when the ceiling cuts the offered sizes', () => {
        renderDataTable({ rowCeiling: 300 });
        expect(screen.getByTestId('row-ceiling')).toHaveTextContent('Server limit: 300 rows per page');
    });

    it('says nothing of a limit every size fits under', () => {
        renderDataTable({ rowCeiling: 10_000 });
        expect(screen.queryByTestId('row-ceiling')).not.toBeInTheDocument();
    });

    it('offers Go to page only when there is more than one page', () => {
        const { unmount } = renderDataTable({ pageCount: 1 });
        expect(screen.queryByRole('textbox', { name: 'Go to page' })).not.toBeInTheDocument();
        unmount();
        renderDataTable({ pageCount: 5 });
        expect(screen.getByRole('textbox', { name: 'Go to page' })).toBeInTheDocument();
    });
});

// G-10: Ctrl+C on a focused cell copies its stored value, through the grid's
// keyboard model, and says so in the live region; a binary value is not copied.
describe('DataTable cell copy', () => {
    interface PhotoRow { id: number; name: string; owner_id: number; photo?: string; [key: string]: unknown }
    const schemaCol = (name: string, dbType: string) => ({
        dbName: name, graphQlName: name, name, label: name, paramType: 'String', dbType,
        isPrimaryKey: false, isIdentity: false, isNullable: true, isReadOnly: false, metadata: {},
    });
    const columns: ColumnDef<DataTableFeatures, PhotoRow, unknown>[] = [
        { id: 'id', accessorKey: 'id', header: 'Id', cell: ({ row }) => <span>{row.original.id}</span> },
        // An FK cell shows the label; the copy is the stored key.
        { id: 'owner_id', accessorKey: 'owner_id', header: 'Owner', meta: { column: schemaCol('owner_id', 'int') }, cell: () => <span>Alice</span> },
        { id: 'photo', accessorKey: 'photo', header: 'Photo', meta: { column: schemaCol('photo', 'varbinary(max)') }, cell: () => <span>content</span> },
    ];
    let writeText: ReturnType<typeof vi.fn>;
    beforeEach(() => {
        writeText = vi.fn().mockResolvedValue(undefined);
        Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true });
    });
    afterEach(() => {
        Object.defineProperty(navigator, 'clipboard', { value: undefined, configurable: true });
    });
    function renderPhotos() {
        render(
            <DataTable<PhotoRow>
                columns={columns}
                data={[{ id: 7, name: 'x', owner_id: 42, photo: 'AAEC' }]}
                pageCount={1} pageIndex={0} pageSize={50} sorting={[]} columnFilters={[]}
                primaryKeys={['id']}
                onSortingChange={() => { /* noop */ }} onColumnFiltersChange={() => { /* noop */ }}
                onPageIndexChange={() => { /* noop */ }} onPageSizeChange={() => { /* noop */ }}
            />,
        );
    }
    const cellOf = (colId: string) => document.querySelector<HTMLTableCellElement>(`tbody td[data-col-id="${colId}"]`)!;

    it('copies the stored value, not the label shown, and announces it', async () => {
        renderPhotos();
        const cell = cellOf('owner_id');
        cell.focus();
        fireEvent.keyDown(cell, { key: 'c', ctrlKey: true });
        await waitFor(() => expect(writeText).toHaveBeenCalledWith('42'));
        expect(await screen.findByText('Copied')).toBeInTheDocument();
        expect(screen.getByTestId('grid-notice')).toHaveAttribute('role', 'status');
    });

    it('copies the text shown for a column with no schema column behind it', async () => {
        renderPhotos();
        fireEvent.keyDown(cellOf('id'), { key: 'c', metaKey: true });
        await waitFor(() => expect(writeText).toHaveBeenCalledWith('7'));
    });

    it('refuses a binary value and says why', async () => {
        renderPhotos();
        fireEvent.keyDown(cellOf('photo'), { key: 'c', ctrlKey: true });
        expect(await screen.findByText('Binary values are not copied.')).toBeInTheDocument();
        expect(writeText).not.toHaveBeenCalled();
    });

    it('leaves Ctrl+C on an element inside a cell (an inline editor, a link) to it', () => {
        renderPhotos();
        const span = cellOf('owner_id').querySelector('span')!;
        fireEvent.keyDown(span, { key: 'c', ctrlKey: true });
        expect(writeText).not.toHaveBeenCalled();
    });
});
