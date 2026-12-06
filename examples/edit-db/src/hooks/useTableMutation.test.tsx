import { describe, it, expect, vi, beforeEach } from 'vitest';
import { renderHook, waitFor } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createElement, type ReactNode } from 'react';
import { useTableMutation } from './useTableMutation';
import { FetcherProvider, GraphQLRequestError, type GraphQLFetcher } from '../common/fetcher';
import { editorQueryKey, FETCHER_CACHE_SCOPE, type EditorQueryFamily } from '../lib/query-keys';
import { GET_DB_SCHEMA } from '../common/schema-queries';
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
        isNullable: true,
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

const editCols = (...cols: Column[]) => cols.map((column) => ({ column }));

describe('useTableMutation', () => {
    beforeEach(() => {
        vi.clearAllMocks();
    });

    it('keeps update and insert stable across re-renders with the same inputs', () => {
        // A fresh closure per render re-rendered every memoized consumer of the
        // save handler (handlePanelSave) on each parent render.
        const { wrapper } = createHarness();
        const idCol = col('id', 'Int!', true);
        const nameCol = col('name', 'String');
        const table = tbl('users', ['id'], [idCol, nameCol]);
        const edit = editCols(nameCol);
        const ids = [idCol];
        const { result, rerender } = renderHook(() => useTableMutation(table, edit, ids, '1'), { wrapper });
        const first = result.current;
        rerender();
        expect(result.current.update).toBe(first.update);
        expect(result.current.insert).toBe(first.insert);
    });

    it('rejects unsafe table names before building mutation text', () => {
        const { wrapper } = createHarness();
        const idCol = col('id', 'Int!', true);
        const nameCol = col('name', 'String');
        const unsafe = tbl('users) { injected', ['id'], [idCol, nameCol]);

        expect(() => renderHook(() => useTableMutation(unsafe, editCols(nameCol), [idCol], '1'), { wrapper }))
            .toThrow(/Invalid GraphQL table mutation table name/);
    });

    describe('keyless update guard', () => {
        it('refuses to update when the editId does not resolve to a primary key', async () => {
            // A malformed/stale editId parses to no PK filter; an UPDATE with no WHERE
            // columns would rewrite every row. Refuse client-side and never call fetch.
            const { query, wrapper } = createHarness();
            const idCol = col('id', 'Int!', true);
            const nameCol = col('name', 'String');
            tbl('users', ['id'], [idCol, nameCol]);
            const { result } = renderHook(
                // editId '' would be treated as insert; use a composite-arity mismatch
                // route against a single-PK table so parsePkRoute yields a value, but
                // pass a table with NO primary keys so idColumns is empty.
                () => useTableMutation(tbl('users', [], [idCol, nameCol]), editCols(nameCol), [], 'stale'),
                { wrapper },
            );

            await expect(result.current.update({ name: 'Ada' })).rejects.toThrow(/no resolvable primary key/);
            expect(query).not.toHaveBeenCalled();
        });
    });

    describe('pre-flight rejections are visible', () => {
        // These rejections happen BEFORE mutateAsync, so react-query never sees
        // them and `mutation.error` stayed null -- and mutation.error is the only
        // error surface the edit dialog renders. Save silently did nothing.
        it('surfaces a keyless-update refusal on mutation.error', async () => {
            const { wrapper } = createHarness();
            const idCol = col('id', 'Int!', true);
            const nameCol = col('name', 'String');
            const { result } = renderHook(
                () => useTableMutation(tbl('users', [], [idCol, nameCol]), editCols(nameCol), [], 'stale'),
                { wrapper },
            );

            await expect(result.current.update({ name: 'Ada' })).rejects.toThrow();
            await waitFor(() => expect(result.current.error?.message).toMatch(/no resolvable primary key/));
        });

        it('surfaces a value-coercion failure on mutation.error', async () => {
            // Typing 1.5 into an Int column is refused by the schema-validation
            // gate (validateRowValues) before coercion ever runs.
            const { query, wrapper } = createHarness();
            const idCol = col('id', 'Int!', true);
            const countCol = col('count', 'Int');
            const users = tbl('users', ['id'], [idCol, countCol]);
            const { result } = renderHook(
                () => useTableMutation(users, editCols(countCol), [idCol], '1'),
                { wrapper },
            );

            await expect(result.current.update({ count: '1.5' })).rejects.toThrow();
            await waitFor(() => expect(result.current.error?.message).toMatch(/count must be a whole number/));
            expect(query).not.toHaveBeenCalled();
        });

        it('surfaces a coercion failure on insert too', async () => {
            const { wrapper } = createHarness();
            const idCol = col('id', 'Int!', true);
            const countCol = col('count', 'Int');
            const users = tbl('users', ['id'], [idCol, countCol]);
            const { result } = renderHook(
                () => useTableMutation(users, editCols(countCol), [idCol], ''),
                { wrapper },
            );

            await expect(result.current.insert({ count: '1.5' })).rejects.toThrow();
            await waitFor(() => expect(result.current.error?.message).toMatch(/count must be a whole number/));
        });

        it('clears a stale pre-flight error once a later attempt succeeds', async () => {
            const { wrapper } = createHarness();
            const idCol = col('id', 'Int!', true);
            const countCol = col('count', 'Int');
            const users = tbl('users', ['id'], [idCol, countCol]);
            const { result } = renderHook(
                () => useTableMutation(users, editCols(countCol), [idCol], '1'),
                { wrapper },
            );

            await expect(result.current.update({ count: '1.5' })).rejects.toThrow();
            await waitFor(() => expect(result.current.error).not.toBeNull());

            await result.current.update({ count: '2' });
            await waitFor(() => expect(result.current.error).toBeNull());
        });
    });

    describe('schema-validation gate (all writes through the hook, not only form fields)', () => {
        it('refuses an out-of-range Int and never sends the mutation', async () => {
            const { query, wrapper } = createHarness();
            const idCol = col('id', 'Int!', true);
            const qtyCol = { ...col('qty', 'Int'), dbType: 'int' };
            const users = tbl('users', ['id'], [idCol, qtyCol]);
            const { result } = renderHook(
                () => useTableMutation(users, editCols(qtyCol), [idCol], '1'),
                { wrapper },
            );

            await expect(result.current.update({ qty: 3000000000 })).rejects.toThrow();
            await waitFor(() => expect(result.current.error?.message).toMatch(/qty must be between/));
            expect(query).not.toHaveBeenCalled();
        });

        it('refuses an unparseable datetime string on insert', async () => {
            const { query, wrapper } = createHarness();
            const idCol = col('id', 'Int!', true);
            const whenCol = { ...col('when', 'String'), dbType: 'datetime' };
            const users = tbl('users', ['id'], [idCol, whenCol]);
            const { result } = renderHook(
                () => useTableMutation(users, editCols(whenCol), [idCol], ''),
                { wrapper },
            );

            await expect(result.current.insert({ when: 'not-a-date' })).rejects.toThrow();
            await waitFor(() => expect(result.current.error?.message).toMatch(/when must be a valid date\/time/));
            expect(query).not.toHaveBeenCalled();
        });

        it('reports every failing field in one refusal', async () => {
            const { wrapper } = createHarness();
            const idCol = col('id', 'Int!', true);
            const qtyCol = { ...col('qty', 'Int'), dbType: 'int' };
            const whenCol = { ...col('when', 'String'), dbType: 'datetime' };
            const users = tbl('users', ['id'], [idCol, qtyCol, whenCol]);
            const { result } = renderHook(
                () => useTableMutation(users, editCols(qtyCol, whenCol), [idCol], '1'),
                { wrapper },
            );

            await expect(result.current.update({ qty: 3000000000, when: 'nope' })).rejects.toThrow();
            await waitFor(() => {
                expect(result.current.error?.message).toMatch(/qty/);
                expect(result.current.error?.message).toMatch(/when/);
            });
        });

        it('still sends a clean payload', async () => {
            const { query, wrapper } = createHarness();
            const idCol = col('id', 'Int!', true);
            const qtyCol = { ...col('qty', 'Int'), dbType: 'int' };
            const users = tbl('users', ['id'], [idCol, qtyCol]);
            const { result } = renderHook(
                () => useTableMutation(users, editCols(qtyCol), [idCol], '1'),
                { wrapper },
            );

            await result.current.update({ qty: 7 });
            expect(query).toHaveBeenCalledTimes(1);
        });
    });

    describe('BigInt precision (values pass as strings, never through Number)', () => {
        // Above Number.MAX_SAFE_INTEGER (2^53-1 = 9007199254740991): Number()
        // rounds both to ...992, so a lossy write would target the wrong row.
        const bigPk = '9007199254740993';
        // Above 2^53 (precision would be lost through Number) but inside int64 —
        // the schema gate correctly refuses anything a bigint column cannot store.
        const bigVal = '1234567890123456789';
        const idCol = col('id', 'BigInt!', true);
        const amountCol = col('amount', 'BigInt');
        const ledger = tbl('ledger', ['id'], [idCol, amountCol]);

        it('keeps a BigInt PK as a string on update so the WHERE targets the exact row', async () => {
            const { query, wrapper } = createHarness();
            const { result } = renderHook(
                () => useTableMutation(ledger, editCols(amountCol), [idCol], bigPk),
                { wrapper },
            );

            await result.current.update({ amount: bigVal });

            const [, variables] = query.mock.calls[0];
            expect((variables as { detail: Record<string, unknown> }).detail).toEqual({
                id: bigPk,
                amount: bigVal,
            });
        });

        it('keeps a BigInt data value as a string on insert', async () => {
            const { query, wrapper } = createHarness();
            const { result } = renderHook(
                () => useTableMutation(ledger, editCols(amountCol), [idCol]),
                { wrapper },
            );

            await result.current.insert({ amount: bigPk });

            const detail = (query.mock.calls[0][1] as { detail: Record<string, unknown> }).detail;
            expect(detail.amount).toBe(bigPk);
        });

        it('clears an emptied BigInt field with null on update and omits it on insert', async () => {
            const { query, wrapper } = createHarness();
            const { result } = renderHook(
                () => useTableMutation(ledger, editCols(amountCol), [idCol], bigPk),
                { wrapper },
            );

            await result.current.update({ amount: '' });
            expect((query.mock.calls[0][1] as { detail: Record<string, unknown> }).detail.amount).toBeNull();

            const { query: q2, wrapper: w2 } = createHarness();
            const { result: r2 } = renderHook(
                () => useTableMutation(ledger, editCols(amountCol), [idCol]),
                { wrapper: w2 },
            );
            await r2.current.insert({ amount: '' });
            expect((q2.mock.calls[0][1] as { detail: Record<string, unknown> }).detail.amount).toBeUndefined();
        });
    });

    describe('empty numeric fields on insert (DB defaults must apply)', () => {
        const idCol = col('id', 'Int!', true);
        const qtyCol = col('qty', 'Int');
        const items = tbl('items', ['id'], [idCol, qtyCol]);

        it('omits an empty numeric field on insert instead of sending an explicit null', async () => {
            const { query, wrapper } = createHarness();
            const { result } = renderHook(
                () => useTableMutation(items, editCols(qtyCol), [idCol]),
                { wrapper },
            );

            await result.current.insert({ qty: '' });

            const detail = (query.mock.calls[0][1] as { detail: Record<string, unknown> }).detail;
            // undefined is dropped by JSON serialization, so the column is
            // absent from the payload and the DB default applies.
            expect(detail.qty).toBeUndefined();
        });

        it('still clears an emptied numeric field with null on update', async () => {
            const { query, wrapper } = createHarness();
            const { result } = renderHook(
                () => useTableMutation(items, editCols(qtyCol), [idCol], '5'),
                { wrapper },
            );

            await result.current.update({ qty: '' });

            const detail = (query.mock.calls[0][1] as { detail: Record<string, unknown> }).detail;
            expect(detail.qty).toBeNull();
        });

        it('coerces an exact non-empty numeric field on both paths', async () => {
            const { query, wrapper } = createHarness();
            const { result } = renderHook(
                () => useTableMutation(items, editCols(qtyCol), [idCol]),
                { wrapper },
            );

            await result.current.insert({ qty: '7' });

            expect((query.mock.calls[0][1] as { detail: Record<string, unknown> }).detail.qty).toBe(7);
        });

        it('rejects malformed and decimal Int values without sending a mutation', async () => {
            const { query, wrapper } = createHarness();
            const { result } = renderHook(
                () => useTableMutation(items, editCols(qtyCol), [idCol]),
                { wrapper },
            );

            await expect(result.current.insert({ qty: '7abc' })).rejects.toThrow(/qty must be a whole number/);
            await expect(result.current.insert({ qty: '7.5' })).rejects.toThrow(/qty must be a whole number/);
            expect(query).not.toHaveBeenCalled();
        });

        it('accepts exact Float values including exponent notation', async () => {
            const { query, wrapper } = createHarness();
            const amountCol = col('amount', 'Float');
            const { result } = renderHook(
                () => useTableMutation(tbl('items', ['id'], [idCol, amountCol]), editCols(amountCol), [idCol]),
                { wrapper },
            );

            await result.current.insert({ amount: '1.25e2' });

            expect((query.mock.calls[0][1] as { detail: Record<string, unknown> }).detail.amount).toBe(125);
        });
    });

    describe('cache invalidation after a write', () => {
        const idCol = col('id', 'Int!', true);
        const nameCol = col('name', 'String');
        const users = tbl('users', ['id'], [idCol, nameCol]);

        // Keys as the editor builds them (lib/query-keys): react's key with the
        // view's family last, in the fetcher provider's scope.
        function seedCaches(queryClient: QueryClient) {
            const k = (family: EditorQueryFamily, query: string, variables: Record<string, unknown> = {}) =>
                editorQueryKey(FETCHER_CACHE_SCOPE, family, query, variables);
            const keys = {
                editRecordSame: k('editRecord', 'query { value: users(filter: {id: {_eq: $id}}) { data { name } } }', { id: 1 }),
                editRecordOther: k('editRecord', 'query { value: orders(filter: {id: {_eq: $id}}) { data { sku } } }', { id: 9 }),
                tableDataOther: k('tableData', 'query { orders { data { id user { id: id label: name } } } }'),
                tableRefSame: k('tableRef', 'query { values: users { data { id label: name } } }', { limit: 1000 }),
                tableRefOther: k('tableRef', 'query { values: orders { data { id label: sku } } }', { limit: 1000 }),
                tableRefValueSame: k('tableRefValue', 'query { values: users { data { id label: name } } }', { key: 1 }),
                rowCounts: k('tableRowCounts', 'query { users { total } orders { total } }'),
                m2mRows: k('m2mRows', 'query { user_roles { data { role_id } } }', { limit: 11, offset: 0 }),
                groupMembers: k('groupMembers', 'query { orders { total data { id } } }'),
                fkLookup: k('fkLookup', 'query { users { data { id label: name } } }'),
                schema: k('dbSchema', GET_DB_SCHEMA),
                otherScope: editorQueryKey('/elsewhere', 'tableData', 'query { users { data { id } } }'),
            };
            for (const key of Object.values(keys)) queryClient.setQueryData(key, {});
            return keys;
        }

        const rowKeys = ['editRecordSame', 'editRecordOther', 'tableDataOther', 'tableRefSame', 'tableRefOther',
            'tableRefValueSame', 'rowCounts', 'm2mRows', 'groupMembers', 'fkLookup'] as const;

        it('invalidates every row view in the scope after update, keeping the schema read and other scopes', async () => {
            const { wrapper, queryClient } = createHarness();
            const keys = seedCaches(queryClient);
            const { result } = renderHook(
                () => useTableMutation(users, editCols(nameCol), [idCol], '1'),
                { wrapper },
            );

            await result.current.update({ name: 'Ada' });

            await waitFor(() => {
                // The critical data-loss path: the edit dialog must not serve the
                // pre-save row when reopened within staleTime.
                expect(queryClient.getQueryState(keys.editRecordSame)?.isInvalidated).toBe(true);
            });
            // Every row view, including other tables' (a grid can show `users` through a
            // relationship field) and the families the old per-family list missed.
            for (const name of rowKeys) expect(queryClient.getQueryState(keys[name])?.isInvalidated, name).toBe(true);
            expect(queryClient.getQueryState(keys.schema)?.isInvalidated).toBe(false);
            expect(queryClient.getQueryState(keys.otherScope)?.isInvalidated).toBe(false);
        });

        it('invalidates the same entries after insert', async () => {
            const { wrapper, queryClient } = createHarness();
            const keys = seedCaches(queryClient);
            const { result } = renderHook(
                () => useTableMutation(users, editCols(nameCol), [idCol]),
                { wrapper },
            );

            await result.current.insert({ name: 'Grace' });

            await waitFor(() => {
                expect(queryClient.getQueryState(keys.editRecordSame)?.isInvalidated).toBe(true);
            });
            for (const name of rowKeys) expect(queryClient.getQueryState(keys[name])?.isInvalidated, name).toBe(true);
            expect(queryClient.getQueryState(keys.schema)?.isInvalidated).toBe(false);
        });
    });

    describe('idempotency key (a retried save applies once)', () => {
        const idCol = col('id', 'Int!', true);
        const nameCol = col('name', 'String');
        const users = tbl('users', ['id'], [idCol, nameCol]);
        const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/;

        function sentKeys(query: ReturnType<typeof createHarness>['query']): (string | undefined)[] {
            return query.mock.calls.map(
                (call) => ((call as unknown[])[2] as { headers?: Record<string, string> } | undefined)?.headers?.['Idempotency-Key'],
            );
        }

        it('repeats the key when the save is retried after a call that got no answer, and mints a new one after', async () => {
            const { query, wrapper } = createHarness();
            query.mockRejectedValueOnce(new Error('network down'));
            const { result } = renderHook(() => useTableMutation(users, editCols(nameCol), [idCol], '1'), { wrapper });

            await expect(result.current.update({ name: 'Ada' })).rejects.toThrow('network down');
            await result.current.update({ name: 'Ada' });
            await result.current.update({ name: 'Ada B' });

            const [first, retry, next] = sentKeys(query);
            expect(first).toMatch(UUID);
            expect(retry).toBe(first);
            expect(next).toMatch(UUID);
            expect(next).not.toBe(first);
        });

        it('mints a new key after the server answered with errors (nothing applied unseen)', async () => {
            const { query, wrapper } = createHarness();
            query.mockRejectedValueOnce(Object.assign(new Error('conflict'), { errors: [{ message: 'conflict', extensions: { code: 'CONFLICT' } }] }));
            const { result } = renderHook(() => useTableMutation(users, editCols(nameCol), [idCol], '1'), { wrapper });

            const error = await result.current.update({ name: 'Ada' }).catch((e: unknown) => e);
            await result.current.update({ name: 'Ada' });

            expect(error).toBeInstanceOf(GraphQLRequestError);
            expect((error as GraphQLRequestError).code).toBe('CONFLICT');
            const [first, second] = sentKeys(query);
            expect(first).toMatch(UUID);
            expect(second).toMatch(UUID);
            expect(second).not.toBe(first);
        });
    });
});
