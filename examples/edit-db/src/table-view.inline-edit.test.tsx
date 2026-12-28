import { describe, it, expect, vi } from 'vitest';
import { render, screen, fireEvent } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { Column, Table } from './types/schema';

// UI-003: staged inline edits were dropped without a prompt when the sidebar
// switched tables. The grid stub stages one cell edit the way a committed cell
// editor does (onCellCommit), and a Link stands in for the sidebar entry.
vi.mock('./components/data-table', () => ({
    DataTable: ({ onCellCommit, pendingEdits, validateCell, inlineNullableColumns }: {
        onCellCommit?: (rowId: string, columnId: string, value: unknown) => void;
        pendingEdits?: ReadonlyMap<string, unknown>;
        inlineNullableColumns?: ReadonlySet<string>;
        validateCell?: (rowId: string, columnId: string, value: unknown) => string | undefined;
    }) => (
        <div data-testid="grid">
            {['qty:3.7', 'qty:abc', 'qty:7', 'price:12,50abc', 'price:12.5', 'name:', 'name:Alpha'].map((probe) => {
                const [col, value] = probe.split(':');
                return <span key={probe} data-testid={`validate-${probe}`}>{validateCell?.('1', col, value) ?? 'ok'}</span>;
            })}
            <button onClick={() => onCellCommit?.('1', 'name', 'Edited')}>stage edit</button>
            <button onClick={() => onCellCommit?.('1', 'price', '')}>clear price</button>
            <span data-testid="staged">{JSON.stringify([...(pendingEdits ?? new Map())])}</span>
            <span data-testid="nullable">{[...(inlineNullableColumns ?? [])].join(',')}</span>
            <span data-testid="pending">{pendingEdits?.size ?? 0}</span>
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

const rows = [{ id: 1, name: 'Alpha', qty: 2, price: 1.5 }];
vi.mock('./hooks/useDataTable', () => ({
    useDataTable: () => ({
        columns: [], sorting: [], columnFilters: [], primaryKeys: ['id'],
        pageIndex: 0, pageSize: 50, pageCount: 1, rows, loading: false, error: null,
        onSortingChange: vi.fn(), onColumnFiltersChange: vi.fn(), onPageIndexChange: vi.fn(), onPageSizeChange: vi.fn(),
    }),
}));

import { TableView } from './table-view';
import { Link, PathProvider, usePath } from './lib/router';
import { UnsavedEditsProvider } from './hooks/useUnsavedEdits';
import { NavigationGuard } from './components/navigation-guard';

const column = (over: Partial<Column>): Column => ({
    dbName: 'c', graphQlName: 'c', name: 'c', label: 'C', paramType: 'String!', dbType: 'nvarchar',
    isPrimaryKey: false, isIdentity: false, isNullable: false, isReadOnly: false, metadata: {}, ...over,
});

const docs: Table = {
    dbName: 'docs', graphQlName: 'docs', name: 'docs', label: 'Docs', labelColumn: 'name',
    primaryKeys: ['id'], isEditable: true, metadata: {}, multiJoins: [], singleJoins: [],
    columns: [
        column({ name: 'id', graphQlName: 'id', dbName: 'id', label: 'Id', paramType: 'Int!', isPrimaryKey: true, isIdentity: true }),
        column({ name: 'name', graphQlName: 'name', dbName: 'name', label: 'Name' }),
        column({ name: 'qty', graphQlName: 'qty', dbName: 'qty', label: 'Qty', paramType: 'Int!', dbType: 'int' }),
        column({ name: 'price', graphQlName: 'price', dbName: 'price', label: 'Price', paramType: 'Float', dbType: 'real', isNullable: true }),
    ],
};

function Where() {
    return <span data-testid="path">{usePath()}</span>;
}

function renderAt(path: string, onUnsavedChange?: (dirty: boolean) => void) {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    return render(
        <QueryClientProvider client={client}>
            <FetcherProvider value={{ query: fetcherQuery } as unknown as GraphQLFetcher}>
                <UnsavedEditsProvider onChange={onUnsavedChange}>
                    <PathProvider path={path}>
                        {/* The editor asks before a held navigation; the router itself renders nothing. */}
                        <NavigationGuard />
                        <Link to="/customers">Customers</Link>
                        <Link to="/docs?sort=name">Sort docs</Link>
                        <Where />
                        <TableView table={docs} />
                    </PathProvider>
                </UnsavedEditsProvider>
            </FetcherProvider>
        </QueryClientProvider>,
    );
}

// UI-004: the grid checks an inline edit against the column before staging it.
describe('TableView inline edit validation', () => {
    it('refuses what the column cannot take and passes what it can', () => {
        renderAt('/docs');
        expect(screen.getByTestId('validate-qty:3.7')).toHaveTextContent(/whole number/);
        expect(screen.getByTestId('validate-qty:abc')).toHaveTextContent(/^Qty /);
        expect(screen.getByTestId('validate-qty:7')).toHaveTextContent('ok');
        expect(screen.getByTestId('validate-price:12,50abc')).toHaveTextContent(/number/);
        expect(screen.getByTestId('validate-price:12.5')).toHaveTextContent('ok');
        expect(screen.getByTestId('validate-name:')).toHaveTextContent(/required/);
        // The stored value is never refused (it un-stages the cell).
        expect(screen.getByTestId('validate-name:Alpha')).toHaveTextContent('ok');
    });
});

// UI-010: a nullable number had no "Set NULL" inline, and clearing it staged
// '' (a date or number column refuses that on Save all).
describe('TableView inline NULL for numbers', () => {
    it('offers Set NULL on a nullable number and stages a cleared one as null', () => {
        renderAt('/docs');
        expect(screen.getByTestId('nullable').textContent!.split(',')).toContain('price');
        fireEvent.click(screen.getByRole('button', { name: 'clear price' }));
        expect(screen.getByTestId('staged')).toHaveTextContent('[["1",{"price":null}]]');
    });
});

describe('TableView staged edits and navigation', () => {
    it('asks before a table switch drops staged edits, and stays on Keep editing', async () => {
        renderAt('/docs');
        fireEvent.click(screen.getByRole('button', { name: 'stage edit' }));
        expect(screen.getByTestId('pending')).toHaveTextContent('1');

        fireEvent.click(screen.getByRole('link', { name: 'Customers' }));
        expect(screen.getByTestId('path')).toHaveTextContent('/docs');
        expect(await screen.findByText('Discard unsaved changes?')).toBeInTheDocument();
        expect(screen.getByText(/1 row has unsaved cell edits in Docs/)).toBeInTheDocument();

        fireEvent.click(screen.getByRole('button', { name: 'Keep editing' }));
        expect(screen.getByTestId('path')).toHaveTextContent('/docs');
        expect(screen.getByTestId('pending')).toHaveTextContent('1');
    });

    it('leaves after Discard', async () => {
        renderAt('/docs');
        fireEvent.click(screen.getByRole('button', { name: 'stage edit' }));
        fireEvent.click(screen.getByRole('link', { name: 'Customers' }));
        fireEvent.click(await screen.findByRole('button', { name: 'Discard' }));
        expect(screen.getByTestId('path')).toHaveTextContent('/customers');
    });

    it('lets a move within the table through, and any move with nothing staged', () => {
        renderAt('/docs');
        fireEvent.click(screen.getByRole('link', { name: 'Customers' }));
        expect(screen.getByTestId('path')).toHaveTextContent('/customers');
    });

    it('does not ask for a move that stays on the table', () => {
        renderAt('/docs');
        fireEvent.click(screen.getByRole('button', { name: 'stage edit' }));
        fireEvent.click(screen.getByRole('link', { name: 'Sort docs' }));
        expect(screen.getByTestId('path')).toHaveTextContent('/docs?sort=name');
        expect(screen.queryByText('Discard unsaved changes?')).not.toBeInTheDocument();
    });
});

// UI-003/UI-051 leftover: the desktop shell's Disconnect, About and transport
// toggle drop the whole editor, so the grid tells the host (Editor's
// onUnsavedChange) while it holds staged edits.
describe('TableView reports staged edits to the host', () => {
    it('reports dirty once, on the first staged edit', () => {
        const onUnsavedChange = vi.fn();
        renderAt('/docs', onUnsavedChange);
        expect(onUnsavedChange).not.toHaveBeenCalled();
        fireEvent.click(screen.getByRole('button', { name: 'stage edit' }));
        expect(onUnsavedChange).toHaveBeenLastCalledWith(true);
        fireEvent.click(screen.getByRole('button', { name: 'clear price' }));
        expect(onUnsavedChange).toHaveBeenCalledTimes(1);
    });

    it('withdraws the report when the grid unmounts', () => {
        const onUnsavedChange = vi.fn();
        const { unmount } = renderAt('/docs', onUnsavedChange);
        fireEvent.click(screen.getByRole('button', { name: 'stage edit' }));
        unmount();
        expect(onUnsavedChange.mock.calls).toEqual([[true], [false]]);
    });
});
