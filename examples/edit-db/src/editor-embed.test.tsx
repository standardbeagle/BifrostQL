import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { render, screen, fireEvent, waitFor, within, act } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { useState } from 'react';
import { DB_SCHEMA_QUERY } from '@bifrostql/react';
import { Editor } from './editor';
import type { GraphQLFetcher } from './common/fetcher';

/** What a host that embeds `<Editor>` in its own page sees. */
const column = (name: string, isPrimaryKey = false) => ({
    dbName: name, graphQlName: name, paramType: 'Int!', dbType: 'int',
    isPrimaryKey, isIdentity: false, isNullable: false, isReadOnly: false, isLargeValue: false,
    readable: true, writable: true, required: true, inputType: null, metadata: [],
});

const join = (destinationTable: string, sourceColumn: string, destinationColumn: string) => ({
    name: destinationTable, fieldName: destinationTable, sourceColumnNames: [sourceColumn],
    destinationTable, destinationColumnNames: [destinationColumn],
});

const table = (name: string, columns: ReturnType<typeof column>[], joins: { singleJoins?: ReturnType<typeof join>[]; multiJoins?: ReturnType<typeof join>[] } = {}) => ({
    schema: 'dbo', dbName: name, graphQlName: name, labelColumn: 'id', primaryKeys: ['id'], isEditable: true,
    allowedActions: ['read', 'create', 'update', 'delete'], metadata: [], columns,
    singleJoins: joins.singleJoins ?? [], multiJoins: joins.multiJoins ?? [], manyToManyJoins: [], indexes: [],
});

const schema = {
    _maxQueryRows: 5000,
    _dbSchema: [
        table('customers', [column('id', true)]),
        table('orders', [column('id', true), column('customer_id')], {
            singleJoins: [join('customers', 'customer_id', 'id')],
            multiJoins: [join('order_items', 'id', 'order_id')],
        }),
        table('order_items', [column('id', true), column('order_id')], {
            singleJoins: [join('orders', 'order_id', 'id')],
        }),
    ],
};

// jsdom has no ResizeObserver; the grid's fit-to-height sizing only needs one to exist.
class NoopResizeObserver {
    observe() {}
    unobserve() {}
    disconnect() {}
}

function fakeFetcher() {
    const reads: string[] = [];
    const query = vi.fn(async (text: string) => {
        if (text === DB_SCHEMA_QUERY) return schema;
        reads.push(text);
        if (text.includes('GetRowsByPk_orders')) return { value: { data: [{ link0: { total: 2 } }] } };
        if (text.startsWith('query Getorders')) {
            return { orders: { data: [{ id: 7, customer_id: 1, customers: { id: 1 }, order_items: { total: 2, data: [{ id: 1 }, { id: 2 }] } }], total: 1, offset: 0, limit: 50 } };
        }
        return {};
    });
    return { fetcher: { query } as unknown as GraphQLFetcher, reads };
}

beforeEach(() => vi.stubGlobal('ResizeObserver', NoopResizeObserver));
afterEach(() => vi.unstubAllGlobals());

// The --ui-* tokens only take effect where an element paints with them: a host
// page with `class="dark"` and no colours of its own got near-white text on white.
describe('Editor colours', () => {
    const painted = ['bg-background', 'text-foreground'];

    it('paints its own root with the theme background and foreground', async () => {
        render(<Editor fetcher={fakeFetcher().fetcher} />);
        const main = await screen.findByRole('main');
        expect(main.parentElement).toHaveClass(...painted);
    });

    it('paints them while the schema is loading', () => {
        const never = { query: vi.fn(() => new Promise(() => {})) } as unknown as GraphQLFetcher;
        render(<Editor fetcher={never} />);
        expect(screen.getByText('Connecting to database...').parentElement).toHaveClass(...painted);
    });

    it('paints them on a failed schema load', async () => {
        const failing = { query: vi.fn(async () => { throw new Error('no database'); }) } as unknown as GraphQLFetcher;
        render(<Editor fetcher={failing} />);
        const alert = await screen.findByRole('alert', {}, { timeout: 10000 });
        expect(alert.parentElement).toHaveClass(...painted);
    });
});

describe('Editor onLocate', () => {
    /**
     * A host with its own history whose callback gets a new identity whenever
     * its location changes, as react-router's `navigate` does.
     */
    let hostBack: () => void;
    let hostPath = '';
    const reports = vi.fn();
    function Host({ fetcher }: { fetcher: GraphQLFetcher }) {
        const [history, setHistory] = useState(['/']);
        const current = history[history.length - 1];
        hostPath = current;
        hostBack = () => setHistory((h) => h.slice(0, -1));
        const onLocate = (path: string) => {
            reports(current, path);
            setHistory((h) => (h[h.length - 1] === path ? h : [...h, path]));
        };
        return <Editor fetcher={fetcher} onLocate={onLocate} />;
    }

    it('reports the first location and each change once, so the host\'s Back is not undone', async () => {
        reports.mockClear();
        render(<Host fetcher={fakeFetcher().fetcher} />);
        await screen.findByRole('main');
        expect(reports.mock.calls.map((c) => c[1])).toEqual(['/']);

        fireEvent.click(within(screen.getByRole('navigation', { name: 'Tables' })).getByRole('link', { name: /^orders$/i }));
        await waitFor(() => expect(hostPath).toBe('/orders'));

        act(() => hostBack());

        expect(hostPath).toBe('/');
        expect(reports.mock.calls.map((c) => c[1])).toEqual(['/', '/orders']);
    });

    it('calls the newest callback on the next change', async () => {
        const first = vi.fn();
        const second = vi.fn();
        const { fetcher } = fakeFetcher();
        const { rerender } = render(<Editor fetcher={fetcher} onLocate={first} />);
        await screen.findByRole('main');
        rerender(<Editor fetcher={fetcher} onLocate={second} />);

        fireEvent.click(within(screen.getByRole('navigation', { name: 'Tables' })).getByRole('link', { name: /^orders$/i }));

        await waitFor(() => expect(second).toHaveBeenCalledWith('/orders'));
        expect(second).toHaveBeenCalledTimes(1);
        expect(first.mock.calls).toEqual([['/']]);
    });
});

// `tables` chooses what the editor shows. It is not access control.
describe('Editor tables allow-list', () => {
    it('shows no child column for a table that is not listed, and does not read it', async () => {
        const { fetcher, reads } = fakeFetcher();
        render(<Editor fetcher={fetcher} uiPath="/orders" tables={['customers', 'orders']} />);
        const grid = await screen.findByRole('grid');
        await within(grid).findByText('7');

        expect(within(grid).queryByRole('columnheader', { name: /order.items/i })).toBeNull();
        expect(grid.querySelector('a[href*="order_items"]')).toBeNull();
        const gridReads = reads.filter((q) => q.startsWith('query Getorders'));
        expect(gridReads.length).toBeGreaterThan(0);
        expect(gridReads.filter((q) => q.includes('order_items'))).toEqual([]);
        // The shown table's own foreign key still reads its linked row.
        expect(gridReads[0]).toMatch(/customer_id customers/);
    });

    it('still says what a delete reaches in a table that is not listed', async () => {
        const { fetcher } = fakeFetcher();
        render(<Editor fetcher={fetcher} uiPath="/orders" tables={['customers', 'orders']} />);
        const grid = await screen.findByRole('grid');
        await within(grid).findByText('7');

        // The row's Delete key; its hover toolbar needs a pointer jsdom does not have.
        fireEvent.keyDown(within(grid).getByText('7').closest('tr')!, { key: 'Delete' });

        const confirm = await screen.findByRole('dialog');
        await waitFor(() => expect(confirm).toHaveTextContent('order_items'));
    });
});
