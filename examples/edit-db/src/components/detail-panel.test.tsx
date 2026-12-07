import { describe, it, expect, vi } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { Column, Join, SchemaContextValue, Table } from '../types/schema';
import { FetcherProvider, type GraphQLFetcher } from '../common/fetcher';

const col = (name: string, isPrimaryKey = false, paramType = 'Int'): Column => ({
    dbName: name, graphQlName: name, name, label: name, paramType, dbType: paramType === 'Int' ? 'int' : 'nvarchar',
    isPrimaryKey, isIdentity: false, isNullable: false, isReadOnly: false, metadata: {},
});
const toOrders = { name: 'salesOrder', fieldName: 'salesOrder', sourceColumnNames: ['customerId'], destinationTable: 'salesOrder', destinationColumnNames: ['customerId'] } as unknown as Join;
const customers = (labelColumn: string): Table => ({
    dbName: 'customer', graphQlName: 'customer', name: 'customer', label: 'Customer', labelColumn,
    primaryKeys: ['customerId'], isEditable: true, metadata: {}, columns: [col('customerId', true), col('name', false, 'String')],
    multiJoins: [toOrders], singleJoins: [],
});
const orders: Table = {
    dbName: 'salesOrder', graphQlName: 'salesOrder', name: 'salesOrder', label: 'Sales Order', labelColumn: 'orderId',
    primaryKeys: ['orderId'], isEditable: true, metadata: {}, columns: [col('orderId', true), col('customerId')],
    multiJoins: [], singleJoins: [],
};

const schemaMock = vi.hoisted(() => ({ value: null as unknown }));
vi.mock('../hooks/useSchema', () => ({ useSchema: () => schemaMock.value }));
// The child grid is not what these facts are about.
vi.mock('../table-view', () => ({ TableView: () => null }));

import { DetailPanel } from './detail-panel';

function renderPanel(parent: Table, onOpenColumn: (f: unknown) => void, query: GraphQLFetcher['query']) {
    const tables = [parent, orders];
    schemaMock.value = { loading: false, error: null, data: tables, findTable: (n: string) => tables.find((t) => t.name === n) } as SchemaContextValue;
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    return render(
        <QueryClientProvider client={client}><FetcherProvider value={{ query } as GraphQLFetcher}>
            <DetailPanel parentTable={parent} selectedRowId="8" onOpenColumn={onOpenColumn} />
        </FetcherProvider></QueryClientProvider>,
    );
}

describe('DetailPanel drill into a child list', () => {
    it('names the selected row by its label column for the breadcrumb', async () => {
        const onOpen = vi.fn();
        const query = vi.fn(async (text: string) => {
            if (text.includes('_RefValue(')) return { values: { data: [{ key: 8, label: 'Ashgrove School' }] } };
            throw new Error(`unexpected query: ${text}`);
        });
        renderPanel(customers('name'), onOpen, query as unknown as GraphQLFetcher['query']);
        const lookup = () => query.mock.calls.map((c) => c[0] as string).find((t) => t.includes('_RefValue('));
        await waitFor(() => expect(lookup()).toBeDefined());
        expect(lookup()).toMatch(/label: name\b/);
        await waitFor(() => {
            fireEvent.click(screen.getByRole('button', { name: 'Open in side column' }));
            expect(onOpen).toHaveBeenLastCalledWith(expect.objectContaining({ tableName: 'salesOrder', filterTable: 'customer', filterId: '8', filterLabel: 'Ashgrove School' }));
        });
    });

    it('keeps #key for a table labelled by its key, with no lookup', () => {
        const onOpen = vi.fn();
        const query = vi.fn(async (text: string) => { throw new Error(`unexpected query: ${text}`); });
        renderPanel(customers('customerId'), onOpen, query as unknown as GraphQLFetcher['query']);
        fireEvent.click(screen.getByRole('button', { name: 'Open in side column' }));
        expect(onOpen).toHaveBeenCalledWith(expect.objectContaining({ filterId: '8', filterLabel: undefined }));
        expect(query).not.toHaveBeenCalled();
    });
});

// UI-060: the related-table switcher was a row of plain buttons, one Tab stop
// each, with nothing saying which one is showing.
describe('DetailPanel related-table tabs', () => {
    const toInvoices = { ...toOrders, name: 'invoice', fieldName: 'invoice', destinationTable: 'invoice' } as unknown as Join;
    const invoices: Table = { ...orders, dbName: 'invoice', graphQlName: 'invoice', name: 'invoice', label: 'Invoice' };

    function renderTwoTabs() {
        const parent: Table = { ...customers('customerId'), multiJoins: [toOrders, toInvoices] };
        const tables = [parent, orders, invoices];
        schemaMock.value = { loading: false, error: null, data: tables, findTable: (n: string) => tables.find((t) => t.name === n) } as SchemaContextValue;
        const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
        render(
            <QueryClientProvider client={client}><FetcherProvider value={{ query: vi.fn() } as unknown as GraphQLFetcher}>
                <DetailPanel parentTable={parent} selectedRowId="8" />
            </FetcherProvider></QueryClientProvider>,
        );
    }

    it('is a tablist with one selected tab, one Tab stop, and a labelled panel', () => {
        renderTwoTabs();
        const tablist = screen.getByRole('tablist', { name: 'Related records' });
        // A tablist owns only tabs (axe aria-required-children): the side-column
        // button sits outside it.
        expect(tablist.querySelectorAll(':scope > :not([role="tab"])')).toHaveLength(0);
        expect(tablist.querySelectorAll(':scope > [role="tab"]')).toHaveLength(2);
        const [first, second] = screen.getAllByRole('tab');
        expect(first).toHaveAccessibleName('Sales Order');
        expect(first).toHaveAttribute('aria-selected', 'true');
        expect(second).toHaveAttribute('aria-selected', 'false');
        expect(first).toHaveAttribute('tabindex', '0');
        expect(second).toHaveAttribute('tabindex', '-1');
        expect(screen.getByRole('tabpanel', { name: 'Sales Order' })).toBeInTheDocument();
    });

    it('moves between tabs with the arrow keys', () => {
        renderTwoTabs();
        const first = screen.getByRole('tab', { name: 'Sales Order' });
        first.focus();
        fireEvent.keyDown(first, { key: 'ArrowRight' });
        const second = screen.getByRole('tab', { name: 'Invoice' });
        expect(second).toHaveAttribute('aria-selected', 'true');
        expect(document.activeElement).toBe(second);
        expect(screen.getByRole('tabpanel', { name: 'Invoice' })).toBeInTheDocument();
        fireEvent.keyDown(second, { key: 'ArrowRight' });
        expect(document.activeElement).toBe(screen.getByRole('tab', { name: 'Sales Order' }));
    });
});
