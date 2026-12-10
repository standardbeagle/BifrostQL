import { describe, it, expect, vi, beforeAll } from 'vitest';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { useEffect, useState } from 'react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ColumnDef, ColumnFiltersState } from '@tanstack/react-table';
import { DataTable } from './data-table';
import type { FilterChip } from './filter-chips';
import { FetcherProvider, type GraphQLFetcher } from '../common/fetcher';
import type { DataTableFeatures } from '@/lib/table-features';
import type { Column, Table } from '@/types/schema';

function col(name: string, label: string, paramType: string, extra: Partial<Column> = {}): Column {
    return { name, graphQlName: name, dbName: name, label, paramType, dbType: '', isPrimaryKey: false, isIdentity: false, isNullable: true, isReadOnly: false, metadata: {}, ...extra } as Column;
}

const nameCol = col('name', 'Customer name', 'String', { dbType: 'nvarchar' });
const priceCol = col('unit_price', 'Unit price', 'Decimal', { dbType: 'money', scale: 4 });
const shippedCol = col('shipped_at', 'Shipped', 'DateTime', { dbType: 'datetime2' });
const customerCol = col('customer_id', 'Customer', 'Int', { dbType: 'int' });

const customers = {
    dbName: 'customers', graphQlName: 'customers', name: 'customers', label: 'Customers', labelColumn: 'name',
    primaryKeys: ['id'], isEditable: true, metadata: {}, multiJoins: [], singleJoins: [],
    columns: [col('id', 'Id', 'Int!', { isPrimaryKey: true }), col('name', 'Name', 'String')],
} as unknown as Table;

vi.mock('../hooks/useSchema', () => ({
    useSchema: () => ({ loading: false, error: null, data: [customers], findTable: (n: string) => (n === 'customers' ? customers : undefined) }),
}));

beforeAll(() => {
    const proto = HTMLElement.prototype as unknown as { showPopover?: () => void; hidePopover?: () => void };
    proto.showPopover ??= () => undefined;
    proto.hidePopover ??= () => undefined;
    (globalThis as unknown as { ResizeObserver: unknown }).ResizeObserver ??= class { observe() {} unobserve() {} disconnect() {} };
    Element.prototype.hasPointerCapture ??= () => false;
    Element.prototype.scrollIntoView ??= () => undefined;
});

type Row = Record<string, unknown>;

function columnDef(c: Column, extraMeta: Record<string, unknown> = {}): ColumnDef<DataTableFeatures, Row, unknown> {
    return {
        id: c.name,
        accessorKey: c.name,
        header: c.label,
        enableSorting: true,
        meta: { sortField: c.name, paramType: c.paramType, filterOperators: ['_eq', '_neq', '_contains', '_gt', '_gte', '_lt', '_lte', '_between', '_null'], column: c, ...extraMeta },
    };
}

const columns = [
    columnDef(nameCol),
    columnDef(priceCol),
    columnDef(shippedCol),
    columnDef(customerCol, { joinTable: 'customers', joinLabelColumn: 'name', joinFkColumn: 'id' }),
];

interface HarnessProps {
    initial: ColumnFiltersState;
    extra?: FilterChip[];
    onClearAll?: () => void;
    /** The rows and total a refetch lands with after the filters change. */
    after?: { rows: Row[]; total: number };
}

let landRows: () => void = () => undefined;

function Harness({ initial, extra, onClearAll, after }: HarnessProps) {
    const [filters, setFilters] = useState<ColumnFiltersState>(initial);
    const [result, setResult] = useState<{ rows: Row[]; total: number }>({ rows: [{ name: 'a' }, { name: 'b' }], total: 2 });
    const [fetching, setFetching] = useState(false);
    useEffect(() => {
        landRows = () => { setResult(after ?? { rows: [{ name: 'x' }], total: 1 }); setFetching(false); };
    }, [after]);
    return (
        <DataTable<Row>
            columns={columns}
            data={result.rows}
            totalRows={result.total}
            fetching={fetching}
            pageCount={1}
            pageIndex={0}
            pageSize={50}
            sorting={[]}
            columnFilters={filters}
            primaryKeys={[]}
            label="Orders"
            onSortingChange={() => undefined}
            onColumnFiltersChange={(next) => { setFilters(next); setFetching(true); }}
            onPageIndexChange={() => undefined}
            onPageSizeChange={() => undefined}
            filterChips={extra}
            onClearAllFilters={onClearAll}
        />
    );
}

function renderChips(props: HarnessProps, fetcher?: GraphQLFetcher) {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const query = fetcher ?? { query: vi.fn(async () => ({ values: { data: [] } })) as GraphQLFetcher['query'] };
    return render(
        <QueryClientProvider client={client}>
            <FetcherProvider value={query}>
                <Harness {...props} />
            </FetcherProvider>
        </QueryClientProvider>,
    );
}

const list = () => screen.getByRole('list', { name: 'Active filters' });

describe('filter chips', () => {
    it('shows one chip per active filter: display label, operator words, grid-formatted value', () => {
        renderChips({
            initial: [
                { id: 'name', value: { operator: '_contains', value: 'acme' } },
                { id: 'unit_price', value: { operator: '_gte', value: '5000.0000' } },
                { id: 'shipped_at', value: { operator: '_between', value: ['2026-05-01', '2026-05-11'] } },
                { id: 'unit_price_empty', value: { operator: '_eq', value: '' } },
            ],
        });
        const items = within(list()).getAllByRole('listitem');
        expect(items).toHaveLength(3);
        expect(items[0]).toHaveTextContent('Customer name contains acme');
        // money is decimal(19,4): the grid shows 5,000.00, and so does the chip.
        expect(items[1]).toHaveTextContent('Unit price greater or equal 5,000.00');
        expect(items[1]).not.toHaveTextContent('unit_price');
        // A date-only bound reads as the day, not midnight of it.
        const may11 = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium' }).format(new Date(2026, 4, 11));
        expect(items[2]).toHaveTextContent(`Shipped between`);
        expect(items[2]).toHaveTextContent(may11);
        expect(items[2]).not.toHaveTextContent('12:00');
    });

    it('names each remove button "Remove filter: <column> <op> <value>"', () => {
        renderChips({ initial: [{ id: 'unit_price', value: { operator: '_lt', value: 12 } }, { id: 'name', value: { operator: '_null', value: true } }] });
        expect(screen.getByRole('button', { name: 'Remove filter: Unit price less than 12.00' })).toBeInTheDocument();
        expect(screen.getByRole('button', { name: 'Remove filter: Customer name is null' })).toBeInTheDocument();
    });

    it('shows an FK filter value by its row label', async () => {
        const query = vi.fn(async () => ({ values: { data: [{ key: 7, label: 'Ashgrove School' }] } }));
        renderChips({ initial: [{ id: 'customer_id', value: { operator: '_eq', value: 7 } }] }, { query: query as GraphQLFetcher['query'] });
        expect(within(list()).getByRole('listitem')).toHaveTextContent('Customer is 7');
        expect(await screen.findByRole('button', { name: 'Remove filter: Customer is Ashgrove School' })).toBeInTheDocument();
        expect(query).toHaveBeenCalledWith(expect.stringContaining('customers'), { key: 7 }, expect.anything());
    });

    // T-07: a key no customer has read as a bare key, like a label still loading.
    it('marks an FK filter value no linked row has as matching nothing', async () => {
        const query = vi.fn(async () => ({ values: { data: [] } }));
        renderChips({ initial: [{ id: 'customer_id', value: { operator: '_eq', value: 17 } }] }, { query: query as GraphQLFetcher['query'] });
        // The remove button's name carries the key and the marker.
        expect(await screen.findByRole('button', { name: /^Remove filter: Customer is 17\b.*\(no matching Customers row\)$/ })).toBeInTheDocument();
        expect(within(list()).getByRole('listitem').querySelector('[data-unmatched-key]')).not.toBeNull();
    });

    it('removes one filter, moves focus to the next chip, and announces the new row count', async () => {
        renderChips({
            initial: [
                { id: 'name', value: { operator: '_contains', value: 'acme' } },
                { id: 'unit_price', value: { operator: '_gt', value: 1 } },
            ],
            after: { rows: [{ name: 'x' }], total: 1234 },
        });
        const status = screen.getByTestId('grid-notice');
        fireEvent.click(screen.getByRole('button', { name: 'Remove filter: Customer name contains acme' }));
        expect(within(list()).getAllByRole('listitem')).toHaveLength(1);
        expect(screen.getByRole('button', { name: 'Remove filter: Unit price greater than 1.00' })).toHaveFocus();
        // Not announced while the read is in flight: the old count is not the new one.
        expect(status.textContent).toBe('');
        act(() => landRows());
        await waitFor(() => expect(status).toHaveTextContent(`Filter removed. ${(1234).toLocaleString()} rows.`));
    });

    it('moves focus into the grid when the last chip goes', () => {
        renderChips({ initial: [{ id: 'name', value: { operator: '_eq', value: 'a' } }] });
        fireEvent.click(screen.getByRole('button', { name: 'Remove filter: Customer name equals a' }));
        expect(screen.queryByRole('list', { name: 'Active filters' })).not.toBeInTheDocument();
        expect(screen.getByRole('grid', { name: 'Orders' }).contains(document.activeElement)).toBe(true);
    });

    it('opens the column filter editor from the chip', async () => {
        renderChips({ initial: [{ id: 'name', value: { operator: '_contains', value: 'acme' } }] });
        const chip = screen.getByRole('button', { name: 'Edit filter: Customer name contains acme' });
        fireEvent.click(chip);
        const editor = await screen.findByRole('dialog', { name: 'Filter Customer name' });
        expect(within(editor).getByPlaceholderText('Filter value...')).toHaveValue('acme');
    });

    it('shows extra chips after the column chips; Clear all keeps the scope', () => {
        const removeSearch = vi.fn();
        const removeScope = vi.fn();
        const openSearch = vi.fn();
        const clearAll = vi.fn();
        renderChips({
            initial: [{ id: 'name', value: { operator: '_contains', value: 'a' } }],
            onClearAll: clearAll,
            extra: [
                { key: 'search', columnLabel: 'Customer name', operator: 'contains', value: 'zed', onRemove: removeSearch, onOpen: openSearch },
                { key: 'scope', columnLabel: 'Customer', operator: 'is', value: 'Ashgrove School', onRemove: removeScope, keepOnClearAll: true },
            ],
        });
        const items = within(list()).getAllByRole('listitem');
        expect(items).toHaveLength(3);
        expect(items[0]).toHaveTextContent('Customer name contains a');
        expect(items[1]).toHaveTextContent('Customer name contains zed');
        expect(items[2]).toHaveTextContent('Customer is Ashgrove School');
        fireEvent.click(screen.getByRole('button', { name: 'Edit filter: Customer name contains zed' }));
        expect(openSearch).toHaveBeenCalled();
        // The scope has no editor: its text is not a button.
        expect(screen.queryByRole('button', { name: /^Edit filter: Customer is/ })).not.toBeInTheDocument();
        fireEvent.click(screen.getByRole('button', { name: 'Remove filter: Customer is Ashgrove School' }));
        expect(removeScope).toHaveBeenCalledTimes(1);
        fireEvent.click(screen.getByRole('button', { name: /Clear all/ }));
        expect(clearAll).toHaveBeenCalledTimes(1);
        expect(removeSearch).not.toHaveBeenCalled();
    });

    it('Clear all defaults to clearing the column filters', () => {
        renderChips({ initial: [{ id: 'name', value: { operator: '_contains', value: 'a' } }, { id: 'unit_price', value: { operator: '_gt', value: 1 } }] });
        fireEvent.click(screen.getByRole('button', { name: /Clear all/ }));
        expect(screen.queryByRole('list', { name: 'Active filters' })).not.toBeInTheDocument();
    });
});
