import { describe, it, expect, vi } from 'vitest';
import { render, screen, fireEvent, act } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import type { ColumnDef } from '@tanstack/react-table';
import { DataTable } from './data-table';
import type { DataTableFeatures } from '@/lib/table-features';
import { rowWindow, VIRTUALIZE_ABOVE, OVERSCAN_ROWS } from '@/hooks/useRowWindow';

// R2-20: a 1000-row page put 1000 <tr> in the DOM (about a second to render,
// p95 167 ms scroll frames). Long pages now render a window of rows.

class NoopResizeObserver { observe() {} unobserve() {} disconnect() {} }
(globalThis as unknown as { ResizeObserver: typeof NoopResizeObserver }).ResizeObserver = NoopResizeObserver;

interface Item { id: number; name: string; [key: string]: unknown }
const columns: ColumnDef<DataTableFeatures, Item, unknown>[] = [
    { id: 'id', accessorKey: 'id', header: 'Id', cell: ({ row }) => <span>{row.original.id}</span> },
    { id: 'name', accessorKey: 'name', header: 'Name', cell: ({ row }) => <span>{row.original.name}</span> },
];
const items = (n: number): Item[] => Array.from({ length: n }, (_, i) => ({ id: i + 1, name: `item ${i + 1}` }));

function renderGrid(n: number, extra: { totalRows?: number; pageCount?: number; pageIndex?: number } = {}) {
    return render(
        <DataTable<Item>
            columns={columns}
            data={items(n)}
            tableName="items"
            label="Items"
            pageCount={extra.pageCount ?? 1}
            pageIndex={extra.pageIndex ?? 0}
            pageSize={n}
            sorting={[]}
            columnFilters={[]}
            primaryKeys={['id']}
            totalRows={extra.totalRows}
            onRowSelect={vi.fn()}
            onSortingChange={vi.fn()}
            onColumnFiltersChange={vi.fn()}
            onPageIndexChange={vi.fn()}
            onPageSizeChange={vi.fn()}
        />,
    );
}

const dataRows = (container: HTMLElement) => container.querySelectorAll('tbody tr[data-row-id]');
const spacers = (container: HTMLElement) => [...container.querySelectorAll<HTMLTableRowElement>('tr[data-grid-spacer]')];

describe('rowWindow', () => {
    it('renders a page of up to 100 rows whole', () => {
        expect(rowWindow(VIRTUALIZE_ABOVE, 2000, 400)).toEqual({ start: 0, end: VIRTUALIZE_ABOVE });
    });

    it('windows the visible rows plus overscan, on even 10-row edges', () => {
        // 400 px from the top at 40 px a row: row 10 is the first visible; 10 rows show.
        expect(rowWindow(1000, 400, 400)).toEqual({ start: 0, end: 30 });
        expect(rowWindow(1000, 4000, 400)).toEqual({ start: 90, end: 120 });
        expect(rowWindow(1000, 4020, 400).start % 2).toBe(0);
    });

    it('windows rows of another height (the hex view: 20 px)', () => {
        expect(rowWindow(1000, 4000, 400, 20)).toEqual({ start: 190, end: 230 });
    });

    it('stops at the last row, and assumes 30 visible rows before it is measured', () => {
        expect(rowWindow(1000, 1e9, 400)).toEqual({ start: 980, end: 1000 });
        expect(rowWindow(1000, 0, 0)).toEqual({ start: 0, end: 30 + OVERSCAN_ROWS });
    });
});

describe('DataTable on a long page', () => {
    it('renders every row of a 100-row page and no spacer', () => {
        const { container } = renderGrid(100);
        expect(dataRows(container)).toHaveLength(100);
        expect(spacers(container)).toHaveLength(0);
    });

    it('renders a window of a 1000-row page, with a spacer holding the rest of its height', () => {
        const { container } = renderGrid(1000, { totalRows: 5000, pageCount: 5, pageIndex: 1 });
        const rows = dataRows(container);
        expect(rows.length).toBeGreaterThan(10);
        expect(rows.length).toBeLessThan(100);
        const [bottom] = spacers(container);
        expect(bottom.style.height).toBe(`${(1000 - rows.length) * 40}px`);
        expect(bottom.closest('tbody')).toHaveAttribute('aria-hidden', 'true');
        // Rows still say where they sit in the whole result.
        expect(screen.getByRole('grid', { name: 'Items' })).toHaveAttribute('aria-rowcount', '5001');
        expect(rows[0]).toHaveAttribute('aria-rowindex', '1002');
        expect(rows[0]).toHaveAttribute('data-row-index', '0');
    });

    it('numbers the rows of a windowed page with no total', () => {
        const { container } = renderGrid(1000);
        expect(screen.getByRole('grid')).toHaveAttribute('aria-rowcount', '1001');
        expect(dataRows(container)[0]).toHaveAttribute('aria-rowindex', '2');
    });

    it('renders every row for print, and the window again after', () => {
        const { container } = renderGrid(1000);
        act(() => { window.dispatchEvent(new Event('beforeprint')); });
        expect(dataRows(container)).toHaveLength(1000);
        expect(spacers(container)).toHaveLength(0);
        act(() => { window.dispatchEvent(new Event('afterprint')); });
        expect(dataRows(container).length).toBeLessThan(100);
    });

    it('Ctrl+End reaches the last row of the page though it was not rendered', () => {
        const { container } = renderGrid(1000);
        expect(container.querySelector('tr[data-row-index="999"]')).toBeNull();
        const first = container.querySelector<HTMLElement>('tr[data-row-index="0"] td[data-col-id="id"]')!;
        first.focus();
        fireEvent.keyDown(first, { key: 'End', ctrlKey: true });
        const focused = document.activeElement as HTMLElement;
        expect(focused.tagName).toBe('TD');
        expect(focused.closest('tr')).toHaveAttribute('data-row-index', '999');
        expect(focused).toHaveAttribute('data-col-id', 'name');
        // The top spacer stands in for the rows above the window.
        expect(spacers(container)[0].style.height).not.toBe('0px');
        // ArrowUp walks back; Ctrl+Home reaches the header.
        fireEvent.keyDown(focused, { key: 'ArrowUp' });
        expect((document.activeElement as HTMLElement).closest('tr')).toHaveAttribute('data-row-index', '998');
        fireEvent.keyDown(document.activeElement!, { key: 'Home', ctrlKey: true });
        expect(document.activeElement!.tagName).toBe('TH');
        // ArrowDown from the header lands on row 0, re-rendered at the top.
        fireEvent.keyDown(document.activeElement!, { key: 'ArrowDown' });
        expect((document.activeElement as HTMLElement).closest('tr')).toHaveAttribute('data-row-index', '0');
    });

    it('keeps exactly one Tab stop in a windowed grid', () => {
        const { container } = renderGrid(1000);
        expect(container.querySelectorAll('table[role="grid"] [tabindex="0"]')).toHaveLength(1);
    });
});
