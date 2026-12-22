import { describe, it, expect, vi, beforeEach } from 'vitest';
import { act, fireEvent, render, screen, within } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import type { Column, Join, SchemaContextValue, Table } from './types/schema';
import type { DrillFrame } from './lib/drill-stack';

const params: Record<string, string> = { table: '' };
vi.mock('./hooks/usePath', () => ({
    useParams: () => params,
    Link: ({ to, children }: { to: string; children: React.ReactNode }) => <a href={to}>{children}</a>,
}));

// The grid is replaced by the one thing the breadcrumb takes from it: the drill
// handler. The frames below have the shapes the grid's cells send
// (useDataTable.tsx): a child list carries filterTable, an FK cell does not.
const drillFrom = new Map<string, (frame: DrillFrame) => void>();
vi.mock('./table-view', () => ({
    TableView: ({ table, onOpenColumn }: { table: Table; onOpenColumn?: (frame: DrillFrame) => void }) => {
        if (onOpenColumn) drillFrom.set(table.name, onOpenColumn);
        return <div data-testid={`grid-${table.name}`} />;
    },
}));

const column = (name: string, label: string) => ({ name, label, dbName: name, graphQlName: name }) as Column;
const table = (name: string, label: string, primaryKeys: string[], columns: Column[] = []): Table => ({
    dbName: name, graphQlName: name, name, label, labelColumn: '', primaryKeys, isEditable: true, metadata: {},
    singleJoins: [], multiJoins: [], columns,
});
const tables = [
    table('customer', 'Customer', ['customer_id']),
    table('order_hdr', 'Order Hdr', ['order_id']),
    table('order_line', 'Order Line', ['order_id', 'line_no'], [column('order_id', 'Order'), column('line_no', 'Line')]),
    table('shipment', 'Shipment', ['shipment_id']),
];
vi.mock('./hooks/useSchema', () => ({ useSchema: () => ({ loading: false, error: null, data: tables }) }));

import { DataPanel } from './data-panel';
import { getTableColumns } from './hooks/useDataTable';

const crumbs = () =>
    within(screen.getByRole('navigation', { name: 'Drill-down breadcrumb' })).getAllByRole('button')
        .map((b) => b.getAttribute('title'));
/** The header text of a collapsed level: its table label, then its selected row, if any. */
const collapsedLevels = () =>
    screen.getAllByRole('button', { name: 'Expand table' }).map((b) => b.parentElement!.textContent);
const drill = (from: string, frame: DrillFrame) => act(() => drillFrom.get(from)!(frame));

// Issue #91: a crumb showed one level's table name with another level's key,
// "Order Hdr #1151" where 1151 is the customer.
describe('DataPanel drill breadcrumb (#91)', () => {
    beforeEach(() => drillFrom.clear());

    // The issue's own steps, with the frame made by the grid's real child-count cell.
    it('steps of #91: opening the orders of customer 1151 from the customer grid', () => {
        params.table = 'customer';
        render(<DataPanel />);
        const orders: Join = {
            name: 'order_hdr', fieldName: 'order_hdr', destinationTable: 'order_hdr',
            sourceColumnNames: ['customer_id'], destinationColumnNames: ['customer_id'],
        };
        const schema = { loading: false, error: null, data: tables, findTable: (n: string) => tables.find((t) => t.name === n) };
        const [ordersColumn] = getTableColumns(
            { ...tables[0], multiJoins: [orders] }, schema as unknown as SchemaContextValue, undefined, drillFrom.get('customer'));
        const { cell } = ordersColumn as unknown as { cell: (ctx: unknown) => React.ReactNode };
        render(<>{cell({ row: { index: 0, original: { customer_id: 1151, order_hdr: { total: 3, data: [] } } } })}</>);
        fireEvent.click(screen.getByRole('button', { name: 'Open in side column' }));

        expect.soft(crumbs()).toEqual(['Customer', 'Order Hdr (from Customer #1151)']);
        expect.soft(collapsedLevels()).toEqual(['Customer#1151']);
    });

    it('customer to its orders: 1151 is shown as the customer, never as an order', () => {
        params.table = 'customer';
        render(<DataPanel />);
        drill('customer', { tableName: 'order_hdr', filterTable: 'customer', filterId: '1151', filterColumn: 'customer_id' });

        expect.soft(crumbs()).toEqual(['Customer', 'Order Hdr (from Customer #1151)']);
        expect.soft(collapsedLevels()).toEqual(['Customer#1151']);
    });

    it('order to its customer: the customer key labels the customer level, not the order level', () => {
        params.table = 'order_hdr';
        render(<DataPanel />);
        drill('order_hdr', { tableName: 'customer', filterId: '1151' });

        expect.soft(crumbs()).toEqual(['Order Hdr', 'Customer (#1151)']);
        expect.soft(collapsedLevels()).toEqual(['Order Hdr']);
    });

    it('three levels: every key stays with its own table', () => {
        params.table = 'customer';
        render(<DataPanel />);
        drill('customer', { tableName: 'order_hdr', filterTable: 'customer', filterId: '1151', filterColumn: 'customer_id' });
        drill('order_hdr', { tableName: 'order_line', filterTable: 'order_hdr', filterId: '88', filterColumn: 'order_id' });

        expect.soft(crumbs()).toEqual(['Customer', 'Order Hdr (from Customer #1151)', 'Order Line (from Order Hdr #88)']);
        expect.soft(collapsedLevels()).toEqual(['Customer#1151', 'Order Hdr#88']);
    });

    it('a composite key shows all its columns, in the crumb and on the collapsed level', () => {
        params.table = 'order_line';
        render(<DataPanel />);
        drill('order_line', { tableName: 'shipment', filterTable: 'order_line', filterId: '7::2' });

        expect.soft(crumbs()).toEqual(['Order Line', 'Shipment (from Order Line #(Order 7, Line 2))']);
        expect.soft(collapsedLevels()).toEqual(['Order Line#(Order 7, Line 2)']);
    });
});
