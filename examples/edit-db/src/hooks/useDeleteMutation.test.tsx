import { describe, it, expect, vi, beforeEach } from 'vitest';
import { renderHook, waitFor } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createElement, type ReactNode } from 'react';
import { useDeleteMutation } from './useDeleteMutation';
import { editorQueryKey, FETCHER_CACHE_SCOPE, type EditorQueryFamily } from '../lib/query-keys';
import { GET_DB_SCHEMA } from '../common/schema-queries';
import { FetcherProvider, type GraphQLFetcher } from '../common/fetcher';
import type { Column, Table } from '../types/schema';

function col(name: string, paramType: string, isPrimaryKey = false): Column {
    return {
        dbName: name,
        graphQlName: name,
        name,
        label: name,
        paramType,
        dbType: '',
        isPrimaryKey,
        isIdentity: false,
        isNullable: false,
        isReadOnly: false,
        metadata: {},
    };
}

function tbl(name: string, primaryKeys: string[], columns: Column[]): Table {
    return {
        dbName: name,
        graphQlName: name,
        name,
        label: name,
        labelColumn: 'id',
        primaryKeys,
        isEditable: true,
        metadata: {},
        columns,
        multiJoins: [],
        singleJoins: [],
    };
}

function createHarness() {
    const query = vi.fn(async (_query: string, _variables?: Record<string, unknown>) => 1 as unknown);
    const fetcher: GraphQLFetcher = { query: query as unknown as GraphQLFetcher['query'] };
    const queryClient = new QueryClient({
        defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
    });

    const wrapper = ({ children }: { children: ReactNode }) =>
        createElement(
            QueryClientProvider,
            { client: queryClient },
            createElement(FetcherProvider, { value: fetcher }, children),
        );

    return { query, wrapper, queryClient };
}

describe('useDeleteMutation', () => {
    beforeEach(() => {
        vi.clearAllMocks();
    });

    it('rejects unsafe table names before building mutation text', () => {
        const { wrapper } = createHarness();
        const unsafe = tbl('users) { injected', ['id'], [col('id', 'Int!', true)]);

        expect(() => renderHook(() => useDeleteMutation(unsafe), { wrapper }))
            .toThrow(/Invalid GraphQL delete mutation table name/);
    });

    describe('single-column PK', () => {
        const users = tbl('users', ['id'], [col('id', 'Int!', true), col('name', 'String')]);

        it('accepts a legacy scalar pk and sends {id: <coerced int>}', async () => {
            const { query, wrapper } = createHarness();
            const { result } = renderHook(() => useDeleteMutation(users), { wrapper });

            await result.current.deleteRow('42');

            expect(query).toHaveBeenCalledTimes(1);
            const [mutationText, variables] = query.mock.calls[0];
            expect(mutationText).toContain('mutation deleteSingle($detail: Delete_users)');
            expect(variables).toEqual({ detail: { id: 42 } });
        });

        it('accepts a PkFilter and sends it as-is', async () => {
            const { query, wrapper } = createHarness();
            const { result } = renderHook(() => useDeleteMutation(users), { wrapper });

            await result.current.deleteRow({ id: 99 });

            expect(query.mock.calls[0][1]).toEqual({ detail: { id: 99 } });
        });

        it('batch-deletes as one delta document of coerced key filters', async () => {
            const { query, wrapper } = createHarness();
            const { result } = renderHook(() => useDeleteMutation(users), { wrapper });

            await result.current.deleteRows(['1', { id: 2 }, 3]);

            expect(query).toHaveBeenCalledTimes(1);
            // Multi-key deletes ride `delta: { deleted }` — the same one-transaction
            // batch pipeline, but eligible for the server's set-based fast path.
            expect(query.mock.calls[0][0]).toContain('mutation deleteMany($delta: users_delta)');
            const variables = query.mock.calls[0][1];
            expect(variables).toEqual({
                delta: { deleted: [{ id: 1 }, { id: 2 }, { id: 3 }] },
            });
        });
    });

    describe('composite PK', () => {
        const enrollment = tbl(
            'enrollment',
            ['student_id', 'course_id'],
            [
                col('student_id', 'Int!', true),
                col('course_id', 'String!', true),
                col('grade', 'String'),
            ],
        );

        it('sends every PK column with the correct type coercion', async () => {
            const { query, wrapper } = createHarness();
            const { result } = renderHook(() => useDeleteMutation(enrollment), { wrapper });

            await result.current.deleteRow({ student_id: '1', course_id: 'cs-101', grade: 'A' });

            // grade (non-PK) must not be in the payload; both PK columns must be coerced.
            expect(query.mock.calls[0][1]).toEqual({
                detail: { student_id: 1, course_id: 'cs-101' },
            });
        });

        it('refuses a scalar key for a composite PK instead of sending a partial delete', async () => {
            // A scalar can only describe one column, so populating just the first PK
            // column (the old behavior) risks matching — and deleting — the wrong rows.
            // Refuse client-side and never issue the mutation.
            const { query, wrapper } = createHarness();
            const { result } = renderHook(() => useDeleteMutation(enrollment), { wrapper });

            await expect(result.current.deleteRow('1')).rejects.toThrow(/composite primary key/);
            expect(query).not.toHaveBeenCalled();
        });

        it('refuses a delete when a required composite key value is missing', async () => {
            const { query, wrapper } = createHarness();
            const { result } = renderHook(() => useDeleteMutation(enrollment), { wrapper });

            await expect(
                result.current.deleteRow({ student_id: 1, course_id: null }),
            ).rejects.toThrow(/missing value for primary-key column 'course_id'/);
            expect(query).not.toHaveBeenCalled();
        });

        it('batch-deletes with composite filters on every action', async () => {
            const { query, wrapper } = createHarness();
            const { result } = renderHook(() => useDeleteMutation(enrollment), { wrapper });

            await result.current.deleteRows([
                { student_id: 1, course_id: 'cs-101' },
                { student_id: 2, course_id: 'cs-202' },
            ]);

            expect(query.mock.calls[0][1]).toEqual({
                delta: {
                    deleted: [
                        { student_id: 1, course_id: 'cs-101' },
                        { student_id: 2, course_id: 'cs-202' },
                    ],
                },
            });
        });
    });

    describe('no primary key', () => {
        it('refuses to delete from a table with no primary key (no {id: null} guess)', async () => {
            const { query, wrapper } = createHarness();
            const pkless = tbl('events', [], [col('name', 'String'), col('at', 'String')]);
            const { result } = renderHook(() => useDeleteMutation(pkless), { wrapper });

            await expect(result.current.deleteRow({ name: 'x' })).rejects.toThrow(/no primary key/);
            expect(query).not.toHaveBeenCalled();
        });
    });

    describe('type coercion', () => {
        it('truncates floats to Int for Int columns', async () => {
            const { query, wrapper } = createHarness();
            const orders = tbl('orders', ['id'], [col('id', 'Int!', true)]);
            const { result } = renderHook(() => useDeleteMutation(orders), { wrapper });

            await result.current.deleteRow({ id: 42.9 });

            expect(query.mock.calls[0][1]).toEqual({ detail: { id: 42 } });
        });

        it('keeps string PKs as strings even when the value looks numeric', async () => {
            const { query, wrapper } = createHarness();
            const codes = tbl('codes', ['code'], [col('code', 'String!', true)]);
            const { result } = renderHook(() => useDeleteMutation(codes), { wrapper });

            await result.current.deleteRow({ code: '42' });

            expect(query.mock.calls[0][1]).toEqual({ detail: { code: '42' } });
        });

        it('parses Float PKs as Float', async () => {
            const { query, wrapper } = createHarness();
            const prices = tbl('prices', ['price'], [col('price', 'Float!', true)]);
            const { result } = renderHook(() => useDeleteMutation(prices), { wrapper });

            await result.current.deleteRow({ price: '3.14' });

            expect(query.mock.calls[0][1]).toEqual({ detail: { price: 3.14 } });
        });

        it('reads a composite Boolean key part "0" as false, not truthy-true', async () => {
            const { query, wrapper } = createHarness();
            const flags = tbl('flags', ['tenant_id', 'enabled'], [col('tenant_id', 'Int!', true), col('enabled', 'Boolean!', true)]);
            const { result } = renderHook(() => useDeleteMutation(flags), { wrapper });

            await result.current.deleteRow({ tenant_id: '7', enabled: '0' });

            expect(query.mock.calls[0][1]).toEqual({ detail: { tenant_id: 7, enabled: false } });
        });

        it('refuses a Boolean key value that is not true/false/0/1 and sends nothing', async () => {
            const { query, wrapper } = createHarness();
            const flags = tbl('flags', ['tenant_id', 'enabled'], [col('tenant_id', 'Int!', true), col('enabled', 'Boolean!', true)]);
            const { result } = renderHook(() => useDeleteMutation(flags), { wrapper });

            await expect(result.current.deleteRow({ tenant_id: '7', enabled: 'no' })).rejects.toThrow(/'enabled'.*not a Boolean/);
            await expect(result.current.deleteRows([{ tenant_id: '7', enabled: 'false' }, { tenant_id: '8', enabled: 'yes' }])).rejects.toThrow(/not a Boolean/);
            expect(query).not.toHaveBeenCalled();
        });
    });

    describe('cache invalidation after a delete', () => {
        const users = tbl('users', ['id'], [col('id', 'Int!', true), col('name', 'String')]);

        it('invalidates every row view in the scope, keeping the schema read', async () => {
            const { wrapper, queryClient } = createHarness();
            const k = (family: EditorQueryFamily, query: string) => editorQueryKey(FETCHER_CACHE_SCOPE, family, query, {});
            const seededKeys = [
                k('editRecord', 'query { value: users { data { name } } }'),
                k('tableData', 'query { orders { data { id user { id: id label: name } } } }'),
                k('tableRowCounts', 'query { users { total } orders { total } }'),
                k('tableRef', 'query { values: users { data { id } } }'),
                k('tableRef', 'query { values: orders { data { id } } }'),
                k('m2mRows', 'query { user_roles { data { role_id } } }'),
            ];
            const untouchedKey = k('dbSchema', GET_DB_SCHEMA);
            for (const key of [...seededKeys, untouchedKey]) queryClient.setQueryData(key, {});

            const { result } = renderHook(() => useDeleteMutation(users), { wrapper });
            await result.current.deleteRow('1');

            await waitFor(() => {
                expect(queryClient.getQueryState(seededKeys[0])?.isInvalidated).toBe(true);
            });
            for (const key of seededKeys) {
                expect(queryClient.getQueryState(key)?.isInvalidated, JSON.stringify(key)).toBe(true);
            }
            expect(queryClient.getQueryState(untouchedKey)?.isInvalidated).toBe(false);
        });

        it('invalidates after a batch delete too', async () => {
            const { wrapper, queryClient } = createHarness();
            const key = editorQueryKey(FETCHER_CACHE_SCOPE, 'editRecord', 'query { value: users { data { name } } }', { id: 2 });
            queryClient.setQueryData(key, {});

            const { result } = renderHook(() => useDeleteMutation(users), { wrapper });
            await result.current.deleteRows(['1', '2']);

            await waitFor(() => {
                expect(queryClient.getQueryState(key)?.isInvalidated).toBe(true);
            });
        });
    });

    describe('error surfacing', () => {
        it('surfaces mutation errors via the hook result', async () => {
            const query = vi.fn().mockRejectedValue(new Error('boom'));
            const fetcher: GraphQLFetcher = { query: query as unknown as GraphQLFetcher['query'] };
            const queryClient = new QueryClient({
                defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
            });
            const wrapper = ({ children }: { children: ReactNode }) =>
                createElement(
                    QueryClientProvider,
                    { client: queryClient },
                    createElement(FetcherProvider, { value: fetcher }, children),
                );

            const users = tbl('users', ['id'], [col('id', 'Int!', true)]);
            const { result } = renderHook(() => useDeleteMutation(users), { wrapper });

            await expect(result.current.deleteRow(1)).rejects.toThrow('boom');
            await waitFor(() => expect(result.current.error?.message).toBe('boom'));
        });
    });
});
