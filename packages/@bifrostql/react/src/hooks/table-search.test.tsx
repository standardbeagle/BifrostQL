import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { renderHook, waitFor, act } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ReactNode } from 'react';
import { BifrostProvider } from '../components/bifrost-provider';
import { useBifrostTable } from './use-bifrost-table';
import type { ColumnConfig } from './use-bifrost-table';

const COLUMNS: ColumnConfig[] = [
  { field: 'client_no', header: 'No' },
  { field: 'name', header: 'Name' },
];

const VIA = { table: 'contacts', fields: ['name', 'email'], key: 'client_id' };

interface Sent {
  query: string;
  variables?: Record<string, unknown>;
  signal?: AbortSignal;
}

type ChildAnswer = { total?: number; rows: Record<string, unknown>[] };

/**
 * `clients` reads answer with no rows; `contacts` reads answer through
 * `child(term)`, which may return a promise the test resolves later.
 */
function createServer(
  child: (term: string) => ChildAnswer | Promise<ChildAnswer>,
) {
  const sent: Sent[] = [];
  const respond = (data: unknown) =>
    ({
      ok: true,
      status: 200,
      statusText: 'OK',
      json: () => Promise.resolve({ data }),
    }) as Response;
  const fetchMock = vi.fn(
    async (_input: RequestInfo | URL, init?: RequestInit) => {
      const body = JSON.parse(String(init?.body)) as Sent;
      sent.push({ ...body, signal: init?.signal ?? undefined });
      if (body.query.includes('_dbSchema')) {
        return respond({ _grants: [], _dbSchema: [] });
      }
      if (body.query.includes('contacts(')) {
        const filter = body.variables?.filter as Record<string, unknown>;
        const first = (filter.or as Record<string, { _contains: string }>[])[0];
        const answer = await child(first.name._contains);
        return respond({
          contacts: {
            total: answer.total ?? answer.rows.length,
            data: answer.rows,
          },
        });
      }
      return respond({ clients: { total: 0, data: [] } });
    },
  );
  const parentReads = () =>
    sent.filter((body) => body.query.includes('clients('));
  const childReads = () =>
    sent.filter((body) => body.query.includes('contacts('));
  const lastParentFilter = () => parentReads().at(-1)?.variables?.filter;
  return { fetchMock, sent, parentReads, childReads, lastParentFilter };
}

function createWrapper() {
  const queryClient = new QueryClient({
    defaultOptions: { queries: { retry: false, gcTime: Infinity } },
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

let originalFetch: typeof globalThis.fetch;
beforeEach(() => {
  originalFetch = globalThis.fetch;
});
afterEach(() => {
  globalThis.fetch = originalFetch;
  vi.restoreAllMocks();
});

function install(server: ReturnType<typeof createServer>) {
  globalThis.fetch = server.fetchMock as unknown as typeof fetch;
}

async function search(
  result: { current: { search: { setSearch: (value: string) => void } } },
  term: string,
) {
  await act(async () => {
    result.current.search.setSearch(term);
    await new Promise((resolve) => setTimeout(resolve, 0));
  });
}

describe('useBifrostTable search: searchFields', () => {
  it('matches the term against the own fields on the server', async () => {
    const server = createServer(() => ({ rows: [] }));
    install(server);
    const { result } = renderHook(
      () =>
        useBifrostTable({
          table: 'clients',
          columns: COLUMNS,
          rowKey: 'client_no',
          urlSync: false,
          searchDebounceMs: 0,
          searchFields: ['name', 'code'],
        }),
      { wrapper: createWrapper() },
    );
    await waitFor(() => expect(result.current.loading).toBe(false));

    await search(result, '  acme ');

    await waitFor(() =>
      expect(server.lastParentFilter()).toEqual({
        or: [{ name: { _contains: 'acme' } }, { code: { _contains: 'acme' } }],
      }),
    );
    expect(server.childReads()).toHaveLength(0);
  });
});

describe('useBifrostTable search: searchVia', () => {
  function renderClients(
    server: ReturnType<typeof createServer>,
    extra: Partial<Parameters<typeof useBifrostTable>[0]> = {},
  ) {
    install(server);
    return renderHook(
      () =>
        useBifrostTable({
          table: 'clients',
          columns: COLUMNS,
          rowKey: 'client_no',
          urlSync: false,
          searchDebounceMs: 0,
          searchFields: ['name'],
          searchVia: VIA,
          ...extra,
        }),
      { wrapper: createWrapper() },
    );
  }

  it('ORs the own fields with the parent key in the de-duplicated child keys', async () => {
    const server = createServer(() => ({
      rows: [{ client_id: 7 }, { client_id: 3 }, { client_id: 7 }],
    }));
    const { result } = renderClients(server);
    await waitFor(() => expect(result.current.loading).toBe(false));

    await search(result, 'ann');

    await waitFor(() =>
      expect(server.lastParentFilter()).toEqual({
        or: [{ name: { _contains: 'ann' } }, { client_no: { _in: [7, 3] } }],
      }),
    );
    // The child read asks for one row past the limit, selecting only the key.
    expect(server.childReads()[0].query).toContain('limit: 1001');
    expect(server.childReads()[0].query).toMatch(/data \{\s*client_id\s*\}/);
    expect(result.current.search.truncated).toBe(false);
  });

  it('sends no _in branch when no child matches', async () => {
    const server = createServer(() => ({ rows: [] }));
    const { result } = renderClients(server);
    await waitFor(() => expect(result.current.loading).toBe(false));

    await search(result, 'zzz');

    await waitFor(() =>
      expect(server.lastParentFilter()).toEqual({
        name: { _contains: 'zzz' },
      }),
    );
    expect(
      server.parentReads().some((body) => JSON.stringify(body).includes('_in')),
    ).toBe(false);
  });

  it('reports a truncated child read instead of silently dropping matches', async () => {
    const server = createServer(() => ({
      rows: [{ client_id: 1 }, { client_id: 2 }, { client_id: 3 }],
    }));
    const { result } = renderClients(server, {
      searchVia: { ...VIA, limit: 2 },
    });
    await waitFor(() => expect(result.current.loading).toBe(false));

    await search(result, 'a');

    await waitFor(() => expect(result.current.search.truncated).toBe(true));
    expect(server.childReads()[0].query).toContain('limit: 3');

    await search(result, '');
    await waitFor(() => expect(result.current.search.truncated).toBe(false));
  });

  it('reports truncation when the server ceiling clamped the read below the limit', async () => {
    const server = createServer(() => ({
      total: 50,
      rows: [{ client_id: 1 }, { client_id: 2 }],
    }));
    const { result } = renderClients(server);
    await waitFor(() => expect(result.current.loading).toBe(false));

    await search(result, 'a');

    await waitFor(() => expect(result.current.search.truncated).toBe(true));
  });

  it('a slower answer for an older term never replaces the newer one', async () => {
    const pending = new Map<string, (answer: ChildAnswer) => void>();
    const server = createServer(
      (term) =>
        new Promise<ChildAnswer>((resolve) => pending.set(term, resolve)),
    );
    const { result } = renderClients(server);
    await waitFor(() => expect(result.current.loading).toBe(false));

    await search(result, 'a');
    await waitFor(() => expect(pending.has('a')).toBe(true));
    await search(result, 'ab');
    await waitFor(() => expect(pending.has('ab')).toBe(true));

    // The newer term answers first, then the older one.
    await act(async () => {
      pending.get('ab')!({ rows: [{ client_id: 2 }] });
    });
    await waitFor(() =>
      expect(server.lastParentFilter()).toEqual({
        or: [{ name: { _contains: 'ab' } }, { client_no: { _in: [2] } }],
      }),
    );
    await act(async () => {
      pending.get('a')!({ rows: [{ client_id: 1 }] });
      await new Promise((resolve) => setTimeout(resolve, 20));
    });

    expect(server.lastParentFilter()).toEqual({
      or: [{ name: { _contains: 'ab' } }, { client_no: { _in: [2] } }],
    });
    expect(
      server
        .parentReads()
        .some((body) =>
          JSON.stringify(body.variables ?? {}).includes('"_in":[1]'),
        ),
    ).toBe(false);
    // The stale read lost its observer and was aborted.
    expect(server.childReads()[0].signal?.aborted).toBe(true);
  });

  it('keeps the previous search on the table while the child read is in flight', async () => {
    let release: ((answer: ChildAnswer) => void) | undefined;
    const server = createServer(
      () => new Promise<ChildAnswer>((resolve) => (release = resolve)),
    );
    const { result } = renderClients(server);
    await waitFor(() => expect(result.current.loading).toBe(false));
    const readsBefore = server.parentReads().length;

    await search(result, 'ann');
    await waitFor(() => expect(release).toBeDefined());

    // No parent read with only half of the new search.
    expect(server.parentReads()).toHaveLength(readsBefore);
    await act(async () => release!({ rows: [{ client_id: 4 }] }));
    await waitFor(() =>
      expect(server.lastParentFilter()).toEqual({
        or: [{ name: { _contains: 'ann' } }, { client_no: { _in: [4] } }],
      }),
    );
  });

  it('a failed child read searches the own fields and says so', async () => {
    const server = createServer(() => Promise.reject(new Error('down')));
    const { result } = renderClients(server);
    await waitFor(() => expect(result.current.loading).toBe(false));

    await search(result, 'ann');

    await waitFor(() => expect(result.current.search.viaError).not.toBeNull());
    await waitFor(() =>
      expect(server.lastParentFilter()).toEqual({
        name: { _contains: 'ann' },
      }),
    );
  });

  it('a refetch that fails after an answer leaves the list standing, with the notice', async () => {
    let failing = false;
    const server = createServer(() =>
      failing
        ? Promise.reject(new Error('down'))
        : { rows: [{ client_id: 7 }] },
    );
    install(server);
    const queryClient = new QueryClient({
      defaultOptions: { queries: { retry: false, gcTime: Infinity } },
    });
    const { result } = renderHook(
      () =>
        useBifrostTable({
          table: 'clients',
          columns: COLUMNS,
          rowKey: 'client_no',
          urlSync: false,
          searchDebounceMs: 0,
          searchFields: ['name'],
          searchVia: VIA,
        }),
      {
        wrapper: ({ children }: { children: ReactNode }) => (
          <QueryClientProvider client={queryClient}>
            <BifrostProvider
              config={{ endpoint: 'http://localhost:5000/graphql' }}
            >
              {children}
            </BifrostProvider>
          </QueryClientProvider>
        ),
      },
    );
    await waitFor(() => expect(result.current.loading).toBe(false));
    await search(result, 'ann');
    await waitFor(() =>
      expect(server.lastParentFilter()).toEqual({
        or: [{ name: { _contains: 'ann' } }, { client_no: { _in: [7] } }],
      }),
    );
    expect(result.current.search.viaError).toBeNull();

    // The window regains focus, or the screen refetches after its own write:
    // the child read runs again and fails, while the cache keeps the answer.
    failing = true;
    const childReadsBefore = server.childReads().length;
    await act(async () => {
      await queryClient.refetchQueries();
    });

    await waitFor(() => expect(result.current.search.viaError).not.toBeNull());
    expect(server.childReads().length).toBeGreaterThan(childReadsBefore);
    expect(result.current.search.viaError?.message).toContain('down');
    await waitFor(() =>
      expect(server.lastParentFilter()).toEqual({
        name: { _contains: 'ann' },
      }),
    );
    expect(result.current.error).toBeNull();

    // The next good answer is taken again.
    failing = false;
    await act(async () => {
      await queryClient.refetchQueries();
    });
    await waitFor(() => expect(result.current.search.viaError).toBeNull());
    await waitFor(() =>
      expect(server.lastParentFilter()).toEqual({
        or: [{ name: { _contains: 'ann' } }, { client_no: { _in: [7] } }],
      }),
    );
  });

  it('filters on the table rowKey, not on a column named id', async () => {
    const server = createServer(() => ({ rows: [{ client_id: 9 }] }));
    const { result } = renderClients(server, { searchFields: [] });
    await waitFor(() => expect(result.current.loading).toBe(false));

    await search(result, 'x');

    await waitFor(() =>
      expect(server.lastParentFilter()).toEqual({ client_no: { _in: [9] } }),
    );
    expect(JSON.stringify(server.lastParentFilter())).not.toContain('"id"');
  });

  it('refuses a composite rowKey with no parentKey at render', () => {
    const server = createServer(() => ({ rows: [] }));
    vi.spyOn(console, 'error').mockImplementation(() => {});
    expect(() =>
      renderClients(server, { rowKey: ['account_id', 'client_no'] }),
    ).toThrow(/needs `parentKey`/);
  });

  it('accepts a composite rowKey with a parentKey', async () => {
    const server = createServer(() => ({ rows: [{ client_id: 5 }] }));
    const { result } = renderClients(server, {
      rowKey: ['account_id', 'client_no'],
      searchVia: { ...VIA, parentKey: 'client_uid' },
    });
    await waitFor(() => expect(result.current.loading).toBe(false));

    await search(result, 'x');

    await waitFor(() =>
      expect(server.lastParentFilter()).toEqual({
        or: [{ name: { _contains: 'x' } }, { client_uid: { _in: [5] } }],
      }),
    );
  });

  it('returns to the first page on a new search', async () => {
    const server = createServer(() => ({ rows: [] }));
    const { result } = renderClients(server);
    await waitFor(() => expect(result.current.loading).toBe(false));
    act(() => result.current.pagination.setPage(3));
    expect(result.current.pagination.page).toBe(3);

    await search(result, 'x');

    await waitFor(() => expect(result.current.pagination.page).toBe(0));
  });
});
