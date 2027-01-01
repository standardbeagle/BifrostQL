import { describe, it, expect, vi, beforeEach } from 'vitest';
import { renderHook, waitFor, act } from '@testing-library/react';
import { createElement, type ReactNode } from 'react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { Column, SchemaContextValue, Table } from '../types/schema';

// The URL, schema and transport are the hook's boundaries; everything between
// them (query builders, filter parsing, grouping) is the real code.
let currentQuery = '';
const navigate = vi.fn();
vi.mock('../lib/router', () => ({
    useSearchParams: () => ({ search: new URLSearchParams(currentQuery), hash: '' }),
    useNavigate: () => navigate,
    Link: () => null,
}));
let schema: SchemaContextValue;
vi.mock('./useSchema', () => ({ useSchema: () => schema }));
const query = vi.fn();
vi.mock('../common/fetcher', () => ({ useFetcher: () => ({ query }) }));

import { useDataTable } from './useDataTable';
import { serializeColumnFilters } from '../lib/query-builder';

const col = (name: string, paramType: string, opts: Partial<Column> = {}): Column => ({
    dbName: name, graphQlName: name, name, label: name, paramType,
    dbType: paramType.startsWith('Int') ? 'int' : 'nvarchar',
    isPrimaryKey: false, isIdentity: false, isNullable: true, isReadOnly: false, metadata: {}, ...opts,
});
const tbl = (name: string, columns: Column[], extra: Partial<Table> = {}): Table => ({
    dbName: name, graphQlName: name, name, label: name, labelColumn: 'id', primaryKeys: ['id'],
    isEditable: true, metadata: {}, columns, multiJoins: [], singleJoins: [], ...extra,
});

const orders = tbl('orders', [col('id', 'Int!', { isPrimaryKey: true }), col('customer_id', 'Int'), col('status', 'String')]);
const customers = tbl('customers', [col('id', 'Int!', { isPrimaryKey: true }), col('region', 'String')], {
    multiJoins: [{ name: 'orders', fieldName: 'orders', sourceColumnNames: ['id'], destinationTable: 'orders', destinationColumnNames: ['customer_id'] }],
});

function wrapper({ children }: { children: ReactNode }) {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    return createElement(QueryClientProvider, { client }, children);
}

beforeEach(() => {
    vi.clearAllMocks();
    schema = { loading: false, error: null, data: [customers, orders], findTable: (n) => [customers, orders].find((t) => t.name === n), maxQueryRows: 10_000 };
    query.mockResolvedValue({ orders: { total: 0, data: [] } });
});

describe('useDataTable drill grid filter scope', () => {
    it("ignores the main grid's URL filters and grouping", async () => {
        // The main grid (customers) has a header filter, a column filter and a
        // grouping on `region` — none of which exists on the child table.
        currentQuery = new URLSearchParams({
            filter: '["region", "_eq", "west", "String"]',
            cf: serializeColumnFilters([{ id: 'region', value: { operator: '_eq', value: 'west' } }]),
            gb: 'status',
        }).toString();
        const { result } = renderHook(() => useDataTable(orders, '7', 'customers'), { wrapper });

        await waitFor(() => expect(query).toHaveBeenCalled());
        expect(result.current.error).toBeNull();
        expect(result.current.grouping).toBeNull();
        for (const [text] of query.mock.calls) {
            expect(text).not.toContain('Aggregate');
            expect(text).not.toContain('region');
        }
    });

    it('keeps its own column filters out of the URL and applies them inside the drill', async () => {
        currentQuery = '';
        const { result } = renderHook(() => useDataTable(orders, '7', 'customers'), { wrapper });
        await waitFor(() => expect(query).toHaveBeenCalled());

        act(() => result.current.onColumnFiltersChange([{ id: 'status', value: { operator: '_eq', value: 'open' } }]));

        expect(navigate).not.toHaveBeenCalled();
        await waitFor(() => expect(query.mock.calls.some(([text]) => String(text).includes('$filter: TableFilterordersInput'))).toBe(true));
        const [text, variables] = query.mock.calls.find(([t]) => String(t).includes('$filter: TableFilterordersInput'))!;
        expect(text).toContain('{and: [{ customer_id: { _eq: $id } }, $filter]}');
        expect(variables).toMatchObject({ id: 7, filter: { status: { _eq: 'open' } } });
        expect(result.current.columnFilters).toEqual([{ id: 'status', value: { operator: '_eq', value: 'open' } }]);
    });
});

describe('useDataTable grouping identity', () => {
    it('returns the same grouping object across re-renders with unchanged inputs', async () => {
        // The grouped summary and grid read this object; a fresh one (and a fresh
        // memberRequest closure) per render re-rendered them on every parent render.
        currentQuery = new URLSearchParams({ gb: 'status' }).toString();
        const { result, rerender } = renderHook(() => useDataTable(orders), { wrapper });
        await waitFor(() => expect(result.current.grouping?.loading).toBe(false));
        const first = result.current.grouping;
        expect(first).not.toBeNull();
        rerender();
        expect(result.current.grouping).toBe(first);
        expect(result.current.grouping?.memberRequest).toBe(first?.memberRequest);
    });
});

describe('useDataTable page sizing (UI-028)', () => {
    it('with waitForPageSize, sends no read until the grid reports its size, then one read at that size', async () => {
        currentQuery = '';
        const { result } = renderHook(
            () => useDataTable(orders, undefined, undefined, undefined, undefined, undefined, { waitForPageSize: true }),
            { wrapper });

        // Waiting for the size counts as loading, and nothing goes out at the 50-row default.
        expect(result.current.loading).toBe(true);
        await new Promise((resolve) => setTimeout(resolve, 20));
        expect(query).not.toHaveBeenCalled();

        act(() => result.current.onPageSizeChange(12));

        await waitFor(() => expect(query).toHaveBeenCalledTimes(1));
        expect(query.mock.calls[0][1]).toMatchObject({ limit: 12, offset: 0 });
        await waitFor(() => expect(result.current.loading).toBe(false));
        expect(query).toHaveBeenCalledTimes(1);
    });

    it('without it, reads at once at the default size', async () => {
        currentQuery = '';
        renderHook(() => useDataTable(orders), { wrapper });
        await waitFor(() => expect(query).toHaveBeenCalledTimes(1));
        expect(query.mock.calls[0][1]).toMatchObject({ limit: 50 });
    });
});

// G-20: the main grid's sort lives in the URL and every key reaches the server.
describe('useDataTable multi-column sort', () => {
    it('reads the URL sort and sends every key, in order, as the query sort', async () => {
        currentQuery = new URLSearchParams({ sort: 'status:desc,customer_id:asc' }).toString();
        const { result } = renderHook(() => useDataTable(orders), { wrapper });
        await waitFor(() => expect(query).toHaveBeenCalled());
        expect(query.mock.calls[0][1]).toMatchObject({ sort: ['status_desc', 'customer_id_asc'] });
        expect(result.current.sorting).toEqual([{ id: 'status', desc: true }, { id: 'customer_id', desc: false }]);
    });

    it('drops a URL sort key naming no column of the table', async () => {
        currentQuery = new URLSearchParams({ sort: 'nope:asc,status:asc' }).toString();
        renderHook(() => useDataTable(orders), { wrapper });
        await waitFor(() => expect(query).toHaveBeenCalled());
        expect(query.mock.calls[0][1]).toMatchObject({ sort: ['status_asc'] });
    });

    it('writes a sort change to the URL, keeping the other parameters', async () => {
        currentQuery = new URLSearchParams({ filter: 'x' }).toString();
        const { result } = renderHook(() => useDataTable(orders), { wrapper });
        act(() => result.current.onSortingChange([{ id: 'status', desc: true }, { id: 'id', desc: false }]));
        expect(navigate).toHaveBeenCalledWith('?filter=x&sort=status%3Adesc%2Cid%3Aasc');
        act(() => result.current.onSortingChange([]));
        expect(navigate).toHaveBeenLastCalledWith('?filter=x');
    });

    it('keeps a drill grid sort out of the URL', async () => {
        currentQuery = new URLSearchParams({ sort: 'region:asc' }).toString();
        const { result } = renderHook(() => useDataTable(orders, '7', 'customers'), { wrapper });
        await waitFor(() => expect(query).toHaveBeenCalled());
        expect(result.current.sorting).toEqual([]);
        act(() => result.current.onSortingChange([{ id: 'status', desc: false }, { id: 'id', desc: true }]));
        expect(navigate).not.toHaveBeenCalled();
        await waitFor(() => expect(query.mock.calls.some(([, v]) => JSON.stringify(v.sort) === '["status_asc","id_desc"]')).toBe(true));
    });
});

// G-08: the server returns at most _maxQueryRows rows; the page size never asks for more.
describe('useDataTable page size under the row ceiling', () => {
    it('clamps a page size above the ceiling to the ceiling', async () => {
        currentQuery = '';
        schema = { ...schema, maxQueryRows: 300 };
        const { result } = renderHook(() => useDataTable(orders), { wrapper });
        act(() => result.current.onPageSizeChange(1000));
        expect(result.current.pageSize).toBe(300);
        await waitFor(() => expect(query.mock.calls.some(([, v]) => v.limit === 300)).toBe(true));
        expect(query.mock.calls.some(([, v]) => v.limit === 1000)).toBe(false);
    });

    it('keeps a page size under the ceiling', () => {
        currentQuery = '';
        const { result } = renderHook(() => useDataTable(orders), { wrapper });
        act(() => result.current.onPageSizeChange(1000));
        expect(result.current.pageSize).toBe(1000);
    });
});

describe('useDataTable filter chip removal', () => {
    const cf = serializeColumnFilters([{ id: 'status', value: { operator: '_eq', value: 'open' } }]);
    const filter = '["status","_contains","op","String"]';

    it('removes the quick search alone, keeping the column filters and other params', async () => {
        currentQuery = new URLSearchParams({ filter, cf, gb: 'status' }).toString();
        const { result } = renderHook(() => useDataTable(orders), { wrapper });
        await waitFor(() => expect(query).toHaveBeenCalled());

        act(() => result.current.onClearQuickSearch());

        const url = new URLSearchParams(String(navigate.mock.calls.at(-1)?.[0]).slice(1));
        expect(url.get('filter')).toBeNull();
        expect(url.get('cf')).toBe(cf);
        expect(url.get('gb')).toBe('status');
    });

    it('"Clear all" drops column filters and quick search in one URL write', async () => {
        currentQuery = new URLSearchParams({ filter, cf, gb: 'status' }).toString();
        const { result } = renderHook(() => useDataTable(orders), { wrapper });
        await waitFor(() => expect(query).toHaveBeenCalled());
        navigate.mockClear();

        act(() => result.current.onClearAllFilters());

        // Two writes from the same query string would each restore what the other dropped.
        expect(navigate).toHaveBeenCalledTimes(1);
        const url = new URLSearchParams(String(navigate.mock.calls[0][0]).slice(1));
        expect(url.get('filter')).toBeNull();
        expect(url.get('cf')).toBeNull();
        expect(url.get('gb')).toBe('status');
    });

    it('a drill grid clears its own column filters without touching the URL', async () => {
        currentQuery = '';
        const { result } = renderHook(() => useDataTable(orders, '7', 'customers'), { wrapper });
        await waitFor(() => expect(query).toHaveBeenCalled());
        act(() => result.current.onColumnFiltersChange([{ id: 'status', value: { operator: '_eq', value: 'open' } }]));

        act(() => result.current.onClearAllFilters());

        expect(navigate).not.toHaveBeenCalled();
        expect(result.current.columnFilters).toEqual([]);
    });
});

// An FK column shows its linked row's label, so it sorts by that label, with
// the key as the tie-break; it used to order by the key under a column of names.
describe('useDataTable foreign-key label sort', () => {
    const people = tbl('people', [col('id', 'Int!', { isPrimaryKey: true }), col('name', 'String')], { labelColumn: 'name' });
    const tickets = tbl('tickets', [col('id', 'Int!', { isPrimaryKey: true }), col('person_id', 'Int'), col('title', 'String')], {
        singleJoins: [{ name: 'person', fieldName: 'person', sourceColumnNames: ['person_id'], destinationTable: 'people', destinationColumnNames: ['id'] }],
    });
    const members = ['id_asc', 'id_desc', 'person_id_asc', 'person_id_desc', 'person__name_asc', 'person__name_desc'];
    const isIntrospection = (text: unknown) => String(text).includes('__type');
    const dataCalls = () => query.mock.calls.filter(([text]) => !isIntrospection(text));

    beforeEach(() => {
        schema = { loading: false, error: null, data: [people, tickets], findTable: (n) => [people, tickets].find((t) => t.name === n), maxQueryRows: 10_000 };
    });

    it('sends the link label member then the key, after reading the sort enum', async () => {
        query.mockImplementation(async (text: string, variables: Record<string, unknown>) => isIntrospection(text)
            ? (expect(variables).toEqual({ name: 'ticketsSortEnum' }), { __type: { enumValues: members.map((name) => ({ name })) } })
            : { tickets: { total: 0, data: [] } });
        currentQuery = new URLSearchParams({ sort: 'person_id:desc,title:asc' }).toString();
        renderHook(() => useDataTable(tickets), { wrapper });
        await waitFor(() => expect(dataCalls().length).toBeGreaterThan(0));
        // No page goes out in key order before the answer.
        expect(dataCalls().map(([, v]) => v.sort)).toEqual([['person__name_desc', 'person_id_desc', 'title_asc']]);
    });

    it('sorts by the key when the server offers no such member or introspection fails', async () => {
        query.mockImplementation(async (text: string) => {
            if (isIntrospection(text)) throw new Error('introspection is disabled');
            return { tickets: { total: 0, data: [] } };
        });
        currentQuery = new URLSearchParams({ sort: 'person_id:asc' }).toString();
        renderHook(() => useDataTable(tickets), { wrapper });
        await waitFor(() => expect(dataCalls().length).toBeGreaterThan(0));
        expect(dataCalls()[0][1]).toMatchObject({ sort: ['person_id_asc'] });
    });

    it('reads no sort enum while no foreign-key column sorts', async () => {
        query.mockResolvedValue({ tickets: { total: 0, data: [] } });
        currentQuery = new URLSearchParams({ sort: 'title:asc' }).toString();
        renderHook(() => useDataTable(tickets), { wrapper });
        await waitFor(() => expect(query).toHaveBeenCalled());
        expect(query.mock.calls.some(([text]) => isIntrospection(text))).toBe(false);
        expect(query.mock.calls[0][1]).toMatchObject({ sort: ['title_asc'] });
    });
});

// The header's quick search writes `filter` on the route that is open, so on a
// drill or by-key route it is that route grid's to read; it used to change the
// URL and nothing else.
describe('useDataTable quick search on a scoped route grid', () => {
    const filter = '["status","_contains","op","String"]';
    const routeGrid = (id: string, filterTable?: string) =>
        renderHook(() => useDataTable(orders, id, filterTable, undefined, undefined, undefined, { routeGrid: true }), { wrapper });

    it('narrows a drill grid inside its parent scope', async () => {
        currentQuery = new URLSearchParams({ filter }).toString();
        routeGrid('7', 'customers');

        await waitFor(() => expect(query).toHaveBeenCalled());
        const [text, variables] = query.mock.calls[0];
        expect(text).toContain('{and: [{ customer_id: { _eq: $id } }, $filter]}');
        expect(variables).toMatchObject({ id: 7, filter: { status: { _contains: 'op' } } });
    });

    it('narrows a by-key grid inside its key', async () => {
        currentQuery = new URLSearchParams({ filter }).toString();
        routeGrid('7');

        await waitFor(() => expect(query).toHaveBeenCalled());
        const [text, variables] = query.mock.calls[0];
        expect(text).toContain('{and: [{ id: { _eq: $id}}, $filter]}');
        expect(variables).toMatchObject({ id: 7, filter: { status: { _contains: 'op' } } });
    });

    it('exports the rows the grid shows: scope and quick search', async () => {
        currentQuery = new URLSearchParams({ filter }).toString();
        const { result } = routeGrid('7', 'customers');
        await waitFor(() => expect(query).toHaveBeenCalled());
        query.mockClear();

        await act(async () => { await result.current.exportRows({ format: 'csv' }); });

        const [text, variables] = query.mock.calls[0];
        expect(text).toContain('{and: [{ customer_id: { _eq: $id } }, $filter]}');
        expect(variables).toMatchObject({ id: 7, filter: { status: { _contains: 'op' } } });
    });

    it('removes the quick search from the URL by its chip and by "Clear all"', async () => {
        currentQuery = new URLSearchParams({ filter }).toString();
        const { result } = routeGrid('7', 'customers');
        await waitFor(() => expect(query).toHaveBeenCalled());

        act(() => result.current.onClearQuickSearch());
        expect(navigate).toHaveBeenLastCalledWith('?');
        navigate.mockClear();
        act(() => result.current.onClearAllFilters());
        expect(navigate).toHaveBeenLastCalledWith('?');
    });
});
