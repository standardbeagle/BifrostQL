import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { renderHook, waitFor, act } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ReactNode } from 'react';
import { BifrostProvider } from '../components/bifrost-provider';
import { BifrostValidationError } from '../utils/graphql-client';
import {
  buildInsertMutation,
  buildUpdateMutation,
} from '../utils/mutation-builder';
import { useBifrostMutation } from './use-bifrost-mutation';
import { useBifrostDiff } from './use-bifrost-diff';
import { useBifrostBatch } from './use-bifrost-batch';
import { useBifrostTable } from './use-bifrost-table';
import { usePolicy } from './use-policy';
import type { ColumnConfig } from './use-bifrost-table';

/**
 * A `_dbSchema` table entry as the server projects it: policy flags plus each
 * column's effective rules.
 */
const USERS_SCHEMA = {
  graphQlName: 'users',
  primaryKeys: ['id'],
  allowedActions: ['read', 'create', 'update', 'delete'],
  columns: [
    {
      graphQlName: 'id',
      readable: true,
      writable: false,
      paramType: 'Int!',
      required: false,
    },
    {
      graphQlName: 'name',
      readable: true,
      writable: true,
      paramType: 'String!',
      required: true,
      maxLength: 10,
    },
    {
      graphQlName: 'email',
      readable: true,
      writable: true,
      paramType: 'String',
      required: false,
      inputType: 'email',
    },
    {
      graphQlName: 'age',
      readable: true,
      writable: true,
      paramType: 'Int',
      required: false,
      min: '0',
    },
  ],
};

const ORDERS_SCHEMA = {
  graphQlName: 'orders',
  primaryKeys: ['id'],
  allowedActions: ['read', 'create', 'update', 'delete'],
  columns: [
    {
      graphQlName: 'id',
      readable: true,
      writable: false,
      paramType: 'Int!',
      required: false,
    },
    {
      graphQlName: 'total',
      readable: true,
      writable: true,
      paramType: 'Decimal!',
      required: true,
      min: '0',
    },
  ],
};

const SCHEMAS: Record<string, unknown> = {
  users: USERS_SCHEMA,
  orders: ORDERS_SCHEMA,
};

const ROWS = [
  { id: 1, name: 'Alice', email: 'alice@test.com', age: 30 },
  { id: 2, name: 'Bob', email: 'bob@test.com', age: 25 },
];

interface SentBody {
  query: string;
  variables?: Record<string, unknown>;
}

/**
 * Answers `_dbSchema` reads from {@link SCHEMAS}, table reads with
 * {@link ROWS}, and every write with success. `sent` records each request.
 */
function createServer() {
  const sent: SentBody[] = [];
  const fetchMock = vi.fn((_input: RequestInfo | URL, init?: RequestInit) => {
    const body = JSON.parse(String(init?.body)) as SentBody;
    sent.push(body);
    let data: Record<string, unknown>;
    if (body.query.includes('_dbSchema')) {
      const table = SCHEMAS[String(body.variables?.table)];
      data = { _grants: [], _dbSchema: table ? [table] : [] };
    } else if (body.query.startsWith('mutation Batch')) {
      const field = /\{ (\w+_batch)\(/.exec(body.query)![1];
      data = { [field]: 1 };
    } else if (body.query.startsWith('mutation')) {
      data = { users: 1 };
    } else {
      data = { users: { total: ROWS.length, data: ROWS } };
    }
    return Promise.resolve({
      ok: true,
      status: 200,
      statusText: 'OK',
      json: () => Promise.resolve({ data }),
    } as Response);
  });
  const writes = () => sent.filter((body) => body.query.startsWith('mutation'));
  const schemaReads = () =>
    sent.filter((body) => body.query.includes('_dbSchema'));
  return { fetchMock, sent, writes, schemaReads };
}

function createWrapper() {
  const queryClient = new QueryClient({
    defaultOptions: {
      queries: { retry: false, gcTime: Infinity },
      mutations: { retry: false },
    },
  });
  return function Wrapper({ children }: { children: ReactNode }) {
    return (
      <QueryClientProvider client={queryClient}>
        <BifrostProvider config={{ endpoint: 'http://localhost:5000/graphql' }}>
          {children}
        </BifrostProvider>
      </QueryClientProvider>
    );
  };
}

let server: ReturnType<typeof createServer>;
let originalFetch: typeof globalThis.fetch;

beforeEach(() => {
  originalFetch = globalThis.fetch;
  server = createServer();
  globalThis.fetch = server.fetchMock as unknown as typeof fetch;
});

afterEach(() => {
  globalThis.fetch = originalFetch;
  vi.restoreAllMocks();
});

async function rejection(promise: Promise<unknown>): Promise<unknown> {
  try {
    await promise;
  } catch (error) {
    return error;
  }
  throw new Error('expected the call to reject');
}

describe('usePolicy: rules', () => {
  it('exposes the table rules from the same _dbSchema read as the policy flags', async () => {
    const { result } = renderHook(() => usePolicy('users'), {
      wrapper: createWrapper(),
    });
    await waitFor(() => expect(result.current.isLoading).toBe(false));

    expect(server.schemaReads()).toHaveLength(1);
    expect(server.schemaReads()[0].query).toMatch(
      /columns \{[^}]*\bmaxLength\b[^}]*\binputType\b/,
    );
    expect(result.current.writable('name')).toBe(true);
    expect(
      result.current.rules?.columns.find((c) => c.graphQlName === 'name')
        ?.maxLength,
    ).toBe(10);
  });

  it('has no rules with no table named', async () => {
    const { result } = renderHook(() => usePolicy(), {
      wrapper: createWrapper(),
    });
    await waitFor(() => expect(result.current.isLoading).toBe(false));
    expect(result.current.rules).toBeUndefined();
  });
});

describe('useBifrostMutation: validate', () => {
  it('does not send an insert that breaks a rule, and rejects with the server shape', async () => {
    const { result } = renderHook(
      () =>
        useBifrostMutation(buildInsertMutation('users'), {
          validate: { table: 'users', mode: 'insert' },
        }),
      { wrapper: createWrapper() },
    );

    const error = await rejection(
      result.current.mutateAsync({
        detail: { email: 'not an email', age: -1 },
      }),
    );

    expect(error).toBeInstanceOf(BifrostValidationError);
    const refusal = error as BifrostValidationError;
    expect(refusal.message).toBe(
      'name is required.; email must be a valid email address.; age must be at least 0.',
    );
    expect(refusal.code).toBe('BIFROST_EXECUTION_ERROR');
    expect(refusal.fieldErrors.map((e) => e.field)).toEqual([
      'name',
      'email',
      'age',
    ]);
    expect(server.writes()).toHaveLength(0);
    expect(server.schemaReads()).toHaveLength(1);
  });

  it('sends a valid row, reading the rules once', async () => {
    const { result } = renderHook(
      () =>
        useBifrostMutation(buildInsertMutation('users'), {
          validate: { table: 'users', mode: 'insert' },
        }),
      { wrapper: createWrapper() },
    );

    await act(() => result.current.mutateAsync({ detail: { name: 'Carol' } }));
    await act(() => result.current.mutateAsync({ detail: { name: 'Dan' } }));

    expect(server.writes()).toHaveLength(2);
    expect(server.schemaReads()).toHaveLength(1);
  });

  it('an update need not repeat untouched required fields', async () => {
    const { result } = renderHook(
      () =>
        useBifrostMutation(buildUpdateMutation('users'), {
          validate: { table: 'users', mode: 'update' },
        }),
      { wrapper: createWrapper() },
    );

    await act(() => result.current.mutateAsync({ detail: { id: 1, age: 31 } }));
    expect(server.writes()).toHaveLength(1);
  });

  it('uses rules passed in, without reading _dbSchema', async () => {
    const { result } = renderHook(
      () =>
        useBifrostMutation(buildInsertMutation('users'), {
          validate: {
            table: { columns: [{ graphQlName: 'name', maxLength: 2 }] },
            mode: 'insert',
          },
        }),
      { wrapper: createWrapper() },
    );

    const error = await rejection(
      result.current.mutateAsync({ detail: { name: 'abc' } }),
    );
    expect((error as BifrostValidationError).message).toBe(
      'name must be at most 2 characters.',
    );
    expect(server.sent).toHaveLength(0);
  });

  it('keeps an unanswered call key for the retry when a refused call comes between', async () => {
    const keys: Array<string | undefined> = [];
    let failNext = true;
    server.fetchMock.mockImplementation((_input, init) => {
      const body = JSON.parse(String(init?.body)) as SentBody;
      keys.push((init?.headers as Record<string, string>)['Idempotency-Key']);
      if (failNext) {
        failNext = false;
        return Promise.reject(new TypeError('network down'));
      }
      return Promise.resolve({
        ok: true,
        status: 200,
        statusText: 'OK',
        json: () => Promise.resolve({ data: { users: 1 }, query: body.query }),
      } as Response);
    });
    const { result } = renderHook(
      () =>
        useBifrostMutation(buildInsertMutation('users'), {
          validate: {
            table: { columns: [{ graphQlName: 'name', required: true }] },
            mode: 'insert',
          },
        }),
      { wrapper: createWrapper() },
    );

    await rejection(result.current.mutateAsync({ detail: { name: 'Carol' } }));
    await rejection(result.current.mutateAsync({ detail: {} }));
    await act(() => result.current.mutateAsync({ detail: { name: 'Carol' } }));

    expect(keys).toHaveLength(2);
    expect(keys[1]).toBe(keys[0]);
  });
});

describe('useBifrostDiff: validate', () => {
  it('does not send changed fields that break a rule', async () => {
    const { result } = renderHook(
      () => useBifrostDiff({ table: 'users', idField: 'id', validate: true }),
      { wrapper: createWrapper() },
    );

    const error = await rejection(
      result.current.mutateAsync({
        id: 1,
        original: ROWS[0],
        updated: { ...ROWS[0], name: 'Alexandria the Great' },
      }),
    );

    expect((error as BifrostValidationError).fieldErrors).toEqual([
      {
        field: 'name',
        message: 'name must be at most 10 characters.',
        code: 'BIFROST_EXECUTION_ERROR',
      },
    ]);
    expect(server.writes()).toHaveLength(0);
  });

  it('checks only what changed, as an update', async () => {
    const { result } = renderHook(
      () => useBifrostDiff({ table: 'users', idField: 'id', validate: true }),
      { wrapper: createWrapper() },
    );

    // `name` is required but untouched: a partial update must not demand it.
    await act(() =>
      result.current.mutateAsync({
        id: 1,
        original: { id: 1, age: 30 },
        updated: { id: 1, age: 31 },
      }),
    );

    expect(server.writes()).toHaveLength(1);
    expect(server.writes()[0].variables).toEqual({
      detail: { id: 1, age: 31 },
    });
  });
});

describe('useBifrostBatch: validate', () => {
  it('refuses the whole batch with nothing sent, naming each bad operation', async () => {
    const { result } = renderHook(() => useBifrostBatch({ validate: true }), {
      wrapper: createWrapper(),
    });

    const error = await rejection(
      result.current.mutateAsync([
        { type: 'insert', table: 'users', data: { name: 'Carol' } },
        { type: 'insert', table: 'users', data: { email: 'x' } },
        { type: 'update', table: 'orders', id: 7, data: { total: -5 } },
        { type: 'delete', table: 'users', id: 2 },
      ]),
    );

    expect(error).toBeInstanceOf(BifrostValidationError);
    expect((error as BifrostValidationError).fieldErrors).toEqual([
      {
        field: 'name',
        message: 'name is required.',
        code: 'BIFROST_EXECUTION_ERROR',
        index: 1,
        table: 'users',
      },
      {
        field: 'email',
        message: 'email must be a valid email address.',
        code: 'BIFROST_EXECUTION_ERROR',
        index: 1,
        table: 'users',
      },
      {
        field: 'total',
        message: 'total must be at least 0.',
        code: 'BIFROST_EXECUTION_ERROR',
        index: 2,
        table: 'orders',
      },
    ]);
    expect(server.writes()).toHaveLength(0);
    expect(server.schemaReads().map((b) => b.variables?.table)).toEqual([
      'users',
      'orders',
    ]);
  });

  it('sends a batch whose updates omit untouched required fields', async () => {
    const { result } = renderHook(() => useBifrostBatch({ validate: true }), {
      wrapper: createWrapper(),
    });

    await act(() =>
      result.current.mutateAsync([
        { type: 'insert', table: 'users', data: { name: 'Carol' } },
        { type: 'update', table: 'users', id: 1, data: { age: 31 } },
      ]),
    );

    expect(server.writes()).toHaveLength(1);
  });
});

describe('useBifrostTable editing: _dbSchema rules', () => {
  const columns: ColumnConfig[] = [
    { field: 'id', header: 'ID', readOnly: true },
    { field: 'name', header: 'Name', editable: true },
    { field: 'age', header: 'Age', editable: true },
  ];

  it('shows the server sentence on the cell and does not save the row', async () => {
    const onRowUpdate = vi.fn().mockResolvedValue(undefined);
    const { result } = renderHook(
      () =>
        useBifrostTable({
          table: 'users',
          columns,
          onRowUpdate,
          urlSync: false,
        }),
      { wrapper: createWrapper() },
    );
    await waitFor(() => expect(result.current.loading).toBe(false));
    await waitFor(() => expect(result.current.policy.rules).toBeDefined());

    act(() => {
      result.current.editing.setCellValue('1', 'name', '');
      result.current.editing.setCellValue('1', 'age', -3);
    });
    let saved = true;
    await act(async () => {
      saved = await result.current.editing.saveRow('1');
    });

    expect(saved).toBe(false);
    expect(onRowUpdate).not.toHaveBeenCalled();
    expect(result.current.editing.getCellError('1', 'name')).toBe(
      'name is required.',
    );
    expect(result.current.editing.getCellError('1', 'age')).toBe(
      'age must be at least 0.',
    );
  });

  it('saves a valid change', async () => {
    const onRowUpdate = vi.fn().mockResolvedValue(undefined);
    const { result } = renderHook(
      () =>
        useBifrostTable({
          table: 'users',
          columns,
          onRowUpdate,
          urlSync: false,
        }),
      { wrapper: createWrapper() },
    );
    await waitFor(() => expect(result.current.policy.rules).toBeDefined());

    act(() => {
      result.current.editing.setCellValue('1', 'age', 31);
    });
    await act(async () => {
      await result.current.editing.saveRow('1');
    });

    expect(onRowUpdate).toHaveBeenCalledWith(ROWS[0], { age: 31 });
  });

  it('validateSchema: false leaves the rules to the server', async () => {
    const onRowUpdate = vi.fn().mockResolvedValue(undefined);
    const { result } = renderHook(
      () =>
        useBifrostTable({
          table: 'users',
          columns,
          onRowUpdate,
          urlSync: false,
          validateSchema: false,
        }),
      { wrapper: createWrapper() },
    );
    await waitFor(() => expect(result.current.policy.rules).toBeDefined());

    act(() => {
      result.current.editing.setCellValue('1', 'age', -3);
    });
    await act(async () => {
      await result.current.editing.saveRow('1');
    });

    expect(onRowUpdate).toHaveBeenCalledWith(ROWS[0], { age: -3 });
  });

  it('refuses a cell commit that breaks a rule', async () => {
    const { result } = renderHook(
      () =>
        useBifrostTable({
          table: 'users',
          columns,
          onRowUpdate: vi.fn(),
          urlSync: false,
        }),
      { wrapper: createWrapper() },
    );
    await waitFor(() => expect(result.current.policy.rules).toBeDefined());

    act(() => {
      result.current.editing.startEditing('1', 'name');
    });
    act(() => {
      result.current.editing.setCellValue('1', 'name', 'x'.repeat(11));
    });
    await act(async () => {
      await result.current.editing.commitCell();
    });

    expect(result.current.editing.getCellError('1', 'name')).toBe(
      'name must be at most 10 characters.',
    );
    expect(result.current.editing.editingCell).not.toBeNull();
  });
});
