import { describe, it, expect, vi, beforeEach } from 'vitest';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { QueryClient, QueryClientProvider, useQuery } from '@tanstack/react-query';
import type { ReactNode } from 'react';
import { GraphQLRequestError, type GraphQLFetcher } from './common/fetcher';
import type { Column, Table } from './types/schema';

/**
 * Every editor view that updates a row, against a fake table that keeps the server's rule for
 * `concurrency-token: version`: an update without the version is refused, one with an old version
 * is a CONFLICT, and a saved row gets the next version. The same views run against the real
 * server in tests/BifrostQL.UI.E2E/tests/concurrency-token.spec.ts.
 */
const grid = vi.hoisted(() => ({ rows: [] as Record<string, unknown>[] }));
const schemaMock = vi.hoisted(() => ({ value: { loading: false, error: null, data: [] as unknown[], findTable: (): unknown => undefined } }));
vi.mock('./hooks/useSchema', async (importOriginal) => ({
    ...(await importOriginal<typeof import('./hooks/useSchema')>()),
    useSchema: () => schemaMock.value,
}));
vi.mock('./hooks/useDataTable', () => ({
    useDataTable: (_t: unknown, _i: unknown, _f: unknown, _c: unknown, onExpand: unknown) => ({
        columns: onExpand, sorting: [], columnFilters: [], pageIndex: 0, pageSize: 50, pageCount: 1, rows: grid.rows, loading: false, error: null,
    }),
}));
vi.mock('./components/data-table', () => ({
    DataTable: ({ columns, onCellCommit, onSaveAllEdits, pendingEdits, inlineEditableColumns }: {
        columns: (row: number, column: string) => void;
        onCellCommit?: (rowId: string, columnId: string, value: unknown) => void;
        onSaveAllEdits?: () => void;
        pendingEdits?: ReadonlyMap<string, unknown>;
        inlineEditableColumns?: ReadonlySet<string>;
    }) => (
        <div>
            {['1', '2'].map((id) => <button key={id} onClick={() => onCellCommit?.(id, 'name', `edit ${id}`)}>stage {id}</button>)}
            <button onClick={() => onSaveAllEdits?.()}>Save all</button>
            <button onClick={() => columns(0, 'name')}>expand name</button>
            <span data-testid="staged">{[...(pendingEdits?.keys() ?? [])].join(',')}</span>
            <span data-testid="editable">{[...(inlineEditableColumns ?? [])].join(',')}</span>
        </div>
    ),
}));

import { FetcherProvider } from './common/fetcher';
import { DataEditDialog, formEditColumns } from './data-edit';
import { TableView } from './table-view';
import { BulkEditDialog } from './components/bulk-edit-dialog';
import { FormRunnerView } from './components/form-runner';
import { PathProvider } from './lib/router';
import { isStaleRowError, tokenInput } from './lib/concurrency-token';
import { refreshTableData } from './lib/invalidate';
import { editorQueryKey, FETCHER_CACHE_SCOPE } from './lib/query-keys';
import type { FormDefinition } from './lib/form-definition';

const col = (name: string, paramType: string, over: Partial<Column> = {}): Column => ({
    dbName: name, graphQlName: name, name, label: name, paramType, dbType: paramType.startsWith('Int') ? 'int' : 'nvarchar',
    isPrimaryKey: false, isIdentity: false, isNullable: true, isReadOnly: false, metadata: {}, ...over,
});
const docs: Table = {
    dbName: 'docs', graphQlName: 'docs', name: 'docs', label: 'Docs', labelColumn: 'id', primaryKeys: ['id'],
    isEditable: true, metadata: {}, multiJoins: [], singleJoins: [],
    columns: [
        col('id', 'Int!', { isPrimaryKey: true, isIdentity: true, isNullable: false }),
        col('name', 'String'), col('note', 'String'),
        col('version', 'Int', { isConcurrencyToken: true }),
    ],
};

const docForm: FormDefinition = {
    table: 'docs', title: 'Doc', columns: 1,
    fields: ['id', 'name', 'note'].map((column) => ({ column, label: column, control: 'text' as const, readOnly: column === 'id', required: false, include: true })),
};

const refusal = (message: string, code: string) => new GraphQLRequestError([{ message, extensions: { code } }]);
const STALE = 'The concurrency token no longer matches — the row was modified or removed since it was read. Reload and retry.';

type Row = { id: number; name: string; note: string; version: number | null };
let rows: Row[];
let sent: Record<string, unknown>[];
let client: QueryClient;

function update(change: Record<string, unknown>) {
    sent.push(change);
    if (!('version' in change)) throw refusal("The update must include the concurrency token column 'version'.", 'INVALID_VALUE');
    const row = rows.find((r) => r.id === change.id);
    if (!row || row.version !== change.version) throw refusal(STALE, 'CONFLICT');
    return { ...row, ...change, version: (row.version ?? 0) + 1 };
}

const server = vi.fn(async (text: string, vars: Record<string, unknown> = {}) => {
    if (text.startsWith('mutation')) {
        const delta = vars.delta as { updated: Record<string, unknown>[] } | undefined;
        const written = (delta?.updated ?? [vars.detail as Record<string, unknown>]).map(update);
        rows = rows.map((r) => (written.find((w) => w.id === r.id) ?? r) as Row);
        return { docs: written.length };
    }
    // Only the selected columns come back, as from a server.
    const picked = /data \{([^}]*)\}/.exec(text)![1].trim().split(/\s+/);
    const pick = (r: Row) => Object.fromEntries(picked.map((c) => [c, r[c as keyof Row]]));
    if (text.includes('FormBrowse_')) return { docs: { total: rows.length, data: rows.slice(Number(vars.offset), Number(vars.offset) + 1).map(pick) } };
    const keys = new Set(Object.values(vars).map(String));
    return { value: { data: rows.filter((r) => keys.has(String(r.id))).map(pick) } };
});

/** Another client saves the row. */
function theirs(id: number, note = 'theirs') {
    rows = rows.map((r) => (r.id === id ? { ...r, note, version: (r.version ?? 0) + 1 } : r));
}

/** Rows on screen whose read fails once something has been saved: the connection drops after the save. */
function GridThatCannotReread() {
    const { data, error } = useQuery({
        queryKey: editorQueryKey(FETCHER_CACHE_SCOPE, 'tableData', 'grid'),
        queryFn: async () => {
            if (sent.length > 0) throw new Error('connection lost');
            return 'rows';
        },
    });
    return <output>{error ? 'rows not read' : data}</output>;
}

/** Nothing on screen says the save failed, or that somebody else changed the row. */
async function expectNoFailedSave() {
    await screen.findByText('rows not read');
    expect(document.body).not.toHaveTextContent(/save failed|someone else|nothing was saved/i);
    expect(screen.queryByRole('alert')).toBeNull();
}

function show(ui: ReactNode) {
    client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const wrap = (node: ReactNode) => (
        <QueryClientProvider client={client}>
            <FetcherProvider value={{ query: server } as unknown as GraphQLFetcher}>
                <PathProvider path="/docs">{node}</PathProvider>
            </FetcherProvider>
        </QueryClientProvider>
    );
    const view = render(wrap(ui));
    return { again: (node: ReactNode) => view.rerender(wrap(node)) };
}

beforeEach(() => {
    server.mockClear();
    sent = [];
    rows = [{ id: 1, name: 'one', note: 'n1', version: 5 }, { id: 2, name: 'two', note: 'n2', version: 8 }];
    grid.rows = rows;
    schemaMock.value = { loading: false, error: null, data: [docs], findTable: () => docs };
});

const press = (name: string | RegExp) => fireEvent.click(screen.getByRole('button', { name }));
const field = (id: string) => waitFor(() => {
    const el = document.getElementById(id) as HTMLInputElement | null;
    if (!el) throw new Error(`no field #${id} yet`);
    return el;
});

describe('the version an update sends', () => {
    it('is the value read, null included, and nothing for a row read without it', () => {
        expect(tokenInput(docs, { version: 5 })).toEqual({ version: 5 });
        expect(tokenInput(docs, { version: null })).toEqual({ version: null });
        expect(tokenInput(docs, { id: 1 })).toEqual({});
        expect(tokenInput({ columns: [col('version', 'Int')] }, { version: 5 })).toEqual({});
    });

    it('tells a changed row from a duplicate key, which has the same code', () => {
        expect(isStaleRowError(refusal(STALE, 'CONFLICT'))).toBe(true);
        expect(isStaleRowError(refusal('A record with this name already exists.', 'CONFLICT'))).toBe(false);
        expect(isStaleRowError(new Error(STALE))).toBe(false);
    });

    it('is a field on insert only', () => {
        expect(formEditColumns(docs, true).map((c) => c.name)).toContain('version');
        expect(formEditColumns(docs, false).map((c) => c.name)).not.toContain('version');
    });
});

describe('record dialog', () => {
    it('sends the opened version over a background read, keeps what was typed, and loads on request', async () => {
        const onClose = vi.fn();
        show(<DataEditDialog table="docs" editId="1" onClose={onClose} />);
        fireEvent.change(await field('name'), { target: { value: 'mine' } });
        theirs(1);
        await act(async () => { refreshTableData(client, FETCHER_CACHE_SCOPE, 'docs'); });
        await waitFor(() => expect(client.isFetching()).toBe(0));
        press('Save');

        const alert = await screen.findByRole('alert');
        expect(alert).toHaveTextContent(/Someone else changed or deleted this row/);
        expect(alert).not.toHaveTextContent(/concurrency/);
        expect(sent).toEqual([{ id: 1, name: 'mine', version: 5 }]);
        expect((await field('name')).value).toBe('mine');

        press('Load current row');
        await waitFor(async () => expect((await field('note')).value).toBe('theirs'));
        expect((await field('name')).value).toBe('one');
        expect(screen.queryByRole('alert')).toBeNull();
        fireEvent.change(await field('name'), { target: { value: 'again' } });
        press('Save');
        await waitFor(() => expect(onClose).toHaveBeenCalled());
        expect(rows[0]).toEqual({ id: 1, name: 'again', note: 'theirs', version: 7 });
    });

    it('closes once the grid behind it holds the new version', async () => {
        const reads: ((data: string) => void)[] = [];
        const Grid = () => (
            <output>{useQuery({
                queryKey: editorQueryKey(FETCHER_CACHE_SCOPE, 'tableData', 'grid'),
                queryFn: () => new Promise<string>((resolve) => { reads.push(resolve); }),
            }).data}</output>
        );
        const onClose = vi.fn();
        show(<><Grid /><DataEditDialog table="docs" editId="1" onClose={onClose} /></>);
        await act(async () => reads[0]('old rows'));
        fireEvent.change(await field('name'), { target: { value: 'mine' } });
        press('Save');
        await waitFor(() => expect(reads).toHaveLength(2));
        expect(rows[0].version).toBe(6);
        await act(async () => { await new Promise((resolve) => setTimeout(resolve, 50)); });
        expect(onClose).not.toHaveBeenCalled();
        await act(async () => reads[1]('new rows'));
        await waitFor(() => expect(onClose).toHaveBeenCalledTimes(1));
        expect(reads).toHaveLength(2);
    });

    it('keeps the form when the row to load is gone', async () => {
        show(<DataEditDialog table="docs" editId="1" onClose={() => {}} />);
        fireEvent.change(await field('name'), { target: { value: 'mine' } });
        rows = rows.slice(1);
        press('Save');
        await screen.findByRole('alert');
        press('Load current row');
        expect(await screen.findByText(/Could not load: the row was deleted/)).toBeInTheDocument();
        expect((await field('name')).value).toBe('mine');
    });
});

describe('cell edits', () => {
    it('send the version the first edit saw, and drop only the changed row on load', async () => {
        const { again } = show(<TableView table={docs} />);
        expect(screen.getByTestId('editable')).toHaveTextContent('name,note');
        press('stage 1');
        press('stage 2');
        // The grid reads the other writer's row before the user saves.
        theirs(1);
        grid.rows = rows;
        again(<TableView table={docs} />);
        press('Save all');

        const notice = await screen.findByRole('dialog');
        expect(notice).toHaveTextContent(/Someone else changed at least one of the rows you edited/);
        expect(sent).toContainEqual({ id: 1, name: 'edit 1', version: 5 });
        expect(screen.getByTestId('staged')).toHaveTextContent('1,2');
        fireEvent.click(within(notice).getByRole('button', { name: 'Load current rows' }));
        await waitFor(() => expect(screen.getByTestId('staged').textContent).toBe('2'));

        press('Save all');
        await waitFor(() => expect(screen.getByTestId('staged').textContent).toBe(''));
        expect(rows).toEqual([
            { id: 1, name: 'one', note: 'theirs', version: 6 },
            { id: 2, name: 'edit 2', note: 'n2', version: 9 },
        ]);
    });
});

describe('content panel', () => {
    it('sends the version of the text that was opened and can load the current one', async () => {
        const { again } = show(<TableView table={docs} />);
        press('expand name');
        fireEvent.click(await screen.findByRole('button', { name: 'Edit' }));
        fireEvent.change(screen.getByRole('textbox', { name: 'Edit name' }), { target: { value: 'long text' } });
        theirs(1);
        grid.rows = rows;
        again(<TableView table={docs} />);
        press('Save');
        expect(await screen.findByText(/Someone else changed or deleted this row/)).toBeInTheDocument();
        expect(sent).toEqual([{ id: 1, name: 'long text', version: 5 }]);
        expect(screen.getByRole('textbox', { name: 'Edit name' })).toHaveValue('long text');

        press('Load current row');
        fireEvent.click(await screen.findByRole('button', { name: 'Edit' }));
        fireEvent.change(screen.getByRole('textbox', { name: 'Edit name' }), { target: { value: 'second' } });
        press('Save');
        await waitFor(() => expect(rows[0]).toMatchObject({ name: 'second', note: 'theirs', version: 7 }));
    });
});

describe('bulk edit', () => {
    it('sends each row its shown version, and the current ones only after Load', async () => {
        const onClose = vi.fn();
        const shownRows = new Map(rows.map((r) => [String(r.id), { ...r }]));
        theirs(2);
        show(<BulkEditDialog table={docs} pks={[{ id: 1 }, { id: 2 }]} shownRows={shownRows} onClose={onClose} />);
        expect(screen.queryByLabelText('version')).toBeNull();
        fireEvent.click(screen.getByLabelText('name'));
        fireEvent.change(screen.getByRole('textbox', { name: 'New value for name' }), { target: { value: 'all' } });
        press('Apply to 2 rows');
        expect(await screen.findByRole('alert')).toHaveTextContent(/nothing was saved/);
        expect(sent).toEqual([{ id: 1, name: 'all', version: 5 }, { id: 2, name: 'all', version: 8 }]);

        press('Load current rows');
        await waitFor(() => expect(screen.queryByRole('alert')).toBeNull());
        expect(screen.getByRole('textbox', { name: 'New value for name' })).toHaveValue('all');
        expect(onClose).not.toHaveBeenCalled();
        press('Apply to 2 rows');
        await waitFor(() => expect(onClose).toHaveBeenCalled());
        expect(rows.map((r) => [r.name, r.version])).toEqual([['all', 6], ['all', 10]]);
    });
});

describe('form runner', () => {
    it('saves twice in a row, then refuses a draft kept over another change until Load', async () => {
        show(<FormRunnerView table={docs} definition={docForm} />);
        const name = await screen.findByLabelText('name');
        await waitFor(() => expect(name).toHaveValue('one'));
        for (const [value, version] of [['first', 6], ['second', 7]] as const) {
            fireEvent.change(name, { target: { value } });
            press('Save');
            await waitFor(() => expect(rows[0]).toMatchObject({ name: value, version }));
            await waitFor(() => expect(name).toBeEnabled());
        }

        fireEvent.change(name, { target: { value: 'mine' } });
        theirs(1);
        press('Refresh record');
        await waitFor(() => expect(client.isFetching()).toBe(0));
        press('Save');
        expect(await screen.findByRole('alert')).toHaveTextContent(/Someone else changed or deleted this row/);
        expect(sent.at(-1)).toEqual({ id: 1, name: 'mine', version: 7 });
        expect(name).toHaveValue('mine');

        press('Load current row');
        await waitFor(() => expect(screen.getByLabelText('note')).toHaveValue('theirs'));
        expect(name).toHaveValue('second');
        fireEvent.change(name, { target: { value: 'third' } });
        press('Save');
        await waitFor(() => expect(rows[0]).toMatchObject({ name: 'third', note: 'theirs', version: 9 }));
    });
});

describe('a save that went through, and a read after it that did not', () => {
    it('closes the record dialog', async () => {
        const onClose = vi.fn();
        show(<><GridThatCannotReread /><DataEditDialog table="docs" editId="1" onClose={onClose} /></>);
        await screen.findByText('rows');
        fireEvent.change(await field('name'), { target: { value: 'mine' } });
        press('Save');
        await waitFor(() => expect(onClose).toHaveBeenCalledTimes(1));
        await expectNoFailedSave();
        expect(rows[0]).toMatchObject({ name: 'mine', version: 6 });
    });

    it('clears the saved cell edits', async () => {
        show(<><GridThatCannotReread /><TableView table={docs} /></>);
        await screen.findByText('rows');
        press('stage 1');
        press('Save all');
        await waitFor(() => expect(screen.getByTestId('staged').textContent).toBe(''));
        await expectNoFailedSave();
        expect(rows[0]).toMatchObject({ name: 'edit 1', version: 6 });
    });

    it('closes the bulk edit', async () => {
        const onClose = vi.fn();
        const shownRows = new Map(rows.map((r) => [String(r.id), { ...r }]));
        show(<><GridThatCannotReread /><BulkEditDialog table={docs} pks={[{ id: 1 }, { id: 2 }]} shownRows={shownRows} onClose={onClose} /></>);
        await screen.findByText('rows');
        fireEvent.click(screen.getByLabelText('name'));
        fireEvent.change(screen.getByRole('textbox', { name: 'New value for name' }), { target: { value: 'all' } });
        press('Apply to 2 rows');
        await waitFor(() => expect(onClose).toHaveBeenCalledTimes(1));
        await expectNoFailedSave();
        expect(rows.map((r) => r.version)).toEqual([6, 9]);
    });

    it('says in the form that the record was not read, and takes no edit over the old version', async () => {
        show(<FormRunnerView table={docs} definition={docForm} />);
        const name = await screen.findByLabelText('name');
        await waitFor(() => expect(name).toHaveValue('one'));
        const answer = server.getMockImplementation()!;
        server.mockImplementation(async (text, vars) => {
            if (!text.startsWith('mutation') && sent.length > 0) throw new Error('connection lost');
            return answer(text, vars);
        });
        try {
            fireEvent.change(name, { target: { value: 'mine' } });
            press('Save');
            expect(await screen.findByText('Failed to load record: connection lost')).toBeInTheDocument();
            expect(screen.getAllByRole('alert')).toHaveLength(1);
            expect(rows[0]).toMatchObject({ name: 'mine', version: 6 });
            await waitFor(() => expect(client.isFetching()).toBe(0));
            expect(name).toHaveValue('mine');
            expect(name).toBeDisabled();
        } finally {
            server.mockImplementation(answer);
        }
        press('Refresh record');
        await waitFor(() => expect(name).toBeEnabled());
        fireEvent.change(name, { target: { value: 'next' } });
        press('Save');
        await waitFor(() => expect(rows[0]).toMatchObject({ name: 'next', version: 7 }));
    });
});
