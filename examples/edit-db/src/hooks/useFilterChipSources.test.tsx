import { describe, it, expect, vi, beforeEach } from 'vitest';
import { renderHook, waitFor, render } from '@testing-library/react';
import { createElement, type ReactNode } from 'react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { Column, SchemaContextValue, Table } from '../types/schema';

const navigate = vi.fn();
vi.mock('../lib/router', () => ({ useNavigate: () => navigate }));
let schema: SchemaContextValue;
vi.mock('./useSchema', () => ({ useSchema: () => schema }));
const query = vi.fn();
vi.mock('../common/fetcher', () => ({ useFetcher: () => ({ query }) }));

import { useFilterChipSources } from './useFilterChipSources';

const col = (name: string, label: string, paramType: string, opts: Partial<Column> = {}): Column => ({
    dbName: name, graphQlName: name, name, label, paramType, dbType: paramType.startsWith('Int') ? 'int' : 'nvarchar',
    isPrimaryKey: false, isIdentity: false, isNullable: true, isReadOnly: false, metadata: {}, ...opts,
});
const tbl = (name: string, label: string, columns: Column[], extra: Partial<Table> = {}): Table => ({
    dbName: name, graphQlName: name, name, label, labelColumn: '', primaryKeys: ['id'],
    isEditable: true, metadata: {}, columns, multiJoins: [], singleJoins: [], ...extra,
});

const orders = tbl('orders', 'Orders', [col('id', 'Order no', 'Int!', { isPrimaryKey: true }), col('customer_id', 'Customer', 'Int'), col('total', 'Order total', 'Int'), col('status', 'Status', 'String')]);
const customers = tbl('customers', 'Customers', [col('id', 'Id', 'Int!', { isPrimaryKey: true }), col('name', 'Name', 'String')], {
    labelColumn: 'name',
    multiJoins: [{ name: 'orders', fieldName: 'orders', sourceColumnNames: ['id'], destinationTable: 'orders', destinationColumnNames: ['customer_id'] }],
});

function wrapper({ children }: { children: ReactNode }) {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    return createElement(QueryClientProvider, { client }, children);
}

const text = (node: ReactNode) => render(<>{node}</>).container.textContent;

beforeEach(() => {
    vi.clearAllMocks();
    schema = { loading: false, error: null, data: [customers, orders], findTable: (n) => [customers, orders].find((t) => t.name === n) };
});

describe('useFilterChipSources', () => {
    it('gives the quick search a chip by its column label, formatted like the grid', () => {
        const clear = vi.fn();
        const { result } = renderHook(() => useFilterChipSources({
            table: orders, quickSearch: '["total","_eq",12500,"Int"]', onClearQuickSearch: clear,
        }), { wrapper });
        expect(result.current).toHaveLength(1);
        const [chip] = result.current;
        expect(chip.columnLabel).toBe('Order total');
        expect(chip.operator).toBe('equals');
        expect(text(chip.value)).toBe('12500');
        expect(chip.onOpen).toBeDefined();
        chip.onRemove();
        expect(clear).toHaveBeenCalledTimes(1);
    });

    it('names a drill scope by the child FK column and the parent row by its label', async () => {
        query.mockResolvedValue({ values: { data: [{ key: 8, label: 'Ashgrove School' }] } });
        const { result } = renderHook(() => useFilterChipSources({
            table: orders, id: '8', filterTable: 'customers', quickSearch: '', onClearQuickSearch: vi.fn(),
        }), { wrapper });
        const scope = () => result.current.find((c) => c.key === 'scope')!;
        expect(scope().columnLabel).toBe('Customer');
        expect(scope().value).toBe('#8');
        await waitFor(() => expect(scope().value).toBe('Ashgrove School'));
        expect(scope().keepOnClearAll).toBe(true);
        expect(scope().onOpen).toBeUndefined();
        scope().onRemove();
        expect(navigate).toHaveBeenCalledWith('/orders');
    });

    it('keeps #key for a by-key link to a table labelled by its key', () => {
        const { result } = renderHook(() => useFilterChipSources({
            table: orders, id: '42', quickSearch: '', onClearQuickSearch: vi.fn(),
        }), { wrapper });
        expect(result.current).toEqual([expect.objectContaining({ key: 'scope', columnLabel: 'Order no', value: '#42' })]);
        expect(query).not.toHaveBeenCalled();
    });
});
