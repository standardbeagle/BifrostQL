import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, fireEvent, waitFor, act } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { Column, Table } from './types/schema';

// The grid itself is not under test — stub it so the panel logic renders alone.
// The stub surfaces onVisualize so the shell-event contract stays testable.
vi.mock('./components/data-table', () => ({
    DataTable: ({ onVisualize }: { onVisualize?: () => void }) =>
        <div data-testid="grid">{onVisualize && <button onClick={onVisualize}>Visualize</button>}</div>,
}));
vi.mock('./data-edit', () => ({ DataEditDialog: () => null }));

const fetcherQuery = vi.fn();
// Partial mock: the editor's write hooks run on @bifrostql/react, whose
// BifrostProvider (FetcherProvider below) routes them through the same mock.
vi.mock('./common/fetcher', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./common/fetcher')>()),
  useFetcher: () => ({ query: fetcherQuery }),
}));
import { FetcherProvider, type GraphQLFetcher } from './common/fetcher';

// Controlled useDataTable: rows come from the mutable module-level `mockRows`
// (so a test can simulate a background refetch reordering/removing rows), and
// the onExpandContent callback is captured so tests can open the content panel
// exactly the way a grid cell does — by grid index.
let capturedExpand: ((rowIndex: number, columnName: string) => void) | undefined;
let mockRows: Record<string, unknown>[] = [];
let mockColumnFilters: Array<{ id: string; value: unknown }> = [];
vi.mock('./hooks/useDataTable', () => ({
    useDataTable: (
        _table: unknown,
        _id: unknown,
        _filterTable: unknown,
        _filterColumn: unknown,
        onExpandContent?: (rowIndex: number, columnName: string) => void,
    ) => {
        capturedExpand = onExpandContent;
        return {
            columns: [],
            sorting: [],
            columnFilters: mockColumnFilters,
            primaryKeys: [],
            pageIndex: 0,
            pageSize: 50,
            pageCount: 1,
            rows: mockRows,
            loading: false,
            error: null,
            onSortingChange: vi.fn(),
            onColumnFiltersChange: vi.fn(),
            onPageIndexChange: vi.fn(),
            onPageSizeChange: vi.fn(),
        };
    },
}));

import { TableView, markedRowId } from './table-view';
import { PathProvider } from './lib/router';

function makeColumn(overrides: Partial<Column> = {}): Column {
    return {
        dbName: 'col',
        graphQlName: 'col',
        name: 'col',
        label: 'Col',
        paramType: 'String',
        dbType: 'nvarchar',
        isPrimaryKey: false,
        isIdentity: false,
        isNullable: true,
        isReadOnly: false,
        metadata: {},
        ...overrides,
    };
}

const table: Table = {
    dbName: 'dbo.docs',
    graphQlName: 'docs',
    name: 'docs',
    label: 'Docs',
    labelColumn: 'name',
    primaryKeys: ['id'],
    isEditable: true,
    metadata: {},
    columns: [
        makeColumn({ name: 'id', label: 'Id', paramType: 'Int!', isPrimaryKey: true, isIdentity: true, isNullable: false }),
        makeColumn({ name: 'name', label: 'Name', paramType: 'String!', isNullable: false }),
        makeColumn({ name: 'note', label: 'Note' }), // nullable, editable — must NOT round-trip
        makeColumn({ name: 'doc', label: 'Doc', dbType: 'text' }), // the panel column
    ],
    multiJoins: [],
    singleJoins: [],
};

const rowA = { id: 1, name: 'Alpha', note: 'note-a', doc: 'hello A' };
const rowB = { id: 2, name: 'Beta', note: 'note-b', doc: 'hello B' };

function ui() {
    return <PathProvider path="/"><TableView table={table} /></PathProvider>;
}

function renderGrid() {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } });
    return render(<QueryClientProvider client={client}><FetcherProvider value={{ query: fetcherQuery } as unknown as GraphQLFetcher}>{ui()}</FetcherProvider></QueryClientProvider>);
}

async function openPanelAtIndex(index: number, column = 'doc') {
    act(() => capturedExpand!(index, column));
}

async function editAndSave(newValue: string) {
    fireEvent.click(await screen.findByRole('button', { name: 'Edit' }));
    fireEvent.change(screen.getByRole('textbox'), { target: { value: newValue } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
}

function mockSaveRoundTrip(freshRow: Record<string, unknown>) {
    fetcherQuery.mockImplementation((query: string) => {
        if (query.includes('GetSingleRow_')) {
            return Promise.resolve({ value: { data: [freshRow] } });
        }
        return Promise.resolve({ docs: 1 });
    });
}

describe('TableView content panel row identity (PK snapshot)', () => {
    beforeEach(() => {
        vi.clearAllMocks();
        capturedExpand = undefined;
        mockRows = [rowA, rowB];
    });

    it('saves to the PK-snapshotted row even after a refetch reorders the grid', async () => {
        const { rerender } = renderGrid();
        await openPanelAtIndex(0); // row A (id 1) at index 0
        expect(await screen.findByText('hello A')).toBeInTheDocument();

        // Background refetch reorders the page: index 0 is now row B.
        mockRows = [rowB, rowA];
        rerender(<QueryClientProvider client={new QueryClient()}><FetcherProvider value={{ query: fetcherQuery } as unknown as GraphQLFetcher}>{ui()}</FetcherProvider></QueryClientProvider>);

        // The panel follows the PK, not the index — still row A.
        expect(screen.getByText('hello A')).toBeInTheDocument();
        expect(screen.queryByText('hello B')).not.toBeInTheDocument();

        mockSaveRoundTrip({ name: 'Alpha', doc: 'hello A' });
        await editAndSave('edited A');

        await waitFor(() => expect(fetcherQuery).toHaveBeenCalledTimes(1));

        // The update targets row A's PK (id 1), not whatever row moved into
        // the opened grid index (row B, id 2).
        const [updateQuery, updateVars] = fetcherQuery.mock.calls[0] as [string, { detail: Record<string, unknown> }];
        expect(updateQuery).toContain('update: $detail');
        expect(updateVars.detail.id).toBe(1);
        expect(updateVars.detail.doc).toBe('edited A');
    });

    // H-34's sibling: the save echoed every NOT NULL column read back from
    // the row, writing back whatever the read could not carry exactly. An
    // update is sparse: the edited column and the key are the whole payload.
    it('sends only the edited column and the key, with no re-read', async () => {
        renderGrid();
        await openPanelAtIndex(0);
        expect(await screen.findByText('hello A')).toBeInTheDocument();

        mockSaveRoundTrip({ name: 'Alpha', doc: 'hello A' });
        await editAndSave('edited A');
        await waitFor(() => expect(fetcherQuery).toHaveBeenCalledTimes(1));

        const [updateQuery, updateVars] = fetcherQuery.mock.calls[0] as [string, { detail: Record<string, unknown> }];
        expect(updateQuery).toContain('update: $detail');
        expect(updateVars.detail).toEqual({ id: 1, doc: 'edited A' });
    });

    it('closes the panel when the snapshotted row is no longer on the page', async () => {
        const { rerender } = renderGrid();
        await openPanelAtIndex(0); // row A
        expect(await screen.findByText('hello A')).toBeInTheDocument();

        // Refetch drops row A entirely (deleted / filtered away).
        mockRows = [rowB];
        rerender(<QueryClientProvider client={new QueryClient()}><FetcherProvider value={{ query: fetcherQuery } as unknown as GraphQLFetcher}>{ui()}</FetcherProvider></QueryClientProvider>);

        await waitFor(() => expect(screen.queryByText('hello A')).not.toBeInTheDocument());
        // And it must not silently re-point at row B.
        expect(screen.queryByText('hello B')).not.toBeInTheDocument();
    });

    it('keeps an open edit when a refetch merely moves the row (reset key is PK-based)', async () => {
        const { rerender } = renderGrid();
        await openPanelAtIndex(0); // row A
        expect(await screen.findByText('hello A')).toBeInTheDocument();

        fireEvent.click(await screen.findByRole('button', { name: 'Edit' }));
        fireEvent.change(screen.getByRole('textbox'), { target: { value: 'in-progress edit' } });

        // Row A moves from index 0 to index 1 — same row, new position.
        mockRows = [rowB, rowA];
        rerender(<QueryClientProvider client={new QueryClient()}><FetcherProvider value={{ query: fetcherQuery } as unknown as GraphQLFetcher}>{ui()}</FetcherProvider></QueryClientProvider>);

        // The editor (and the unsaved text) survives the move.
        expect(screen.getByRole('textbox')).toHaveValue('in-progress edit');
    });
});

// The panel parsed the text back, so a JSON string "123" was saved as the number 123.
describe('TableView content panel on a JSON column', () => {
    it('sends the edited JSON text as it is', async () => {
        capturedExpand = undefined;
        mockRows = [{ id: 1, name: 'Alpha', doc: '122' }];
        mockSaveRoundTrip({});
        const json: Table = { ...table, columns: [...table.columns.slice(0, 3), makeColumn({ name: 'doc', label: 'Doc', paramType: 'JSON', dbType: 'jsonb' })] };
        const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
        render(<QueryClientProvider client={client}><FetcherProvider value={{ query: fetcherQuery } as unknown as GraphQLFetcher}><PathProvider path="/"><TableView table={json} /></PathProvider></FetcherProvider></QueryClientProvider>);
        await openPanelAtIndex(0);
        fetcherQuery.mockClear();
        await editAndSave('"123"');
        await waitFor(() => expect(fetcherQuery).toHaveBeenCalled());
        const [, vars] = fetcherQuery.mock.calls[0] as [string, { detail: Record<string, unknown> }];
        expect(vars.detail.doc).toBe('"123"');
    });
});

describe('TableView Visualize shell event', () => {
    it('dispatches the schema-generated TableFilter<table>Input type name with the active filter', () => {
        // The event is the cross-package contract with the workbench shell: the
        // filterType string is interpolated into the chart's aggregate document,
        // so a guessed name ("docsFilter", the shipped bug) makes every FILTERED
        // Visualize fail server-side with an unknown-type error.
        // The filter is the grid's own `$filter` value (gridFilterInput), keyed
        // by the column name the filter carries (the schema's graphQlName).
        mockColumnFilters = [{ id: 'name', value: { operator: '_eq', value: 'Alpha' } }];
        try {
            renderGrid();
            const events: Array<Record<string, unknown>> = [];
            const listen = (event: Event) => events.push((event as CustomEvent).detail);
            window.addEventListener('bifrostql:visualize', listen);
            fireEvent.click(screen.getByRole('button', { name: 'Visualize' }));
            window.removeEventListener('bifrostql:visualize', listen);

            expect(events).toEqual([{
                table: 'docs',
                filter: { name: { _eq: 'Alpha' } },
                filterType: 'TableFilterdocsInput',
            }]);
        } finally {
            mockColumnFilters = [];
        }
    });
});

// H-41: Next row moved the content panel to another row with no sign in the
// grid of which row it showed. While the panel is open, its row is the marked one.
describe('markedRowId', () => {
    const enrollment = { primaryKeys: ['course_code', 'year'] };
    it('marks the row the content panel shows, by its composite key', () => {
        expect(markedRowId({ course_code: 'BIO101', year: 2026, grade: 'A' }, enrollment, 3, 'CHM200::2025'))
            .toBe('BIO101::2026');
    });
    it('keeps the selected row when no panel is open', () => {
        expect(markedRowId(undefined, enrollment, -1, 'CHM200::2025')).toBe('CHM200::2025');
    });
});

// A large value takes seconds to fetch, and nothing showed until it arrived.
describe('TableView content panel while a large value loads', () => {
    it('opens the panel with a loading state', async () => {
        capturedExpand = undefined;
        mockRows = [{ id: 1, name: 'Alpha' }];
        fetcherQuery.mockImplementation(() => new Promise(() => {}));
        const big: Table = { ...table, columns: [...table.columns.slice(0, 2), makeColumn({ name: 'blob', label: 'Blob', dbType: 'varbinary(max)' })] };
        const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
        render(<QueryClientProvider client={client}><FetcherProvider value={{ query: fetcherQuery } as unknown as GraphQLFetcher}><PathProvider path="/"><TableView table={big} /></PathProvider></FetcherProvider></QueryClientProvider>);
        await openPanelAtIndex(0, 'blob');
        expect(await screen.findByText('Loading content…')).toBeInTheDocument();
        // Nothing to copy or edit yet, and no size or "empty" claim.
        expect(screen.queryByRole('button', { name: 'Copy' })).toBeNull();
        expect(screen.queryByText(/0 bytes/)).toBeNull();
    });
});
