import { describe, it, expect, vi } from 'vitest';
import { render, screen, fireEvent } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import type { ColumnDef } from '@tanstack/react-table';
import { DataTable } from './data-table';
import type { DataTableFeatures } from '@/lib/table-features';

// R2-22: the grid toolbar's controls (Go to record, Refresh, Visualize,
// Export, Stacked, Group by, Columns) were seven Tab stops between the quick
// search and the grid. The toolbar is now one stop; arrows move along it.

class NoopResizeObserver { observe() {} unobserve() {} disconnect() {} }
(globalThis as unknown as { ResizeObserver: typeof NoopResizeObserver }).ResizeObserver = NoopResizeObserver;

interface Item { id: number; [key: string]: unknown }
const columns: ColumnDef<DataTableFeatures, Item, unknown>[] = [
    { id: 'id', accessorKey: 'id', header: 'Id', cell: ({ row }) => <span>{row.original.id}</span> },
];

function renderGrid() {
    return render(
        <DataTable<Item>
            columns={columns}
            data={[{ id: 1 }, { id: 2 }]}
            tableName="items"
            pageCount={1}
            pageIndex={0}
            pageSize={10}
            sorting={[]}
            columnFilters={[]}
            primaryKeys={['id']}
            onSortingChange={vi.fn()}
            onColumnFiltersChange={vi.fn()}
            onPageIndexChange={vi.fn()}
            onPageSizeChange={vi.fn()}
            onGoToRecord={vi.fn()}
            onRefresh={vi.fn()}
            onVisualize={vi.fn()}
            onToggleStacking={vi.fn()}
        />,
    );
}

describe('DataTable toolbar', () => {
    it('is one Tab stop, named, with arrows moving along it', () => {
        renderGrid();
        const toolbar = screen.getByRole('toolbar', { name: 'Grid tools' });
        const stops = [...toolbar.querySelectorAll<HTMLElement>('button')].filter((b) => b.tabIndex === 0);
        expect(stops).toHaveLength(1);
        const goTo = screen.getByRole('button', { name: /Go to record/ });
        expect(stops[0]).toBe(goTo);

        goTo.focus();
        fireEvent.keyDown(goTo, { key: 'ArrowRight' });
        const refresh = screen.getByRole('button', { name: 'Refresh rows' });
        expect(refresh).toHaveFocus();
        // The stop follows focus, so Shift+Tab back lands on the last control used.
        expect(refresh).toHaveAttribute('tabindex', '0');
        expect(goTo).toHaveAttribute('tabindex', '-1');
        fireEvent.keyDown(refresh, { key: 'End' });
        expect(screen.getByRole('button', { name: /Columns/ })).toHaveFocus();
        fireEvent.keyDown(document.activeElement!, { key: 'ArrowRight' });
        expect(goTo).toHaveFocus();
        fireEvent.keyDown(goTo, { key: 'ArrowLeft' });
        expect(screen.getByRole('button', { name: /Columns/ })).toHaveFocus();
        fireEvent.keyDown(document.activeElement!, { key: 'Home' });
        expect(goTo).toHaveFocus();
    });
});
