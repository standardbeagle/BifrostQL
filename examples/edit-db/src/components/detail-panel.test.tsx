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
