import { describe, it, expect, vi, beforeAll, beforeEach } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { Column, SchemaContextValue, Table } from '../../types/schema';

const query = vi.fn();
vi.mock('@/common/fetcher', () => ({ useFetcher: () => ({ query }) }));
let schema: SchemaContextValue;
vi.mock('@/hooks/useSchema', () => ({ useSchema: () => schema }));

import { FkFilter, FkTupleFilter } from './fk-filter';

// The column filter listed the first 100 parents with no search and no word
// that there were more: parent 101 onwards could not be picked.

const col = (name: string, paramType: string): Column => ({
    dbName: name, graphQlName: name, name, label: name, paramType, dbType: 'x',
    isPrimaryKey: name === 'id', isIdentity: false, isNullable: false, isReadOnly: false, metadata: {},
});
const customers: Table = {
    dbName: 'customers', graphQlName: 'customers', name: 'customers', label: 'Customers', labelColumn: 'name',
    primaryKeys: ['id'], isEditable: true, metadata: {}, multiJoins: [], singleJoins: [],
    columns: [col('id', 'Int!'), col('region', 'Int!'), col('name', 'String')],
};
const CEILING = 3;

beforeAll(() => {
    Element.prototype.hasPointerCapture ??= () => false;
    Element.prototype.setPointerCapture ??= () => undefined;
    Element.prototype.releasePointerCapture ??= () => undefined;
    Element.prototype.scrollIntoView ??= () => undefined;
});

beforeEach(() => {
    query.mockReset();
    schema = { loading: false, error: null, data: [customers], findTable: () => customers, maxQueryRows: CEILING };
    // The server: the first CEILING rows, or the rows a search matches.
    query.mockImplementation(async (_text: string, variables?: { search?: string }) => {
        const names = variables?.search ? [variables.search] : ['Customer 1', 'Customer 2', 'Customer 3'];
        return {
            values: { data: names.map((name, i) => ({ key: variables?.search ? 999 : i + 1, label: name, id: variables?.search ? 999 : i + 1, region: 1, name })) },
            customers: { data: names.map((name, i) => ({ id: i + 1, label: name, k0: i + 1, k1: 1 })) },
        };
    });
});

const filterColumn = () => ({ getFilterValue: () => undefined, setFilterValue: vi.fn() });

function show(node: React.ReactElement) {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    return render(<QueryClientProvider client={client}>{node}</QueryClientProvider>);
}

async function openList() {
    fireEvent.keyDown(screen.getByRole('combobox'), { key: 'Enter' });
    await screen.findByRole('option', { name: 'Customer 1' });
}

describe.each([
    ['FkFilter', (column: ReturnType<typeof filterColumn>) =>
        <FkFilter column={column as never} joinTable="customers" joinLabelColumn="name" joinFkColumn="id" />,
        { operator: '_eq', value: 999 }],
    ['FkTupleFilter', (column: ReturnType<typeof filterColumn>) =>
        <FkTupleFilter column={column as never} joinTable="customers" joinLabelColumn="name" sourceColumns={['customer_id', 'customer_region']} destinationColumns={['id', 'region']} />,
        { operator: '_fk_tuple', value: [['customer_id', 999], ['customer_region', 1]] }],
])('%s parent list', (_name, element, picked) => {
    it('says the list is cut, and finds a parent beyond it by searching', async () => {
        const column = filterColumn();
        show(element(column));
        await openList();
        expect(screen.getByText(`Only the first ${CEILING} are listed. Search to find others.`)).toBeInTheDocument();

        fireEvent.change(screen.getByRole('textbox', { name: 'Search Customers' }), { target: { value: 'Customer 999' } });
        fireEvent.click(await screen.findByRole('option', { name: 'Customer 999' }));

        await waitFor(() => expect(column.setFilterValue).toHaveBeenCalledWith(picked));
    });
});
