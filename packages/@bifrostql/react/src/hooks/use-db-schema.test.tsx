import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { renderHook, waitFor, act } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ReactNode } from 'react';
import type { DbSchemaColumn, DbSchemaTable } from '@bifrostql/types';
import { BifrostProvider } from '../components/bifrost-provider';
import { COLUMN_RULE_FIELDS, BifrostValidationError } from '../utils';
import { buildInsertMutation } from '../utils/mutation-builder';
import { useDbSchema } from './use-db-schema';
import { usePolicy } from './use-policy';
import { useBifrostMutation } from './use-bifrost-mutation';

/** A column as `dbColumnSchema` serves it, with no rules declared. */
function column(
  graphQlName: string,
  overrides: Partial<DbSchemaColumn> = {},
): DbSchemaColumn {
  return {
    dbName: graphQlName,
    graphQlName,
    readable: true,
    writable: true,
    paramType: 'Int!',
    dbType: 'int',
    isNullable: false,
    isReadOnly: false,
    isPrimaryKey: false,
    isIdentity: false,
    isLargeValue: false,
    required: false,
    maxLength: null,
    minLength: null,
    lengthUnit: 'codePoints',
    min: null,
    max: null,
    step: null,
    precision: null,
    scale: null,
    pattern: null,
    patternMessage: null,
    inputType: null,
    defaultValue: null,
    enumValues: null,
    enumLabels: null,
    metadata: [],
    ...overrides,
  };
}

function table(overrides: Partial<DbSchemaTable>): DbSchemaTable {
  return {
    schema: 'dbo',
    dbName: 'x',
    graphQlName: 'x',
    labelColumn: 'id',
    primaryKeys: ['id'],
    isEditable: true,
    allowedActions: ['read', 'create', 'update', 'delete'],
    metadata: [],
    columns: [column('id', { isPrimaryKey: true, isIdentity: true })],
    singleJoins: [],
    multiJoins: [],
    manyToManyJoins: [],
    indexes: [],
    ...overrides,
  };
}

const USERS = table({
  dbName: 'users',
  graphQlName: 'users',
  labelColumn: 'name',
  allowedActions: ['read', 'update'],
  columns: [
    column('id', { isPrimaryKey: true, isIdentity: true, writable: false }),
    column('name', {
      paramType: 'String!',
      dbType: 'nvarchar',
      required: true,
      maxLength: 10,
    }),
    column('ssn', { readable: false, writable: false }),
  ],
});

/** Composite key, with a composite to-one link and a many-to-many. */
const ORDER_LINES = table({
  dbName: 'order_lines',
  graphQlName: 'order_lines',
  labelColumn: 'line_no',
  primaryKeys: ['order_id', 'line_no'],
  allowedActions: ['read'],
  columns: [
    column('order_id', { isPrimaryKey: true }),
    column('line_no', { isPrimaryKey: true }),
    column('region', { paramType: 'String!' }),
  ],
  singleJoins: [
    {
      name: 'order',
      fieldName: 'order',
      sourceColumnNames: ['order_id', 'region'],
      destinationTable: 'orders',
      destinationColumnNames: ['id', 'region'],
    },
  ],
  manyToManyJoins: [
    {
      name: 'tags',
      targetTable: 'tags',
      junctionTable: 'line_tags',
      junctionTargetField: 'tag',
      sourceColumnNames: ['order_id', 'line_no'],
      junctionSourceColumnNames: ['order_id', 'line_no'],
      junctionTargetColumnNames: ['tag_id'],
      targetColumnNames: ['id'],
      hasPayload: false,
    },
  ],
  indexes: [
    {
      name: 'PK_order_lines',
      isUnique: true,
      isClustered: true,
      isPrimaryKey: true,
      columns: ['order_id', 'line_no'],
    },
  ],
});

/** No key: the server answers `primaryKeys: null` and `isEditable: false`. */
const AUDIT_LOG = table({
  dbName: 'audit_log',
  graphQlName: 'audit_log',
  labelColumn: 'message',
  primaryKeys: null,
  isEditable: false,
  allowedActions: ['read'],
  columns: [column('message', { paramType: 'String' })],
});

interface SentBody {
  query: string;
  variables?: Record<string, unknown>;
}

interface ServerAnswer {
  tables: DbSchemaTable[];
  maxQueryRows?: number;
  grants?: string[];
}

/**
 * Answers like the server: the full `_dbSchema` (no argument) lists every
 * table, `_dbSchema(graphQlName:)` only the named one. `_grants` and
 * `_maxQueryRows` only when the document selects them. `answer` is read on
 * every request, so a test can change what the next read returns.
 */
function createServer(answer: () => ServerAnswer) {
  const sent: SentBody[] = [];
  const fetchMock = vi.fn((_input: RequestInfo | URL, init?: RequestInit) => {
    const body = JSON.parse(String(init?.body)) as SentBody;
    sent.push(body);
    const now = answer();
    const data: Record<string, unknown> = {};
    if (/\b_grants\b/.test(body.query)) data._grants = now.grants ?? [];
    if (/\b_maxQueryRows\b/.test(body.query) && now.maxQueryRows !== undefined)
      data._maxQueryRows = now.maxQueryRows;
    if (body.query.includes('_dbSchema')) {
      const named = body.variables?.table;
      data._dbSchema =
        named === undefined
          ? now.tables
          : now.tables.filter((t) => t.graphQlName === named);
    }
    if (body.query.startsWith('mutation')) data.users = 1;
    return Promise.resolve({
      ok: true,
      status: 200,
      statusText: 'OK',
      json: () => Promise.resolve({ data }),
    } as Response);
  });
  const schemaReads = () =>
    sent.filter((body) => body.query.includes('_dbSchema'));
  return { fetchMock, sent, schemaReads };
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

describe('useDbSchema', () => {
  let originalFetch: typeof globalThis.fetch;

  beforeEach(() => {
    originalFetch = globalThis.fetch;
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
    vi.restoreAllMocks();
  });

  it('reports loading, then the typed tables and _maxQueryRows from one full read', async () => {
    const server = createServer(() => ({
      tables: [USERS, ORDER_LINES],
      maxQueryRows: 5000,
    }));
    globalThis.fetch = server.fetchMock;

    const { result } = renderHook(() => useDbSchema(), {
      wrapper: createWrapper(),
    });

    expect(result.current.isLoading).toBe(true);
    expect(result.current.tables).toEqual([]);
    expect(result.current.maxQueryRows).toBeUndefined();
    await waitFor(() => expect(result.current.isLoading).toBe(false));

    expect(result.current.tables.map((t) => t.graphQlName)).toEqual([
      'users',
      'order_lines',
    ]);
    expect(result.current.maxQueryRows).toBe(5000);
    expect(result.current.findTable('users')).toEqual(USERS);
    expect(result.current.findTable('missing')).toBeUndefined();
    expect(result.current.isError).toBe(false);

    // One request: the whole model, no table named, no user name in the text.
    expect(server.sent).toHaveLength(1);
    const [body] = server.sent;
    expect(body.variables).toBeUndefined();
    expect(body.query).toMatch(/\b_maxQueryRows\b/);
    expect(body.query).toMatch(/_dbSchema \{/);
    expect(body.query).not.toMatch(/_dbSchema\(/);
    // `_grants` is left out: SchemaFieldSchemaGenerator does not declare it,
    // so selecting it would fail the whole read on a schema-field server.
    expect(body.query).not.toMatch(/\b_grants\b/);
  });

  it('selects every field edit-db reads, the policy flags and every validation rule', async () => {
    const server = createServer(() => ({ tables: [], maxQueryRows: 1 }));
    globalThis.fetch = server.fetchMock;
    const { result } = renderHook(() => useDbSchema(), {
      wrapper: createWrapper(),
    });
    await waitFor(() => expect(result.current.isLoading).toBe(false));

    const query = server.sent[0].query;
    const block = (field: string) => {
      const match = new RegExp(`\\b${field} \\{([^}]*)\\}`).exec(query);
      expect(match, `${field} block`).not.toBeNull();
      return new Set(match![1].trim().split(/\s+/));
    };
    const columns = new RegExp(
      '\\bcolumns \\{([^{}]*)metadata \\{ key value \\}([^{}]*)\\}',
    ).exec(query);
    expect(columns, 'columns block').not.toBeNull();
    const columnFields = new Set(
      `${columns![1]} ${columns![2]}`.trim().split(/\s+/),
    );
    for (const field of [
      ...COLUMN_RULE_FIELDS.split(' '),
      'dbName',
      'readable',
      'writable',
      'isPrimaryKey',
      'isIdentity',
      'isNullable',
      'isReadOnly',
      'isLargeValue',
      'defaultValue',
      'enumLabels',
    ]) {
      expect(columnFields, `columns.${field}`).toContain(field);
    }
    for (const field of [
      'schema',
      'dbName',
      'graphQlName',
      'labelColumn',
      'primaryKeys',
      'isEditable',
      'allowedActions',
    ]) {
      expect(query).toMatch(new RegExp(`_dbSchema \\{[^{]*\\b${field}\\b`));
    }
    for (const join of ['singleJoins', 'multiJoins']) {
      expect([...block(join)].sort()).toEqual(
        [
          'destinationColumnNames',
          'destinationTable',
          'fieldName',
          'name',
          'sourceColumnNames',
        ].sort(),
      );
    }
    expect([...block('manyToManyJoins')].sort()).toEqual(
      [
        'hasPayload',
        'junctionSourceColumnNames',
        'junctionTable',
        'junctionTargetColumnNames',
        'junctionTargetField',
        'name',
        'sourceColumnNames',
        'targetColumnNames',
        'targetTable',
      ].sort(),
    );
    expect([...block('indexes')].sort()).toEqual(
      ['columns', 'isClustered', 'isPrimaryKey', 'isUnique', 'name'].sort(),
    );
  });

  it('leaves maxQueryRows undefined when the answer has no _maxQueryRows', async () => {
    const server = createServer(() => ({ tables: [USERS] }));
    globalThis.fetch = server.fetchMock;
    const { result } = renderHook(() => useDbSchema(), {
      wrapper: createWrapper(),
    });
    await waitFor(() => expect(result.current.isLoading).toBe(false));

    expect(result.current.maxQueryRows).toBeUndefined();
    expect(result.current.tables).toEqual([USERS]);
  });

  it('keeps a composite key in key order, with composite joins paired by position', async () => {
    const server = createServer(() => ({
      tables: [ORDER_LINES],
      maxQueryRows: 100,
    }));
    globalThis.fetch = server.fetchMock;
    const { result } = renderHook(() => useDbSchema(), {
      wrapper: createWrapper(),
    });
    await waitFor(() => expect(result.current.isLoading).toBe(false));

    const lines = result.current.findTable('order_lines')!;
    expect(lines.primaryKeys).toEqual(['order_id', 'line_no']);
    expect(
      lines.columns.filter((c) => c.isPrimaryKey).map((c) => c.graphQlName),
    ).toEqual(['order_id', 'line_no']);
    expect(lines.singleJoins[0].sourceColumnNames).toEqual([
      'order_id',
      'region',
    ]);
    expect(lines.singleJoins[0].destinationColumnNames).toEqual([
      'id',
      'region',
    ]);
    expect(lines.manyToManyJoins[0].junctionSourceColumnNames).toEqual([
      'order_id',
      'line_no',
    ]);
    expect(lines.indexes[0].columns).toEqual(['order_id', 'line_no']);
  });

  it('serves a table with no key as it is, without inventing one', async () => {
    const server = createServer(() => ({
      tables: [AUDIT_LOG],
      maxQueryRows: 100,
    }));
    globalThis.fetch = server.fetchMock;
    const { result } = renderHook(() => useDbSchema(), {
      wrapper: createWrapper(),
    });
    await waitFor(() => expect(result.current.isLoading).toBe(false));

    const log = result.current.findTable('audit_log')!;
    expect(log.primaryKeys).toBeNull();
    expect(log.isEditable).toBe(false);
    expect(log.columns.some((c) => c.isPrimaryKey)).toBe(false);
  });

  it('surfaces a failed read as error data, with no tables, without throwing', async () => {
    globalThis.fetch = vi.fn(() =>
      Promise.resolve({
        ok: false,
        status: 500,
        statusText: 'Internal Server Error',
        json: () => Promise.resolve({}),
      } as Response),
    );
    const { result } = renderHook(() => useDbSchema(), {
      wrapper: createWrapper(),
    });
    await waitFor(() => expect(result.current.isError).toBe(true));

    expect(result.current.error).toBeInstanceOf(Error);
    expect(result.current.isLoading).toBe(false);
    expect(result.current.tables).toEqual([]);
    expect(result.current.maxQueryRows).toBeUndefined();
    expect(result.current.findTable('users')).toBeUndefined();
  });

  it('reads again for a new identity, never serving the previous one', async () => {
    let tables = [USERS];
    const server = createServer(() => ({ tables, maxQueryRows: 10 }));
    globalThis.fetch = server.fetchMock;
    const { result, rerender } = renderHook(
      ({ identity }: { identity?: string }) => useDbSchema({ identity }),
      { wrapper: createWrapper(), initialProps: { identity: 'user-1' } },
    );
    await waitFor(() => expect(result.current.tables).toEqual([USERS]));

    tables = [AUDIT_LOG];
    rerender({ identity: 'user-2' });

    await waitFor(() => expect(result.current.tables).toEqual([AUDIT_LOG]));
    expect(server.sent).toHaveLength(2);
  });

  it('does not read while disabled', async () => {
    const server = createServer(() => ({ tables: [USERS] }));
    globalThis.fetch = server.fetchMock;
    const { result } = renderHook(() => useDbSchema({ enabled: false }), {
      wrapper: createWrapper(),
    });
    await act(() => Promise.resolve());
    expect(result.current.isLoading).toBe(false);
    expect(server.sent).toHaveLength(0);
  });
});

describe('useDbSchema shares its read with usePolicy and write validation', () => {
  let originalFetch: typeof globalThis.fetch;

  beforeEach(() => {
    originalFetch = globalThis.fetch;
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
    vi.restoreAllMocks();
  });

  it('one page with the full model and two tables policy reads _dbSchema once', async () => {
    const server = createServer(() => ({
      tables: [USERS, ORDER_LINES],
      maxQueryRows: 100,
      grants: ['dbo.users.update'],
    }));
    globalThis.fetch = server.fetchMock;

    const { result } = renderHook(
      () => ({
        schema: useDbSchema({ identity: 'user-1' }),
        users: usePolicy('users', { identity: 'user-1' }),
        lines: usePolicy('order_lines', { identity: 'user-1' }),
      }),
      { wrapper: createWrapper() },
    );
    await waitFor(() => {
      expect(result.current.schema.isLoading).toBe(false);
      expect(result.current.users.isLoading).toBe(false);
      expect(result.current.lines.isLoading).toBe(false);
    });

    // One `_dbSchema` request serves all three, plus one `_grants` read.
    expect(server.schemaReads()).toHaveLength(1);
    expect(server.schemaReads()[0].variables).toBeUndefined();
    expect(server.sent).toHaveLength(2);

    // usePolicy answers as it does from its own read.
    expect(result.current.users.grants).toEqual(['dbo.users.update']);
    expect(result.current.users.can('update')).toBe(true);
    expect(result.current.users.can('delete')).toBe(false);
    expect(result.current.users.readable('ssn')).toBe(false);
    expect(result.current.users.writable('name')).toBe(true);
    expect(result.current.users.hasColumn('order_id')).toBe(false);
    expect(
      result.current.users.rules?.columns.find((c) => c.graphQlName === 'name')
        ?.maxLength,
    ).toBe(10);
    expect(result.current.lines.can('read')).toBe(true);
    expect(result.current.lines.can('update')).toBe(false);
    expect(result.current.lines.hasColumn('order_id')).toBe(true);
  });

  it('usePolicy alone still reads only its own table', async () => {
    // Control for the test above: without useDbSchema the per-table read is
    // what goes out, so the sharing above is the full model's doing.
    const server = createServer(() => ({
      tables: [USERS, ORDER_LINES],
      grants: [],
    }));
    globalThis.fetch = server.fetchMock;
    const { result } = renderHook(
      () => usePolicy('users', { identity: 'user-1' }),
      { wrapper: createWrapper() },
    );
    await waitFor(() => expect(result.current.isLoading).toBe(false));

    expect(server.sent).toHaveLength(1);
    expect(server.sent[0].variables).toEqual({ table: 'users' });
    expect(result.current.can('update')).toBe(true);
  });

  it('a validated write after the full model loaded reads no schema again', async () => {
    const server = createServer(() => ({
      tables: [USERS],
      maxQueryRows: 100,
    }));
    globalThis.fetch = server.fetchMock;
    const { result } = renderHook(
      () => ({
        schema: useDbSchema(),
        insert: useBifrostMutation(buildInsertMutation('users'), {
          validate: { table: 'users', mode: 'insert' },
        }),
      }),
      { wrapper: createWrapper() },
    );
    await waitFor(() => expect(result.current.schema.isLoading).toBe(false));

    let error: unknown;
    await act(async () => {
      try {
        await result.current.insert.mutateAsync({
          detail: { name: 'far too long a name' },
        });
      } catch (caught) {
        error = caught;
      }
    });

    expect(error).toBeInstanceOf(BifrostValidationError);
    expect((error as BifrostValidationError).fieldErrors[0].field).toBe('name');
    // The full model's request is the only one: no per-table read, no
    // grants read, and the refused row is not sent.
    expect(server.sent).toHaveLength(1);
    expect(server.schemaReads()).toHaveLength(1);
  });

  it('usePolicy refresh() re-reads the shared model, and both hooks see the new answer', async () => {
    let allowed = ['read', 'update'];
    const server = createServer(() => ({
      tables: [{ ...USERS, allowedActions: allowed }],
      maxQueryRows: 100,
    }));
    globalThis.fetch = server.fetchMock;
    const { result } = renderHook(
      () => ({
        schema: useDbSchema(),
        users: usePolicy('users'),
      }),
      { wrapper: createWrapper() },
    );
    await waitFor(() => expect(result.current.users.can('update')).toBe(true));
    expect(server.schemaReads()).toHaveLength(1);

    allowed = ['read'];
    act(() => result.current.users.refresh());

    await waitFor(() => expect(result.current.users.can('update')).toBe(false));
    expect(result.current.schema.findTable('users')?.allowedActions).toEqual([
      'read',
    ]);
    expect(server.schemaReads()).toHaveLength(2);
  });

  it('useDbSchema refresh() also refreshes the policy answers taken from it', async () => {
    let allowed = ['read', 'update'];
    const server = createServer(() => ({
      tables: [{ ...USERS, allowedActions: allowed }],
      maxQueryRows: 100,
    }));
    globalThis.fetch = server.fetchMock;
    const { result } = renderHook(
      () => ({
        schema: useDbSchema(),
        users: usePolicy('users'),
      }),
      { wrapper: createWrapper() },
    );
    await waitFor(() => expect(result.current.users.can('update')).toBe(true));

    allowed = ['read'];
    act(() => result.current.schema.refresh());

    await waitFor(() => expect(result.current.users.can('update')).toBe(false));
    expect(server.schemaReads()).toHaveLength(2);
  });
});
