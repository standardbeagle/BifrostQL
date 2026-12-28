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
import { PathProvider } from './lib/router';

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
                <PathProvider path="/">
                    <TableView table={categories} />
                </PathProvider>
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

    // UI review R1-22: every link read "deleted too, unlinked, or refused" though
    // the foreign key's ON DELETE rule decides one; the confirm now says which.
    const withRules = (products: string | null, banners: string | null, bannerCount = 0) => {
        fetcherQuery.mockReset();
        fetcherQuery.mockImplementation(async (query: string) => {
            if (query.includes('GetRowsByPk')) return { value: { data: [{ link0: { total: 6 }, link1: { total: bannerCount } }] } };
            if (query.includes('DeleteRules')) return { _dbSchema: [{ multiJoins: [
                { fieldName: 'products', onDelete: products },
                { fieldName: 'banners', onDelete: banners },
            ] }] };
            return {};
        });
    };
    const openConfirm = async () => {
        renderView();
        fireEvent.click(screen.getByRole('button', { name: 'delete row' }));
        const dialog = await screen.findByRole('dialog');
        return within(dialog).findByTestId('delete-dependents');
    };

    it('says the linked rows will be deleted when the key cascades', async () => {
        withRules('CASCADE', null);
        const dependents = await openConfirm();
        await within(dependents).findByText('6 products will be deleted too');
        expect(dependents).not.toHaveTextContent(/ON DELETE CASCADE/);
        const [, variables] = fetcherQuery.mock.calls.find(([q]) => String(q).includes('DeleteRules'))!;
        expect(variables).toEqual({ table: 'categories' });
    });

    it('says the linked rows will be unlinked when the key sets null', async () => {
        withRules('SET NULL', null);
        const dependents = await openConfirm();
        await within(dependents).findByText('6 products will be unlinked (their link set to empty)');
    });

    it('says the database will refuse the delete when the key restricts', async () => {
        withRules('NO ACTION', 'CASCADE', 2);
        const dependents = await openConfirm();
        await within(dependents).findByText('6 products still link to it, so the database will refuse this delete');
        expect(dependents).toHaveTextContent('2 banners will be deleted too');
        expect(dependents).toHaveTextContent('Delete or reassign them first.');
        expect(dependents).not.toHaveTextContent(/ON DELETE CASCADE/);
    });

    // R2-05: the confirm predicted the refusal and still offered "Delete row",
    // which sent the doomed delete and stacked a second error.
    it('does not offer a delete the database will refuse', async () => {
        withRules('RESTRICT', null);
        const dependents = await openConfirm();
        await within(dependents).findByText('6 products still link to it, so the database will refuse this delete');
        const dialog = screen.getByRole('dialog');
        const confirm = within(dialog).getByRole('button', { name: 'Delete row' });
        expect(confirm).toHaveAttribute('aria-disabled', 'true');
        expect(confirm).toHaveAccessibleDescription('Delete or reassign them first.');
        const sent = fetcherQuery.mock.calls.length;
        fireEvent.click(confirm);
        await new Promise((r) => setTimeout(r, 20));
        expect(fetcherQuery.mock.calls.slice(sent).some(([q]) => /delete/i.test(String(q)) && !String(q).includes('DeleteRules'))).toBe(false);
        expect(within(dialog).getByRole('button', { name: 'Close' })).toBeInTheDocument();
    });

    it('offers the delete when every linked row cascades', async () => {
        // Control: the same confirm with no restricting key sends the delete.
        withRules('CASCADE', null);
        const dependents = await openConfirm();
        await within(dependents).findByText('6 products will be deleted too');
        const confirm = within(screen.getByRole('dialog')).getByRole('button', { name: 'Delete row' });
        expect(confirm).not.toHaveAttribute('aria-disabled');
        fireEvent.click(confirm);
        await vi.waitFor(() => expect(fetcherQuery.mock.calls.some(([q]) => /\(delete:|delete\w*\(/i.test(String(q)) && !String(q).includes('DeleteRules'))).toBe(true));
    });

    it('keeps the neutral sentence when the server does not report the rule', async () => {
        fetcherQuery.mockReset();
        fetcherQuery.mockImplementation(async (query: string) => {
            if (query.includes('GetRowsByPk')) return { value: { data: [{ link0: { total: 6 }, link1: { total: 0 } }] } };
            if (query.includes('DeleteRules')) throw new Error('Cannot query field "onDelete" on type "dbJoinSchema".');
            return {};
        });
        const dependents = await openConfirm();
        expect(dependents).toHaveTextContent('6 products');
        expect(dependents).toHaveTextContent(/ON DELETE CASCADE/);
        expect(dependents).not.toHaveTextContent('will be');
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
