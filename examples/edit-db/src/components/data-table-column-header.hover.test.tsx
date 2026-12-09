import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import type { Column, Table } from '@tanstack/react-table';
import type { DataTableFeatures } from '@/lib/table-features';
import type { Column as ColumnSchema } from '@/types/schema';
import { DataTableColumnHeader } from './data-table-column-header';

// The column hover card with the real Radix primitives (the other header
// tests mock them). It opened on focus as well as hover, and its trigger wraps
// both header buttons, so focus handed back to the menu button when the menu
// closed opened it with no pointer near it. Open on focus, it stayed after the
// pointer left and sat topmost: Escape closed it instead of the chip's filter
// editor, and axe found its content outside every landmark.
type Row = Record<string, unknown>;

const schema: ColumnSchema = {
    dbName: 'title', graphQlName: 'title', name: 'title', label: 'Title', paramType: 'String', dbType: 'varchar',
    isPrimaryKey: false, isIdentity: false, isNullable: true, isReadOnly: false, metadata: {},
};
const column = {
    id: 'title',
    columnDef: { meta: { column: schema, paramType: 'String', filterOperators: ['_eq'] } },
    getCanSort: () => true,
    getIsSorted: () => false,
    getFilterValue: () => undefined,
    getCanHide: () => false,
    toggleSorting: vi.fn(),
    clearSorting: vi.fn(),
    toggleVisibility: vi.fn(),
} as unknown as Column<DataTableFeatures, Row, unknown>;
const table = { options: { meta: {} } } as unknown as Table<DataTableFeatures, Row>;

const card = () => document.querySelector('[data-slot="hover-card-content"]');
const wait = (ms: number) => act(() => { vi.advanceTimersByTime(ms); });

beforeEach(() => vi.useFakeTimers());
afterEach(() => vi.useRealTimers());

describe('DataTableColumnHeader hover card', () => {
    it('does not open when focus lands in the header', () => {
        render(<DataTableColumnHeader column={column} table={table} title="Title" />);
        act(() => screen.getByRole('button', { name: 'Title column actions' }).focus());
        wait(1000);
        expect(card()).toBeNull();
        act(() => screen.getByRole('button', { name: 'Title' }).focus());
        wait(1000);
        expect(card()).toBeNull();
    });

    it('opens for a pointer over the header', () => {
        // Control: the card is still the pointer's.
        render(<DataTableColumnHeader column={column} table={table} title="Title" />);
        const header = screen.getByRole('button', { name: 'Title' }).parentElement!;
        fireEvent.pointerOver(header, { pointerType: 'mouse' });
        fireEvent.pointerEnter(header, { pointerType: 'mouse' });
        fireEvent.pointerMove(header, { pointerType: 'mouse' });
        wait(1000);
        expect(card()).not.toBeNull();
    });

    // T-04: a click on the sort label with the pointer resting there let the
    // card's open delay run out, and the card popped over the sorted rows.
    const enter = (el: Element) => {
        fireEvent.pointerOver(el, { pointerType: 'mouse' });
        fireEvent.pointerEnter(el, { pointerType: 'mouse' });
        fireEvent.pointerMove(el, { pointerType: 'mouse' });
    };
    const leave = (el: Element) => {
        fireEvent.pointerOut(el, { pointerType: 'mouse' });
        fireEvent.pointerLeave(el, { pointerType: 'mouse' });
    };
    const press = (el: Element) => {
        fireEvent.pointerDown(el, { pointerType: 'mouse' });
        act(() => (el as HTMLElement).focus());
        fireEvent.pointerUp(el, { pointerType: 'mouse' });
        fireEvent.click(el);
    };

    it('stays shut after a click on the sort label until the pointer leaves and comes back', () => {
        render(<DataTableColumnHeader column={column} table={table} title="Title" />);
        const label = screen.getByRole('button', { name: 'Title' });
        const header = label.parentElement!;
        enter(header);
        wait(100);
        press(label);
        wait(1000);
        expect(card()).toBeNull();
        // Control: the same pointer, back after leaving, opens it.
        leave(header);
        wait(500);
        enter(header);
        wait(1000);
        expect(card()).not.toBeNull();
    });

    it('closes an open card on a click on the sort label', () => {
        render(<DataTableColumnHeader column={column} table={table} title="Title" />);
        const label = screen.getByRole('button', { name: 'Title' });
        enter(label.parentElement!);
        wait(1000);
        expect(card()).not.toBeNull();
        press(label);
        wait(1000);
        expect(card()).toBeNull();
    });
});
