import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { renderHook, waitFor, act } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ReactNode } from 'react';
import type { DbSchemaProjection } from '@bifrostql/types';
import { BifrostProvider } from '../components/bifrost-provider';
import type { BifrostConfig } from '../types';
import type {
  BifrostTransport,
  BifrostTransportRequest,
  BifrostTransportResponse,
} from '../utils/graphql-client';
import { useBifrost } from './use-bifrost';
import { useBifrostMutation } from './use-bifrost-mutation';
import { useBifrostBatch } from './use-bifrost-batch';
import { useBifrostDiff } from './use-bifrost-diff';
import { useBifrostInfinite } from './use-bifrost-infinite';
import { useBifrostTable } from './use-bifrost-table';
import { useBifrostClient } from './use-bifrost-client';
import { useDbSchema } from './use-db-schema';
import { usePolicy } from './use-policy';
import { DB_SCHEMA_QUERY, dbSchemaQueryKey } from '../utils/table-schema';
import { fetchBifrostQuery } from '../server/fetch-bifrost-query';

/**
 * Every request react makes goes through `BifrostConfig.transport` when it is
 * set. Each fact drives one of the request paths (the nine call sites that
 * used to call `fetch` directly) against a transport double, with a `fetch`
 * that fails the test if anything reaches it.
 */

const ENDPOINT = 'http://unused.invalid/graphql';

const FULL_ACCESS: DbSchemaProjection = {
  graphQlName: 'users',
  primaryKeys: ['id'],
  allowedActions: ['read', 'create', 'update', 'delete'],
  columns: ['id', 'name'].map((graphQlName) => ({
    graphQlName,
    readable: true,
    writable: true,
  })),
};

function paged(rows: unknown[]) {
  return { total: rows.length, data: rows };
}

/** Answers by what the document reads; records every request. */
function transportDouble() {
  const requests: BifrostTransportRequest[] = [];
  const transport = vi.fn(
    async (
      request: BifrostTransportRequest,
    ): Promise<BifrostTransportResponse> => {
      requests.push(request);
      const q = request.query;
      if (q.includes('_dbSchema')) {
        return {
          data: { _grants: [], _maxQueryRows: 500, _dbSchema: [FULL_ACCESS] },
        };
      }
      if (q.includes('_grants')) return { data: { _grants: ['staff'] } };
      if (q.includes('_batch')) return { data: { users_batch: 1 } };
      if (q.startsWith('mutation')) return { data: { users: 1 } };
      if (q.includes('orders'))
        return { data: { orders: paged([{ id: 10 }]) } };
      return { data: { users: paged([{ id: 1, name: 'Ann' }]) } };
    },
  );
  return {
    transport: transport as BifrostTransport & typeof transport,
    requests,
  };
}

function wrapperFor(config: BifrostConfig, queryClient = newClient()) {
  return function Wrapper({ children }: { children: ReactNode }) {
    return (
      <QueryClientProvider client={queryClient}>
        <BifrostProvider config={config}>{children}</BifrostProvider>
      </QueryClientProvider>
    );
  };
}

function newClient() {
  return new QueryClient({
    defaultOptions: {
      queries: { retry: false, gcTime: 0 },
      mutations: { retry: false },
    },
  });
}

describe('BifrostConfig.transport carries every request', () => {
  let originalFetch: typeof globalThis.fetch;
  let double: ReturnType<typeof transportDouble>;
  let wrapper: ReturnType<typeof wrapperFor>;

  beforeEach(() => {
    originalFetch = globalThis.fetch;
    globalThis.fetch = vi.fn(() => {
      throw new Error('fetch was called although a transport is set');
    }) as unknown as typeof fetch;
    double = transportDouble();
    wrapper = wrapperFor({
      endpoint: ENDPOINT,
      headers: { 'X-Tenant': 't1' },
      getToken: () => 'tok',
      transport: double.transport,
    });
  });

  afterEach(() => {
    expect(globalThis.fetch).not.toHaveBeenCalled();
    globalThis.fetch = originalFetch;
    vi.restoreAllMocks();
  });

  it('useBifrost', async () => {
    const { result } = renderHook(
      () => useBifrost('{ users { total data { id } } }', { a: 1 }),
      { wrapper },
    );
    await waitFor(() => expect(result.current.isSuccess).toBe(true));

    expect(result.current.data).toEqual({
      users: paged([{ id: 1, name: 'Ann' }]),
    });
    expect(double.requests[0]).toMatchObject({
      query: '{ users { total data { id } } }',
      variables: { a: 1 },
      headers: { 'X-Tenant': 't1', Authorization: 'Bearer tok' },
    });
    expect(double.requests[0].signal).toBeInstanceOf(AbortSignal);
  });

  it('useBifrostMutation, with its Idempotency-Key', async () => {
    const mutation =
      'mutation Insert($detail: Insert_users) { users(insert: $detail) }';
    const { result } = renderHook(() => useBifrostMutation(mutation), {
      wrapper,
    });

    await act(async () => {
      await result.current.mutateAsync({ detail: { name: 'a' } });
    });

    await waitFor(() => expect(result.current.data).toEqual({ users: 1 }));
    expect(double.requests).toHaveLength(1);
    expect(double.requests[0].variables).toEqual({ detail: { name: 'a' } });
    expect(double.requests[0].headers['Idempotency-Key']).toMatch(
      /^[0-9a-f-]{36}$/,
    );
  });

  it("useBifrostMutation's rule read for validate", async () => {
    const mutation =
      'mutation Insert($detail: Insert_users) { users(insert: $detail) }';
    const { result } = renderHook(
      () =>
        useBifrostMutation(mutation, {
          validate: { table: 'users', mode: 'insert' },
        }),
      { wrapper },
    );

    await act(async () => {
      await result.current.mutateAsync({ detail: { name: 'a' } });
    });

    expect(double.requests.map((r) => r.query.includes('_dbSchema'))).toEqual([
      true,
      false,
    ]);
  });

  it('useBifrostBatch', async () => {
    const { result } = renderHook(() => useBifrostBatch(), { wrapper });

    await act(async () => {
      await result.current.mutateAsync([
        { type: 'insert', table: 'users', data: { name: 'a' } },
      ]);
    });

    expect(double.requests).toHaveLength(1);
    expect(double.requests[0].query).toContain('users_batch');
  });

  it('useBifrostDiff', async () => {
    const { result } = renderHook(
      () => useBifrostDiff({ table: 'users', idField: 'id' }),
      { wrapper },
    );

    await act(async () => {
      await result.current.mutateAsync({
        id: 1,
        original: { name: 'a' },
        updated: { name: 'b' },
      });
    });

    expect(double.requests).toHaveLength(1);
    expect(double.requests[0].variables).toEqual({
      detail: { id: 1, name: 'b' },
    });
  });

  it('useBifrostInfinite', async () => {
    const { result } = renderHook(
      () =>
        useBifrostInfinite(
          'query($offset: Int) { users(offset: $offset) { total data { id } } }',
          (offset: number) => ({ offset }),
          { initialPageParam: 0, getNextPageParam: () => undefined },
        ),
      { wrapper },
    );
    await waitFor(() => expect(result.current.isSuccess).toBe(true));

    expect(double.requests[0].variables).toEqual({ offset: 0 });
  });

  it("useBifrostTable's page read, export read and child read", async () => {
    const { result } = renderHook(
      () =>
        useBifrostTable({
          table: 'users',
          columns: [{ field: 'id', header: 'Id' }],
          urlSync: false,
          expandable: true,
          childQuery: {
            table: 'orders',
            fields: ['id'],
            childFilterField: 'user_id',
          },
        }),
      { wrapper },
    );
    await waitFor(() => expect(result.current.data).toHaveLength(1));
    const pageReads = double.requests.length;

    const all = await result.current.export.fetchAll();
    expect(all.rows).toEqual([{ id: 1, name: 'Ann' }]);
    expect(double.requests.length).toBe(pageReads + 1);

    act(() => {
      result.current.expansion.toggleExpand('1');
      result.current.expansion.fetchChildData('1', { id: 1 });
    });
    await waitFor(() =>
      expect(result.current.expansion.getChildData('1').data).toEqual([
        { id: 10 },
      ]),
    );
    expect(double.requests.some((r) => r.query.includes('orders'))).toBe(true);
  });

  it('useBifrostClient query and mutate', async () => {
    const { result } = renderHook(() => useBifrostClient(), { wrapper });

    await result.current.query('{ users { total data { id } } }');
    await result.current.mutate(
      'mutation Insert($detail: Insert_users) { users(insert: $detail) }',
      { detail: { name: 'a' } },
    );

    expect(double.requests).toHaveLength(2);
    expect(double.requests[1].headers['Idempotency-Key']).toMatch(
      /^[0-9a-f-]{36}$/,
    );
  });

  it('useDbSchema', async () => {
    const { result } = renderHook(() => useDbSchema(), { wrapper });
    await waitFor(() => expect(result.current.tables).toHaveLength(1));

    expect(result.current.maxQueryRows).toBe(500);
    expect(double.requests).toHaveLength(1);
    expect(double.requests[0].query).toBe(DB_SCHEMA_QUERY);
    expect(double.requests[0].headers.Authorization).toBe('Bearer tok');
  });

  it('usePolicy() grants read', async () => {
    const { result } = renderHook(() => usePolicy(), { wrapper });
    await waitFor(() => expect(result.current.grants).toEqual(['staff']));

    expect(double.requests.map((r) => r.query)).toEqual([
      'query Policy { _grants }',
    ]);
  });

  it('usePolicy(table) and validate, shared with useDbSchema in one _dbSchema read', async () => {
    const mutation =
      'mutation Insert($detail: Insert_users) { users(insert: $detail) }';
    const { result } = renderHook(
      () => ({
        schema: useDbSchema(),
        policy: usePolicy('users'),
        write: useBifrostMutation(mutation, {
          validate: { table: 'users', mode: 'insert' },
        }),
      }),
      { wrapper },
    );
    await waitFor(() => expect(result.current.policy.can('read')).toBe(true));
    await act(async () => {
      await result.current.write.mutateAsync({ detail: { name: 'a' } });
    });

    const schemaReads = double.requests.filter((r) =>
      r.query.includes('_dbSchema'),
    );
    expect(schemaReads.map((r) => r.query)).toEqual([DB_SCHEMA_QUERY]);
    expect(result.current.policy.grants).toEqual(['staff']);
  });

  it('fetchBifrostQuery (SSR prefetch)', async () => {
    const queryClient = newClient();
    const rows = await fetchBifrostQuery(queryClient, {
      endpoint: ENDPOINT,
      transport: double.transport,
      table: 'users',
      fields: ['id'],
    });

    expect(rows).toEqual([{ id: 1, name: 'Ann' }]);
    expect(double.requests).toHaveLength(1);
  });
});

describe('a transport answer is read like an HTTP answer', () => {
  it('carries the errors a transport returns, codes and all, into BifrostGraphQLError', async () => {
    const errors = [
      {
        message: 'Row changed since you read it.',
        path: ['users'],
        extensions: { code: 'CONFLICT', columns: ['name'] },
      },
    ];
    const transport: BifrostTransport = async () => ({ errors });
    const { result } = renderHook(
      () => useBifrost('{ users { total data { id } } }'),
      { wrapper: wrapperFor({ endpoint: ENDPOINT, transport }) },
    );
    await waitFor(() => expect(result.current.isError).toBe(true));

    expect(result.current.error).toMatchObject({
      name: 'BifrostGraphQLError',
      code: 'CONFLICT',
      errors,
      fieldErrors: [
        {
          field: 'name',
          message: 'Row changed since you read it.',
          code: 'CONFLICT',
        },
      ],
    });
  });

  it('runs the refresh flow on a transport status 401', async () => {
    const transport = vi
      .fn<BifrostTransport>()
      .mockResolvedValueOnce({ status: 401 })
      .mockResolvedValueOnce({ data: { users: paged([]) } });
    const refreshToken = vi.fn(() => 'fresh');
    const { result } = renderHook(
      () => useBifrost('{ users { total data { id } } }'),
      {
        wrapper: wrapperFor({ endpoint: ENDPOINT, transport, refreshToken }),
      },
    );
    await waitFor(() => expect(result.current.isSuccess).toBe(true));

    expect(refreshToken).toHaveBeenCalledTimes(1);
    expect(transport.mock.calls[1][0].headers.Authorization).toBe(
      'Bearer fresh',
    );
  });
});

describe('cacheScope', () => {
  it('keeps two providers on one QueryClient and one endpoint apart', async () => {
    const queryClient = newClient();
    const a: BifrostTransport = async () => ({
      data: { users: paged([{ id: 'a' }]) },
    });
    const b: BifrostTransport = async () => ({
      data: { users: paged([{ id: 'b' }]) },
    });
    const query = '{ users { total data { id } } }';

    const first = renderHook(() => useBifrost(query), {
      wrapper: wrapperFor(
        { endpoint: ENDPOINT, transport: a, cacheScope: 'ws:a' },
        queryClient,
      ),
    });
    await waitFor(() => expect(first.result.current.isSuccess).toBe(true));
    const second = renderHook(() => useBifrost(query), {
      wrapper: wrapperFor(
        { endpoint: ENDPOINT, transport: b, cacheScope: 'ws:b' },
        queryClient,
      ),
    });
    await waitFor(() => expect(second.result.current.isSuccess).toBe(true));

    expect(first.result.current.data).toEqual({ users: paged([{ id: 'a' }]) });
    expect(second.result.current.data).toEqual({ users: paged([{ id: 'b' }]) });
    expect(queryClient.getQueryData(['bifrost', 'ws:a', query, {}])).toEqual({
      users: paged([{ id: 'a' }]),
    });
  });

  it('keys the schema reads by cacheScope', async () => {
    const queryClient = newClient();
    const transport: BifrostTransport = async (request) =>
      request.query.includes('_dbSchema')
        ? { data: { _maxQueryRows: 1, _dbSchema: [] } }
        : { data: { _grants: [] } };
    const { result } = renderHook(() => useDbSchema(), {
      wrapper: wrapperFor(
        { endpoint: ENDPOINT, transport, cacheScope: 'ws:a' },
        queryClient,
      ),
    });
    await waitFor(() => expect(result.current.maxQueryRows).toBe(1));

    expect(queryClient.getQueryData(dbSchemaQueryKey('ws:a'))).toBeDefined();
    expect(
      queryClient.getQueryData(dbSchemaQueryKey(ENDPOINT)),
    ).toBeUndefined();
  });

  it("scopes a write hook's invalidation to its own cacheScope", async () => {
    const queryClient = newClient();
    let reads = 0;
    const transport: BifrostTransport = async (request) => {
      if (request.query.startsWith('mutation')) return { data: { users: 1 } };
      reads += 1;
      return { data: { users: paged([]) } };
    };
    const config = { endpoint: ENDPOINT, transport, cacheScope: 'ws:a' };
    const { result } = renderHook(
      () => ({
        list: useBifrost('{ users { total data { id } } }'),
        write: useBifrostMutation(
          'mutation Insert($detail: Insert_users) { users(insert: $detail) }',
          { invalidateQueries: ['users'] },
        ),
      }),
      { wrapper: wrapperFor(config, queryClient) },
    );
    await waitFor(() => expect(result.current.list.isSuccess).toBe(true));
    expect(reads).toBe(1);

    await act(async () => {
      await result.current.write.mutateAsync({ detail: { name: 'x' } });
    });

    await waitFor(() => expect(reads).toBe(2));
  });
});
