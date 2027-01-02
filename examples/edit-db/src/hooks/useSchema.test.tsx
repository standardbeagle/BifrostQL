import { describe, it, expect, vi } from 'vitest';
import { renderHook, waitFor } from '@testing-library/react';
import { createElement, type ReactNode } from 'react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { DB_SCHEMA_QUERY } from '@bifrostql/react';
import { FetcherProvider, type GraphQLFetcher } from '../common/fetcher';
import { SchemaProvider, useSchema } from './useSchema';
import { EditorConfigProvider } from './useEditorConfig';
import { invalidateAfterTableWrite } from '../lib/invalidate';
import { FETCHER_CACHE_SCOPE } from '../lib/query-keys';

// The fields the editor relies on, in the document react's useDbSchema sends
// (moved here from the editor's own GET_DB_SCHEMA when it was retired).
describe('the schema read (react DB_SCHEMA_QUERY)', () => {
    it('requests relationship fieldName metadata for aliased joins', () => {
        expect(DB_SCHEMA_QUERY).toMatch(/multiJoins\s*{[^}]*fieldName/s);
        expect(DB_SCHEMA_QUERY).toMatch(/singleJoins\s*{[^}]*fieldName/s);
    });

    it('requests many-to-many junction metadata for skip-the-junction rendering', () => {
        expect(DB_SCHEMA_QUERY).toMatch(/manyToManyJoins\s*{[^}]*targetTable/s);
        expect(DB_SCHEMA_QUERY).toMatch(/manyToManyJoins\s*{[^}]*junctionTargetField/s);
        expect(DB_SCHEMA_QUERY).toMatch(/manyToManyJoins\s*{[^}]*hasPayload/s);
    });

    it('requests the owning schema of each table, so a bare dbName two schemas share stays tellable apart', () => {
        expect(DB_SCHEMA_QUERY).toMatch(/_dbSchema\s*{\s*schema\s/);
    });

    it('requests the server row ceiling beside the tables, so grouping can size its window', () => {
        expect(DB_SCHEMA_QUERY).toMatch(/^query DbSchema\s*{\s*_maxQueryRows\s/);
    });

    it('requests the column fields the grid, forms and validation read', () => {
        for (const field of ['isLargeValue', 'defaultValue', 'enumValues', 'enumLabels', 'inputType', 'precision', 'scale', 'step', 'pattern', 'patternMessage']) {
            expect(DB_SCHEMA_QUERY).toMatch(new RegExp(`columns \\{[^}]*\\b${field}\\b`, 's'));
        }
        expect(DB_SCHEMA_QUERY).toMatch(/indexes\s*{[^}]*isClustered/s);
    });
});

const answer = {
    _maxQueryRows: 5000,
    _dbSchema: [
        {
            schema: 'dbo',
            dbName: 'order_lines',
            graphQlName: 'order_lines',
            labelColumn: 'note',
            primaryKeys: ['order_id', 'line_id'],
            isEditable: true,
            allowedActions: ['read', 'update'],
            metadata: [{ key: 'type', value: 'lookup(id, note)' }, { key: 'label', value: 'Lines' }],
            columns: [
                {
                    dbName: 'order_id', graphQlName: 'order_id', paramType: 'BigInt!', dbType: 'bigint',
                    isPrimaryKey: true, isIdentity: false, isNullable: false, isReadOnly: false, isLargeValue: false,
                    readable: true, writable: true, required: true, inputType: null, metadata: [],
                },
                {
                    dbName: 'contact_email', graphQlName: 'contact_email', paramType: 'String', dbType: 'nvarchar',
                    isPrimaryKey: false, isIdentity: false, isNullable: true, isReadOnly: false, isLargeValue: false,
                    readable: true, writable: true, required: false, inputType: 'email', maxLength: 80, metadata: [{ key: 'hint', value: 'x' }],
                },
                {
                    dbName: 'body', graphQlName: 'body', paramType: 'String', dbType: 'nvarchar(max)',
                    isPrimaryKey: false, isIdentity: false, isNullable: true, isReadOnly: false, isLargeValue: true,
                    readable: true, writable: true, required: false, inputType: 'bogus', metadata: [],
                },
            ],
            singleJoins: [], multiJoins: [], manyToManyJoins: [], indexes: [],
        },
        {
            schema: 'dbo', dbName: 'audit_log', graphQlName: 'audit_log', labelColumn: 'id', primaryKeys: [], isEditable: false,
            allowedActions: ['read'], metadata: [], columns: [], singleJoins: [], multiJoins: [], manyToManyJoins: [], indexes: [],
        },
    ],
};

function harness(tables?: string[], schemaAnswer: typeof answer = answer) {
    const query = vi.fn(async (text: string) => {
        if (text === DB_SCHEMA_QUERY) return schemaAnswer;
        return { order_lines: 1 };
    });
    const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const wrapper = ({ children }: { children: ReactNode }) =>
        createElement(
            QueryClientProvider,
            { client: queryClient },
            createElement(
                FetcherProvider,
                { value: { query } as unknown as GraphQLFetcher },
                createElement(EditorConfigProvider, { config: { showStats: false, tables }, children: createElement(SchemaProvider, null, children) }),
            ),
        );
    return { query, queryClient, wrapper };
}

describe('useSchema over react useDbSchema', () => {
    it("maps react's model onto the editor's tables in one request", async () => {
        const { query, wrapper } = harness();
        const { result } = renderHook(() => useSchema(), { wrapper });

        await waitFor(() => expect(result.current.loading).toBe(false));

        expect(query).toHaveBeenCalledTimes(1);
        expect(query.mock.calls[0][0]).toBe(DB_SCHEMA_QUERY);
        expect(result.current.error).toBeNull();
        expect(result.current.maxQueryRows).toBe(5000);
        expect(result.current.data.map((t) => t.name)).toEqual(['order_lines', 'audit_log']);
        const lines = result.current.findTable('order_lines')!;
        expect(lines.label).toBe('Order Lines');
        expect(lines.primaryKeys).toEqual(['order_id', 'line_id']);
        expect(lines.metadata).toEqual({ type: { type: 'lookup', id: 'id', label: 'note' }, label: 'Lines' });
        const [orderId, email, body] = lines.columns;
        expect(orderId).toMatchObject({ name: 'order_id', label: 'Order ID', paramType: 'BigInt!', isPrimaryKey: true, metadata: {} });
        expect(email).toMatchObject({ name: 'contact_email', inputType: 'email', maxLength: 80, metadata: { hint: 'x' } });
        expect(body.inputType).toBeUndefined();
        expect(body.isLargeValue).toBe(true);
    });

    // Legacy databases name every table `tbl<Name>`; the label read "Tbl Stock".
    // Only TABLE labels drop the prefix: the column named like one is the
    // control that the strip is not applied to every name.
    it('drops a legacy tbl prefix from table labels, not from column labels', async () => {
        const legacy = {
            _maxQueryRows: 5000,
            _dbSchema: [
                { ...answer._dbSchema[1], dbName: 'tblStock', graphQlName: 'tblStock', columns: [
                    { ...answer._dbSchema[0].columns[0], dbName: 'tblRef', graphQlName: 'tblRef' },
                ] },
                { ...answer._dbSchema[1], dbName: 'tbl_order_hdr', graphQlName: 'tbl_order_hdr' },
                { ...answer._dbSchema[1], dbName: 'tblx', graphQlName: 'tblx' },
            ],
        } as unknown as typeof answer;
        const { wrapper } = harness(undefined, legacy);
        const { result } = renderHook(() => useSchema(), { wrapper });
        await waitFor(() => expect(result.current.loading).toBe(false));

        expect(result.current.data.map((t) => t.label)).toEqual(['Stock', 'Order Hdr', 'Tblx']);
        expect(result.current.findTable('tblStock')!.columns[0].label).toBe('Tbl Ref');
    });

    it('shows a table by its title metadata', async () => {
        const titled = {
            _maxQueryRows: 5000,
            _dbSchema: [{ ...answer._dbSchema[1], dbName: 'wp_posts', graphQlName: 'wp_posts', metadata: [{ key: 'title', value: 'Posts' }] }],
        } as unknown as typeof answer;
        const { wrapper } = harness(undefined, titled);
        const { result } = renderHook(() => useSchema(), { wrapper });
        await waitFor(() => expect(result.current.loading).toBe(false));

        expect(result.current.findTable('wp_posts')!.label).toBe('Posts');
    });

    it("labels a column by its label metadata, the rest by their humanized names", async () => {
        const labelled = {
            _maxQueryRows: 5000,
            _dbSchema: [
                { ...answer._dbSchema[1], dbName: 'SalesOrder', graphQlName: 'salesOrder', columns: [
                    { ...answer._dbSchema[0].columns[0], dbName: 'OrderDate', graphQlName: 'orderDate',
                        metadata: [{ key: 'display-format', value: 'date' }, { key: 'label', value: 'Ordered' }] },
                    { ...answer._dbSchema[0].columns[0], dbName: 'CustomerId', graphQlName: 'customerId', metadata: [] },
                ] },
            ],
        } as unknown as typeof answer;
        const { wrapper } = harness(undefined, labelled);
        const { result } = renderHook(() => useSchema(), { wrapper });
        await waitFor(() => expect(result.current.loading).toBe(false));

        expect(result.current.findTable('salesOrder')!.columns.map((c) => c.label)).toEqual(['Ordered', 'Customer ID']);
    });

    // H-24: dbo.Customer and sales.Customer both read "Customer", so the
    // sidebar showed two identical rows and sales.Customer could not be told
    // apart. A shared label carries its schema; an unshared one does not.
    it('adds the schema to a table label only when two schemas share the name', async () => {
        const twoSchemas = {
            _maxQueryRows: 5000,
            _dbSchema: [
                { ...answer._dbSchema[1], schema: 'dbo', dbName: 'Customer', graphQlName: 'Customer' },
                { ...answer._dbSchema[1], schema: 'sales', dbName: 'Customer', graphQlName: 'sales_Customer' },
                { ...answer._dbSchema[1], schema: 'sales', dbName: 'vOpenOrders', graphQlName: 'sales_vOpenOrders' },
            ],
        } as unknown as typeof answer;
        const { wrapper } = harness(undefined, twoSchemas);
        const { result } = renderHook(() => useSchema(), { wrapper });
        await waitFor(() => expect(result.current.loading).toBe(false));

        expect(result.current.data.map((t) => t.label)).toEqual(['Customer (dbo)', 'Customer (sales)', 'Open Orders']);
    });

    it("keeps only the host's allow-listed tables", async () => {
        const { wrapper } = harness(['AUDIT_LOG']);
        const { result } = renderHook(() => useSchema(), { wrapper });
        await waitFor(() => expect(result.current.loading).toBe(false));
        expect(result.current.data.map((t) => t.name)).toEqual(['audit_log']);
        expect(result.current.findTable('order_lines')).toBeUndefined();
    });

    it('reports a failed read as an error', async () => {
        const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
        const fetcher: GraphQLFetcher = { query: async () => Promise.reject(new Error('schema unavailable')) };
        const wrapper = ({ children }: { children: ReactNode }) =>
            createElement(QueryClientProvider, { client: queryClient },
                createElement(FetcherProvider, { value: fetcher }, createElement(SchemaProvider, null, children)));
        const { result } = renderHook(() => useSchema(), { wrapper });
        await waitFor(() => expect(result.current.loading).toBe(false));
        expect(result.current.error).toEqual({ message: 'schema unavailable' });
        expect(result.current.data).toEqual([]);
    });

    it('is not invalidated by a write (schema reads are kept)', async () => {
        const { queryClient, wrapper } = harness();
        const { result } = renderHook(() => useSchema(), { wrapper });
        await waitFor(() => expect(result.current.loading).toBe(false));

        invalidateAfterTableWrite(queryClient, FETCHER_CACHE_SCOPE, 'order_lines');

        const schemaEntries = queryClient.getQueryCache().getAll().filter((q) => q.queryKey[2] === DB_SCHEMA_QUERY);
        expect(schemaEntries).toHaveLength(1);
        expect(schemaEntries[0].state.isInvalidated).toBe(false);
    });
});
