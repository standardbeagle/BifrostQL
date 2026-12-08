import { afterEach, describe, it, expect, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import type { ReactNode } from 'react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { Table } from './types/schema';

// G-05: a login that cannot write was handed Edit, Delete and inline edits on
// every grid. The stub reports which write props TableView hands the grid, and
// renders the toolbar notice the way the real grid does.
vi.mock('./components/data-table', () => ({
    DataTable: (props: {
        selectable?: boolean;
        onEditRow?: unknown;
        onDeleteRow?: unknown;
        onDeleteSelected?: unknown;
        onBulkEditSelected?: unknown;
        onCellCommit?: unknown;
        accessNotice?: ReactNode;
    }) => (
        <div data-testid="grid">
            {props.accessNotice}
            <span data-testid="writes">
                {JSON.stringify({
                    selectable: !!props.selectable,
                    edit: !!props.onEditRow,
                    delete: !!props.onDeleteRow,
                    deleteSelected: !!props.onDeleteSelected,
                    bulkEdit: !!props.onBulkEditSelected,
                    inline: !!props.onCellCommit,
                })}
            </span>
        </div>
    ),
}));
vi.mock('./data-edit', () => ({ DataEditDialog: () => null }));

const fetcherQuery = vi.fn();
vi.mock('./common/fetcher', async (importOriginal) => ({
    ...(await importOriginal<typeof import('./common/fetcher')>()),
    useFetcher: () => ({ query: fetcherQuery }),
}));
import { FetcherProvider, type GraphQLFetcher } from './common/fetcher';

vi.mock('./hooks/useDataTable', () => ({
    useDataTable: () => ({
        columns: [], sorting: [], columnFilters: [], primaryKeys: ['id'],
        pageIndex: 0, pageSize: 50, pageCount: 1, rows: [{ id: 1, name: 'Alpha' }], loading: false, error: null,
        onSortingChange: vi.fn(), onColumnFiltersChange: vi.fn(), onPageIndexChange: vi.fn(), onPageSizeChange: vi.fn(),
    }),
}));

import { TableView } from './table-view';
import { PathProvider } from './hooks/usePath';
import { UnsavedEditsProvider } from './hooks/useUnsavedEdits';

const docs = (allowedActions?: string[]): Table => ({
    dbName: 'docs', graphQlName: 'docs', name: 'docs', label: 'Docs', labelColumn: 'name',
    primaryKeys: ['id'], isEditable: true, allowedActions, metadata: {}, multiJoins: [], singleJoins: [],
    columns: [
        { dbName: 'id', graphQlName: 'id', name: 'id', label: 'Id', paramType: 'Int!', dbType: 'int', isPrimaryKey: true, isIdentity: true, isNullable: false, isReadOnly: true, metadata: {} },
        { dbName: 'name', graphQlName: 'name', name: 'name', label: 'Name', paramType: 'String!', dbType: 'nvarchar', isPrimaryKey: false, isIdentity: false, isNullable: false, isReadOnly: false, metadata: {} },
    ],
});

function renderTable(table: Table) {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(
        <QueryClientProvider client={client}>
            <FetcherProvider value={{ query: fetcherQuery } as unknown as GraphQLFetcher}>
                <UnsavedEditsProvider>
                    <PathProvider path="/docs">
                        <TableView table={table} />
                    </PathProvider>
                </UnsavedEditsProvider>
            </FetcherProvider>
        </QueryClientProvider>,
    );
    return JSON.parse(screen.getByTestId('writes').textContent!);
}

afterEach(cleanup);

describe('TableView with the login grants', () => {
    it('offers every write and no notice when the login has every grant', () => {
        expect(renderTable(docs(['read', 'create', 'update', 'delete']))).toEqual({
            selectable: true, edit: true, delete: true, deleteSelected: true, bulkEdit: true, inline: true,
        });
        expect(screen.queryByRole('note')).toBeNull();
    });

    it('offers no write and says read-only to a SELECT-only login', () => {
        expect(renderTable(docs(['read']))).toEqual({
            selectable: false, edit: false, delete: false, deleteSelected: false, bulkEdit: false, inline: false,
        });
        expect(screen.getByRole('note')).toHaveTextContent("Read-only: your login can't change this table.");
    });

    it('lets an update-without-delete login edit in place but not delete', () => {
        expect(renderTable(docs(['read', 'update']))).toEqual({
            selectable: true, edit: true, delete: false, deleteSelected: false, bulkEdit: true, inline: true,
        });
        expect(screen.getByRole('note')).toHaveTextContent("Limited: your login can't add or delete rows in this table.");
    });

    it('lets a delete-only login select and delete but not edit', () => {
        expect(renderTable(docs(['read', 'delete']))).toEqual({
            selectable: true, edit: false, delete: true, deleteSelected: true, bulkEdit: false, inline: false,
        });
    });

    it('treats an insert-only login as unable to change existing rows', () => {
        expect(renderTable(docs(['read', 'create']))).toEqual({
            selectable: false, edit: false, delete: false, deleteSelected: false, bulkEdit: false, inline: false,
        });
        expect(screen.getByRole('note')).toHaveTextContent("Limited: your login can't edit or delete rows in this table.");
    });
});
