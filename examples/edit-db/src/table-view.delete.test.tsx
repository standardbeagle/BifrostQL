import { describe, it, expect, vi } from 'vitest';
import { render, screen, fireEvent, within } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { Column, Table } from './types/schema';

// UI-007: deleting a category silently nulled category_id on 6 products and
// deleting an order deleted its order items, while the confirm said only
// "Delete 1 row". The grid stub asks to delete row 1 the way a row action does.
vi.mock('./components/data-table', () => ({
    DataTable: ({ onDeleteRow }: { onDeleteRow?: (pk: Record<string, unknown>) => void }) => (
        <button onClick={() => onDeleteRow?.({ category_id: 1 })}>delete row</button>
    ),
}));
vi.mock('./data-edit', () => ({ DataEditDialog: () => null }));

const fetcherQuery = vi.fn();
vi.mock('./common/fetcher', async (importOriginal) => ({
    ...(await importOriginal<typeof import('./common/fetcher')>()),
    useFetcher: () => ({ query: fetcherQuery }),
}));
import { FetcherProvider, type GraphQLFetcher } from './common/fetcher';
vi.mock('./hooks/useSchema', () => ({
    useSchema: () => ({ findTable: (name: string) => (name === 'products' ? { label: 'products' } : undefined) }),
}));

vi.mock('./hooks/useDataTable', () => ({
    useDataTable: () => ({
        columns: [], sorting: [], columnFilters: [], primaryKeys: ['category_id'],
        pageIndex: 0, pageSize: 50, pageCount: 1, rows: [{ category_id: 1, name: 'Laptops' }], loading: false, error: null,
        onSortingChange: vi.fn(), onColumnFiltersChange: vi.fn(), onPageIndexChange: vi.fn(), onPageSizeChange: vi.fn(),
    }),
}));

import { TableView } from './table-view';

const column = (name: string, over: Partial<Column> = {}): Column => ({
    dbName: name, graphQlName: name, name, label: name, paramType: 'String!', dbType: 'text',
    isPrimaryKey: false, isIdentity: false, isNullable: false, isReadOnly: false, metadata: {}, ...over,
});

const categories: Table = {
    dbName: 'categories', graphQlName: 'categories', name: 'categories', label: 'Categories', labelColumn: 'name',
    primaryKeys: ['category_id'], isEditable: true, metadata: {}, singleJoins: [],
    multiJoins: [
        { name: 'products', fieldName: 'products', sourceColumnNames: ['category_id'], destinationTable: 'products', destinationColumnNames: ['category_id'] },
        { name: 'banners', fieldName: 'banners', sourceColumnNames: ['category_id'], destinationTable: 'banners', destinationColumnNames: ['category_id'] },
    ],
    columns: [column('category_id', { paramType: 'Int!', isPrimaryKey: true, isIdentity: true }), column('name')],
};

function renderView() {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    return render(
        <QueryClientProvider client={client}>
            <FetcherProvider value={{ query: fetcherQuery } as unknown as GraphQLFetcher}>
                <TableView table={categories} />
            </FetcherProvider>
        </QueryClientProvider>,
    );
}

describe('TableView delete confirm names what else the delete reaches', () => {
    it('counts the rows in every table that links to the row', async () => {
        fetcherQuery.mockReset();
        fetcherQuery.mockImplementation(async (query: string) =>
            query.includes('GetRowsByPk')
                ? { value: { data: [{ link0: { total: 6 }, link1: { total: 0 } }] } }
                : {});
        renderView();
        fireEvent.click(screen.getByRole('button', { name: 'delete row' }));

        const dialog = await screen.findByRole('dialog');
        const dependents = await within(dialog).findByTestId('delete-dependents');
        expect(dependents).toHaveTextContent('6 products');
        expect(dependents).toHaveTextContent(/ON DELETE CASCADE/);
        // A table with no linked rows is not listed.
        expect(dependents).not.toHaveTextContent('banners');
        // The counts arrive after the confirm opened: a live region reads them.
        expect(dependents.closest('[role="status"]')).toHaveAttribute('aria-live', 'polite');

        const [query, variables] = fetcherQuery.mock.calls.find(([q]) => String(q).includes('GetRowsByPk'))!;
        expect(query).toContain('link0: products(limit: 1) { total }');
        expect(query).toContain('link1: banners(limit: 1) { total }');
        expect(Object.values(variables as Record<string, unknown>)).toEqual([1]);
    });

    it('lists nothing when no row links to it', async () => {
        fetcherQuery.mockReset();
        fetcherQuery.mockResolvedValue({ value: { data: [{ link0: { total: 0 }, link1: { total: 0 } }] } });
        renderView();
        fireEvent.click(screen.getByRole('button', { name: 'delete row' }));
        const dialog = await screen.findByRole('dialog');
        await within(dialog).findByText('This action cannot be undone.');
        expect(within(dialog).queryByTestId('delete-dependents')).toBeNull();
    });
});
