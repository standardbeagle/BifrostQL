import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { renderHook, waitFor, act } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { useEffect, useState, type ReactNode } from 'react';
import { flushSync } from 'react-dom';
import { BifrostProvider } from '../components/bifrost-provider';
import { useBifrostTable } from './use-bifrost-table';
import { usePolicy } from './use-policy';
import { fkLabelFields } from '../utils/grid-selection';
import { invalidateBifrostQueries } from '../utils/invalidation';
import type { TableFilter } from '../types';
import type {
  ColumnConfig,
  AggregateConfig,
  GroupByConfig,
  UrlSyncConfig,
  CustomSortFn,
  FilterPreset,
  ExportFormatter,
} from './use-bifrost-table';
import type { DbSchemaProjection } from '@bifrostql/types';

/** Every action allowed; the columns the editing fixtures use are writable. */
const FULL_ACCESS: DbSchemaProjection = {
  graphQlName: 'users',
  primaryKeys: ['id'],
  allowedActions: ['read', 'create', 'update', 'delete'],
  columns: ['id', 'name', 'email', 'age'].map((graphQlName) => ({
    graphQlName,
    readable: true,
    writable: true,
  })),
};

/**
 * Answers the table's data query with `response` (honouring `ok`/`status`)
 * and its `_dbSchema` policy query with `projection`. `null` leaves the table
 * unprojected, as the server does for a table the caller may not read.
 */
function createFetchMock(
  response: unknown,
  ok = true,
  status = 200,
  projection: DbSchemaProjection | null = FULL_ACCESS,
) {
  return vi.fn((_input: RequestInfo | URL, init?: RequestInit) => {
    const body = JSON.parse(String(init?.body));
    if (body.query.includes('_dbSchema')) {
      return Promise.resolve({
        ok: true,
        status: 200,
        statusText: 'OK',
        json: () =>
          Promise.resolve({
            data: { _grants: [], _dbSchema: projection ? [projection] : [] },
          }),
      } as Response);
    }
    return Promise.resolve({
      ok,
      status,
      statusText: ok ? 'OK' : 'Internal Server Error',
      json: () => Promise.resolve(response),
    } as Response);
  });
}

/**
 * Body of the most recent fetch whose query selects `field` — the table's
 * data query. The policy document goes out alongside it, so "the last fetch"
 * is not a stable name for the data query.
 */
function lastQueryBodySelecting(field: string): {
  query: string;
  variables?: Record<string, unknown>;
} {
  const calls = (globalThis.fetch as ReturnType<typeof vi.fn>).mock.calls;
  const bodies = calls.map((call) => JSON.parse(call[1].body));
  const match = bodies.filter((body) => body.query.includes(field)).pop();
  if (!match) throw new Error(`no fetch selected '${field}'`);
  return match;
}

/**
 * The first fetch that is not a schema read: the table's data query. The
 * policy read (which also names the table's key) may go out first.
 */
function firstDataCall(): [unknown, { body: string }] {
  const calls = (globalThis.fetch as ReturnType<typeof vi.fn>).mock.calls;
  const call = calls.find(
    (c) => !JSON.parse(String(c[1]?.body)).query.includes('_dbSchema'),
  );
  if (!call) throw new Error('no data query was sent');
  return call as [unknown, { body: string }];
}

/** Wrap rows in the server's paged envelope (`{ total, data }`). */
function paged(rows: unknown[], total = rows.length) {
  return { total, data: rows };
}

function createWrapper(
  endpoint = 'http://localhost:5000/graphql',
  headers?: Record<string, string>,
) {
  const queryClient = new QueryClient({
    defaultOptions: {
      queries: { retry: false, gcTime: 0 },
    },
  });

  return function Wrapper({ children }: { children: ReactNode }) {
    return (
      <QueryClientProvider client={queryClient}>
        <BifrostProvider config={{ endpoint, headers }}>
          {children}
        </BifrostProvider>
      </QueryClientProvider>
    );
  };
}

interface MockBlob {
  text: () => Promise<string>;
}

interface DownloadMock {
  contents: string[];
  blobs: MockBlob[];
  links: HTMLAnchorElement[];
  cleanup: () => void;
}

function setupDownloadMocks(): DownloadMock {
  const contents: string[] = [];
  const blobs: MockBlob[] = [];
  const links: HTMLAnchorElement[] = [];

  // Ensure URL methods exist in jsdom
  if (!URL.createObjectURL) {
    (URL as unknown as Record<string, unknown>).createObjectURL = () => '';
  }
  if (!URL.revokeObjectURL) {
    (URL as unknown as Record<string, unknown>).revokeObjectURL = () => {};
  }

  // Intercept Blob constructor to capture string content directly,
  // since jsdom doesn't support blob.text() or blob.arrayBuffer()
  const OrigBlob = globalThis.Blob;
  const origBlobCtor = globalThis.Blob;
  vi.spyOn(URL, 'createObjectURL').mockImplementation(() => 'blob:mock');
  globalThis.Blob = class extends OrigBlob {
    constructor(parts?: BlobPart[], options?: BlobPropertyBag) {
      super(parts, options);
      if (parts) {
        const text = parts
          .map((p) => (typeof p === 'string' ? p : ''))
          .join('');
        if (text) {
          contents.push(text);
          blobs.push({ text: () => Promise.resolve(text) });
        }
      }
    }
  } as typeof Blob;
  vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {});
  vi.spyOn(document, 'createElement').mockImplementation((tag: string) => {
    const el = document.createElementNS(
      'http://www.w3.org/1999/xhtml',
      tag,
    ) as HTMLAnchorElement;
    if (tag === 'a') {
      Object.defineProperty(el, 'click', { value: () => {} });
      links.push(el);
    }
    return el;
  });
  vi.spyOn(document.body, 'appendChild').mockImplementation((el) => el);
  vi.spyOn(document.body, 'removeChild').mockImplementation((el) => el);

  return {
    contents,
    blobs,
    links,
    cleanup: () => {
      globalThis.Blob = origBlobCtor;
      vi.restoreAllMocks();
    },
  };
}

const defaultColumns: ColumnConfig[] = [
  { field: 'id', header: 'ID', width: 80, sortable: true },
  { field: 'name', header: 'Name', sortable: true, filterable: true },
  { field: 'email', header: 'Email', sortable: true },
];

describe('useBifrostTable', () => {
  let originalFetch: typeof globalThis.fetch;

  beforeEach(() => {
    originalFetch = globalThis.fetch;
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
    vi.restoreAllMocks();
    // urlSync is on by default: a test that outlasts its debounce writes its sort/filter to
    // the URL, and the next test would read that state back on mount.
    window.history.replaceState(null, '', '/');
  });

  describe('column configuration', () => {
    it('returns configured columns', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      expect(result.current.columns).toEqual(defaultColumns);
    });

    it('derives fields from columns when fields not provided', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      const [, fetchOptions] = firstDataCall();
      const body = JSON.parse(fetchOptions.body);
      expect(body.query).toContain('id');
      expect(body.query).toContain('name');
      expect(body.query).toContain('email');
    });

    it('uses explicit fields when provided', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            fields: ['id', 'name'],
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      const [, fetchOptions] = firstDataCall();
      const body = JSON.parse(fetchOptions.body);
      expect(body.query).toContain('id');
      expect(body.query).toContain('name');
      expect(body.query).not.toContain('email');
    });

    it('selects every rowKey column even when no displayed column names it', async () => {
      globalThis.fetch = createFetchMock({ data: { lines: paged([]) } });
      const selected = (query: string) =>
        query.slice(query.indexOf('data')).match(/\b[a-z_]+\b/g) ?? [];

      const derived = renderHook(
        () =>
          useBifrostTable({
            table: 'lines',
            columns: [{ field: 'sku', header: 'SKU' }],
            rowKey: ['order_id', 'line_no'],
          }),
        { wrapper: createWrapper() },
      );
      await waitFor(() => expect(derived.result.current.loading).toBe(false));
      const derivedQuery = lastQueryBodySelecting('sku').query;
      expect(selected(derivedQuery)).toEqual(
        expect.arrayContaining(['sku', 'order_id', 'line_no']),
      );
      derived.unmount();

      const explicit = renderHook(
        () =>
          useBifrostTable({
            table: 'lines',
            columns: [{ field: 'sku', header: 'SKU' }],
            fields: ['sku', 'qty'],
            rowKey: 'line_uid',
          }),
        { wrapper: createWrapper() },
      );
      await waitFor(() => expect(explicit.result.current.loading).toBe(false));
      const explicitQuery = lastQueryBodySelecting('qty').query;
      expect(selected(explicitQuery)).toEqual(
        expect.arrayContaining(['sku', 'qty', 'line_uid']),
      );
      // The implicit default key is not forced onto a table that may lack it.
      expect(selected(explicitQuery)).not.toContain('id');
    });
  });

  describe('data fetching', () => {
    it('fetches data and returns rows', async () => {
      const mockUsers = [
        { id: 1, name: 'Alice', email: 'alice@test.com' },
        { id: 2, name: 'Bob', email: 'bob@test.com' },
      ];
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(result.current.data).toEqual(mockUsers);
    });

    it('exposes the unpaged match count as totalRows', async () => {
      const mockUsers = [{ id: 1, name: 'Alice', email: 'a@test.com' }];
      globalThis.fetch = createFetchMock({
        data: { users: paged(mockUsers, 57) },
      });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(result.current.data).toEqual(mockUsers);
      expect(result.current.totalRows).toBe(57);
    });

    it('returns empty array when no data', async () => {
      globalThis.fetch = createFetchMock({ data: { other: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(result.current.data).toEqual([]);
    });

    it('exposes loading state', () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      expect(result.current.loading).toBe(true);
    });

    it('exposes error state', async () => {
      globalThis.fetch = createFetchMock({}, false, 500);

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            retry: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.error).not.toBeNull());

      expect(result.current.error?.message).toContain('500');
    });

    it('exposes refetch function', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(typeof result.current.refetch).toBe('function');
    });
  });

  describe('sorting', () => {
    it('applies default sort', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultSort: [{ field: 'name', direction: 'asc' }],
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(result.current.sorting.current).toEqual([
        { field: 'name', direction: 'asc' },
      ]);

      const [, fetchOptions] = firstDataCall();
      const body = JSON.parse(fetchOptions.body);
      expect(body.query).toContain('sort:');
      expect(body.query).toContain('name_asc');
    });

    it('toggleSort cycles asc -> desc -> none', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.sorting.toggleSort('name');
      });
      expect(result.current.sorting.current).toEqual([
        { field: 'name', direction: 'asc' },
      ]);

      act(() => {
        result.current.sorting.toggleSort('name');
      });
      expect(result.current.sorting.current).toEqual([
        { field: 'name', direction: 'desc' },
      ]);

      act(() => {
        result.current.sorting.toggleSort('name');
      });
      expect(result.current.sorting.current).toEqual([]);
    });

    it('ignores toggleSort for non-sortable columns', async () => {
      const columns: ColumnConfig[] = [
        { field: 'id', header: 'ID', sortable: false },
        { field: 'name', header: 'Name', sortable: true },
      ];
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.sorting.toggleSort('id');
      });
      expect(result.current.sorting.current).toEqual([]);
    });

    it('replaces sort in single-sort mode', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            multiSort: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.sorting.toggleSort('name');
      });
      expect(result.current.sorting.current).toEqual([
        { field: 'name', direction: 'asc' },
      ]);

      act(() => {
        result.current.sorting.toggleSort('email');
      });
      expect(result.current.sorting.current).toEqual([
        { field: 'email', direction: 'asc' },
      ]);
    });

    it('accumulates sorts in multi-sort mode', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            multiSort: true,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.sorting.toggleSort('name');
      });
      act(() => {
        result.current.sorting.toggleSort('email');
      });
      expect(result.current.sorting.current).toEqual([
        { field: 'name', direction: 'asc' },
        { field: 'email', direction: 'asc' },
      ]);
    });

    it('setSorting replaces all sorts', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultSort: [{ field: 'name', direction: 'asc' }],
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.sorting.setSorting([
          { field: 'email', direction: 'desc' },
        ]);
      });
      expect(result.current.sorting.current).toEqual([
        { field: 'email', direction: 'desc' },
      ]);
    });

    it('resets page to 0 when sorting changes', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.pagination.setPage(3);
      });
      expect(result.current.pagination.page).toBe(3);

      act(() => {
        result.current.sorting.toggleSort('name');
      });
      expect(result.current.pagination.page).toBe(0);
    });
  });

  describe('filtering', () => {
    it('applies filters to query', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultFilter: { name: { _contains: 'alice' } },
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      const [, fetchOptions] = firstDataCall();
      const body = JSON.parse(fetchOptions.body);
      expect(body.query).toContain('filter: $filter');
      expect(body.variables).toEqual({
        filter: { name: { _contains: 'alice' } },
      });
    });

    it('setColumnFilter adds a filter for a specific field', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.filters.setColumnFilter('name', { _eq: 'Alice' });
      });
      expect(result.current.filters.current).toEqual({
        name: { _eq: 'Alice' },
      });
    });

    it('setColumnFilter removes filter when value is null', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultFilter: { name: { _eq: 'Alice' } },
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.filters.setColumnFilter('name', null);
      });
      expect(result.current.filters.current).toEqual({});
    });

    it('setColumnFilter removes filter when value is empty string', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultFilter: { name: 'Alice' },
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.filters.setColumnFilter('name', '');
      });
      expect(result.current.filters.current).toEqual({});
    });

    it('setFilters replaces all filters', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultFilter: { name: 'Alice' },
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.filters.setFilters({ email: { _contains: 'test' } });
      });
      expect(result.current.filters.current).toEqual({
        email: { _contains: 'test' },
      });
    });

    it('clearFilters removes all filters', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultFilter: { name: 'Alice', email: 'test' },
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.filters.clearFilters();
      });
      expect(result.current.filters.current).toEqual({});
    });

    it('resets page to 0 when filters change', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.pagination.setPage(2);
      });
      expect(result.current.pagination.page).toBe(2);

      act(() => {
        result.current.filters.setColumnFilter('name', 'test');
      });
      expect(result.current.pagination.page).toBe(0);
    });
  });

  describe('pagination', () => {
    it('uses default page size of 25', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      expect(result.current.pagination.pageSize).toBe(25);

      await waitFor(() => expect(result.current.loading).toBe(false));

      const [, fetchOptions] = firstDataCall();
      const body = JSON.parse(fetchOptions.body);
      expect(body.query).toContain('limit: 25');
      expect(body.query).toContain('offset: 0');
    });

    it('uses configured page size', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            pagination: { pageSize: 10 },
          }),
        { wrapper: createWrapper() },
      );

      expect(result.current.pagination.pageSize).toBe(10);

      await waitFor(() => expect(result.current.loading).toBe(false));

      const [, fetchOptions] = firstDataCall();
      const body = JSON.parse(fetchOptions.body);
      expect(body.query).toContain('limit: 10');
    });

    it('setPage updates offset in query', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            pagination: { pageSize: 10 },
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.pagination.setPage(2);
      });
      expect(result.current.pagination.page).toBe(2);
    });

    it('setPage ignores negative values', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.pagination.setPage(-1);
      });
      expect(result.current.pagination.page).toBe(0);
    });

    it('nextPage increments page', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.pagination.nextPage();
      });
      expect(result.current.pagination.page).toBe(1);

      act(() => {
        result.current.pagination.nextPage();
      });
      expect(result.current.pagination.page).toBe(2);
    });

    it('previousPage decrements page but not below 0', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.pagination.setPage(2);
      });

      act(() => {
        result.current.pagination.previousPage();
      });
      expect(result.current.pagination.page).toBe(1);

      act(() => {
        result.current.pagination.previousPage();
      });
      expect(result.current.pagination.page).toBe(0);

      act(() => {
        result.current.pagination.previousPage();
      });
      expect(result.current.pagination.page).toBe(0);
    });

    it('setPageSize resets page to 0', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.pagination.setPage(3);
      });

      act(() => {
        result.current.pagination.setPageSize(50);
      });
      expect(result.current.pagination.pageSize).toBe(50);
      expect(result.current.pagination.page).toBe(0);
    });
  });

  describe('row selection', () => {
    it('starts with empty selection', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      expect(result.current.selection.selectedRows).toEqual([]);
    });

    it('toggleRow adds a row to selection', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      const row = { id: 1, name: 'Alice', email: 'alice@test.com' };

      act(() => {
        result.current.selection.toggleRow(row);
      });
      expect(result.current.selection.selectedRows).toEqual([row]);
    });

    it('toggleRow removes a previously selected row', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      const row = { id: 1, name: 'Alice', email: 'alice@test.com' };

      act(() => {
        result.current.selection.toggleRow(row);
      });
      expect(result.current.selection.selectedRows).toHaveLength(1);

      act(() => {
        result.current.selection.toggleRow(row);
      });
      expect(result.current.selection.selectedRows).toEqual([]);
    });

    it('selectAll sets all provided rows as selected', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      const rows = [
        { id: 1, name: 'Alice', email: 'alice@test.com' },
        { id: 2, name: 'Bob', email: 'bob@test.com' },
      ];

      act(() => {
        result.current.selection.selectAll(rows);
      });
      expect(result.current.selection.selectedRows).toEqual(rows);
    });

    it('clearSelection removes all selected rows', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      const rows = [
        { id: 1, name: 'Alice', email: 'alice@test.com' },
        { id: 2, name: 'Bob', email: 'bob@test.com' },
      ];

      act(() => {
        result.current.selection.selectAll(rows);
      });
      expect(result.current.selection.selectedRows).toHaveLength(2);

      act(() => {
        result.current.selection.clearSelection();
      });
      expect(result.current.selection.selectedRows).toEqual([]);
    });

    it('uses custom rowKey for identity comparison', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            rowKey: 'email',
          }),
        { wrapper: createWrapper() },
      );

      const row1 = { id: 1, name: 'Alice', email: 'alice@test.com' };
      const row1Copy = {
        id: 99,
        name: 'Alice Updated',
        email: 'alice@test.com',
      };

      act(() => {
        result.current.selection.toggleRow(row1);
      });
      expect(result.current.selection.selectedRows).toHaveLength(1);

      act(() => {
        result.current.selection.toggleRow(row1Copy);
      });
      expect(result.current.selection.selectedRows).toEqual([]);
    });
  });

  describe('selection follows the result set', () => {
    const alice = { id: 1, name: 'Alice', email: 'a@test.com' };
    const bob = { id: 2, name: 'Bob', email: 'b@test.com' };

    function renderSelecting(filter?: Record<string, unknown>) {
      globalThis.fetch = createFetchMock({
        data: { users: paged([alice, bob], 60) },
      });
      return renderHook(
        (props: { filter?: Record<string, unknown> }) =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            filter: props.filter as never,
            filterDebounceMs: 0,
            searchDebounceMs: 0,
            searchFields: ['name'],
            urlSync: false,
          }),
        { wrapper: createWrapper(), initialProps: { filter } },
      );
    }

    async function selectAlice(
      result: ReturnType<typeof renderSelecting>['result'],
    ) {
      await waitFor(() => expect(result.current.data).toHaveLength(2));
      act(() => {
        result.current.selection.toggleRow(alice);
      });
      expect(result.current.selection.selectedRows).toEqual([alice]);
    }

    it('clears the selection when a column filter changes', async () => {
      const { result } = renderSelecting();
      await selectAlice(result);

      act(() => {
        result.current.filters.setColumnFilter('name', { _contains: 'B' });
      });

      await waitFor(() =>
        expect(result.current.selection.selectedRows).toEqual([]),
      );
    });

    it('clears the selection when the search term changes', async () => {
      const { result } = renderSelecting();
      await selectAlice(result);

      act(() => {
        result.current.search.setSearch('bo');
      });

      await waitFor(() =>
        expect(result.current.selection.selectedRows).toEqual([]),
      );
    });

    it('clears the selection when the controlled filter changes', async () => {
      const { result, rerender } = renderSelecting({ team: 'red' });
      await selectAlice(result);

      rerender({ filter: { team: 'blue' } });

      await waitFor(() =>
        expect(result.current.selection.selectedRows).toEqual([]),
      );
    });

    it('keeps the selection across pages and sorts', async () => {
      const { result } = renderSelecting();
      await selectAlice(result);

      act(() => {
        result.current.pagination.nextPage();
      });
      await waitFor(() => expect(result.current.pagination.page).toBe(1));
      act(() => {
        result.current.sorting.toggleSort('name');
      });
      await waitFor(() =>
        expect(lastQueryBodySelecting('users').query).toContain('name_asc'),
      );

      expect(result.current.selection.selectedRows).toEqual([alice]);
    });
  });

  describe('composite row keys', () => {
    // Two lines of one order: they share order_id and differ on line_no.
    const line1 = { order_id: 7, line_no: 1, qty: 2 };
    const line2 = { order_id: 7, line_no: 2, qty: 5 };

    it('selects rows that share one key column as distinct rows', async () => {
      // Arrange
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });
      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            rowKey: ['order_id', 'line_no'],
          }),
        { wrapper: createWrapper() },
      );

      // Act
      act(() => {
        result.current.selection.toggleRow(line1);
      });
      act(() => {
        result.current.selection.toggleRow(line2);
      });

      // Assert: both lines selected; neither toggled the other off.
      expect(result.current.selection.selectedRows).toEqual([line1, line2]);

      // Act: toggling line1 again removes only line1.
      act(() => {
        result.current.selection.toggleRow({ ...line1, qty: 99 });
      });
      expect(result.current.selection.selectedRows).toEqual([line2]);
    });

    it('filters expanded children on every parent key column', async () => {
      // Arrange
      globalThis.fetch = createFetchMock({ data: { lines: paged([]) } });
      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            expandable: true,
            rowKey: ['order_id', 'line_no'],
            childQuery: { table: 'lines', fields: ['id'] },
          }),
        { wrapper: createWrapper() },
      );

      // Act
      act(() => {
        result.current.expansion.fetchChildData('row', line2);
      });

      // Assert: an AND over both key columns, never one column alone.
      await waitFor(() => {
        const childBody = lastQueryBodySelecting('lines');
        expect(childBody.variables).toEqual({
          filter: {
            and: [{ order_id: { _eq: 7 } }, { line_no: { _eq: 2 } }],
          },
        });
      });
    });

    it('reports a parent/child key column count mismatch on the row', async () => {
      // Arrange
      globalThis.fetch = createFetchMock({ data: { lines: paged([]) } });
      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            expandable: true,
            rowKey: ['order_id', 'line_no'],
            childQuery: {
              table: 'lines',
              fields: ['id'],
              childFilterField: 'order_id',
            },
          }),
        { wrapper: createWrapper() },
      );

      // Act
      act(() => {
        result.current.expansion.fetchChildData('row', line2);
      });

      // Assert: refused on the row; no child query joined on one column.
      expect(
        result.current.expansion.getChildData('row').error?.message,
      ).toMatch(/same number of columns/);
      expect(() => lastQueryBodySelecting('lines')).toThrow();
    });
  });

  describe('integration', () => {
    it('combines sorting, filtering, and pagination in query', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultSort: [{ field: 'name', direction: 'asc' }],
            defaultFilter: { name: { _contains: 'a' } },
            pagination: { pageSize: 10 },
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      const [, fetchOptions] = firstDataCall();
      const body = JSON.parse(fetchOptions.body);
      expect(body.query).toContain('filter:');
      expect(body.query).toContain('sort:');
      expect(body.query).toContain('limit: 10');
      expect(body.query).toContain('offset: 0');
    });
  });

  describe('URL sync', () => {
    let replaceStateSpy: ReturnType<typeof vi.spyOn>;
    // These tests swap in a fake location on another origin (http://localhost, not jsdom's
    // http://localhost:3000). Left in place, a later test's debounced URL write would hand
    // that cross-origin URL to the real replaceState, which throws SecurityError.
    const jsdomLocation = Object.getOwnPropertyDescriptor(window, 'location')!;

    beforeEach(() => {
      Object.defineProperty(window, 'location', {
        writable: true,
        configurable: true,
        value: { href: 'http://localhost/users', search: '' },
      });
      replaceStateSpy = vi
        .spyOn(window.history, 'replaceState')
        .mockImplementation(() => {});
    });

    afterEach(() => {
      replaceStateSpy.mockRestore();
      Object.defineProperty(window, 'location', jsdomLocation);
    });

    it('syncs state to URL when urlSync is enabled (default)', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.sorting.toggleSort('name');
      });

      await waitFor(() => {
        expect(replaceStateSpy).toHaveBeenCalled();
      });

      const lastCall =
        replaceStateSpy.mock.calls[replaceStateSpy.mock.calls.length - 1];
      const url = lastCall[2] as string;
      expect(url).toContain('table_sort=');
    });

    it('does not sync to URL when urlSync is false', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.sorting.toggleSort('name');
      });

      // Give time for any debounced calls.
      await act(async () => {
        await new Promise((r) => setTimeout(r, 600));
      });

      expect(replaceStateSpy).not.toHaveBeenCalled();
    });

    it('reads initial state from URL on mount', async () => {
      Object.defineProperty(window, 'location', {
        writable: true,
        configurable: true,
        value: {
          href: 'http://localhost/users?table_sort=name:desc&table_page=2&table_size=50',
          search: '?table_sort=name:desc&table_page=2&table_size=50',
        },
      });

      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
          }),
        { wrapper: createWrapper() },
      );

      expect(result.current.sorting.current).toEqual([
        { field: 'name', direction: 'desc' },
      ]);
      expect(result.current.pagination.page).toBe(2);
      expect(result.current.pagination.pageSize).toBe(50);
    });

    function setUrlSearch(search: string) {
      Object.defineProperty(window, 'location', {
        writable: true,
        configurable: true,
        value: { href: `http://localhost/users${search}`, search },
      });
    }

    it('ignores a URL page size outside the defaults', async () => {
      // Arrange: a crafted link asking for a million rows per page.
      setUrlSearch('?table_size=1000000');
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      // Act
      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      // Assert: the table's own default, and the query asks for it.
      expect(result.current.pagination.pageSize).toBe(25);
      await waitFor(() =>
        expect(lastQueryBodySelecting('users').query).toContain('limit: 25'),
      );
    });

    it('accepts only configured page sizes from the URL', async () => {
      // Arrange
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });
      const configured = {
        table: 'users',
        columns: defaultColumns,
        pagination: { pageSize: 20, pageSizeOptions: [20, 40] },
      };

      // Act / Assert: a listed option is restored ...
      setUrlSearch('?table_size=40');
      const listed = renderHook(() => useBifrostTable(configured), {
        wrapper: createWrapper(),
      });
      expect(listed.result.current.pagination.pageSize).toBe(40);

      // ... a default option the table did not list is not.
      setUrlSearch('?table_size=50');
      const unlisted = renderHook(() => useBifrostTable(configured), {
        wrapper: createWrapper(),
      });
      expect(unlisted.result.current.pagination.pageSize).toBe(20);
    });

    it('URL state overrides defaults on mount', async () => {
      Object.defineProperty(window, 'location', {
        writable: true,
        configurable: true,
        value: {
          href: 'http://localhost/users?table_sort=email:asc',
          search: '?table_sort=email:asc',
        },
      });

      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultSort: [{ field: 'name', direction: 'desc' }],
          }),
        { wrapper: createWrapper() },
      );

      expect(result.current.sorting.current).toEqual([
        { field: 'email', direction: 'asc' },
      ]);
    });

    it('uses custom prefix for URL params', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const urlSyncConfig: UrlSyncConfig = {
        enabled: true,
        prefix: 'grid',
      };

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            urlSync: urlSyncConfig,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.pagination.setPage(3);
      });

      await waitFor(() => {
        expect(replaceStateSpy).toHaveBeenCalled();
      });

      const lastCall =
        replaceStateSpy.mock.calls[replaceStateSpy.mock.calls.length - 1];
      const url = lastCall[2] as string;
      expect(url).toContain('grid_page=');
      expect(url).not.toContain('table_page=');
    });

    it('debounces URL updates', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const urlSyncConfig: UrlSyncConfig = {
        enabled: true,
        debounceMs: 100,
      };

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            urlSync: urlSyncConfig,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      replaceStateSpy.mockClear();

      act(() => {
        result.current.pagination.setPage(1);
      });
      act(() => {
        result.current.pagination.setPage(2);
      });
      act(() => {
        result.current.pagination.setPage(3);
      });

      // Before debounce fires, no calls should have been made
      expect(replaceStateSpy).not.toHaveBeenCalled();

      await waitFor(
        () => {
          expect(replaceStateSpy).toHaveBeenCalledTimes(1);
        },
        { timeout: 500 },
      );

      const url = replaceStateSpy.mock.calls[0][2] as string;
      expect(url).toContain('table_page=3');
    });

    it('responds to popstate events (back/forward)', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.pagination.setPage(5);
      });
      expect(result.current.pagination.page).toBe(5);

      // Simulate back button by changing URL and firing popstate
      Object.defineProperty(window, 'location', {
        writable: true,
        configurable: true,
        value: {
          href: 'http://localhost/users?table_page=2',
          search: '?table_page=2',
        },
      });

      act(() => {
        window.dispatchEvent(new PopStateEvent('popstate'));
      });

      expect(result.current.pagination.page).toBe(2);
    });

    it('restores defaults on popstate when URL has no params', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultSort: [{ field: 'name', direction: 'asc' }],
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.sorting.setSorting([
          { field: 'email', direction: 'desc' },
        ]);
      });
      expect(result.current.sorting.current).toEqual([
        { field: 'email', direction: 'desc' },
      ]);

      // Simulate navigating to URL without sort params
      Object.defineProperty(window, 'location', {
        writable: true,
        configurable: true,
        value: {
          href: 'http://localhost/users',
          search: '',
        },
      });

      act(() => {
        window.dispatchEvent(new PopStateEvent('popstate'));
      });

      expect(result.current.sorting.current).toEqual([
        { field: 'name', direction: 'asc' },
      ]);
    });

    it('does not read URL on mount when urlSync is false', async () => {
      Object.defineProperty(window, 'location', {
        writable: true,
        configurable: true,
        value: {
          href: 'http://localhost/users?table_page=5&table_sort=name:desc',
          search: '?table_page=5&table_sort=name:desc',
        },
      });

      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      expect(result.current.pagination.page).toBe(0);
      expect(result.current.sorting.current).toEqual([]);
    });

    it('reads filter from URL on mount', async () => {
      const filter = encodeURIComponent('{"name":{"_contains":"alice"}}');
      Object.defineProperty(window, 'location', {
        writable: true,
        configurable: true,
        value: {
          href: `http://localhost/users?table_filter=${filter}`,
          search: `?table_filter=${filter}`,
        },
      });

      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
          }),
        { wrapper: createWrapper() },
      );

      expect(result.current.filters.current).toEqual({
        name: { _contains: 'alice' },
      });
    });
  });

  describe('search term URL sync', () => {
    function lastUsersFilter() {
      return lastQueryBodySelecting('users(').variables?.filter;
    }

    it('seeds the search from <prefix>_search and keeps the restored page', async () => {
      window.history.replaceState(null, '', '/?grid_search=ann&grid_page=2');
      globalThis.fetch = createFetchMock({ data: { users: paged([], 90) } });
      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            searchFields: ['name'],
            searchDebounceMs: 0,
            urlSync: { prefix: 'grid', debounceMs: 0 },
          }),
        { wrapper: createWrapper() },
      );

      expect(result.current.search.debouncedSearch).toBe('ann');
      await waitFor(() =>
        expect(lastUsersFilter()).toEqual({ name: { _contains: 'ann' } }),
      );
      expect(lastQueryBodySelecting('users(').query).toContain('offset: 50');
      expect(result.current.pagination.page).toBe(2);
    });

    it('writes a new term to the URL and removes a cleared one', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });
      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            searchFields: ['name'],
            searchDebounceMs: 0,
            urlSync: { prefix: 'grid', debounceMs: 0 },
          }),
        { wrapper: createWrapper() },
      );

      act(() => result.current.search.setSearch('bob'));
      await waitFor(() =>
        expect(
          new URLSearchParams(window.location.search).get('grid_search'),
        ).toBe('bob'),
      );

      act(() => result.current.search.setSearch(''));
      await waitFor(() =>
        expect(
          new URLSearchParams(window.location.search).has('grid_search'),
        ).toBe(false),
      );
    });

    it('neither reads nor writes the term with urlSync off', async () => {
      window.history.replaceState(null, '', '/?table_search=ann');
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });
      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            searchFields: ['name'],
            searchDebounceMs: 0,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      expect(result.current.search.debouncedSearch).toBe('');
      act(() => result.current.search.setSearch('bob'));
      await waitFor(() =>
        expect(lastUsersFilter()).toEqual({ name: { _contains: 'bob' } }),
      );
      expect(
        new URLSearchParams(window.location.search).get('table_search'),
      ).toBe('ann');
    });
  });

  describe('computed columns', () => {
    it('adds computed values to row data', async () => {
      const mockUsers = [
        { id: 1, first_name: 'Alice', last_name: 'Smith' },
        { id: 2, first_name: 'Bob', last_name: 'Jones' },
      ];
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const columns: ColumnConfig[] = [
        { field: 'id', header: 'ID' },
        { field: 'first_name', header: 'First' },
        { field: 'last_name', header: 'Last' },
        {
          field: 'full_name',
          header: 'Full Name',
          computed: (row) => `${row.first_name} ${row.last_name}`,
        },
      ];

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(result.current.data).toEqual([
        {
          id: 1,
          first_name: 'Alice',
          last_name: 'Smith',
          full_name: 'Alice Smith',
        },
        {
          id: 2,
          first_name: 'Bob',
          last_name: 'Jones',
          full_name: 'Bob Jones',
        },
      ]);
    });

    it('excludes computed columns from query fields', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const columns: ColumnConfig[] = [
        { field: 'id', header: 'ID' },
        { field: 'first_name', header: 'First' },
        {
          field: 'display',
          header: 'Display',
          computed: (row) => row.first_name,
        },
      ];

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      const [, fetchOptions] = firstDataCall();
      const body = JSON.parse(fetchOptions.body);
      expect(body.query).toContain('id');
      expect(body.query).toContain('first_name');
      expect(body.query).not.toContain('display');
    });

    it('returns raw data when no computed columns exist', async () => {
      const mockUsers = [{ id: 1, name: 'Alice' }];
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(result.current.data).toEqual(mockUsers);
    });
  });

  describe('aggregates', () => {
    const mockOrders = [
      { id: 1, amount: 100, quantity: 2 },
      { id: 2, amount: 200, quantity: 3 },
      { id: 3, amount: 150, quantity: 1 },
    ];

    const orderColumns: ColumnConfig[] = [
      { field: 'id', header: 'ID' },
      { field: 'amount', header: 'Amount' },
      { field: 'quantity', header: 'Qty' },
    ];

    it('computes sum aggregate', async () => {
      globalThis.fetch = createFetchMock({
        data: { orders: paged(mockOrders) },
      });

      const aggregates: Record<string, AggregateConfig> = {
        total: { field: 'amount', fn: 'sum' },
      };

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'orders',
            columns: orderColumns,
            aggregates,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(result.current.aggregates.total).toBe(450);
    });

    it('computes avg aggregate', async () => {
      globalThis.fetch = createFetchMock({
        data: { orders: paged(mockOrders) },
      });

      const aggregates: Record<string, AggregateConfig> = {
        average: { field: 'amount', fn: 'avg' },
      };

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'orders',
            columns: orderColumns,
            aggregates,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(result.current.aggregates.average).toBe(150);
    });

    it('computes min and max aggregates', async () => {
      globalThis.fetch = createFetchMock({
        data: { orders: paged(mockOrders) },
      });

      const aggregates: Record<string, AggregateConfig> = {
        lowest: { field: 'amount', fn: 'min' },
        highest: { field: 'amount', fn: 'max' },
      };

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'orders',
            columns: orderColumns,
            aggregates,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(result.current.aggregates.lowest).toBe(100);
      expect(result.current.aggregates.highest).toBe(200);
    });

    it('computes count aggregate', async () => {
      globalThis.fetch = createFetchMock({
        data: { orders: paged(mockOrders) },
      });

      const aggregates: Record<string, AggregateConfig> = {
        count: { fn: 'count' },
      };

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'orders',
            columns: orderColumns,
            aggregates,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(result.current.aggregates.count).toBe(3);
    });

    it('supports custom aggregate functions', async () => {
      globalThis.fetch = createFetchMock({
        data: { orders: paged(mockOrders) },
      });

      const aggregates: Record<string, AggregateConfig> = {
        product: {
          field: 'quantity',
          fn: (values) => (values as number[]).reduce((a, b) => a * b, 1),
        },
      };

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'orders',
            columns: orderColumns,
            aggregates,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(result.current.aggregates.product).toBe(6);
    });

    it('returns empty object when no aggregates configured', async () => {
      globalThis.fetch = createFetchMock({
        data: { orders: paged(mockOrders) },
      });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'orders', columns: orderColumns }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(result.current.aggregates).toEqual({});
    });

    it('returns 0 for aggregates on empty data', async () => {
      globalThis.fetch = createFetchMock({ data: { orders: paged([]) } });

      const aggregates: Record<string, AggregateConfig> = {
        total: { field: 'amount', fn: 'sum' },
        count: { fn: 'count' },
      };

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'orders',
            columns: orderColumns,
            aggregates,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(result.current.aggregates.total).toBe(0);
      expect(result.current.aggregates.count).toBe(0);
    });
  });

  describe('expansion state', () => {
    it('starts with no rows expanded', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            expandable: true,
          }),
        { wrapper: createWrapper() },
      );

      expect(result.current.expansion.expandedRows.size).toBe(0);
    });

    it('toggleExpand adds a row id', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            expandable: true,
          }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.expansion.toggleExpand('1');
      });
      expect(result.current.expansion.expandedRows.has('1')).toBe(true);
      expect(result.current.expansion.expandedRows.size).toBe(1);
    });

    it('toggleExpand removes a previously expanded row', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            expandable: true,
          }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.expansion.toggleExpand('1');
      });
      expect(result.current.expansion.expandedRows.has('1')).toBe(true);

      act(() => {
        result.current.expansion.toggleExpand('1');
      });
      expect(result.current.expansion.expandedRows.has('1')).toBe(false);
      expect(result.current.expansion.expandedRows.size).toBe(0);
    });

    it('expandAll sets all provided row ids', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            expandable: true,
          }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.expansion.expandAll(['1', '2', '3']);
      });
      expect(result.current.expansion.expandedRows.size).toBe(3);
      expect(result.current.expansion.expandedRows.has('1')).toBe(true);
      expect(result.current.expansion.expandedRows.has('2')).toBe(true);
      expect(result.current.expansion.expandedRows.has('3')).toBe(true);
    });

    it('collapseAll clears all expanded rows', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            expandable: true,
          }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.expansion.expandAll(['1', '2']);
      });
      expect(result.current.expansion.expandedRows.size).toBe(2);

      act(() => {
        result.current.expansion.collapseAll();
      });
      expect(result.current.expansion.expandedRows.size).toBe(0);
    });

    it('toggleExpand does nothing when expandable is false', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            expandable: false,
          }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.expansion.toggleExpand('1');
      });
      expect(result.current.expansion.expandedRows.size).toBe(0);
    });
  });

  describe('child rows follow their parent', () => {
    const ENDPOINT = 'http://localhost:5000/graphql';
    const ordersChild = {
      table: 'orders',
      fields: ['id'],
      childFilterField: 'user_id',
    };

    /** users read answers one row; orders reads answer `orders.current`. */
    function serve(orders: { current: unknown[] }) {
      const parent = createFetchMock({ data: { users: paged([{ id: 1 }]) } });
      return vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
        const body = JSON.parse(String(init?.body));
        if (body.query.includes('orders(')) {
          return Promise.resolve({
            ok: true,
            status: 200,
            statusText: 'OK',
            json: () =>
              Promise.resolve({ data: { orders: paged(orders.current) } }),
          } as Response);
        }
        return parent(input, init);
      });
    }

    function withClient(queryClient: QueryClient) {
      return function Wrapper({ children }: { children: ReactNode }) {
        return (
          <QueryClientProvider client={queryClient}>
            <BifrostProvider config={{ endpoint: ENDPOINT }}>
              {children}
            </BifrostProvider>
          </QueryClientProvider>
        );
      };
    }

    it("re-reads an expanded row's children when the parent refetches", async () => {
      const orders = { current: [{ id: 10 }] as unknown[] };
      globalThis.fetch = serve(orders) as unknown as typeof fetch;
      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            expandable: true,
            childQuery: ordersChild,
          }),
        { wrapper: createWrapper(ENDPOINT) },
      );
      await waitFor(() => expect(result.current.data).toHaveLength(1));

      act(() => {
        result.current.expansion.toggleExpand('1');
        result.current.expansion.fetchChildData('1', { id: 1 });
      });
      await waitFor(() =>
        expect(result.current.expansion.getChildData('1').data).toEqual([
          { id: 10 },
        ]),
      );

      // The server's children change; the parent list is refetched.
      orders.current = [{ id: 10 }, { id: 11 }];
      act(() => {
        result.current.refetch();
      });

      await waitFor(() =>
        expect(result.current.expansion.getChildData('1').data).toEqual([
          { id: 10 },
          { id: 11 },
        ]),
      );
    });

    it("re-reads an expanded row's children when a write invalidates the child table", async () => {
      const orders = { current: [{ id: 10 }] as unknown[] };
      globalThis.fetch = serve(orders) as unknown as typeof fetch;
      const queryClient = new QueryClient({
        defaultOptions: { queries: { retry: false, gcTime: 0 } },
      });
      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            expandable: true,
            childQuery: ordersChild,
          }),
        { wrapper: withClient(queryClient) },
      );
      await waitFor(() => expect(result.current.data).toHaveLength(1));
      act(() => {
        result.current.expansion.fetchChildData('1', { id: 1 });
      });
      await waitFor(() =>
        expect(result.current.expansion.getChildData('1').data).toHaveLength(1),
      );

      // What useBifrostMutation({ invalidateQueries: ['orders'] }) does.
      orders.current = [{ id: 10 }, { id: 11 }];
      act(() => {
        invalidateBifrostQueries(queryClient, ENDPOINT, ['orders']);
      });

      await waitFor(() =>
        expect(result.current.expansion.getChildData('1').data).toHaveLength(2),
      );
    });
  });

  describe('column management', () => {
    it('initializes visibleColumns from column config', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      expect(result.current.columnManagement.visibleColumns).toEqual([
        'id',
        'name',
        'email',
      ]);
    });

    it('toggleColumn hides a visible column', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.toggleColumn('email');
      });
      expect(result.current.columnManagement.visibleColumns).toEqual([
        'id',
        'name',
      ]);
    });

    it('toggleColumn shows a hidden column', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.toggleColumn('email');
      });
      expect(result.current.columnManagement.visibleColumns).not.toContain(
        'email',
      );

      act(() => {
        result.current.columnManagement.toggleColumn('email');
      });
      expect(result.current.columnManagement.visibleColumns).toContain('email');
    });

    it('initializes columnOrder from column config', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      expect(result.current.columnManagement.columnOrder).toEqual([
        'id',
        'name',
        'email',
      ]);
    });

    it('reorderColumn moves a column to a new position', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.reorderColumn(0, 2);
      });
      expect(result.current.columnManagement.columnOrder).toEqual([
        'name',
        'email',
        'id',
      ]);
    });

    it('reorderColumn ignores out-of-bounds indices', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.reorderColumn(-1, 2);
      });
      expect(result.current.columnManagement.columnOrder).toEqual([
        'id',
        'name',
        'email',
      ]);

      act(() => {
        result.current.columnManagement.reorderColumn(0, 5);
      });
      expect(result.current.columnManagement.columnOrder).toEqual([
        'id',
        'name',
        'email',
      ]);
    });
  });

  describe('column management - controlled visibleColumns', () => {
    const userReads = () =>
      (globalThis.fetch as ReturnType<typeof vi.fn>).mock.calls
        .map(([, init]) => JSON.parse(String(init?.body)).query as string)
        .filter((query) => query.includes('users('));

    it('shows the named columns, in column order, and selects only them', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result, rerender } = renderHook(
        ({ shown }: { shown: string[] }) =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            visibleColumns: shown,
          }),
        {
          wrapper: createWrapper(),
          initialProps: { shown: ['name', 'id'] },
        },
      );

      expect(result.current.columnManagement.visibleColumns).toEqual([
        'id',
        'name',
      ]);
      expect(result.current.serverQuery.fields).not.toContain('email');
      await waitFor(() => expect(userReads().length).toBeGreaterThan(0));
      expect(userReads().every((q) => !/\bemail\b/.test(q))).toBe(true);

      rerender({ shown: ['id', 'name', 'email'] });

      expect(result.current.columnManagement.visibleColumns).toEqual([
        'id',
        'name',
        'email',
      ]);
      expect(result.current.serverQuery.fields).toContain('email');
      await waitFor(() => expect(userReads().at(-1)).toMatch(/\bemail\b/));
    });

    it('reports a change through onVisibleColumnsChange and draws only what is passed back', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });
      const onVisibleColumnsChange = vi.fn();

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            visibleColumns: ['id', 'name'],
            onVisibleColumnsChange,
          }),
        { wrapper: createWrapper() },
      );

      await act(async () => {
        result.current.columnManagement.toggleColumn('email');
      });
      expect(onVisibleColumnsChange).toHaveBeenLastCalledWith([
        'id',
        'name',
        'email',
      ]);
      // A later event starts again from the list the page passes.
      await act(async () => {
        result.current.columnManagement.hideColumn('id');
      });
      expect(onVisibleColumnsChange).toHaveBeenLastCalledWith(['name']);
      expect(result.current.columnManagement.visibleColumns).toEqual([
        'id',
        'name',
      ]);
    });

    // Answers a users read with only the fields its `data { ... }` asks for,
    // as the server does, so a field the selection drops is really absent.
    const PEOPLE = [
      { id: 1, name: 'Alice', email: 'c@x.com' },
      { id: 2, name: 'Bob', email: 'a@x.com' },
      { id: 3, name: 'Cara', email: 'c@x.com' },
    ];
    function serveSelected(people: Record<string, unknown>[] = PEOPLE) {
      const policy = createFetchMock({ data: {} });
      globalThis.fetch = vi.fn(
        (input: RequestInfo | URL, init?: RequestInit) => {
          const query = JSON.parse(String(init?.body)).query as string;
          if (query.includes('_dbSchema') || query.includes('__type(')) {
            return policy(input, init);
          }
          const asked =
            /data\s*\{([^}]*)\}/.exec(query)?.[1].trim().split(/\s+/) ?? [];
          const rows = people.map((row) =>
            Object.fromEntries(
              Object.entries(row).filter(([field]) => asked.includes(field)),
            ),
          );
          return Promise.resolve({
            ok: true,
            status: 200,
            statusText: 'OK',
            json: () => Promise.resolve({ data: { users: paged(rows) } }),
          } as Response);
        },
      ) as typeof fetch;
    }

    it('keeps a hidden column selected while a client-side filter reads it', async () => {
      serveSelected();
      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            visibleColumns: ['id', 'name'],
            clientSideFilter: true,
            defaultFilter: { email: { _eq: 'c@x.com' } },
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.data).toHaveLength(2));
      expect(result.current.data.map((row) => row.name)).toEqual([
        'Alice',
        'Cara',
      ]);
      expect(result.current.columnManagement.visibleColumns).toEqual([
        'id',
        'name',
      ]);
      expect(result.current.serverQuery.fields).toContain('email');
    });

    it('keeps a hidden column selected while a client-side sort reads it', async () => {
      serveSelected();
      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            visibleColumns: ['id', 'name'],
            clientSideSort: true,
            defaultSort: [
              { field: 'email', direction: 'asc' },
              { field: 'name', direction: 'desc' },
            ],
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.data).toHaveLength(3));
      expect(result.current.sorting.current[0]).toEqual({
        field: 'email',
        direction: 'asc',
      });
      expect(result.current.data.map((row) => row.name)).toEqual([
        'Bob',
        'Cara',
        'Alice',
      ]);
    });

    it('keeps a hidden column selected while groupBy reads it', async () => {
      serveSelected();
      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            visibleColumns: ['name'],
            groupBy: { field: 'email', aggregates: {} },
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.groups).toHaveLength(2));
      expect(
        result.current.groups.map((g) => [g.groupKey, g.rows.length]),
      ).toEqual([
        ['c@x.com', 2],
        ['a@x.com', 1],
      ]);
    });

    it('drops a hidden column from the selection when no local operation reads it', async () => {
      serveSelected();
      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            visibleColumns: ['id', 'name'],
            defaultSort: [{ field: 'email', direction: 'asc' }],
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.data).toHaveLength(3));
      // The server sorts, so the column it sorts by is not read.
      expect(result.current.serverQuery.fields).not.toContain('email');
      expect(result.current.serverQuery.sort).toEqual([
        { field: 'email', direction: 'asc' },
      ]);
      expect(result.current.data[0]).not.toHaveProperty('email');
    });

    it('keeps the rows on screen while the row key joins the selection', async () => {
      serveSelected();
      const serve = globalThis.fetch;
      let sendPolicy = () => {};
      const policyGate = new Promise<void>((resolve) => {
        sendPolicy = resolve;
      });
      let sendKeyed = () => {};
      const keyedGate = new Promise<void>((resolve) => {
        sendKeyed = resolve;
      });
      globalThis.fetch = vi.fn(async (input, init) => {
        const query = JSON.parse(String(init?.body)).query as string;
        if (query.includes('_dbSchema')) await policyGate;
        else if (/data\s*\{[^}]*\bid\b/.test(query)) await keyedGate;
        return serve(input, init);
      }) as typeof fetch;

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: [{ field: 'name', header: 'Name' }],
          }),
        { wrapper: createWrapper() },
      );
      await waitFor(() => expect(result.current.data).toHaveLength(3));

      await act(async () => sendPolicy());
      await waitFor(() =>
        expect(result.current.serverQuery.fields).toContain('id'),
      );
      expect(result.current.data.map((row) => row.name)).toEqual([
        'Alice',
        'Bob',
        'Cara',
      ]);

      await act(async () => sendKeyed());
      await waitFor(() => expect(result.current.data[0]).toHaveProperty('id'));
    });

    it('keeps what a hidden FK label block supplies while a client-side filter reads it', async () => {
      serveSelected([
        { id: 1, name: 'Ana', client_id: 7, client: { id: 7, label: 'Acme' } },
        { id: 2, name: 'Ben', client_id: 8, client: { id: 8, label: 'Bolt' } },
        { id: 3, name: 'Cy', client_id: 7, client: { id: 7, label: 'Acme' } },
      ]);
      const columns: ColumnConfig[] = [
        { field: 'name', header: 'Name' },
        {
          field: 'client.label',
          header: 'Client',
          selection: fkLabelFields('client_id', 'client', ['id'], 'name'),
        },
      ];
      const { result, rerender } = renderHook(
        ({ filter }: { filter: TableFilter }) =>
          useBifrostTable({
            table: 'users',
            columns,
            visibleColumns: ['name'],
            clientSideFilter: true,
            filter,
          }),
        {
          wrapper: createWrapper(),
          initialProps: { filter: { client_id: { _eq: 7 } } as TableFilter },
        },
      );

      await waitFor(() => expect(result.current.data).toHaveLength(2));
      expect(result.current.data.map((row) => row.name)).toEqual(['Ana', 'Cy']);
      expect(result.current.columnManagement.visibleColumns).toEqual(['name']);
      // Only the entry the filter reads is kept, not the label join.
      expect(result.current.serverQuery.fields).toContain('client_id');
      expect(JSON.stringify(result.current.serverQuery.fields)).not.toContain(
        'label',
      );
      const all = await result.current.export.fetchAll();
      expect(all.rows.map((row) => row.name)).toEqual(['Ana', 'Cy']);

      rerender({ filter: {} });
      await waitFor(() => expect(result.current.data).toHaveLength(3));
      expect(result.current.serverQuery.fields).not.toContain('client_id');

      // A path inside the block (the group reads `client.id`, no column's
      // field) keeps the entry that reaches it.
      const grouped = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns,
            visibleColumns: ['name'],
            groupBy: { field: 'client.id', aggregates: {} },
          }),
        { wrapper: createWrapper() },
      );
      await waitFor(() =>
        expect(
          grouped.result.current.groups.map((g) => [g.groupKey, g.rows.length]),
        ).toEqual([
          [7, 2],
          [8, 1],
        ]),
      );
    });

    it('selects a hidden column for an aggregate only when the aggregate reads it', async () => {
      serveSelected();
      const emails = (rows: unknown[]) =>
        rows.map((row) => (row as { email?: string }).email).join();
      const { result, rerender } = renderHook(
        ({ aggregates }: { aggregates: Record<string, AggregateConfig> }) =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            visibleColumns: ['id', 'name'],
            aggregates,
          }),
        {
          wrapper: createWrapper(),
          initialProps: {
            aggregates: { email: { fn: 'count', field: 'email' } } as Record<
              string,
              AggregateConfig
            >,
          },
        },
      );
      await waitFor(() => expect(result.current.data).toHaveLength(3));
      expect(result.current.aggregates.email).toBe(3);
      expect(result.current.serverQuery.fields).not.toContain('email');

      rerender({ aggregates: { email: { fn: 'count' } } });
      expect(result.current.serverQuery.fields).not.toContain('email');

      // With no `field` a custom reducer is handed whole rows.
      rerender({ aggregates: { all: { fn: emails } } });
      await waitFor(() =>
        expect(result.current.aggregates.all).toBe('c@x.com,a@x.com,c@x.com'),
      );
    });

    it('starts each controlled change from the list the page last committed', () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => {
          const [shown, setShown] = useState(['id', 'name', 'email']);
          const table = useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            visibleColumns: shown,
            onVisibleColumnsChange: setShown,
          });
          return { table, setShown };
        },
        { wrapper: createWrapper() },
      );
      const { hideColumn, toggleColumn, setVisibleColumns } =
        result.current.table.columnManagement;
      const shown = () => result.current.table.columnManagement.visibleColumns;

      // One event: hide a column, apply a preset synchronously, toggle again.
      act(() => {
        hideColumn('email');
        flushSync(() => result.current.setShown(['id']));
        toggleColumn('email');
      });
      expect(shown()).toEqual(['id', 'email']);

      // A bulk change is one call.
      act(() => setVisibleColumns(['name']));
      expect(shown()).toEqual(['name']);
    });

    it('uncontrolled, two hides in one event both land', () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.hideColumn('id');
        result.current.columnManagement.hideColumn('email');
      });
      expect(result.current.columnManagement.visibleColumns).toEqual(['name']);
    });

    it('uncontrolled, a hidden column taken out of columns and put back is shown', () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });
      const withoutEmail = defaultColumns.filter((c) => c.field !== 'email');

      const { result, rerender } = renderHook(
        ({ columns }: { columns: ColumnConfig[] }) =>
          useBifrostTable({ table: 'users', columns }),
        {
          wrapper: createWrapper(),
          initialProps: { columns: defaultColumns },
        },
      );

      act(() => {
        result.current.columnManagement.hideColumn('email');
        result.current.columnManagement.hideColumn('name');
      });
      expect(result.current.columnManagement.visibleColumns).toEqual(['id']);

      rerender({ columns: withoutEmail });
      expect(result.current.columnManagement.visibleColumns).toEqual(['id']);

      rerender({ columns: [...defaultColumns] });
      // email was taken out, so it comes back shown; name never left.
      expect(result.current.columnManagement.visibleColumns).toEqual([
        'id',
        'email',
      ]);
    });

    it('uncontrolled, the visibility actions keep one identity across toggles', () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });
      let effectRuns = 0;

      const { result } = renderHook(
        () => {
          const table = useBifrostTable({
            table: 'users',
            columns: defaultColumns,
          });
          const { toggleColumn } = table.columnManagement;
          // A consumer effect that toggles once on mount: it must not loop.
          useEffect(() => {
            effectRuns += 1;
            toggleColumn('email');
          }, [toggleColumn]);
          return table;
        },
        { wrapper: createWrapper() },
      );

      expect(effectRuns).toBe(1);
      expect(result.current.columnManagement.visibleColumns).toEqual([
        'id',
        'name',
      ]);
      const { toggleColumn, hideColumn, showColumn, setVisibleColumns } =
        result.current.columnManagement;
      act(() => toggleColumn('email'));
      act(() => hideColumn('id'));
      act(() => showColumn('id'));
      act(() => setVisibleColumns(['name']));
      expect(result.current.columnManagement.visibleColumns).toEqual(['name']);
      expect(result.current.columnManagement.toggleColumn).toBe(toggleColumn);
      expect(result.current.columnManagement.hideColumn).toBe(hideColumn);
      expect(result.current.columnManagement.showColumn).toBe(showColumn);
      expect(result.current.columnManagement.setVisibleColumns).toBe(
        setVisibleColumns,
      );
    });
  });

  describe('column management - capability gates', () => {
    it('hideable: false makes visibility mutators no-ops', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            columnManagement: { hideable: false },
          }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.hideColumn('email');
        result.current.columnManagement.toggleColumn('name');
      });
      expect(result.current.columnManagement.visibleColumns).toEqual([
        'id',
        'name',
        'email',
      ]);
    });

    it('reorderable: false makes reorderColumn a no-op', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            columnManagement: { reorderable: false },
          }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.reorderColumn(0, 2);
      });
      expect(result.current.columnManagement.columnOrder).toEqual([
        'id',
        'name',
        'email',
      ]);
    });

    it('resizable: false makes resizeColumn a no-op', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            columnManagement: { resizable: false },
          }),
        { wrapper: createWrapper() },
      );

      const before = result.current.columnManagement.columnWidths.name;
      act(() => {
        result.current.columnManagement.resizeColumn('name', 999);
      });
      expect(result.current.columnManagement.columnWidths.name).toBe(before);
    });

    it('freezable: false makes pinColumn a no-op', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            columnManagement: { freezable: false },
          }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.pinColumn('id', 'left');
      });
      expect(result.current.columnManagement.pinnedColumns).toEqual({});
    });

    it('omitted config leaves every operation enabled', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.hideColumn('email');
        result.current.columnManagement.pinColumn('id', 'left');
      });
      expect(result.current.columnManagement.visibleColumns).not.toContain(
        'email',
      );
      expect(result.current.columnManagement.pinnedColumns.id).toBe('left');
    });
  });

  describe('column management - show/hide helpers', () => {
    it('showColumn makes a hidden column visible', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.hideColumn('email');
      });
      expect(result.current.columnManagement.visibleColumns).not.toContain(
        'email',
      );

      act(() => {
        result.current.columnManagement.showColumn('email');
      });
      expect(result.current.columnManagement.visibleColumns).toContain('email');
    });

    it('hideColumn removes a column from visible list', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.hideColumn('name');
      });
      expect(result.current.columnManagement.visibleColumns).toEqual([
        'id',
        'email',
      ]);
    });

    it('showColumn is idempotent for already visible column', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.showColumn('name');
      });
      const nameCount = result.current.columnManagement.visibleColumns.filter(
        (f) => f === 'name',
      ).length;
      expect(nameCount).toBe(1);
    });

    it('showAllColumns restores all columns', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.hideColumn('name');
        result.current.columnManagement.hideColumn('email');
      });
      expect(result.current.columnManagement.visibleColumns).toEqual(['id']);

      act(() => {
        result.current.columnManagement.showAllColumns();
      });
      expect(result.current.columnManagement.visibleColumns).toEqual([
        'id',
        'name',
        'email',
      ]);
    });
  });

  describe('column management - resize', () => {
    it('initializes columnWidths from column config', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      expect(result.current.columnManagement.columnWidths.id).toBe(80);
      expect(result.current.columnManagement.columnWidths.name).toBe(150);
      expect(result.current.columnManagement.columnWidths.email).toBe(150);
    });

    it('resizeColumn changes the width of a column', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.resizeColumn('name', 250);
      });
      expect(result.current.columnManagement.columnWidths.name).toBe(250);
    });

    it('resizeColumn clamps width to minimum of 30', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.resizeColumn('name', 10);
      });
      expect(result.current.columnManagement.columnWidths.name).toBe(30);
    });

    it('autoFitColumn estimates width from data', async () => {
      const mockUsers = [
        { id: 1, name: 'Alice', email: 'alice@example.com' },
        { id: 2, name: 'Bob', email: 'bob@example.com' },
      ];
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.columnManagement.autoFitColumn('email');
      });

      expect(
        result.current.columnManagement.columnWidths.email,
      ).toBeGreaterThan(50);
    });

    it('autoFitAllColumns estimates widths for all columns', async () => {
      const mockUsers = [{ id: 1, name: 'Alice', email: 'alice@example.com' }];
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.columnManagement.autoFitAllColumns();
      });

      expect(
        result.current.columnManagement.columnWidths.id,
      ).toBeGreaterThanOrEqual(50);
      expect(
        result.current.columnManagement.columnWidths.name,
      ).toBeGreaterThanOrEqual(50);
      expect(
        result.current.columnManagement.columnWidths.email,
      ).toBeGreaterThanOrEqual(50);
    });

    it('autoFitColumn does nothing for unknown field', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      const before = { ...result.current.columnManagement.columnWidths };
      act(() => {
        result.current.columnManagement.autoFitColumn('nonexistent');
      });
      expect(result.current.columnManagement.columnWidths).toEqual(before);
    });
  });

  describe('column management - pin/freeze', () => {
    it('initializes with no pinned columns', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      expect(result.current.columnManagement.pinnedColumns).toEqual({});
    });

    it('pinColumn pins a column to the left', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.pinColumn('id', 'left');
      });
      expect(result.current.columnManagement.pinnedColumns.id).toBe('left');
    });

    it('pinColumn pins a column to the right', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.pinColumn('email', 'right');
      });
      expect(result.current.columnManagement.pinnedColumns.email).toBe('right');
    });

    it('pinColumn with null removes the pin', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.pinColumn('id', 'left');
      });
      expect(result.current.columnManagement.pinnedColumns.id).toBe('left');

      act(() => {
        result.current.columnManagement.pinColumn('id', null);
      });
      expect(result.current.columnManagement.pinnedColumns.id).toBeUndefined();
    });

    it('unpinColumn removes a pinned column', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.pinColumn('name', 'left');
      });
      expect(result.current.columnManagement.pinnedColumns.name).toBe('left');

      act(() => {
        result.current.columnManagement.unpinColumn('name');
      });
      expect(
        result.current.columnManagement.pinnedColumns.name,
      ).toBeUndefined();
    });

    it('unpinColumn is a no-op for unpinned column', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      const before = { ...result.current.columnManagement.pinnedColumns };
      act(() => {
        result.current.columnManagement.unpinColumn('name');
      });
      expect(result.current.columnManagement.pinnedColumns).toEqual(before);
    });

    it('supports pinning multiple columns to different sides', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.pinColumn('id', 'left');
        result.current.columnManagement.pinColumn('email', 'right');
      });
      expect(result.current.columnManagement.pinnedColumns).toEqual({
        id: 'left',
        email: 'right',
      });
    });
  });

  describe('column management - presets', () => {
    it('initializes with empty column presets', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      expect(result.current.columnManagement.presets).toEqual([]);
    });

    it('savePreset saves current column configuration', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.hideColumn('email');
        result.current.columnManagement.resizeColumn('name', 300);
        result.current.columnManagement.pinColumn('id', 'left');
      });

      act(() => {
        result.current.columnManagement.savePreset('My Preset');
      });

      expect(result.current.columnManagement.presets).toHaveLength(1);
      expect(result.current.columnManagement.presets[0].name).toBe('My Preset');
      expect(result.current.columnManagement.presets[0].visibleColumns).toEqual(
        ['id', 'name'],
      );
      expect(result.current.columnManagement.presets[0].columnWidths.name).toBe(
        300,
      );
      expect(result.current.columnManagement.presets[0].pinnedColumns.id).toBe(
        'left',
      );
    });

    it('loadPreset restores column configuration', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.hideColumn('email');
        result.current.columnManagement.resizeColumn('name', 300);
      });

      act(() => {
        result.current.columnManagement.savePreset('Saved');
      });

      // Reset to defaults
      act(() => {
        result.current.columnManagement.resetColumns();
      });
      expect(result.current.columnManagement.visibleColumns).toEqual([
        'id',
        'name',
        'email',
      ]);

      // Load preset
      act(() => {
        result.current.columnManagement.loadPreset('Saved');
      });
      expect(result.current.columnManagement.visibleColumns).toEqual([
        'id',
        'name',
      ]);
      expect(result.current.columnManagement.columnWidths.name).toBe(300);
    });

    it('loadPreset does nothing for unknown preset name', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      const beforeVisible = [...result.current.columnManagement.visibleColumns];
      act(() => {
        result.current.columnManagement.loadPreset('does-not-exist');
      });
      expect(result.current.columnManagement.visibleColumns).toEqual(
        beforeVisible,
      );
    });

    it('deletePreset removes a preset', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.savePreset('A');
        result.current.columnManagement.savePreset('B');
      });
      expect(result.current.columnManagement.presets).toHaveLength(2);

      act(() => {
        result.current.columnManagement.deletePreset('A');
      });
      expect(result.current.columnManagement.presets).toHaveLength(1);
      expect(result.current.columnManagement.presets[0].name).toBe('B');
    });

    it('savePreset overwrites existing preset with same name', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.savePreset('Config');
      });

      act(() => {
        result.current.columnManagement.hideColumn('email');
      });

      act(() => {
        result.current.columnManagement.savePreset('Config');
      });

      expect(result.current.columnManagement.presets).toHaveLength(1);
      expect(
        result.current.columnManagement.presets[0].visibleColumns,
      ).not.toContain('email');
    });

    it('column presets persist to localStorage', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            localStorage: { key: 'test-col-presets' },
          }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.savePreset('Persisted');
      });

      const stored = window.localStorage.getItem(
        'test-col-presets_columnPresets',
      );
      expect(stored).not.toBeNull();
      const parsed = JSON.parse(stored!);
      expect(parsed).toHaveLength(1);
      expect(parsed[0].name).toBe('Persisted');

      // Clean up
      window.localStorage.removeItem('test-col-presets_columnPresets');
    });

    it('deletePreset removes from localStorage', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            localStorage: { key: 'test-del-preset' },
          }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.savePreset('ToDelete');
      });
      expect(
        window.localStorage.getItem('test-del-preset_columnPresets'),
      ).not.toBeNull();

      act(() => {
        result.current.columnManagement.deletePreset('ToDelete');
      });
      // When no presets remain, the key is removed
      expect(
        window.localStorage.getItem('test-del-preset_columnPresets'),
      ).toBeNull();
    });
  });

  describe('column management - resetColumns', () => {
    it('resets visibility, order, widths, and pins to defaults', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.columnManagement.hideColumn('email');
        result.current.columnManagement.reorderColumn(0, 2);
        result.current.columnManagement.resizeColumn('name', 400);
        result.current.columnManagement.pinColumn('id', 'left');
      });

      act(() => {
        result.current.columnManagement.resetColumns();
      });

      expect(result.current.columnManagement.visibleColumns).toEqual([
        'id',
        'name',
        'email',
      ]);
      expect(result.current.columnManagement.columnOrder).toEqual([
        'id',
        'name',
        'email',
      ]);
      expect(result.current.columnManagement.columnWidths.id).toBe(80);
      expect(result.current.columnManagement.columnWidths.name).toBe(150);
      expect(result.current.columnManagement.pinnedColumns).toEqual({});
    });

    it('reconciles column state when columns change', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const nextColumns: ColumnConfig[] = [
        { field: 'id', header: 'ID', width: 80 },
        { field: 'name', header: 'Name', width: 150 },
        { field: 'age', header: 'Age', width: 90 },
      ];

      const { result, rerender } = renderHook(
        ({ columns }) => useBifrostTable({ table: 'users', columns }),
        {
          initialProps: { columns: defaultColumns },
          wrapper: createWrapper(),
        },
      );

      act(() => {
        result.current.columnManagement.hideColumn('name');
        result.current.columnManagement.reorderColumn(2, 0);
        result.current.columnManagement.resizeColumn('email', 320);
        result.current.columnManagement.pinColumn('email', 'right');
      });

      rerender({ columns: nextColumns });

      expect(result.current.columnManagement.visibleColumns).toEqual([
        'id',
        'age',
      ]);
      expect(result.current.columnManagement.columnOrder).toEqual([
        'id',
        'name',
        'age',
      ]);
      expect(result.current.columnManagement.columnWidths).toEqual({
        id: 80,
        name: 150,
        age: 90,
      });
      expect(result.current.columnManagement.pinnedColumns).toEqual({});
    });

    it('prunes query state when columns change', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const nextColumns: ColumnConfig[] = [
        { field: 'id', header: 'ID', width: 80, sortable: true },
        { field: 'name', header: 'Name', width: 150, sortable: true },
        { field: 'age', header: 'Age', width: 90, sortable: true },
      ];

      const { result, rerender } = renderHook(
        ({ columns }) => useBifrostTable({ table: 'users', columns }),
        {
          initialProps: { columns: defaultColumns },
          wrapper: createWrapper(),
        },
      );

      act(() => {
        result.current.sorting.setSorting([
          { field: 'email', direction: 'asc' },
          { field: 'name', direction: 'desc' },
        ]);
        result.current.filters.setFilters({
          email: { _contains: 'example.com' },
          name: { _contains: 'Ada' },
        });
        result.current.filters.setCompoundFilter({
          _or: [
            { email: { _contains: 'test.com' } },
            { name: { _contains: 'Grace' } },
          ],
        });
      });

      rerender({ columns: nextColumns });

      await waitFor(() => {
        expect(result.current.sorting.current).toEqual([
          { field: 'name', direction: 'desc' },
        ]);
      });
      expect(result.current.filters.current).toEqual({
        name: { _contains: 'Ada' },
      });
      expect(result.current.filters.compoundFilter).toEqual({
        _or: [{ name: { _contains: 'Grace' } }],
      });
    });
  });

  describe('export - every page of the current query', () => {
    const rows = [
      { id: 1, name: 'Ann', email: 'ann@test.com' },
      { id: 2, name: 'Bo', email: 'bo@test.com' },
      { id: 3, name: 'Cy', email: 'cy@test.com' },
    ];

    /** users reads answer `rows`; orders (searchVia) reads answer user 3. */
    function serveUsers() {
      const parent = createFetchMock({ data: { users: paged(rows) } });
      return vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
        const body = JSON.parse(String(init?.body));
        if (body.query.includes('orders(')) {
          return Promise.resolve({
            ok: true,
            status: 200,
            statusText: 'OK',
            json: () =>
              Promise.resolve({ data: { orders: paged([{ user_id: 3 }]) } }),
          } as Response);
        }
        return parent(input, init);
      });
    }

    function userReads() {
      const calls = (globalThis.fetch as ReturnType<typeof vi.fn>).mock.calls;
      return calls
        .map((call) => JSON.parse(call[1].body))
        .filter((body: { query: string }) => body.query.includes('users('));
    }

    function renderSearchable(maxRows?: number) {
      globalThis.fetch = serveUsers() as unknown as typeof fetch;
      return renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: [
              ...defaultColumns,
              {
                field: 'label',
                header: 'Label',
                computed: (row) => `${row.name} <${row.email}>`,
              },
            ],
            urlSync: false,
            pagination: { pageSize: 2 },
            defaultSort: [{ field: 'name', direction: 'desc' }],
            searchFields: ['name'],
            searchVia: { table: 'orders', fields: ['sku'], key: 'user_id' },
            searchDebounceMs: 0,
            export: maxRows === undefined ? undefined : { maxRows },
          }),
        { wrapper: createWrapper() },
      );
    }

    it('exposes the server query, searchVia branch included', async () => {
      const { result } = renderSearchable();
      act(() => result.current.search.setSearch('widget'));

      await waitFor(() =>
        expect(result.current.serverQuery.filter).toEqual({
          _or: [{ name: { _contains: 'widget' } }, { id: { _in: [3] } }],
        }),
      );
      expect(result.current.serverQuery.sort).toEqual([
        { field: 'name', direction: 'desc' },
      ]);
      expect(result.current.serverQuery.fields).toEqual([
        'id',
        'name',
        'email',
      ]);
    });

    it('exports every row of the query, paged in the table sort', async () => {
      const mock = setupDownloadMocks();
      const { result } = renderSearchable();
      act(() => result.current.search.setSearch('widget'));
      await waitFor(() =>
        expect(result.current.serverQuery.filter).toHaveProperty('_or'),
      );
      await waitFor(() => expect(result.current.loading).toBe(false));
      const pageRead = userReads().at(-1);

      let outcome: unknown;
      await act(async () => {
        outcome = await result.current.export.exportCsv(true);
      });

      expect(outcome).toEqual({ rows: 3, truncated: false });
      const exportRead = userReads().at(-1);
      expect(exportRead.variables).toEqual(pageRead.variables);
      expect(exportRead.query).toContain('sort: [name_desc]');
      expect(exportRead.query).toContain('limit: 500');
      expect(exportRead.query).toContain('offset: 0');
      const csv = mock.contents.at(-1)!;
      expect(csv.split('\n')).toHaveLength(4);
      // Computed columns are filled in on the exported rows too.
      expect(csv).toContain('Cy <cy@test.com>');
      mock.cleanup();
    });

    it('reports truncation instead of silently dropping rows', async () => {
      const mock = setupDownloadMocks();
      const { result } = renderSearchable(2);
      await waitFor(() => expect(result.current.loading).toBe(false));

      let outcome: unknown;
      await act(async () => {
        outcome = await result.current.export.exportCsv(true);
      });

      expect(outcome).toEqual({ rows: 2, truncated: true });
      expect(userReads().at(-1).query).toContain('limit: 3');
      expect(mock.contents.at(-1)!.split('\n')).toHaveLength(3);
      mock.cleanup();
    });

    it('also reports truncation when the server counts more than it sent', async () => {
      // The server answers one page and then nothing, while counting 50000.
      let served = false;
      const base = createFetchMock({ data: { users: paged(rows, 50_000) } });
      globalThis.fetch = vi.fn(
        (input: RequestInfo | URL, init?: RequestInit) => {
          const body = JSON.parse(String(init?.body));
          if (
            !body.query.includes('_dbSchema') &&
            /offset: [1-9]/.test(body.query)
          ) {
            served = true;
            return Promise.resolve({
              ok: true,
              status: 200,
              statusText: 'OK',
              json: () =>
                Promise.resolve({ data: { users: paged([], 50_000) } }),
            } as Response);
          }
          return base(input, init);
        },
      ) as unknown as typeof fetch;
      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );
      await waitFor(() => expect(result.current.loading).toBe(false));

      const all = await result.current.export.fetchAll();

      expect(served).toBe(true);
      expect(all.truncated).toBe(true);
      expect(all.total).toBe(50_000);
      expect(all.rows).toHaveLength(3);
    });
  });

  describe('export - CSV', () => {
    it('exportCsv triggers a file download', async () => {
      const mockUsers = [
        { id: 1, name: 'Alice', email: 'alice@test.com' },
        { id: 2, name: 'Bob', email: 'bob@test.com' },
      ];
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const mock = setupDownloadMocks();

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.export.exportCsv();
      });

      expect(mock.blobs).toHaveLength(1);
      expect(mock.links.some((l) => l.download.includes('.csv'))).toBe(true);

      mock.cleanup();
    });

    it('exportCsv uses configured filename', async () => {
      const mockUsers = [{ id: 1, name: 'Alice', email: 'a@b.com' }];
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const mock = setupDownloadMocks();

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            urlSync: false,
            export: { filename: 'my-users' },
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.export.exportCsv();
      });

      expect(mock.links.some((l) => l.download === 'my-users-export.csv')).toBe(
        true,
      );

      mock.cleanup();
    });

    it('exportCsv only includes visible columns in order', async () => {
      const mockUsers = [{ id: 1, name: 'Alice', email: 'a@b.com' }];
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const mock = setupDownloadMocks();

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.columnManagement.hideColumn('email');
      });

      act(() => {
        result.current.export.exportCsv();
      });

      expect(mock.blobs).toHaveLength(1);
      const text = await mock.blobs[0].text();
      const header = text.split('\n')[0];
      expect(header).toContain('ID');
      expect(header).toContain('Name');
      expect(header).not.toContain('Email');

      mock.cleanup();
    });

    it('exportCsv escapes commas and quotes in values', async () => {
      const mockUsers = [
        { id: 1, name: 'Doe, Jane', email: 'jane@test.com' },
        { id: 2, name: 'He said "hello"', email: 'hello@test.com' },
      ];
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const mock = setupDownloadMocks();

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.export.exportCsv();
      });

      const text = await mock.blobs[0].text();
      expect(text).toContain('"Doe, Jane"');
      expect(text).toContain('"He said ""hello"""');

      mock.cleanup();
    });
  });

  describe('export - JSON', () => {
    it('exportJson triggers a file download', async () => {
      const mockUsers = [{ id: 1, name: 'Alice', email: 'alice@test.com' }];
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const mock = setupDownloadMocks();

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.export.exportJson();
      });

      expect(mock.blobs).toHaveLength(1);
      const text = await mock.blobs[0].text();
      const parsed = JSON.parse(text);
      expect(parsed).toHaveLength(1);
      expect(parsed[0].id).toBe(1);
      expect(parsed[0].name).toBe('Alice');

      mock.cleanup();
    });

    it('exportJson only includes visible columns', async () => {
      const mockUsers = [{ id: 1, name: 'Alice', email: 'alice@test.com' }];
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const mock = setupDownloadMocks();

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.columnManagement.hideColumn('email');
      });

      act(() => {
        result.current.export.exportJson();
      });

      const text = await mock.blobs[0].text();
      const parsed = JSON.parse(text);
      expect(parsed[0]).toHaveProperty('id');
      expect(parsed[0]).toHaveProperty('name');
      expect(parsed[0]).not.toHaveProperty('email');

      mock.cleanup();
    });
  });

  describe('export - Excel', () => {
    it('exportExcel triggers a file download with .xls extension', async () => {
      const mockUsers = [{ id: 1, name: 'Alice', email: 'a@b.com' }];
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const mock = setupDownloadMocks();

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.export.exportExcel();
      });

      expect(mock.links.some((l) => l.download.includes('.xls'))).toBe(true);

      mock.cleanup();
    });
  });

  describe('export - custom formatters', () => {
    it('applies custom formatter to exported values', async () => {
      const mockUsers = [{ id: 1, name: 'Alice', email: 'alice@test.com' }];
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const mock = setupDownloadMocks();

      const formatters: Record<string, ExportFormatter> = {
        name: (value) => `Name: ${value}`,
      };

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            urlSync: false,
            export: { formatters },
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.export.exportJson();
      });

      const text = await mock.blobs[0].text();
      const parsed = JSON.parse(text);
      expect(parsed[0].name).toBe('Name: Alice');

      mock.cleanup();
    });
  });

  describe('export - copyToClipboard', () => {
    it('copies data to clipboard as TSV', async () => {
      const mockUsers = [{ id: 1, name: 'Alice', email: 'alice@test.com' }];
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const writeTextSpy = vi.fn().mockResolvedValue(undefined);
      Object.defineProperty(navigator, 'clipboard', {
        value: { writeText: writeTextSpy },
        writable: true,
        configurable: true,
      });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      await act(async () => {
        await result.current.export.copyToClipboard();
      });

      expect(writeTextSpy).toHaveBeenCalledTimes(1);
      const clipboardContent = writeTextSpy.mock.calls[0][0];
      expect(clipboardContent).toContain('ID');
      expect(clipboardContent).toContain('Name');
      expect(clipboardContent).toContain('Email');
      expect(clipboardContent).toContain('Alice');
    });
  });

  describe('export - downloadFile', () => {
    it('dispatches to correct format handler via downloadFile', async () => {
      const mockUsers = [{ id: 1, name: 'Alice', email: 'a@b.com' }];
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const mock = setupDownloadMocks();

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.export.downloadFile('csv');
      });
      expect(mock.links.some((l) => l.download.includes('.csv'))).toBe(true);

      act(() => {
        result.current.export.downloadFile('json');
      });
      expect(mock.links.some((l) => l.download.includes('.json'))).toBe(true);

      act(() => {
        result.current.export.downloadFile('excel');
      });
      expect(mock.links.some((l) => l.download.includes('.xls'))).toBe(true);

      mock.cleanup();
    });
  });

  describe('export - handles null and undefined values', () => {
    it('exports null values as empty strings in CSV', async () => {
      const mockUsers = [{ id: 1, name: null, email: 'alice@test.com' }];
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const mock = setupDownloadMocks();

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.export.exportCsv();
      });

      const text = await mock.blobs[0].text();
      const lines = text.split('\n');
      expect(lines[1]).toBe('1,,alice@test.com');

      mock.cleanup();
    });
  });

  describe('multi-column sort helpers', () => {
    it('toggleSort with multi=true appends sort even when multiSort option is false', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            multiSort: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.sorting.toggleSort('name');
      });
      act(() => {
        result.current.sorting.toggleSort('email', true);
      });
      expect(result.current.sorting.current).toEqual([
        { field: 'name', direction: 'asc' },
        { field: 'email', direction: 'asc' },
      ]);
    });

    it('toggleSort with multi=false replaces sort even when multiSort option is true', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            multiSort: true,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.sorting.toggleSort('name');
      });
      act(() => {
        result.current.sorting.toggleSort('email', false);
      });
      expect(result.current.sorting.current).toEqual([
        { field: 'email', direction: 'asc' },
      ]);
    });

    it('addSort appends a new field with specified direction', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.sorting.addSort('name', 'desc');
      });
      expect(result.current.sorting.current).toEqual([
        { field: 'name', direction: 'desc' },
      ]);
    });

    it('addSort replaces direction if field already sorted', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultSort: [{ field: 'name', direction: 'asc' }],
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.sorting.addSort('name', 'desc');
      });
      expect(result.current.sorting.current).toEqual([
        { field: 'name', direction: 'desc' },
      ]);
    });

    it('addSort ignores non-sortable columns', async () => {
      const columns: ColumnConfig[] = [
        { field: 'id', header: 'ID', sortable: false },
        { field: 'name', header: 'Name', sortable: true },
      ];
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.sorting.addSort('id', 'asc');
      });
      expect(result.current.sorting.current).toEqual([]);
    });

    it('addSort resets page to 0', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.pagination.setPage(3);
      });
      expect(result.current.pagination.page).toBe(3);

      act(() => {
        result.current.sorting.addSort('name', 'asc');
      });
      expect(result.current.pagination.page).toBe(0);
    });

    it('removeSort removes a specific field from sort', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultSort: [
              { field: 'name', direction: 'asc' },
              { field: 'email', direction: 'desc' },
            ],
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.sorting.removeSort('name');
      });
      expect(result.current.sorting.current).toEqual([
        { field: 'email', direction: 'desc' },
      ]);
    });

    it('removeSort does nothing for non-existent field', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultSort: [{ field: 'name', direction: 'asc' }],
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.sorting.removeSort('nonexistent');
      });
      expect(result.current.sorting.current).toEqual([
        { field: 'name', direction: 'asc' },
      ]);
    });

    it('removeSort resets page to 0', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultSort: [{ field: 'name', direction: 'asc' }],
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.pagination.setPage(5);
      });

      act(() => {
        result.current.sorting.removeSort('name');
      });
      expect(result.current.pagination.page).toBe(0);
    });

    it('clearSort removes all sorts', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultSort: [
              { field: 'name', direction: 'asc' },
              { field: 'email', direction: 'desc' },
            ],
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.sorting.clearSort();
      });
      expect(result.current.sorting.current).toEqual([]);
    });

    it('clearSort resets page to 0', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultSort: [{ field: 'name', direction: 'asc' }],
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.pagination.setPage(2);
      });

      act(() => {
        result.current.sorting.clearSort();
      });
      expect(result.current.pagination.page).toBe(0);
    });
  });

  describe('sort indicators and priority', () => {
    it('getSortIndicator returns up arrow for asc', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultSort: [{ field: 'name', direction: 'asc' }],
          }),
        { wrapper: createWrapper() },
      );

      expect(result.current.sorting.getSortIndicator('name')).toBe('\u25B2');
    });

    it('getSortIndicator returns down arrow for desc', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultSort: [{ field: 'name', direction: 'desc' }],
          }),
        { wrapper: createWrapper() },
      );

      expect(result.current.sorting.getSortIndicator('name')).toBe('\u25BC');
    });

    it('getSortIndicator returns empty string for unsorted field', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      expect(result.current.sorting.getSortIndicator('name')).toBe('');
    });

    it('getSortPriority returns 1-based index for sorted fields', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultSort: [
              { field: 'name', direction: 'asc' },
              { field: 'email', direction: 'desc' },
            ],
          }),
        { wrapper: createWrapper() },
      );

      expect(result.current.sorting.getSortPriority('name')).toBe(1);
      expect(result.current.sorting.getSortPriority('email')).toBe(2);
    });

    it('getSortPriority returns -1 for unsorted fields', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultSort: [{ field: 'name', direction: 'asc' }],
          }),
        { wrapper: createWrapper() },
      );

      expect(result.current.sorting.getSortPriority('email')).toBe(-1);
      expect(result.current.sorting.getSortPriority('id')).toBe(-1);
    });

    it('indicators update when sort changes', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () => useBifrostTable({ table: 'users', columns: defaultColumns }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(result.current.sorting.getSortIndicator('name')).toBe('');
      expect(result.current.sorting.getSortPriority('name')).toBe(-1);

      act(() => {
        result.current.sorting.toggleSort('name');
      });

      expect(result.current.sorting.getSortIndicator('name')).toBe('\u25B2');
      expect(result.current.sorting.getSortPriority('name')).toBe(1);

      act(() => {
        result.current.sorting.toggleSort('name');
      });

      expect(result.current.sorting.getSortIndicator('name')).toBe('\u25BC');
      expect(result.current.sorting.getSortPriority('name')).toBe(1);
    });
  });

  describe('client-side sorting', () => {
    const mockUsers = [
      { id: 3, name: 'Charlie', email: 'charlie@test.com' },
      { id: 1, name: 'Alice', email: 'alice@test.com' },
      { id: 2, name: 'Bob', email: 'bob@test.com' },
    ];

    it('sorts data client-side when clientSideSort is true', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            clientSideSort: true,
            defaultSort: [{ field: 'name', direction: 'asc' }],
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(
        result.current.data.map((r: Record<string, unknown>) => r.name),
      ).toEqual(['Alice', 'Bob', 'Charlie']);
    });

    it('does not send sort to server when clientSideSort is enabled', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            clientSideSort: true,
            defaultSort: [{ field: 'name', direction: 'asc' }],
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      const [, fetchOptions] = firstDataCall();
      const body = JSON.parse(fetchOptions.body);
      expect(body.query).not.toContain('sort:');
    });

    it('sorts descending client-side', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            clientSideSort: true,
            defaultSort: [{ field: 'name', direction: 'desc' }],
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(
        result.current.data.map((r: Record<string, unknown>) => r.name),
      ).toEqual(['Charlie', 'Bob', 'Alice']);
    });

    it('supports multi-column client-side sort', async () => {
      const data = [
        { id: 1, name: 'Alice', email: 'z@test.com' },
        { id: 2, name: 'Alice', email: 'a@test.com' },
        { id: 3, name: 'Bob', email: 'm@test.com' },
      ];
      globalThis.fetch = createFetchMock({ data: { users: paged(data) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            clientSideSort: true,
            multiSort: true,
            defaultSort: [
              { field: 'name', direction: 'asc' },
              { field: 'email', direction: 'asc' },
            ],
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(
        result.current.data.map((r: Record<string, unknown>) => r.email),
      ).toEqual(['a@test.com', 'z@test.com', 'm@test.com']);
    });

    it('handles numeric sorting correctly', async () => {
      const data = [
        { id: 10, name: 'Ten', email: 'ten@test.com' },
        { id: 2, name: 'Two', email: 'two@test.com' },
        { id: 1, name: 'One', email: 'one@test.com' },
      ];
      globalThis.fetch = createFetchMock({ data: { users: paged(data) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            clientSideSort: true,
            defaultSort: [{ field: 'id', direction: 'asc' }],
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(
        result.current.data.map((r: Record<string, unknown>) => r.id),
      ).toEqual([1, 2, 10]);
    });

    it('handles null values by sorting them last', async () => {
      const data = [
        { id: 1, name: null, email: 'a@test.com' },
        { id: 2, name: 'Bob', email: 'b@test.com' },
        { id: 3, name: 'Alice', email: 'c@test.com' },
      ];
      globalThis.fetch = createFetchMock({ data: { users: paged(data) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            clientSideSort: true,
            defaultSort: [{ field: 'name', direction: 'asc' }],
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(
        result.current.data.map((r: Record<string, unknown>) => r.name),
      ).toEqual(['Alice', 'Bob', null]);
    });

    it('respects threshold - skips client sort when data exceeds threshold', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            clientSideSort: { enabled: true, threshold: 2 },
            defaultSort: [{ field: 'name', direction: 'asc' }],
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      // Data should NOT be sorted client-side since 3 > threshold of 2
      expect(
        result.current.data.map((r: Record<string, unknown>) => r.name),
      ).toEqual(['Charlie', 'Alice', 'Bob']);
    });

    it('applies client sort when data is within threshold', async () => {
      const data = [
        { id: 2, name: 'Bob', email: 'bob@test.com' },
        { id: 1, name: 'Alice', email: 'alice@test.com' },
      ];
      globalThis.fetch = createFetchMock({ data: { users: paged(data) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            clientSideSort: { enabled: true, threshold: 5 },
            defaultSort: [{ field: 'name', direction: 'asc' }],
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(
        result.current.data.map((r: Record<string, unknown>) => r.name),
      ).toEqual(['Alice', 'Bob']);
    });

    it('returns unsorted data when no sort is active', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            clientSideSort: true,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(
        result.current.data.map((r: Record<string, unknown>) => r.id),
      ).toEqual([3, 1, 2]);
    });
  });

  describe('custom sort functions', () => {
    it('uses column customSort when provided', async () => {
      const data = [
        { id: 1, name: 'high', email: 'a@test.com' },
        { id: 2, name: 'low', email: 'b@test.com' },
        { id: 3, name: 'medium', email: 'c@test.com' },
      ];
      globalThis.fetch = createFetchMock({ data: { users: paged(data) } });

      const priorityOrder: Record<string, number> = {
        low: 0,
        medium: 1,
        high: 2,
      };
      const customSort: CustomSortFn = (a, b, direction) => {
        const aVal = priorityOrder[a as string] ?? 0;
        const bVal = priorityOrder[b as string] ?? 0;
        return direction === 'asc' ? aVal - bVal : bVal - aVal;
      };

      const columns: ColumnConfig[] = [
        { field: 'id', header: 'ID', sortable: true },
        {
          field: 'name',
          header: 'Priority',
          sortable: true,
          customSort,
        },
        { field: 'email', header: 'Email', sortable: true },
      ];

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns,
            clientSideSort: true,
            defaultSort: [{ field: 'name', direction: 'asc' }],
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(
        result.current.data.map((r: Record<string, unknown>) => r.name),
      ).toEqual(['low', 'medium', 'high']);
    });

    it('custom sort respects desc direction', async () => {
      const data = [
        { id: 1, name: 'high', email: 'a@test.com' },
        { id: 2, name: 'low', email: 'b@test.com' },
        { id: 3, name: 'medium', email: 'c@test.com' },
      ];
      globalThis.fetch = createFetchMock({ data: { users: paged(data) } });

      const priorityOrder: Record<string, number> = {
        low: 0,
        medium: 1,
        high: 2,
      };
      const customSort: CustomSortFn = (a, b, direction) => {
        const aVal = priorityOrder[a as string] ?? 0;
        const bVal = priorityOrder[b as string] ?? 0;
        return direction === 'asc' ? aVal - bVal : bVal - aVal;
      };

      const columns: ColumnConfig[] = [
        { field: 'id', header: 'ID', sortable: true },
        {
          field: 'name',
          header: 'Priority',
          sortable: true,
          customSort,
        },
        { field: 'email', header: 'Email', sortable: true },
      ];

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns,
            clientSideSort: true,
            defaultSort: [{ field: 'name', direction: 'desc' }],
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(
        result.current.data.map((r: Record<string, unknown>) => r.name),
      ).toEqual(['high', 'medium', 'low']);
    });
  });

  describe('localStorage persistence', () => {
    let getItemSpy: ReturnType<typeof vi.fn>;
    let setItemSpy: ReturnType<typeof vi.fn>;
    let removeItemSpy: ReturnType<typeof vi.fn>;

    beforeEach(() => {
      getItemSpy = vi.fn().mockReturnValue(null);
      setItemSpy = vi.fn();
      removeItemSpy = vi.fn();
      Object.defineProperty(window, 'localStorage', {
        value: {
          getItem: getItemSpy,
          setItem: setItemSpy,
          removeItem: removeItemSpy,
        },
        writable: true,
        configurable: true,
      });
    });

    it('reads sort state from localStorage on mount', async () => {
      getItemSpy.mockReturnValue(
        JSON.stringify([{ field: 'name', direction: 'desc' }]),
      );
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            localStorage: { key: 'test-table-sort' },
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      expect(result.current.sorting.current).toEqual([
        { field: 'name', direction: 'desc' },
      ]);
    });

    it('localStorage sort overrides defaultSort', async () => {
      getItemSpy.mockReturnValue(
        JSON.stringify([{ field: 'email', direction: 'asc' }]),
      );
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultSort: [{ field: 'name', direction: 'desc' }],
            localStorage: { key: 'test-table-sort' },
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      expect(result.current.sorting.current).toEqual([
        { field: 'email', direction: 'asc' },
      ]);
    });

    it('URL state takes precedence over localStorage', async () => {
      getItemSpy.mockReturnValue(
        JSON.stringify([{ field: 'email', direction: 'asc' }]),
      );
      Object.defineProperty(window, 'location', {
        writable: true,
        configurable: true,
        value: {
          href: 'http://localhost/users?table_sort=id:desc',
          search: '?table_sort=id:desc',
        },
      });

      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            localStorage: { key: 'test-table-sort' },
          }),
        { wrapper: createWrapper() },
      );

      expect(result.current.sorting.current).toEqual([
        { field: 'id', direction: 'desc' },
      ]);
    });

    it('writes sort state to localStorage when sort changes', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            localStorage: { key: 'test-table-sort' },
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.sorting.toggleSort('name');
      });

      expect(setItemSpy).toHaveBeenCalledWith(
        'test-table-sort',
        JSON.stringify([{ field: 'name', direction: 'asc' }]),
      );
    });

    it('removes localStorage entry when sort is cleared', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultSort: [{ field: 'name', direction: 'asc' }],
            localStorage: { key: 'test-table-sort' },
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.sorting.clearSort();
      });

      expect(removeItemSpy).toHaveBeenCalledWith('test-table-sort');
    });

    it('handles invalid JSON in localStorage gracefully', async () => {
      getItemSpy.mockReturnValue('not-json');
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultSort: [{ field: 'name', direction: 'asc' }],
            localStorage: { key: 'test-table-sort' },
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      // Falls back to defaultSort since localStorage is invalid
      expect(result.current.sorting.current).toEqual([
        { field: 'name', direction: 'asc' },
      ]);
    });

    it('handles non-array JSON in localStorage gracefully', async () => {
      getItemSpy.mockReturnValue('{"not":"array"}');
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultSort: [{ field: 'name', direction: 'asc' }],
            localStorage: { key: 'test-table-sort' },
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      expect(result.current.sorting.current).toEqual([
        { field: 'name', direction: 'asc' },
      ]);
    });

    it('does not use localStorage when config is not provided', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.sorting.toggleSort('name');
      });

      expect(setItemSpy).not.toHaveBeenCalled();
    });

    it('filters invalid sort entries from localStorage', async () => {
      getItemSpy.mockReturnValue(
        JSON.stringify([
          { field: 'name', direction: 'asc' },
          { field: 'bad', direction: 'invalid' },
          { field: 'email', direction: 'desc' },
        ]),
      );
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            localStorage: { key: 'test-table-sort' },
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      expect(result.current.sorting.current).toEqual([
        { field: 'name', direction: 'asc' },
        { field: 'email', direction: 'desc' },
      ]);
    });
  });

  describe('filter debouncing', () => {
    it('debounces filter changes before sending to server', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            filterDebounceMs: 100,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.filters.setColumnFilter('name', { _contains: 'a' });
      });
      act(() => {
        result.current.filters.setColumnFilter('name', { _contains: 'al' });
      });
      act(() => {
        result.current.filters.setColumnFilter('name', {
          _contains: 'ali',
        });
      });

      // Immediate state should reflect latest filter
      expect(result.current.filters.current).toEqual({
        name: { _contains: 'ali' },
      });

      // After debounce, the query should fire with the final filter
      await waitFor(
        () => {
          const lastBody = lastQueryBodySelecting('users');
          expect(lastBody.variables).toEqual({
            filter: { name: { _contains: 'ali' } },
          });
        },
        { timeout: 500 },
      );
    });
  });

  describe('active filter count', () => {
    it('returns 0 when no filters are active', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      expect(result.current.filters.activeFilterCount).toBe(0);
    });

    it('counts column filters', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultFilter: { name: 'Alice', email: { _contains: 'test' } },
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      expect(result.current.filters.activeFilterCount).toBe(2);
    });

    it('counts compound filter conditions', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.filters.setCompoundFilter({
          _and: [
            { status: { _eq: 'active' } },
            { created_at: { _gte: '2024-01-01' } },
          ],
        });
      });

      expect(result.current.filters.activeFilterCount).toBe(2);
    });

    it('sums column and compound filter counts', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultFilter: { name: 'test' },
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.filters.setCompoundFilter({
          _or: [{ email: { _contains: 'a' } }, { email: { _contains: 'b' } }],
        });
      });

      expect(result.current.filters.activeFilterCount).toBe(3);
    });

    it('returns 0 after clearFilters', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultFilter: { name: 'Alice' },
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      expect(result.current.filters.activeFilterCount).toBe(1);

      act(() => {
        result.current.filters.clearFilters();
      });

      expect(result.current.filters.activeFilterCount).toBe(0);
    });
  });

  describe('compound filters', () => {
    it('starts with null compound filter', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      expect(result.current.filters.compoundFilter).toBeNull();
    });

    it('sets compound filter with _and', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.filters.setCompoundFilter({
          _and: [
            { status: { _eq: 'active' } },
            { created_at: { _gte: '2024-01-01' } },
          ],
        });
      });

      expect(result.current.filters.compoundFilter).toEqual({
        _and: [
          { status: { _eq: 'active' } },
          { created_at: { _gte: '2024-01-01' } },
        ],
      });
    });

    it('sets compound filter with _or', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.filters.setCompoundFilter({
          _or: [{ name: { _eq: 'Alice' } }, { name: { _eq: 'Bob' } }],
        });
      });

      expect(result.current.filters.compoundFilter).toEqual({
        _or: [{ name: { _eq: 'Alice' } }, { name: { _eq: 'Bob' } }],
      });
    });

    it('clears compound filter with null', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.filters.setCompoundFilter({
          _and: [{ status: { _eq: 'active' } }],
        });
      });
      expect(result.current.filters.compoundFilter).not.toBeNull();

      act(() => {
        result.current.filters.setCompoundFilter(null);
      });
      expect(result.current.filters.compoundFilter).toBeNull();
    });

    it('clearFilters also clears compound filter', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultFilter: { name: 'Alice' },
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.filters.setCompoundFilter({
          _and: [{ status: { _eq: 'active' } }],
        });
      });

      act(() => {
        result.current.filters.clearFilters();
      });

      expect(result.current.filters.current).toEqual({});
      expect(result.current.filters.compoundFilter).toBeNull();
    });

    it('resets page when compound filter changes', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.pagination.setPage(3);
      });
      expect(result.current.pagination.page).toBe(3);

      act(() => {
        result.current.filters.setCompoundFilter({
          _and: [{ status: { _eq: 'active' } }],
        });
      });
      expect(result.current.pagination.page).toBe(0);
    });

    it('sends compound filter to server via query', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            filterDebounceMs: 0,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.filters.setCompoundFilter({
          _and: [
            { status: { _eq: 'active' } },
            { created_at: { _gte: '2024-01-01' } },
          ],
        });
      });

      await waitFor(() => {
        const lastBody = lastQueryBodySelecting('users');
        expect(lastBody.variables).toEqual({
          filter: {
            and: [
              { status: { _eq: 'active' } },
              { created_at: { _gte: '2024-01-01' } },
            ],
          },
        });
      });
    });
  });

  describe('client-side filtering', () => {
    const mockUsers = [
      { id: 1, name: 'Alice', email: 'alice@test.com', age: 30 },
      { id: 2, name: 'Bob', email: 'bob@test.com', age: 25 },
      { id: 3, name: 'Charlie', email: 'charlie@test.com', age: 35 },
      { id: 4, name: 'Alice B', email: 'aliceb@test.com', age: 28 },
    ];

    const extendedColumns: ColumnConfig[] = [
      { field: 'id', header: 'ID', sortable: true },
      { field: 'name', header: 'Name', sortable: true, filterable: true },
      { field: 'email', header: 'Email', sortable: true, filterable: true },
      { field: 'age', header: 'Age', sortable: true, filterable: true },
    ];

    it('filters data client-side with _eq', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: extendedColumns,
            clientSideFilter: true,
            defaultFilter: { name: { _eq: 'Alice' } },
            filterDebounceMs: 0,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      // Wait for debounced filters to apply
      await waitFor(() => {
        expect(result.current.data).toHaveLength(1);
      });
      expect((result.current.data[0] as Record<string, unknown>).name).toBe(
        'Alice',
      );
    });

    it('filters data client-side with _contains', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: extendedColumns,
            clientSideFilter: true,
            defaultFilter: { name: { _contains: 'Alice' } },
            filterDebounceMs: 0,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      await waitFor(() => {
        expect(result.current.data).toHaveLength(2);
      });
    });

    it('filters data client-side with _gt', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: extendedColumns,
            clientSideFilter: true,
            defaultFilter: { age: { _gt: 28 } },
            filterDebounceMs: 0,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      await waitFor(() => {
        expect(result.current.data).toHaveLength(2);
      });
      expect(
        result.current.data.map((r: Record<string, unknown>) => r.name),
      ).toEqual(['Alice', 'Charlie']);
    });

    it('filters data client-side with _in', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: extendedColumns,
            clientSideFilter: true,
            defaultFilter: { name: { _in: ['Alice', 'Bob'] } },
            filterDebounceMs: 0,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      await waitFor(() => {
        expect(result.current.data).toHaveLength(2);
      });
    });

    it('filters data client-side with _between', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: extendedColumns,
            clientSideFilter: true,
            defaultFilter: { age: { _between: [26, 32] } },
            filterDebounceMs: 0,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      await waitFor(() => {
        expect(result.current.data).toHaveLength(2);
      });
      expect(
        result.current.data.map((r: Record<string, unknown>) => r.name),
      ).toEqual(['Alice', 'Alice B']);
    });

    it('filters data client-side with _starts_with', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: extendedColumns,
            clientSideFilter: true,
            defaultFilter: { email: { _starts_with: 'alice' } },
            filterDebounceMs: 0,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      await waitFor(() => {
        expect(result.current.data).toHaveLength(2);
      });
    });

    it('filters data client-side with _ends_with', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: extendedColumns,
            clientSideFilter: true,
            defaultFilter: { email: { _ends_with: 'test.com' } },
            filterDebounceMs: 0,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      await waitFor(() => {
        expect(result.current.data).toHaveLength(4);
      });
    });

    it('does not send filter to server when clientSideFilter is enabled', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: extendedColumns,
            clientSideFilter: true,
            defaultFilter: { name: { _eq: 'Alice' } },
            filterDebounceMs: 0,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      const [, fetchOptions] = firstDataCall();
      const body = JSON.parse(fetchOptions.body);
      expect(body.query).not.toContain('filter:');
    });

    it('applies compound filter client-side', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: extendedColumns,
            clientSideFilter: true,
            filterDebounceMs: 0,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.filters.setCompoundFilter({
          _or: [{ name: { _eq: 'Alice' } }, { name: { _eq: 'Bob' } }],
        });
      });

      await waitFor(() => {
        expect(result.current.data).toHaveLength(2);
      });
    });

    it('respects client-side filter threshold', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: extendedColumns,
            clientSideFilter: { enabled: true, threshold: 2 },
            defaultFilter: { name: { _eq: 'Alice' } },
            filterDebounceMs: 0,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      // Data count (4) exceeds threshold (2), so no client filtering
      await waitFor(() => {
        expect(result.current.data).toHaveLength(4);
      });
    });

    it('filters with _neq', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: extendedColumns,
            clientSideFilter: true,
            defaultFilter: { name: { _neq: 'Alice' } },
            filterDebounceMs: 0,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      await waitFor(() => {
        expect(result.current.data).toHaveLength(3);
      });
    });

    it('filters with _nin', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: extendedColumns,
            clientSideFilter: true,
            defaultFilter: { name: { _nin: ['Alice', 'Bob'] } },
            filterDebounceMs: 0,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      await waitFor(() => {
        expect(result.current.data).toHaveLength(2);
      });
    });

    it('filters with _null', async () => {
      const dataWithNulls = [
        { id: 1, name: 'Alice', email: null, age: 30 },
        { id: 2, name: 'Bob', email: 'bob@test.com', age: 25 },
      ];
      globalThis.fetch = createFetchMock({
        data: { users: paged(dataWithNulls) },
      });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: extendedColumns,
            clientSideFilter: true,
            defaultFilter: { email: { _null: true } },
            filterDebounceMs: 0,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      await waitFor(() => {
        expect(result.current.data).toHaveLength(1);
      });
      expect((result.current.data[0] as Record<string, unknown>).name).toBe(
        'Alice',
      );
    });

    it('filters with direct value (shorthand for _eq)', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: extendedColumns,
            clientSideFilter: true,
            defaultFilter: { name: 'Bob' },
            filterDebounceMs: 0,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      await waitFor(() => {
        expect(result.current.data).toHaveLength(1);
      });
    });

    it('filters with null value (shorthand for _null)', async () => {
      const dataWithNulls = [
        { id: 1, name: null, email: 'a@test.com', age: 30 },
        { id: 2, name: 'Bob', email: 'bob@test.com', age: 25 },
      ];
      globalThis.fetch = createFetchMock({
        data: { users: paged(dataWithNulls) },
      });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: extendedColumns,
            clientSideFilter: true,
            defaultFilter: { name: null },
            filterDebounceMs: 0,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      await waitFor(() => {
        expect(result.current.data).toHaveLength(1);
      });
    });
  });

  describe('filter presets', () => {
    let getItemSpy: ReturnType<typeof vi.fn>;
    let setItemSpy: ReturnType<typeof vi.fn>;
    let removeItemSpy: ReturnType<typeof vi.fn>;

    beforeEach(() => {
      getItemSpy = vi.fn().mockReturnValue(null);
      setItemSpy = vi.fn();
      removeItemSpy = vi.fn();
      Object.defineProperty(window, 'localStorage', {
        value: {
          getItem: getItemSpy,
          setItem: setItemSpy,
          removeItem: removeItemSpy,
        },
        writable: true,
        configurable: true,
      });
    });

    it('starts with empty presets when no localStorage config', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      expect(result.current.filters.presets).toEqual([]);
    });

    it('saves a filter preset', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultFilter: { name: { _contains: 'alice' } },
            localStorage: { key: 'test-table' },
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.filters.savePreset('My Filter');
      });

      expect(result.current.filters.presets).toHaveLength(1);
      expect(result.current.filters.presets[0].name).toBe('My Filter');
      expect(result.current.filters.presets[0].filters).toEqual({
        name: { _contains: 'alice' },
      });
    });

    it('loads a saved filter preset', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultFilter: { name: { _contains: 'alice' } },
            localStorage: { key: 'test-table' },
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.filters.savePreset('Saved');
      });

      act(() => {
        result.current.filters.clearFilters();
      });
      expect(result.current.filters.current).toEqual({});

      act(() => {
        result.current.filters.loadPreset('Saved');
      });
      expect(result.current.filters.current).toEqual({
        name: { _contains: 'alice' },
      });
    });

    it('deletes a filter preset', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultFilter: { name: 'test' },
            localStorage: { key: 'test-table' },
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.filters.savePreset('ToDelete');
      });
      expect(result.current.filters.presets).toHaveLength(1);

      act(() => {
        result.current.filters.deletePreset('ToDelete');
      });
      expect(result.current.filters.presets).toHaveLength(0);
    });

    it('overwrites preset with same name', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultFilter: { name: 'v1' },
            localStorage: { key: 'test-table' },
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.filters.savePreset('Reusable');
      });

      act(() => {
        result.current.filters.setFilters({ name: 'v2' });
      });

      act(() => {
        result.current.filters.savePreset('Reusable');
      });

      expect(result.current.filters.presets).toHaveLength(1);
      expect(result.current.filters.presets[0].filters).toEqual({
        name: 'v2',
      });
    });

    it('loads presets from localStorage on mount', async () => {
      const storedPresets: FilterPreset[] = [
        { name: 'Active', filters: { status: { _eq: 'active' } } },
      ];
      getItemSpy.mockImplementation((key: string) => {
        if (key === 'test-table_presets') return JSON.stringify(storedPresets);
        return null;
      });

      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            localStorage: { key: 'test-table' },
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      expect(result.current.filters.presets).toHaveLength(1);
      expect(result.current.filters.presets[0].name).toBe('Active');
    });

    it('loadPreset does nothing for non-existent preset', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultFilter: { name: 'test' },
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      act(() => {
        result.current.filters.loadPreset('NonExistent');
      });

      expect(result.current.filters.current).toEqual({ name: 'test' });
    });

    it('loading preset resets page to 0', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultFilter: { name: 'test' },
            localStorage: { key: 'test-table' },
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.filters.savePreset('Test');
      });

      act(() => {
        result.current.pagination.setPage(5);
      });
      expect(result.current.pagination.page).toBe(5);

      act(() => {
        result.current.filters.loadPreset('Test');
      });
      expect(result.current.pagination.page).toBe(0);
    });
  });

  describe('localStorage filter persistence', () => {
    let getItemSpy: ReturnType<typeof vi.fn>;
    let setItemSpy: ReturnType<typeof vi.fn>;
    let removeItemSpy: ReturnType<typeof vi.fn>;

    beforeEach(() => {
      getItemSpy = vi.fn().mockReturnValue(null);
      setItemSpy = vi.fn();
      removeItemSpy = vi.fn();
      Object.defineProperty(window, 'localStorage', {
        value: {
          getItem: getItemSpy,
          setItem: setItemSpy,
          removeItem: removeItemSpy,
        },
        writable: true,
        configurable: true,
      });
    });

    it('persists filters to localStorage when persistFilters is true', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            localStorage: { key: 'test-table', persistFilters: true },
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.filters.setColumnFilter('name', { _contains: 'test' });
      });

      expect(setItemSpy).toHaveBeenCalledWith(
        'test-table_filters',
        JSON.stringify({ name: { _contains: 'test' } }),
      );
    });

    it('reads filters from localStorage on mount when persistFilters is true', async () => {
      getItemSpy.mockImplementation((key: string) => {
        if (key === 'test-table_filters')
          return JSON.stringify({ email: { _contains: '@test' } });
        return null;
      });
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            localStorage: { key: 'test-table', persistFilters: true },
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      expect(result.current.filters.current).toEqual({
        email: { _contains: '@test' },
      });
    });

    it('does not persist filters when persistFilters is not set', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            localStorage: { key: 'test-table' },
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.filters.setColumnFilter('name', 'test');
      });

      expect(setItemSpy).not.toHaveBeenCalledWith(
        'test-table_filters',
        expect.anything(),
      );
    });

    it('removes filters from localStorage when cleared', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultFilter: { name: 'test' },
            localStorage: { key: 'test-table', persistFilters: true },
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.filters.clearFilters();
      });

      expect(removeItemSpy).toHaveBeenCalledWith('test-table_filters');
    });

    it('localStorage filters override defaultFilter', async () => {
      getItemSpy.mockImplementation((key: string) => {
        if (key === 'test-table_filters')
          return JSON.stringify({ name: { _eq: 'Stored' } });
        return null;
      });
      globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: defaultColumns,
            defaultFilter: { name: { _eq: 'Default' } },
            localStorage: { key: 'test-table', persistFilters: true },
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      expect(result.current.filters.current).toEqual({
        name: { _eq: 'Stored' },
      });
    });
  });

  describe('editing', () => {
    const editableColumns: ColumnConfig[] = [
      { field: 'id', header: 'ID', sortable: true, readOnly: true },
      {
        field: 'name',
        header: 'Name',
        sortable: true,
        editable: true,
        editorType: 'text',
      },
      {
        field: 'email',
        header: 'Email',
        sortable: true,
        editable: true,
        editorType: 'text',
      },
      {
        field: 'age',
        header: 'Age',
        editable: true,
        editorType: 'number',
        validate: (value) =>
          typeof value === 'number' && value < 0
            ? 'Age must be non-negative'
            : null,
      },
      {
        field: 'fullName',
        header: 'Full Name',
        computed: (row) => `${row.name} (${row.email})`,
      },
    ];

    const mockUsers = [
      { id: 1, name: 'Alice', email: 'alice@test.com', age: 30 },
      { id: 2, name: 'Bob', email: 'bob@test.com', age: 25 },
      { id: 3, name: 'Charlie', email: 'charlie@test.com', age: 35 },
    ];

    describe('editing state initialization', () => {
      it('returns editing state with no active edits', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        expect(result.current.editing.editingCell).toBeNull();
        expect(result.current.editing.isDirty).toBe(false);
        expect(result.current.editing.dirtyRowCount).toBe(0);
        expect(result.current.editing.dirtyRows.size).toBe(0);
      });

      it('identifies editable columns correctly', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        expect(result.current.editing.isColumnEditable('name')).toBe(true);
        expect(result.current.editing.isColumnEditable('email')).toBe(true);
        expect(result.current.editing.isColumnEditable('age')).toBe(true);
        expect(result.current.editing.isColumnEditable('id')).toBe(false);
        expect(result.current.editing.isColumnEditable('fullName')).toBe(false);
      });

      it('respects readOnly on columns', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const cols: ColumnConfig[] = [
          { field: 'id', header: 'ID', readOnly: true },
          { field: 'name', header: 'Name' },
        ];

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: cols,
              editable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        expect(result.current.editing.isColumnEditable('id')).toBe(false);
        expect(result.current.editing.isColumnEditable('name')).toBe(true);
      });
    });

    describe('startEditing and cancelEditing', () => {
      it('starts editing a cell', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.editing.startEditing('1', 'name');
        });

        expect(result.current.editing.editingCell).toEqual({
          rowKey: '1',
          field: 'name',
        });
      });

      it('does not start editing on a read-only column', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.editing.startEditing('1', 'id');
        });

        expect(result.current.editing.editingCell).toBeNull();
      });

      it('does not start editing on a computed column', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.editing.startEditing('1', 'fullName');
        });

        expect(result.current.editing.editingCell).toBeNull();
      });

      it('cancels editing', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.editing.startEditing('1', 'name');
        });
        expect(result.current.editing.editingCell).not.toBeNull();

        act(() => {
          result.current.editing.cancelEditing();
        });
        expect(result.current.editing.editingCell).toBeNull();
      });
    });

    describe('setCellValue and dirty state tracking', () => {
      it('tracks cell value changes', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.editing.startEditing('1', 'name');
          result.current.editing.setCellValue('1', 'name', 'Alice Updated');
        });

        expect(result.current.editing.isDirty).toBe(true);
        expect(result.current.editing.dirtyRowCount).toBe(1);
        expect(result.current.editing.isCellDirty('1', 'name')).toBe(true);
        expect(result.current.editing.isCellDirty('1', 'email')).toBe(false);
        expect(result.current.editing.getCellValue('1', 'name')).toBe(
          'Alice Updated',
        );
      });

      it('removes dirty state when value reverts to original', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.editing.setCellValue('1', 'name', 'Changed');
        });
        expect(result.current.editing.isDirty).toBe(true);

        act(() => {
          result.current.editing.setCellValue('1', 'name', 'Alice');
        });
        expect(result.current.editing.isDirty).toBe(false);
        expect(result.current.editing.dirtyRowCount).toBe(0);
      });

      it('tracks multiple dirty cells in the same row', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.editing.setCellValue('1', 'name', 'Alice Updated');
          result.current.editing.setCellValue(
            '1',
            'email',
            'newalice@test.com',
          );
        });

        expect(result.current.editing.dirtyRowCount).toBe(1);
        expect(result.current.editing.isCellDirty('1', 'name')).toBe(true);
        expect(result.current.editing.isCellDirty('1', 'email')).toBe(true);
        expect(result.current.editing.getRowChanges('1')).toEqual({
          name: 'Alice Updated',
          email: 'newalice@test.com',
        });
      });

      it('tracks dirty rows across multiple rows', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.editing.setCellValue('1', 'name', 'Alice Updated');
          result.current.editing.setCellValue('2', 'name', 'Bob Updated');
        });

        expect(result.current.editing.dirtyRowCount).toBe(2);
        expect(result.current.editing.isRowDirty('1')).toBe(true);
        expect(result.current.editing.isRowDirty('2')).toBe(true);
        expect(result.current.editing.isRowDirty('3')).toBe(false);
      });

      it('getCellValue returns original value for non-dirty cells', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        expect(result.current.editing.getCellValue('1', 'name')).toBe('Alice');
        expect(result.current.editing.getCellValue('1', 'email')).toBe(
          'alice@test.com',
        );
      });

      it('ignores setCellValue on non-editable columns', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.editing.setCellValue('1', 'id', 999);
        });

        expect(result.current.editing.isDirty).toBe(false);
      });
    });

    describe('validation', () => {
      it('validates cell values on commitCell', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.editing.startEditing('1', 'age');
          result.current.editing.setCellValue('1', 'age', -5);
        });

        await act(async () => {
          await result.current.editing.commitCell();
        });

        expect(result.current.editing.getCellError('1', 'age')).toBe(
          'Age must be non-negative',
        );
        // Should remain in editing mode when validation fails
        expect(result.current.editing.editingCell).toEqual({
          rowKey: '1',
          field: 'age',
        });
      });

      it('clears error on valid commitCell', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        // First set invalid value
        act(() => {
          result.current.editing.startEditing('1', 'age');
          result.current.editing.setCellValue('1', 'age', -5);
        });

        await act(async () => {
          await result.current.editing.commitCell();
        });

        expect(result.current.editing.getCellError('1', 'age')).toBe(
          'Age must be non-negative',
        );

        // Now set valid value and commit
        act(() => {
          result.current.editing.setCellValue('1', 'age', 25);
        });
        act(() => {
          result.current.editing.startEditing('1', 'age');
        });

        await act(async () => {
          await result.current.editing.commitCell();
        });

        expect(result.current.editing.getCellError('1', 'age')).toBeNull();
        expect(result.current.editing.editingCell).toBeNull();
      });

      it('supports async validators', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const asyncColumns: ColumnConfig[] = [
          { field: 'id', header: 'ID', readOnly: true },
          {
            field: 'name',
            header: 'Name',
            editable: true,
            validate: async (value) => {
              await new Promise((r) => setTimeout(r, 10));
              return value === 'taken' ? 'Name already taken' : null;
            },
          },
        ];

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: asyncColumns,
              editable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.editing.startEditing('1', 'name');
          result.current.editing.setCellValue('1', 'name', 'taken');
        });

        await act(async () => {
          await result.current.editing.commitCell();
        });

        expect(result.current.editing.getCellError('1', 'name')).toBe(
          'Name already taken',
        );
      });

      it('validates all changed cells on saveRow', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const onRowUpdate = vi.fn();

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              onRowUpdate,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.editing.setCellValue('1', 'age', -10);
        });

        let success = false;
        await act(async () => {
          success = await result.current.editing.saveRow('1');
        });

        expect(success).toBe(false);
        expect(onRowUpdate).not.toHaveBeenCalled();
        expect(result.current.editing.getCellError('1', 'age')).toBe(
          'Age must be non-negative',
        );
      });
    });

    describe('saveRow', () => {
      it('calls onRowUpdate with original row and changes', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const onRowUpdate = vi.fn().mockResolvedValue(undefined);

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              onRowUpdate,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.editing.setCellValue('1', 'name', 'Alice Updated');
        });

        let success = false;
        await act(async () => {
          success = await result.current.editing.saveRow('1');
        });

        expect(success).toBe(true);
        expect(onRowUpdate).toHaveBeenCalledWith(
          expect.objectContaining({
            id: 1,
            name: 'Alice',
            email: 'alice@test.com',
            age: 30,
          }),
          { name: 'Alice Updated' },
        );
      });

      it('clears dirty state on successful save', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const onRowUpdate = vi.fn().mockResolvedValue(undefined);

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              onRowUpdate,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.editing.setCellValue('1', 'name', 'Alice Updated');
        });

        expect(result.current.editing.isDirty).toBe(true);

        await act(async () => {
          await result.current.editing.saveRow('1');
        });

        expect(result.current.editing.isDirty).toBe(false);
        expect(result.current.editing.isRowDirty('1')).toBe(false);
      });

      it('keeps dirty state on failed save', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const onRowUpdate = vi.fn().mockRejectedValue(new Error('Save failed'));

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              onRowUpdate,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.editing.setCellValue('1', 'name', 'Alice Updated');
        });

        let success = false;
        await act(async () => {
          success = await result.current.editing.saveRow('1');
        });

        expect(success).toBe(false);
        expect(result.current.editing.isDirty).toBe(true);
        expect(result.current.editing.isRowDirty('1')).toBe(true);
      });

      it('returns true for row with no changes', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const onRowUpdate = vi.fn();

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              onRowUpdate,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        let success = false;
        await act(async () => {
          success = await result.current.editing.saveRow('1');
        });

        expect(success).toBe(true);
        expect(onRowUpdate).not.toHaveBeenCalled();
      });

      it('returns false when onRowUpdate is not provided', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.editing.setCellValue('1', 'name', 'New Name');
        });

        let success = false;
        await act(async () => {
          success = await result.current.editing.saveRow('1');
        });

        expect(success).toBe(false);
      });
    });

    describe('batch save', () => {
      it('saves all dirty rows via saveAllDirty', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const onRowUpdate = vi.fn().mockResolvedValue(undefined);

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              onRowUpdate,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.editing.setCellValue('1', 'name', 'Alice Updated');
          result.current.editing.setCellValue('2', 'name', 'Bob Updated');
        });

        let batchResult = { saved: 0, failed: 0 };
        await act(async () => {
          batchResult = await result.current.editing.saveAllDirty();
        });

        expect(batchResult.saved).toBe(2);
        expect(batchResult.failed).toBe(0);
        expect(onRowUpdate).toHaveBeenCalledTimes(2);
        expect(result.current.editing.isDirty).toBe(false);
      });

      it('uses onBatchSave when provided', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const onBatchSave = vi.fn().mockResolvedValue(undefined);

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              onBatchSave,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.editing.setCellValue('1', 'name', 'Alice Updated');
          result.current.editing.setCellValue('2', 'name', 'Bob Updated');
        });

        let batchResult = { saved: 0, failed: 0 };
        await act(async () => {
          batchResult = await result.current.editing.saveAllDirty();
        });

        expect(batchResult.saved).toBe(2);
        expect(batchResult.failed).toBe(0);
        expect(onBatchSave).toHaveBeenCalledTimes(1);
        expect(onBatchSave).toHaveBeenCalledWith(
          expect.arrayContaining([
            expect.objectContaining({
              changes: { name: 'Alice Updated' },
            }),
            expect.objectContaining({
              changes: { name: 'Bob Updated' },
            }),
          ]),
        );
      });

      it('reports failed saves in batch result', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        let callCount = 0;
        const onRowUpdate = vi.fn().mockImplementation(async () => {
          callCount++;
          if (callCount === 2) throw new Error('Failed');
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              onRowUpdate,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.editing.setCellValue('1', 'name', 'Alice Updated');
          result.current.editing.setCellValue('2', 'name', 'Bob Updated');
        });

        let batchResult = { saved: 0, failed: 0 };
        await act(async () => {
          batchResult = await result.current.editing.saveAllDirty();
        });

        expect(batchResult.saved).toBe(1);
        expect(batchResult.failed).toBe(1);
      });

      it('returns zero counts when nothing is dirty', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        let batchResult = { saved: 0, failed: 0 };
        await act(async () => {
          batchResult = await result.current.editing.saveAllDirty();
        });

        expect(batchResult.saved).toBe(0);
        expect(batchResult.failed).toBe(0);
      });
    });

    describe('discard', () => {
      it('discardRow clears dirty state for a single row', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.editing.setCellValue('1', 'name', 'Alice Updated');
          result.current.editing.setCellValue('2', 'name', 'Bob Updated');
        });

        expect(result.current.editing.dirtyRowCount).toBe(2);

        act(() => {
          result.current.editing.discardRow('1');
        });

        expect(result.current.editing.dirtyRowCount).toBe(1);
        expect(result.current.editing.isRowDirty('1')).toBe(false);
        expect(result.current.editing.isRowDirty('2')).toBe(true);
      });

      it('discardRow clears editing cell if it belongs to discarded row', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.editing.startEditing('1', 'name');
          result.current.editing.setCellValue('1', 'name', 'Changed');
        });

        expect(result.current.editing.editingCell).not.toBeNull();

        act(() => {
          result.current.editing.discardRow('1');
        });

        expect(result.current.editing.editingCell).toBeNull();
      });

      it('discardAll clears all dirty state', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.editing.startEditing('1', 'name');
          result.current.editing.setCellValue('1', 'name', 'Changed');
          result.current.editing.setCellValue('2', 'email', 'new@test.com');
        });

        expect(result.current.editing.isDirty).toBe(true);

        act(() => {
          result.current.editing.discardAll();
        });

        expect(result.current.editing.isDirty).toBe(false);
        expect(result.current.editing.dirtyRowCount).toBe(0);
        expect(result.current.editing.editingCell).toBeNull();
      });
    });

    describe('auto-save on blur', () => {
      it('auto-saves when autoSave is true and commitCell is called', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const onRowUpdate = vi.fn().mockResolvedValue(undefined);

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              autoSave: true,
              onRowUpdate,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.editing.startEditing('1', 'name');
          result.current.editing.setCellValue('1', 'name', 'Alice Updated');
        });

        await act(async () => {
          await result.current.editing.commitCell();
        });

        expect(onRowUpdate).toHaveBeenCalledWith(
          expect.objectContaining({ id: 1, name: 'Alice' }),
          { name: 'Alice Updated' },
        );
      });

      it('does not auto-save when autoSave is false', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const onRowUpdate = vi.fn().mockResolvedValue(undefined);

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              autoSave: false,
              onRowUpdate,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.editing.startEditing('1', 'name');
          result.current.editing.setCellValue('1', 'name', 'Alice Updated');
        });

        await act(async () => {
          await result.current.editing.commitCell();
        });

        expect(onRowUpdate).not.toHaveBeenCalled();
        expect(result.current.editing.isDirty).toBe(true);
      });
    });

    describe('commitCell', () => {
      it('closes editing cell when no changes', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.editing.startEditing('1', 'name');
        });

        expect(result.current.editing.editingCell).not.toBeNull();

        await act(async () => {
          await result.current.editing.commitCell();
        });

        expect(result.current.editing.editingCell).toBeNull();
      });

      it('does nothing when no cell is being edited', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        await act(async () => {
          await result.current.editing.commitCell();
        });

        expect(result.current.editing.editingCell).toBeNull();
      });
    });

    describe("editable: 'auto' (default) without a write handler", () => {
      it('exposes editing state but no columns are editable', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        expect(result.current.editing).toBeDefined();
        expect(result.current.editable).toBe(false);
        expect(result.current.editing.isColumnEditable('name')).toBe(false);
        expect(result.current.editing.isColumnEditable('id')).toBe(false);
      });

      const perColumn: ColumnConfig[] = [
        { field: 'id', header: 'ID' },
        { field: 'name', header: 'Name', editable: true },
        { field: 'email', header: 'Email' },
      ];

      it('per-column editable is refused when the server projects nothing writable', async () => {
        // Arrange: the table is not projected for this caller at all.
        globalThis.fetch = createFetchMock(
          { data: { users: paged(mockUsers) } },
          true,
          200,
          null,
        );

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: perColumn,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));
        await waitFor(() =>
          expect(result.current.policy.isLoading).toBe(false),
        );

        // Assert: a column flag cannot grant what the server withholds.
        expect(result.current.editing.isColumnEditable('name')).toBe(false);
        expect(result.current.editing.isColumnEditable('id')).toBe(false);
        expect(result.current.editing.isColumnEditable('email')).toBe(false);
      });

      it('per-column editable holds when the projection marks the column writable', async () => {
        globalThis.fetch = createFetchMock(
          { data: { users: paged(mockUsers) } },
          true,
          200,
          {
            ...FULL_ACCESS,
            columns: [
              { graphQlName: 'id', readable: true, writable: false },
              { graphQlName: 'name', readable: true, writable: true },
              { graphQlName: 'email', readable: true, writable: true },
            ],
          },
        );

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: perColumn,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() =>
          expect(result.current.editing.isColumnEditable('name')).toBe(true),
        );
        expect(result.current.editing.isColumnEditable('id')).toBe(false);
        // Writable by policy, but the column config did not opt in.
        expect(result.current.editing.isColumnEditable('email')).toBe(false);
      });
    });

    describe("editable: 'auto' derived from the policy projection", () => {
      const MEMBER: DbSchemaProjection = {
        graphQlName: 'users',
        primaryKeys: ['id'],
        allowedActions: ['read'],
        columns: ['id', 'name', 'email', 'age'].map((graphQlName) => ({
          graphQlName,
          readable: true,
          writable: false,
        })),
      };
      const MANAGER: DbSchemaProjection = {
        graphQlName: 'users',
        primaryKeys: ['id'],
        allowedActions: ['read', 'update', 'delete'],
        columns: [
          { graphQlName: 'id', readable: true, writable: false },
          { graphQlName: 'name', readable: true, writable: true },
          { graphQlName: 'email', readable: true, writable: false },
          { graphQlName: 'age', readable: true, writable: false },
        ],
      };

      function renderAuto(
        projection: DbSchemaProjection | null,
        options: Partial<Parameters<typeof useBifrostTable>[0]> = {},
      ) {
        globalThis.fetch = createFetchMock(
          { data: { users: paged(mockUsers) } },
          true,
          200,
          projection,
        );
        return renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              urlSync: false,
              ...options,
            }),
          { wrapper: createWrapper() },
        );
      }

      it('member projection: not editable, no editable columns', async () => {
        const { result } = renderAuto(MEMBER, { onRowUpdate: vi.fn() });
        await waitFor(() =>
          expect(result.current.policy.isLoading).toBe(false),
        );

        expect(result.current.editable).toBe(false);
        expect(result.current.editing.isColumnEditable('name')).toBe(false);
        expect(result.current.editing.isColumnEditable('email')).toBe(false);
      });

      it('manager projection: editable, writable columns only', async () => {
        const { result } = renderAuto(MANAGER, { onRowUpdate: vi.fn() });
        await waitFor(() => expect(result.current.editable).toBe(true));

        expect(result.current.editing.isColumnEditable('name')).toBe(true);
        expect(result.current.editing.isColumnEditable('email')).toBe(false);
        expect(result.current.editing.isColumnEditable('age')).toBe(false);
      });

      it('update allowed but no write handler: not editable', async () => {
        // Columns carry no per-column opt-in; that path is covered above.
        const { result } = renderAuto(MANAGER, { columns: defaultColumns });
        await waitFor(() =>
          expect(result.current.policy.isLoading).toBe(false),
        );

        expect(result.current.policy.can('update')).toBe(true);
        expect(result.current.editable).toBe(false);
        expect(result.current.editing.isColumnEditable('name')).toBe(false);
      });

      it('explicit editable: false wins over a manager projection', async () => {
        const { result } = renderAuto(MANAGER, {
          columns: defaultColumns,
          editable: false,
          onRowUpdate: vi.fn(),
        });
        await waitFor(() =>
          expect(result.current.policy.isLoading).toBe(false),
        );

        expect(result.current.editable).toBe(false);
        expect(result.current.editing.isColumnEditable('name')).toBe(false);
      });

      it('rowCan follows the row _can and falls back to the table answer', async () => {
        const { result } = renderAuto(MEMBER, { onRowUpdate: vi.fn() });
        await waitFor(() =>
          expect(result.current.policy.isLoading).toBe(false),
        );

        const overriding = { id: 9, _can: { update: true, delete: true } };
        const denying = { id: 8, _can: { update: false, delete: false } };
        const silent = { id: 7 };

        expect(result.current.rowCan(overriding, 'update')).toBe(true);
        expect(result.current.rowCan(overriding, 'delete')).toBe(true);
        expect(result.current.rowCan(denying, 'update')).toBe(false);
        expect(result.current.rowCan(denying, 'delete')).toBe(false);
        expect(result.current.rowCan(silent, 'update')).toBe(false);
        expect(result.current.rowCan(silent, 'delete')).toBe(false);
      });

      it('rowCan update needs somewhere to write even when the row allows it', async () => {
        const { result } = renderAuto(MANAGER);
        await waitFor(() =>
          expect(result.current.policy.isLoading).toBe(false),
        );

        expect(
          result.current.rowCan({ id: 9, _can: { update: true } }, 'update'),
        ).toBe(false);
        expect(
          result.current.rowCan({ id: 9, _can: { delete: true } }, 'delete'),
        ).toBe(true);
      });

      it('isColumnMasked marks a readable:false column and nothing on an unprojected table', async () => {
        const masked = renderAuto({
          ...MEMBER,
          columns: [
            { graphQlName: 'id', readable: true, writable: false },
            { graphQlName: 'name', readable: false, writable: false },
          ],
        });
        await waitFor(() =>
          expect(masked.result.current.isColumnMasked('name')).toBe(true),
        );
        expect(masked.result.current.isColumnMasked('id')).toBe(false);

        const unprojected = renderAuto(null);
        await waitFor(() =>
          expect(unprojected.result.current.policy.isLoading).toBe(false),
        );
        expect(unprojected.result.current.isColumnMasked('name')).toBe(false);
      });

      it('isColumnMasked leaves a client computed column alone on a projected table', async () => {
        // Arrange: a member projection withholds `email`; `fullName` is a
        // client `computed` column the projection never names.
        const { result } = renderAuto({
          ...MEMBER,
          columns: [
            { graphQlName: 'id', readable: true, writable: false },
            { graphQlName: 'name', readable: true, writable: false },
            { graphQlName: 'email', readable: false, writable: false },
            { graphQlName: 'age', readable: true, writable: false },
          ],
        });
        await waitFor(() =>
          expect(result.current.isColumnMasked('email')).toBe(true),
        );

        // Assert: only the column the projection withholds is masked; the
        // computed value is still on the row.
        expect(result.current.isColumnMasked('fullName')).toBe(false);
        expect(result.current.isColumnMasked('name')).toBe(false);
        await waitFor(() => expect(result.current.data).toHaveLength(3));
        expect(result.current.data[0].fullName).toBe('Alice (alice@test.com)');
      });

      it('fetches the projection once per identity and shares it with usePolicy', async () => {
        // Arrange: two tables and a direct usePolicy on one of them, all for
        // the same identity, in one QueryClient.
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers), orders: paged([]) },
        });

        const { result } = renderHook(
          () => ({
            users: useBifrostTable({
              table: 'users',
              columns: editableColumns,
              urlSync: false,
              identity: 'user-1',
            }),
            orders: useBifrostTable({
              table: 'orders',
              columns: [{ field: 'id', header: 'ID' }],
              urlSync: false,
              identity: 'user-1',
            }),
            policy: usePolicy('users', { identity: 'user-1' }),
          }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.users.loading).toBe(false));
        await waitFor(() =>
          expect(result.current.policy.isLoading).toBe(false),
        );

        // Assert: one policy document per table, none for the duplicate.
        const calls = (globalThis.fetch as ReturnType<typeof vi.fn>).mock.calls;
        const policyTables = calls
          .map((call) => JSON.parse(call[1].body))
          .filter((body) => body.query.includes('_dbSchema'))
          .map((body) => body.variables.table)
          .sort();
        expect(policyTables).toEqual(['orders', 'users']);
        expect(result.current.users.policy.can('update')).toBe(true);
        expect(result.current.policy.can('update')).toBe(true);
      });

      it('projection failure: read-only, error exposed on policy', async () => {
        globalThis.fetch = vi.fn(
          (_input: RequestInfo | URL, init?: RequestInit) => {
            const body = JSON.parse(String(init?.body));
            const isPolicy = body.query.includes('_dbSchema');
            return Promise.resolve({
              ok: !isPolicy,
              status: isPolicy ? 500 : 200,
              statusText: isPolicy ? 'Internal Server Error' : 'OK',
              json: () =>
                Promise.resolve(
                  isPolicy ? {} : { data: { users: paged(mockUsers) } },
                ),
            } as Response);
          },
        );

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              urlSync: false,
              onRowUpdate: vi.fn(),
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.policy.isError).toBe(true));

        expect(result.current.policy.error).toBeInstanceOf(Error);
        expect(result.current.data).toHaveLength(3);
        expect(result.current.error).toBeNull();
        expect(result.current.editable).toBe(false);
        expect(result.current.editing.isColumnEditable('name')).toBe(false);
        expect(result.current.isColumnMasked('name')).toBe(false);
      });
    });

    describe('getRowChanges', () => {
      it('returns empty object for clean row', async () => {
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockUsers) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        expect(result.current.editing.getRowChanges('1')).toEqual({});
        expect(result.current.editing.getRowChanges('999')).toEqual({});
      });
    });
  });

  describe('computed column sorting', () => {
    const mockUsers = [
      { id: 1, first_name: 'Charlie', last_name: 'Zeta' },
      { id: 2, first_name: 'Alice', last_name: 'Beta' },
      { id: 3, first_name: 'Bob', last_name: 'Alpha' },
    ];

    const computedColumns: ColumnConfig[] = [
      { field: 'id', header: 'ID' },
      { field: 'first_name', header: 'First' },
      { field: 'last_name', header: 'Last' },
      {
        field: 'full_name',
        header: 'Full Name',
        sortable: true,
        computed: (row) => `${row.first_name} ${row.last_name}`,
      },
    ];

    it('sorts by computed column client-side ascending', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: computedColumns,
            clientSideSort: true,
            defaultSort: [{ field: 'full_name', direction: 'asc' }],
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      const names = result.current.data.map(
        (r: Record<string, unknown>) => r.full_name,
      );
      expect(names).toEqual(['Alice Beta', 'Bob Alpha', 'Charlie Zeta']);
    });

    it('sorts by computed column client-side descending', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: computedColumns,
            clientSideSort: true,
            defaultSort: [{ field: 'full_name', direction: 'desc' }],
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      const names = result.current.data.map(
        (r: Record<string, unknown>) => r.full_name,
      );
      expect(names).toEqual(['Charlie Zeta', 'Bob Alpha', 'Alice Beta']);
    });

    it('toggles sort on computed column', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: computedColumns,
            clientSideSort: true,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      act(() => {
        result.current.sorting.toggleSort('full_name');
      });

      await waitFor(() => {
        const names = result.current.data.map(
          (r: Record<string, unknown>) => r.full_name,
        );
        expect(names).toEqual(['Alice Beta', 'Bob Alpha', 'Charlie Zeta']);
      });
    });
  });

  describe('computed column filtering', () => {
    const mockUsers = [
      { id: 1, first_name: 'Alice', last_name: 'Smith' },
      { id: 2, first_name: 'Bob', last_name: 'Jones' },
      { id: 3, first_name: 'Alice', last_name: 'Walker' },
    ];

    const computedColumns: ColumnConfig[] = [
      { field: 'id', header: 'ID' },
      { field: 'first_name', header: 'First' },
      { field: 'last_name', header: 'Last' },
      {
        field: 'full_name',
        header: 'Full Name',
        filterable: true,
        computed: (row) => `${row.first_name} ${row.last_name}`,
      },
    ];

    it('filters on computed column with _eq', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: computedColumns,
            clientSideFilter: true,
            defaultFilter: { full_name: { _eq: 'Alice Smith' } },
            filterDebounceMs: 0,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      await waitFor(() => {
        expect(result.current.data).toHaveLength(1);
      });
      expect(
        (result.current.data[0] as Record<string, unknown>).full_name,
      ).toBe('Alice Smith');
    });

    it('filters on computed column with _contains', async () => {
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns: computedColumns,
            clientSideFilter: true,
            defaultFilter: { full_name: { _contains: 'Alice' } },
            filterDebounceMs: 0,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      await waitFor(() => {
        expect(result.current.data).toHaveLength(2);
      });
    });
  });

  describe('aggregate formatting', () => {
    const mockOrders = [
      { id: 1, amount: 100, rating: 0.85 },
      { id: 2, amount: 200, rating: 0.92 },
      { id: 3, amount: 150, rating: 0.78 },
    ];

    const orderColumns: ColumnConfig[] = [
      { field: 'id', header: 'ID' },
      { field: 'amount', header: 'Amount' },
      { field: 'rating', header: 'Rating' },
    ];

    it('formats aggregate as currency', async () => {
      globalThis.fetch = createFetchMock({
        data: { orders: paged(mockOrders) },
      });

      const aggregates: Record<string, AggregateConfig> = {
        total: { field: 'amount', fn: 'sum', format: 'currency' },
      };

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'orders',
            columns: orderColumns,
            aggregates,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(result.current.formattedAggregates.total.value).toBe(450);
      expect(result.current.formattedAggregates.total.formatted).toContain(
        '450',
      );
      expect(result.current.formattedAggregates.total.formatted).not.toBeNull();
    });

    it('formats aggregate as percentage', async () => {
      globalThis.fetch = createFetchMock({
        data: { orders: paged(mockOrders) },
      });

      const aggregates: Record<string, AggregateConfig> = {
        avgRating: { field: 'rating', fn: 'avg', format: 'percentage' },
      };

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'orders',
            columns: orderColumns,
            aggregates,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(result.current.formattedAggregates.avgRating.value).toBeCloseTo(
        0.85,
        2,
      );
      expect(
        result.current.formattedAggregates.avgRating.formatted,
      ).not.toBeNull();
      expect(result.current.formattedAggregates.avgRating.formatted).toContain(
        '%',
      );
    });

    it('formats aggregate as number', async () => {
      globalThis.fetch = createFetchMock({
        data: { orders: paged(mockOrders) },
      });

      const aggregates: Record<string, AggregateConfig> = {
        total: { field: 'amount', fn: 'sum', format: 'number' },
      };

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'orders',
            columns: orderColumns,
            aggregates,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(result.current.formattedAggregates.total.value).toBe(450);
      expect(result.current.formattedAggregates.total.formatted).not.toBeNull();
    });

    it('formats aggregate with custom function', async () => {
      globalThis.fetch = createFetchMock({
        data: { orders: paged(mockOrders) },
      });

      const aggregates: Record<string, AggregateConfig> = {
        total: {
          field: 'amount',
          fn: 'sum',
          format: (v) => `Total: $${v}`,
        },
      };

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'orders',
            columns: orderColumns,
            aggregates,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(result.current.formattedAggregates.total.value).toBe(450);
      expect(result.current.formattedAggregates.total.formatted).toBe(
        'Total: $450',
      );
    });

    it('returns null formatted when no format specified', async () => {
      globalThis.fetch = createFetchMock({
        data: { orders: paged(mockOrders) },
      });

      const aggregates: Record<string, AggregateConfig> = {
        total: { field: 'amount', fn: 'sum' },
      };

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'orders',
            columns: orderColumns,
            aggregates,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(result.current.formattedAggregates.total.value).toBe(450);
      expect(result.current.formattedAggregates.total.formatted).toBeNull();
    });

    it('returns empty formattedAggregates when no aggregates configured', async () => {
      globalThis.fetch = createFetchMock({
        data: { orders: paged(mockOrders) },
      });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'orders',
            columns: orderColumns,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(result.current.formattedAggregates).toEqual({});
    });
  });

  describe('aggregates update on filter change', () => {
    const mockOrders = [
      { id: 1, amount: 100, status: 'paid' },
      { id: 2, amount: 200, status: 'paid' },
      { id: 3, amount: 150, status: 'pending' },
    ];

    const orderColumns: ColumnConfig[] = [
      { field: 'id', header: 'ID' },
      { field: 'amount', header: 'Amount' },
      { field: 'status', header: 'Status', filterable: true },
    ];

    it('recalculates aggregates when client-side filter changes', async () => {
      globalThis.fetch = createFetchMock({
        data: { orders: paged(mockOrders) },
      });

      const aggregates: Record<string, AggregateConfig> = {
        total: { field: 'amount', fn: 'sum' },
        count: { fn: 'count' },
      };

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'orders',
            columns: orderColumns,
            aggregates,
            clientSideFilter: true,
            filterDebounceMs: 0,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(result.current.aggregates.total).toBe(450);
      expect(result.current.aggregates.count).toBe(3);

      act(() => {
        result.current.filters.setColumnFilter('status', { _eq: 'paid' });
      });

      await waitFor(() => {
        expect(result.current.aggregates.total).toBe(300);
      });
      expect(result.current.aggregates.count).toBe(2);
    });
  });

  describe('group by', () => {
    const mockOrders = [
      { id: 1, amount: 100, category: 'electronics' },
      { id: 2, amount: 200, category: 'clothing' },
      { id: 3, amount: 150, category: 'electronics' },
      { id: 4, amount: 50, category: 'clothing' },
    ];

    const orderColumns: ColumnConfig[] = [
      { field: 'id', header: 'ID' },
      { field: 'amount', header: 'Amount' },
      { field: 'category', header: 'Category' },
    ];

    it('groups data by field with sub-aggregates', async () => {
      globalThis.fetch = createFetchMock({
        data: { orders: paged(mockOrders) },
      });

      const groupBy: GroupByConfig = {
        field: 'category',
        aggregates: {
          total: { field: 'amount', fn: 'sum' },
          count: { fn: 'count' },
        },
      };

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'orders',
            columns: orderColumns,
            groupBy,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(result.current.groups).toHaveLength(2);

      const electronicsGroup = result.current.groups.find(
        (g) => g.groupKey === 'electronics',
      );
      const clothingGroup = result.current.groups.find(
        (g) => g.groupKey === 'clothing',
      );

      expect(electronicsGroup).toBeDefined();
      expect(electronicsGroup!.rows).toHaveLength(2);
      expect(electronicsGroup!.aggregates.total.value).toBe(250);
      expect(electronicsGroup!.aggregates.count.value).toBe(2);

      expect(clothingGroup).toBeDefined();
      expect(clothingGroup!.rows).toHaveLength(2);
      expect(clothingGroup!.aggregates.total.value).toBe(250);
      expect(clothingGroup!.aggregates.count.value).toBe(2);
    });

    it('returns empty groups when no groupBy configured', async () => {
      globalThis.fetch = createFetchMock({
        data: { orders: paged(mockOrders) },
      });

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'orders',
            columns: orderColumns,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      expect(result.current.groups).toEqual([]);
    });

    it('groups with formatted aggregates', async () => {
      globalThis.fetch = createFetchMock({
        data: { orders: paged(mockOrders) },
      });

      const groupBy: GroupByConfig = {
        field: 'category',
        aggregates: {
          total: {
            field: 'amount',
            fn: 'sum',
            format: (v) => `$${v}`,
          },
        },
      };

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'orders',
            columns: orderColumns,
            groupBy,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      const electronicsGroup = result.current.groups.find(
        (g) => g.groupKey === 'electronics',
      );
      expect(electronicsGroup!.aggregates.total.formatted).toBe('$250');
    });

    it('groups with custom aggregate function', async () => {
      globalThis.fetch = createFetchMock({
        data: { orders: paged(mockOrders) },
      });

      const groupBy: GroupByConfig = {
        field: 'category',
        aggregates: {
          avgAmount: { field: 'amount', fn: 'avg' },
          minAmount: { field: 'amount', fn: 'min' },
          maxAmount: { field: 'amount', fn: 'max' },
        },
      };

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'orders',
            columns: orderColumns,
            groupBy,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      const electronicsGroup = result.current.groups.find(
        (g) => g.groupKey === 'electronics',
      );
      expect(electronicsGroup!.aggregates.avgAmount.value).toBe(125);
      expect(electronicsGroup!.aggregates.minAmount.value).toBe(100);
      expect(electronicsGroup!.aggregates.maxAmount.value).toBe(150);
    });

    it('recalculates groups when data changes via client-side filter', async () => {
      globalThis.fetch = createFetchMock({
        data: { orders: paged(mockOrders) },
      });

      const groupBy: GroupByConfig = {
        field: 'category',
        aggregates: {
          total: { field: 'amount', fn: 'sum' },
        },
      };

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'orders',
            columns: orderColumns,
            groupBy,
            clientSideFilter: true,
            defaultFilter: { amount: { _gt: 100 } },
            filterDebounceMs: 0,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      await waitFor(() => {
        expect(result.current.groups).toHaveLength(2);
      });

      const electronicsGroup = result.current.groups.find(
        (g) => g.groupKey === 'electronics',
      );
      const clothingGroup = result.current.groups.find(
        (g) => g.groupKey === 'clothing',
      );

      expect(electronicsGroup!.rows).toHaveLength(1);
      expect(electronicsGroup!.aggregates.total.value).toBe(150);

      expect(clothingGroup!.rows).toHaveLength(1);
      expect(clothingGroup!.aggregates.total.value).toBe(200);
    });
  });

  describe('computed column memoization', () => {
    it('does not recompute when unrelated state changes', async () => {
      const mockUsers = [{ id: 1, first_name: 'Alice', last_name: 'Smith' }];
      globalThis.fetch = createFetchMock({ data: { users: paged(mockUsers) } });

      const computeFn = vi.fn(
        (row: Record<string, unknown>) => `${row.first_name} ${row.last_name}`,
      );

      const columns: ColumnConfig[] = [
        { field: 'id', header: 'ID' },
        { field: 'first_name', header: 'First' },
        { field: 'last_name', header: 'Last' },
        { field: 'full_name', header: 'Full', computed: computeFn },
      ];

      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'users',
            columns,
            urlSync: false,
          }),
        { wrapper: createWrapper() },
      );

      await waitFor(() => expect(result.current.loading).toBe(false));

      const callCount = computeFn.mock.calls.length;

      act(() => {
        result.current.selection.toggleRow(result.current.data[0]);
      });

      // Selection change should not trigger recomputation
      expect(computeFn.mock.calls.length).toBe(callCount);
    });
  });

  describe('accessibility (a11y)', () => {
    const defaultColumns: ColumnConfig[] = [
      { field: 'id', header: 'ID', sortable: true },
      { field: 'name', header: 'Name', sortable: true },
      { field: 'email', header: 'Email' },
    ];

    describe('getTableProps', () => {
      it('returns grid role and default label', async () => {
        const mockData = [
          { id: 1, name: 'Alice', email: 'alice@test.com' },
          { id: 2, name: 'Bob', email: 'bob@test.com' },
        ];
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        const props = result.current.a11y.getTableProps();
        expect(props.role).toBe('grid');
        expect(props['aria-label']).toBe('users data table');
        expect(props['aria-rowcount']).toBe(3); // 2 data rows + 1 header
        expect(props['aria-colcount']).toBe(3);
      });

      it('uses custom label from options', async () => {
        const mockData = [{ id: 1, name: 'Alice', email: 'a@test.com' }];
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              tableLabel: 'User Directory',
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        const props = result.current.a11y.getTableProps();
        expect(props['aria-label']).toBe('User Directory');
      });

      it('uses label override argument', async () => {
        const mockData = [{ id: 1, name: 'Alice', email: 'a@test.com' }];
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              tableLabel: 'User Directory',
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        const props = result.current.a11y.getTableProps('Override Label');
        expect(props['aria-label']).toBe('Override Label');
      });

      it('includes aria-multiselectable', async () => {
        globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        const props = result.current.a11y.getTableProps();
        expect(props['aria-multiselectable']).toBe(true);
      });
    });

    describe('getRowProps', () => {
      it('returns row role and aria-rowindex', async () => {
        globalThis.fetch = createFetchMock({
          data: {
            users: paged([{ id: 1, name: 'Alice', email: 'a@test.com' }]),
          },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        const props = result.current.a11y.getRowProps(0);
        expect(props.role).toBe('row');
        expect(props['aria-rowindex']).toBe(1);
      });

      it('includes aria-selected for selected row', async () => {
        const mockData = [
          { id: 1, name: 'Alice', email: 'a@test.com' },
          { id: 2, name: 'Bob', email: 'b@test.com' },
        ];
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.selection.toggleRow(result.current.data[0]);
        });

        const row0Props = result.current.a11y.getRowProps(0, '1');
        expect(row0Props['aria-selected']).toBe(true);

        const row1Props = result.current.a11y.getRowProps(1, '2');
        expect(row1Props['aria-selected']).toBe(false);
      });

      it('includes aria-expanded for expandable rows', async () => {
        const mockData = [{ id: 1, name: 'Alice', email: 'a@test.com' }];
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              expandable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        const propsCollapsed = result.current.a11y.getRowProps(0, '1');
        expect(propsCollapsed['aria-expanded']).toBe(false);

        act(() => {
          result.current.expansion.toggleExpand('1');
        });

        const propsExpanded = result.current.a11y.getRowProps(0, '1');
        expect(propsExpanded['aria-expanded']).toBe(true);
      });
    });

    describe('getCellProps', () => {
      it('returns gridcell role and aria-colindex', async () => {
        globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        const props = result.current.a11y.getCellProps(0, 0);
        expect(props.role).toBe('gridcell');
        expect(props['aria-colindex']).toBe(1);
        expect(props['aria-readonly']).toBe(true);
      });

      it('marks editable cells as not readonly', async () => {
        const editableColumns: ColumnConfig[] = [
          { field: 'id', header: 'ID', readOnly: true },
          { field: 'name', header: 'Name', editable: true },
        ];
        globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        const nameProps = result.current.a11y.getCellProps(0, 1, 'name');
        expect(nameProps['aria-readonly']).toBe(false);

        const idProps = result.current.a11y.getCellProps(0, 0, 'id');
        expect(idProps['aria-readonly']).toBe(true);
      });
    });

    describe('getHeaderCellProps', () => {
      it('returns columnheader role and sort state', async () => {
        globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              defaultSort: [{ field: 'name', direction: 'asc' }],
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        const nameProps = result.current.a11y.getHeaderCellProps(1, 'name');
        expect(nameProps.role).toBe('columnheader');
        expect(nameProps['aria-colindex']).toBe(2);
        expect(nameProps['aria-sort']).toBe('ascending');

        const idProps = result.current.a11y.getHeaderCellProps(0, 'id');
        expect(idProps['aria-sort']).toBe('none');
      });

      it('omits aria-sort on a header that cannot be sorted', async () => {
        globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: [
                { field: 'id', header: 'ID', sortable: true },
                { field: 'notes', header: 'Notes' },
              ],
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        const { a11y } = result.current;
        expect(a11y.getHeaderCellProps(0, 'id')['aria-sort']).toBe('none');
        expect(a11y.getHeaderCellProps(1, 'notes')).not.toHaveProperty(
          'aria-sort',
        );
        // A synthetic column (a checkbox, the actions) passes no field.
        expect(a11y.getHeaderCellProps(2)).not.toHaveProperty('aria-sort');
      });

      it('reflects descending sort', async () => {
        globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              defaultSort: [{ field: 'name', direction: 'desc' }],
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        const props = result.current.a11y.getHeaderCellProps(1, 'name');
        expect(props['aria-sort']).toBe('descending');
      });
    });

    describe('getLiveRegionProps', () => {
      it('returns polite live region props', async () => {
        globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        const props = result.current.a11y.getLiveRegionProps();
        expect(props.role).toBe('status');
        expect(props['aria-live']).toBe('polite');
        expect(props['aria-atomic']).toBe(true);
      });
    });

    describe('announcements', () => {
      it('announces row count on data load', async () => {
        const mockData = [
          { id: 1, name: 'Alice', email: 'a@test.com' },
          { id: 2, name: 'Bob', email: 'b@test.com' },
          { id: 3, name: 'Carol', email: 'c@test.com' },
        ];
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        await waitFor(() => {
          expect(result.current.a11y.announcement).toBe(
            'Table updated, 3 rows displayed',
          );
        });
      });

      it('announces singular row count', async () => {
        globalThis.fetch = createFetchMock({
          data: {
            users: paged([{ id: 1, name: 'Alice', email: 'a@test.com' }]),
          },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        await waitFor(() => {
          expect(result.current.a11y.announcement).toBe(
            'Table updated, 1 row displayed',
          );
        });
      });

      it('announces sort changes', async () => {
        globalThis.fetch = createFetchMock({
          data: {
            users: paged([{ id: 1, name: 'Alice', email: 'a@test.com' }]),
          },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.sorting.toggleSort('name');
        });

        await waitFor(() => {
          expect(result.current.a11y.announcement).toBe(
            'Sorted by Name ascending',
          );
        });
      });

      it('announces sort cleared', async () => {
        globalThis.fetch = createFetchMock({
          data: {
            users: paged([{ id: 1, name: 'Alice', email: 'a@test.com' }]),
          },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              defaultSort: [{ field: 'name', direction: 'asc' }],
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.sorting.clearSort();
        });

        await waitFor(() => {
          expect(result.current.a11y.announcement).toBe('Sort cleared');
        });
      });

      it('announces filter changes', async () => {
        globalThis.fetch = createFetchMock({
          data: {
            users: paged([{ id: 1, name: 'Alice', email: 'a@test.com' }]),
          },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              filterDebounceMs: 0,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.filters.setColumnFilter('name', { _eq: 'Alice' });
        });

        await waitFor(() => {
          expect(result.current.a11y.announcement).toBe('1 filter active');
        });
      });

      it('announces multiple filters', async () => {
        globalThis.fetch = createFetchMock({
          data: {
            users: paged([{ id: 1, name: 'Alice', email: 'a@test.com' }]),
          },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              filterDebounceMs: 0,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.filters.setFilters({
            name: { _eq: 'Alice' },
            email: { _contains: 'test' },
          });
        });

        await waitFor(() => {
          expect(result.current.a11y.announcement).toBe('2 filters active');
        });
      });

      it('announces filters cleared', async () => {
        globalThis.fetch = createFetchMock({
          data: {
            users: paged([{ id: 1, name: 'Alice', email: 'a@test.com' }]),
          },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              defaultFilter: { name: { _eq: 'Alice' } },
              filterDebounceMs: 0,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.filters.clearFilters();
        });

        await waitFor(() => {
          expect(result.current.a11y.announcement).toBe('Filters cleared');
        });
      });
    });

    describe('keyboard navigation', () => {
      it('starts with no focused cell', async () => {
        globalThis.fetch = createFetchMock({
          data: {
            users: paged([{ id: 1, name: 'Alice', email: 'a@test.com' }]),
          },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        expect(result.current.a11y.keyboard.focusedCell).toBeNull();
      });

      it('allows setting focused cell', async () => {
        globalThis.fetch = createFetchMock({
          data: {
            users: paged([{ id: 1, name: 'Alice', email: 'a@test.com' }]),
          },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.a11y.keyboard.setFocusedCell({
            rowIndex: 0,
            colIndex: 0,
          });
        });

        expect(result.current.a11y.keyboard.focusedCell).toEqual({
          rowIndex: 0,
          colIndex: 0,
        });
      });

      it('moves down with ArrowDown', async () => {
        const mockData = [
          { id: 1, name: 'Alice', email: 'a@test.com' },
          { id: 2, name: 'Bob', email: 'b@test.com' },
        ];
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.a11y.keyboard.setFocusedCell({
            rowIndex: 0,
            colIndex: 0,
          });
        });

        act(() => {
          result.current.a11y.keyboard.handleKeyDown({
            key: 'ArrowDown',
            preventDefault: vi.fn(),
          });
        });

        expect(result.current.a11y.keyboard.focusedCell).toEqual({
          rowIndex: 1,
          colIndex: 0,
        });
      });

      it('does not move past last row with ArrowDown', async () => {
        const mockData = [{ id: 1, name: 'Alice', email: 'a@test.com' }];
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.a11y.keyboard.setFocusedCell({
            rowIndex: 0,
            colIndex: 0,
          });
        });

        act(() => {
          result.current.a11y.keyboard.handleKeyDown({
            key: 'ArrowDown',
            preventDefault: vi.fn(),
          });
        });

        expect(result.current.a11y.keyboard.focusedCell).toEqual({
          rowIndex: 0,
          colIndex: 0,
        });
      });

      it('moves up with ArrowUp', async () => {
        const mockData = [
          { id: 1, name: 'Alice', email: 'a@test.com' },
          { id: 2, name: 'Bob', email: 'b@test.com' },
        ];
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.a11y.keyboard.setFocusedCell({
            rowIndex: 1,
            colIndex: 0,
          });
        });

        act(() => {
          result.current.a11y.keyboard.handleKeyDown({
            key: 'ArrowUp',
            preventDefault: vi.fn(),
          });
        });

        expect(result.current.a11y.keyboard.focusedCell).toEqual({
          rowIndex: 0,
          colIndex: 0,
        });
      });

      it('moves to header row with ArrowUp from row 0', async () => {
        globalThis.fetch = createFetchMock({
          data: {
            users: paged([{ id: 1, name: 'Alice', email: 'a@test.com' }]),
          },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.a11y.keyboard.setFocusedCell({
            rowIndex: 0,
            colIndex: 1,
          });
        });

        act(() => {
          result.current.a11y.keyboard.handleKeyDown({
            key: 'ArrowUp',
            preventDefault: vi.fn(),
          });
        });

        expect(result.current.a11y.keyboard.focusedCell).toEqual({
          rowIndex: -1,
          colIndex: 1,
        });
      });

      it('moves right with ArrowRight', async () => {
        globalThis.fetch = createFetchMock({
          data: {
            users: paged([{ id: 1, name: 'Alice', email: 'a@test.com' }]),
          },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.a11y.keyboard.setFocusedCell({
            rowIndex: 0,
            colIndex: 0,
          });
        });

        act(() => {
          result.current.a11y.keyboard.handleKeyDown({
            key: 'ArrowRight',
            preventDefault: vi.fn(),
          });
        });

        expect(result.current.a11y.keyboard.focusedCell).toEqual({
          rowIndex: 0,
          colIndex: 1,
        });
      });

      it('does not move past last column with ArrowRight', async () => {
        globalThis.fetch = createFetchMock({
          data: {
            users: paged([{ id: 1, name: 'Alice', email: 'a@test.com' }]),
          },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.a11y.keyboard.setFocusedCell({
            rowIndex: 0,
            colIndex: 2,
          });
        });

        act(() => {
          result.current.a11y.keyboard.handleKeyDown({
            key: 'ArrowRight',
            preventDefault: vi.fn(),
          });
        });

        expect(result.current.a11y.keyboard.focusedCell).toEqual({
          rowIndex: 0,
          colIndex: 2,
        });
      });

      it('moves left with ArrowLeft', async () => {
        globalThis.fetch = createFetchMock({
          data: {
            users: paged([{ id: 1, name: 'Alice', email: 'a@test.com' }]),
          },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.a11y.keyboard.setFocusedCell({
            rowIndex: 0,
            colIndex: 1,
          });
        });

        act(() => {
          result.current.a11y.keyboard.handleKeyDown({
            key: 'ArrowLeft',
            preventDefault: vi.fn(),
          });
        });

        expect(result.current.a11y.keyboard.focusedCell).toEqual({
          rowIndex: 0,
          colIndex: 0,
        });
      });

      it('does not move past first column with ArrowLeft', async () => {
        globalThis.fetch = createFetchMock({
          data: {
            users: paged([{ id: 1, name: 'Alice', email: 'a@test.com' }]),
          },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.a11y.keyboard.setFocusedCell({
            rowIndex: 0,
            colIndex: 0,
          });
        });

        act(() => {
          result.current.a11y.keyboard.handleKeyDown({
            key: 'ArrowLeft',
            preventDefault: vi.fn(),
          });
        });

        expect(result.current.a11y.keyboard.focusedCell).toEqual({
          rowIndex: 0,
          colIndex: 0,
        });
      });

      it('moves to first column with Home', async () => {
        globalThis.fetch = createFetchMock({
          data: {
            users: paged([{ id: 1, name: 'Alice', email: 'a@test.com' }]),
          },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.a11y.keyboard.setFocusedCell({
            rowIndex: 0,
            colIndex: 2,
          });
        });

        act(() => {
          result.current.a11y.keyboard.handleKeyDown({
            key: 'Home',
            preventDefault: vi.fn(),
          });
        });

        expect(result.current.a11y.keyboard.focusedCell).toEqual({
          rowIndex: 0,
          colIndex: 0,
        });
      });

      it('moves to first cell with Shift+Home', async () => {
        globalThis.fetch = createFetchMock({
          data: {
            users: paged([{ id: 1, name: 'Alice', email: 'a@test.com' }]),
          },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.a11y.keyboard.setFocusedCell({
            rowIndex: 0,
            colIndex: 2,
          });
        });

        act(() => {
          result.current.a11y.keyboard.handleKeyDown({
            key: 'Home',
            preventDefault: vi.fn(),
            shiftKey: true,
          });
        });

        expect(result.current.a11y.keyboard.focusedCell).toEqual({
          rowIndex: -1,
          colIndex: 0,
        });
      });

      it('moves to last column with End', async () => {
        globalThis.fetch = createFetchMock({
          data: {
            users: paged([{ id: 1, name: 'Alice', email: 'a@test.com' }]),
          },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.a11y.keyboard.setFocusedCell({
            rowIndex: 0,
            colIndex: 0,
          });
        });

        act(() => {
          result.current.a11y.keyboard.handleKeyDown({
            key: 'End',
            preventDefault: vi.fn(),
          });
        });

        expect(result.current.a11y.keyboard.focusedCell).toEqual({
          rowIndex: 0,
          colIndex: 2,
        });
      });

      it('moves to last cell with Shift+End', async () => {
        const mockData = [
          { id: 1, name: 'Alice', email: 'a@test.com' },
          { id: 2, name: 'Bob', email: 'b@test.com' },
        ];
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.a11y.keyboard.setFocusedCell({
            rowIndex: 0,
            colIndex: 0,
          });
        });

        act(() => {
          result.current.a11y.keyboard.handleKeyDown({
            key: 'End',
            preventDefault: vi.fn(),
            shiftKey: true,
          });
        });

        expect(result.current.a11y.keyboard.focusedCell).toEqual({
          rowIndex: 1,
          colIndex: 2,
        });
      });

      it('toggles row selection with Space', async () => {
        const mockData = [
          { id: 1, name: 'Alice', email: 'a@test.com' },
          { id: 2, name: 'Bob', email: 'b@test.com' },
        ];
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.a11y.keyboard.setFocusedCell({
            rowIndex: 0,
            colIndex: 0,
          });
        });

        act(() => {
          result.current.a11y.keyboard.handleKeyDown({
            key: ' ',
            preventDefault: vi.fn(),
          });
        });

        expect(result.current.selection.selectedRows).toHaveLength(1);
        expect(
          (result.current.selection.selectedRows[0] as Record<string, unknown>)
            .id,
        ).toBe(1);
      });

      it('parks focus on the header row with Escape when not editing', async () => {
        globalThis.fetch = createFetchMock({
          data: {
            users: paged([{ id: 1, name: 'Alice', email: 'a@test.com' }]),
          },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.a11y.keyboard.setFocusedCell({
            rowIndex: 0,
            colIndex: 0,
          });
        });

        expect(result.current.a11y.keyboard.focusedCell).not.toBeNull();

        act(() => {
          result.current.a11y.keyboard.handleKeyDown({
            key: 'Escape',
            preventDefault: vi.fn(),
          });
        });

        // Escape leaves the grid with one reachable tab stop rather than
        // nulling the focus and dropping every tabIndex to -1.
        expect(result.current.a11y.keyboard.focusedCell).toEqual({
          rowIndex: -1,
          colIndex: 0,
        });
      });

      it('enters edit mode with Enter on editable cell', async () => {
        const editableColumns: ColumnConfig[] = [
          { field: 'id', header: 'ID' },
          { field: 'name', header: 'Name', editable: true },
        ];
        const mockData = [{ id: 1, name: 'Alice' }];
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: editableColumns,
              editable: true,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.a11y.keyboard.setFocusedCell({
            rowIndex: 0,
            colIndex: 1,
          });
        });

        act(() => {
          result.current.a11y.keyboard.handleKeyDown({
            key: 'Enter',
            preventDefault: vi.fn(),
          });
        });

        expect(result.current.editing.editingCell).toEqual({
          rowKey: '1',
          field: 'name',
        });
      });

      it('does nothing on Enter for non-editable cell', async () => {
        const mockData = [{ id: 1, name: 'Alice', email: 'a@test.com' }];
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.a11y.keyboard.setFocusedCell({
            rowIndex: 0,
            colIndex: 0,
          });
        });

        act(() => {
          result.current.a11y.keyboard.handleKeyDown({
            key: 'Enter',
            preventDefault: vi.fn(),
          });
        });

        expect(result.current.editing.editingCell).toBeNull();
      });

      it('does nothing when no cell is focused', async () => {
        globalThis.fetch = createFetchMock({
          data: {
            users: paged([{ id: 1, name: 'Alice', email: 'a@test.com' }]),
          },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        const preventDefault = vi.fn();
        act(() => {
          result.current.a11y.keyboard.handleKeyDown({
            key: 'ArrowDown',
            preventDefault,
          });
        });

        expect(preventDefault).not.toHaveBeenCalled();
        expect(result.current.a11y.keyboard.focusedCell).toBeNull();
      });

      it('tabIndex reflects focused cell in row props', async () => {
        const mockData = [
          { id: 1, name: 'Alice', email: 'a@test.com' },
          { id: 2, name: 'Bob', email: 'b@test.com' },
        ];
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.a11y.keyboard.setFocusedCell({
            rowIndex: 1,
            colIndex: 0,
          });
        });

        expect(result.current.a11y.getRowProps(0).tabIndex).toBe(-1);
        expect(result.current.a11y.getRowProps(1).tabIndex).toBe(0);
      });
    });
  });

  describe('responsive', () => {
    const defaultColumns: ColumnConfig[] = [
      { field: 'id', header: 'ID' },
      { field: 'name', header: 'Name' },
      { field: 'email', header: 'Email' },
      { field: 'phone', header: 'Phone' },
    ];

    describe('breakpoint detection', () => {
      it('defaults to current window width breakpoint', async () => {
        globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        // jsdom defaults to 1024px inner width (or custom)
        expect(['xs', 'sm', 'md', 'lg', 'xl']).toContain(
          result.current.responsive.currentBreakpoint,
        );
      });

      it('exposes isMobile, isTablet, isDesktop flags', async () => {
        globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        const { isMobile, isTablet, isDesktop } = result.current.responsive;
        // Exactly one of these should match the current breakpoint group
        const trueCount = [isMobile, isTablet, isDesktop].filter(
          Boolean,
        ).length;
        expect(trueCount).toBe(1);
      });
    });

    describe('responsive column hiding', () => {
      it('shows all columns when no responsiveColumns configured', async () => {
        globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        expect(result.current.responsive.responsiveVisibleColumns).toEqual(
          defaultColumns.map((c) => c.field),
        );
      });

      it('hides columns below their minimum breakpoint', async () => {
        globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

        // Force a small window width to trigger xs breakpoint before rendering
        Object.defineProperty(window, 'innerWidth', {
          value: 400,
          writable: true,
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              responsiveColumns: [
                { field: 'email', priority: 3, minBreakpoint: 'md' },
                { field: 'phone', priority: 4, minBreakpoint: 'lg' },
              ],
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        // At xs, email (md+) and phone (lg+) should be hidden
        expect(result.current.responsive.responsiveVisibleColumns).toContain(
          'id',
        );
        expect(result.current.responsive.responsiveVisibleColumns).toContain(
          'name',
        );
        expect(
          result.current.responsive.responsiveVisibleColumns,
        ).not.toContain('email');
        expect(
          result.current.responsive.responsiveVisibleColumns,
        ).not.toContain('phone');

        // Restore
        Object.defineProperty(window, 'innerWidth', {
          value: 1024,
          writable: true,
        });
      });

      it('shows columns at or above their minimum breakpoint', async () => {
        globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

        Object.defineProperty(window, 'innerWidth', {
          value: 1100,
          writable: true,
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              responsiveColumns: [
                { field: 'email', priority: 3, minBreakpoint: 'md' },
                { field: 'phone', priority: 4, minBreakpoint: 'lg' },
              ],
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        // At lg (1024+), both should be visible
        expect(result.current.responsive.responsiveVisibleColumns).toContain(
          'email',
        );
        expect(result.current.responsive.responsiveVisibleColumns).toContain(
          'phone',
        );

        // Restore
        Object.defineProperty(window, 'innerWidth', {
          value: 1024,
          writable: true,
        });
      });
    });

    describe('card view data', () => {
      it('generates card view data from rows', async () => {
        const mockData = [
          { id: 1, name: 'Alice', email: 'alice@test.com', phone: '555-0001' },
          { id: 2, name: 'Bob', email: 'bob@test.com', phone: '555-0002' },
        ];
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        const cards = result.current.responsive.cardViewData;
        expect(cards).toHaveLength(2);
        expect(cards[0].key).toBe('1');
        expect(cards[0].fields).toHaveLength(4);
        expect(cards[0].fields[0]).toEqual({
          field: 'id',
          header: 'ID',
          value: 1,
        });
        expect(cards[0].fields[1]).toEqual({
          field: 'name',
          header: 'Name',
          value: 'Alice',
        });
      });

      it('uses only responsive visible columns for card fields', async () => {
        const mockData = [
          { id: 1, name: 'Alice', email: 'alice@test.com', phone: '555-0001' },
        ];
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        Object.defineProperty(window, 'innerWidth', {
          value: 400,
          writable: true,
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              responsiveColumns: [
                { field: 'email', priority: 3, minBreakpoint: 'md' },
                { field: 'phone', priority: 4, minBreakpoint: 'lg' },
              ],
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        const cards = result.current.responsive.cardViewData;
        expect(cards).toHaveLength(1);
        // At xs, only id and name should appear in card fields
        const fieldNames = cards[0].fields.map((f) => f.field);
        expect(fieldNames).toContain('id');
        expect(fieldNames).toContain('name');
        expect(fieldNames).not.toContain('email');
        expect(fieldNames).not.toContain('phone');

        // Restore
        Object.defineProperty(window, 'innerWidth', {
          value: 1024,
          writable: true,
        });
      });

      it('returns empty card view for empty data', async () => {
        globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        expect(result.current.responsive.cardViewData).toHaveLength(0);
      });

      it('card data includes original row data', async () => {
        const mockData = [
          { id: 1, name: 'Alice', email: 'alice@test.com', phone: '555-0001' },
        ];
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        const card = result.current.responsive.cardViewData[0];
        expect(card.data).toEqual(mockData[0]);
      });
    });

    describe('custom breakpoints', () => {
      it('accepts custom breakpoint values', async () => {
        globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

        // Set window to 800px before rendering
        Object.defineProperty(window, 'innerWidth', {
          value: 800,
          writable: true,
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              breakpoints: { md: 900 },
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        // With md at 900px and window at 800px, should be sm
        expect(result.current.responsive.currentBreakpoint).toBe('sm');

        // Restore
        Object.defineProperty(window, 'innerWidth', {
          value: 1024,
          writable: true,
        });
      });
    });
  });

  describe('virtual scrolling', () => {
    const generateRows = (count: number) =>
      Array.from({ length: count }, (_, i) => ({
        id: i + 1,
        name: `User ${i + 1}`,
        email: `user${i + 1}@example.com`,
      }));

    describe('disabled by default', () => {
      it('returns disabled virtual scroll state when not configured', async () => {
        const mockData = generateRows(5);
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        expect(result.current.virtualScroll.enabled).toBe(false);
        expect(result.current.virtualScroll.isVirtualized).toBe(false);
      });

      it('returns all rows as visibleRows when disabled', async () => {
        const mockData = generateRows(10);
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        expect(result.current.virtualScroll.visibleRows).toHaveLength(10);
      });

      it('visible range covers all data when disabled', async () => {
        const mockData = generateRows(5);
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        const range = result.current.virtualScroll.visibleRange;
        expect(range.startIndex).toBe(0);
        expect(range.endIndex).toBe(4);
      });
    });

    describe('enabled with configuration', () => {
      it('returns enabled virtual scroll state', async () => {
        const mockData = generateRows(100);
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
              virtualScroll: {
                enabled: true,
                rowHeight: 40,
                containerHeight: 400,
              },
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        expect(result.current.virtualScroll.enabled).toBe(true);
        expect(result.current.virtualScroll.isVirtualized).toBe(true);
        expect(result.current.virtualScroll.rowHeight).toBe(40);
        expect(result.current.virtualScroll.containerHeight).toBe(400);
      });

      it('calculates totalHeight based on row count and row height', async () => {
        const mockData = generateRows(100);
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
              virtualScroll: {
                enabled: true,
                rowHeight: 40,
                containerHeight: 400,
              },
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        expect(result.current.virtualScroll.totalHeight).toBe(4000);
      });

      it('only renders visible rows plus overscan', async () => {
        const mockData = generateRows(100);
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
              virtualScroll: {
                enabled: true,
                rowHeight: 40,
                containerHeight: 400,
                overscan: 3,
              },
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        // containerHeight=400, rowHeight=40 => 10 visible rows
        // overscan=3, scrollTop=0 => rows 0-12 (10 visible + 3 after)
        const range = result.current.virtualScroll.visibleRange;
        expect(range.startIndex).toBe(0);
        expect(range.endIndex).toBe(9);
        expect(range.overscanStartIndex).toBe(0);
        expect(range.overscanEndIndex).toBe(12);
        expect(result.current.virtualScroll.visibleRows).toHaveLength(13);
      });

      it('uses default overscan of 5 when not specified', async () => {
        const mockData = generateRows(100);
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
              virtualScroll: {
                enabled: true,
                rowHeight: 40,
                containerHeight: 400,
              },
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        const range = result.current.virtualScroll.visibleRange;
        // 10 visible + 5 overscan after = 15
        expect(range.overscanEndIndex).toBe(14);
        expect(result.current.virtualScroll.visibleRows).toHaveLength(15);
      });
    });

    describe('scroll position tracking', () => {
      it('starts with scrollTop at 0', async () => {
        const mockData = generateRows(100);
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
              virtualScroll: {
                enabled: true,
                rowHeight: 40,
                containerHeight: 400,
              },
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        expect(result.current.virtualScroll.scrollTop).toBe(0);
      });

      it('updates visible range when onScroll is called', async () => {
        const mockData = generateRows(100);
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
              virtualScroll: {
                enabled: true,
                rowHeight: 40,
                containerHeight: 400,
                overscan: 2,
              },
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        // Scroll down 200px (5 rows down)
        act(() => {
          result.current.virtualScroll.onScroll(200);
        });

        expect(result.current.virtualScroll.scrollTop).toBe(200);
        const range = result.current.virtualScroll.visibleRange;
        expect(range.startIndex).toBe(5);
        expect(range.endIndex).toBe(14);
        expect(range.overscanStartIndex).toBe(3);
        expect(range.overscanEndIndex).toBe(16);
      });

      it('calculates offsetTop for spacer element', async () => {
        const mockData = generateRows(100);
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
              virtualScroll: {
                enabled: true,
                rowHeight: 40,
                containerHeight: 400,
                overscan: 2,
              },
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.virtualScroll.onScroll(200);
        });

        // overscanStartIndex=3 * rowHeight=40 = 120
        expect(result.current.virtualScroll.offsetTop).toBe(120);
      });

      it('clamps scrollTop to non-negative', async () => {
        const mockData = generateRows(100);
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
              virtualScroll: {
                enabled: true,
                rowHeight: 40,
                containerHeight: 400,
              },
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.virtualScroll.onScroll(-100);
        });

        expect(result.current.virtualScroll.scrollTop).toBe(0);
      });
    });

    describe('scroll navigation', () => {
      it('scrollToRow sets scroll position for given row index', async () => {
        const mockData = generateRows(100);
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
              virtualScroll: {
                enabled: true,
                rowHeight: 40,
                containerHeight: 400,
                overscan: 2,
              },
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.virtualScroll.scrollToRow(50);
        });

        expect(result.current.virtualScroll.scrollTop).toBe(2000);
        expect(result.current.virtualScroll.visibleRange.startIndex).toBe(50);
      });

      it('scrollToRow clamps to valid range', async () => {
        const mockData = generateRows(20);
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
              virtualScroll: {
                enabled: true,
                rowHeight: 40,
                containerHeight: 400,
              },
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.virtualScroll.scrollToRow(999);
        });

        // Should clamp to last row (index 19)
        expect(result.current.virtualScroll.scrollTop).toBe(19 * 40);
      });

      it('scrollToRow clamps negative index to 0', async () => {
        const mockData = generateRows(20);
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
              virtualScroll: {
                enabled: true,
                rowHeight: 40,
                containerHeight: 400,
              },
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.virtualScroll.scrollToRow(-5);
        });

        expect(result.current.virtualScroll.scrollTop).toBe(0);
      });

      it('scrollToTop sets scroll position to 0', async () => {
        const mockData = generateRows(100);
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
              virtualScroll: {
                enabled: true,
                rowHeight: 40,
                containerHeight: 400,
              },
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.virtualScroll.onScroll(1000);
        });

        expect(result.current.virtualScroll.scrollTop).toBe(1000);

        act(() => {
          result.current.virtualScroll.scrollToTop();
        });

        expect(result.current.virtualScroll.scrollTop).toBe(0);
      });

      it('scrollToBottom sets scroll to max position', async () => {
        const mockData = generateRows(100);
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
              virtualScroll: {
                enabled: true,
                rowHeight: 40,
                containerHeight: 400,
              },
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.virtualScroll.scrollToBottom();
        });

        // totalHeight=4000 - containerHeight=400 = 3600
        expect(result.current.virtualScroll.scrollTop).toBe(3600);
      });
    });

    describe('empty data', () => {
      it('handles empty dataset gracefully', async () => {
        globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
              virtualScroll: {
                enabled: true,
                rowHeight: 40,
                containerHeight: 400,
              },
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        expect(result.current.virtualScroll.totalHeight).toBe(0);
        expect(result.current.virtualScroll.visibleRows).toHaveLength(0);
        expect(result.current.virtualScroll.isVirtualized).toBe(false);
        const range = result.current.virtualScroll.visibleRange;
        expect(range.startIndex).toBe(0);
        expect(range.endIndex).toBe(-1);
      });
    });

    describe('large datasets', () => {
      it('handles 10000+ rows efficiently', async () => {
        const mockData = generateRows(10000);
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
              virtualScroll: {
                enabled: true,
                rowHeight: 35,
                containerHeight: 500,
                overscan: 5,
              },
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        expect(result.current.virtualScroll.totalHeight).toBe(350000);
        // Only renders visible + overscan, not all 10000
        const visibleCount = result.current.virtualScroll.visibleRows.length;
        expect(visibleCount).toBeLessThan(30);
        expect(visibleCount).toBeGreaterThan(0);
      });

      it('scrolls to middle of large dataset', async () => {
        const mockData = generateRows(10000);
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
              virtualScroll: {
                enabled: true,
                rowHeight: 35,
                containerHeight: 500,
                overscan: 3,
              },
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.virtualScroll.scrollToRow(5000);
        });

        const range = result.current.virtualScroll.visibleRange;
        expect(range.startIndex).toBe(5000);
        // visibleRows should contain row with id 5001
        const hasExpectedRow = result.current.virtualScroll.visibleRows.some(
          (r) => r.id === 5001,
        );
        expect(hasExpectedRow).toBe(true);
      });

      it('scrolls to end of large dataset', async () => {
        const mockData = generateRows(10000);
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
              virtualScroll: {
                enabled: true,
                rowHeight: 35,
                containerHeight: 500,
              },
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.virtualScroll.scrollToBottom();
        });

        const range = result.current.virtualScroll.visibleRange;
        expect(range.endIndex).toBe(9999);
        // Last visible row should be the final row
        const lastRow =
          result.current.virtualScroll.visibleRows[
            result.current.virtualScroll.visibleRows.length - 1
          ];
        expect(lastRow.id).toBe(10000);
      });
    });

    describe('scroll restoration', () => {
      it('preserves scroll position across re-renders', async () => {
        const mockData = generateRows(100);
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result, rerender } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
              virtualScroll: {
                enabled: true,
                rowHeight: 40,
                containerHeight: 400,
              },
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        act(() => {
          result.current.virtualScroll.onScroll(800);
        });

        expect(result.current.virtualScroll.scrollTop).toBe(800);

        rerender();

        expect(result.current.virtualScroll.scrollTop).toBe(800);
      });
    });
  });

  describe('search', () => {
    describe('search debouncing', () => {
      it('exposes search state with empty default', async () => {
        globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        expect(result.current.search.debouncedSearch).toBe('');
        expect(result.current.search.isSearchPending).toBe(false);
      });

      it('debounces search input', async () => {
        globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
              searchDebounceMs: 300,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        // Now switch to fake timers for debounce testing
        vi.useFakeTimers();

        act(() => {
          result.current.search.setSearch('test');
        });

        // Immediately: debounced value should still be empty, pending should be true
        expect(result.current.search.debouncedSearch).toBe('');
        expect(result.current.search.isSearchPending).toBe(true);

        // After debounce period
        act(() => {
          vi.advanceTimersByTime(300);
        });

        expect(result.current.search.debouncedSearch).toBe('test');
        expect(result.current.search.isSearchPending).toBe(false);

        vi.useRealTimers();
      });

      it('cancels previous debounce on rapid input', async () => {
        globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
              searchDebounceMs: 300,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        vi.useFakeTimers();

        act(() => {
          result.current.search.setSearch('t');
        });

        act(() => {
          vi.advanceTimersByTime(100);
        });

        act(() => {
          result.current.search.setSearch('te');
        });

        act(() => {
          vi.advanceTimersByTime(100);
        });

        act(() => {
          result.current.search.setSearch('tes');
        });

        // Only 200ms since last input - should not have resolved yet
        act(() => {
          vi.advanceTimersByTime(200);
        });

        expect(result.current.search.debouncedSearch).toBe('');
        expect(result.current.search.isSearchPending).toBe(true);

        // Complete the debounce
        act(() => {
          vi.advanceTimersByTime(100);
        });

        expect(result.current.search.debouncedSearch).toBe('tes');
        expect(result.current.search.isSearchPending).toBe(false);

        vi.useRealTimers();
      });

      it('uses custom searchDebounceMs', async () => {
        globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
              searchDebounceMs: 500,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        vi.useFakeTimers();

        act(() => {
          result.current.search.setSearch('query');
        });

        act(() => {
          vi.advanceTimersByTime(300);
        });

        // Should still be pending at 300ms with 500ms debounce
        expect(result.current.search.debouncedSearch).toBe('');
        expect(result.current.search.isSearchPending).toBe(true);

        act(() => {
          vi.advanceTimersByTime(200);
        });

        expect(result.current.search.debouncedSearch).toBe('query');
        expect(result.current.search.isSearchPending).toBe(false);

        vi.useRealTimers();
      });
    });

    describe('request tracking', () => {
      it('tracks request count', async () => {
        globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        // At least one request was made
        expect(result.current.search.requestCount).toBeGreaterThanOrEqual(1);
      });

      it('tracks last request time', async () => {
        globalThis.fetch = createFetchMock({ data: { users: paged([]) } });
        const before = Date.now();

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        const lastTime = result.current.search.lastRequestTime;
        expect(lastTime).not.toBeNull();
        if (lastTime !== null) {
          expect(lastTime).toBeGreaterThanOrEqual(before);
        }
      });

      it('isStale is false when not loading', async () => {
        globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

        const { result } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        expect(result.current.search.isStale).toBe(false);
      });
    });

    describe('memoization', () => {
      it('virtualScroll functions maintain referential identity across renders', async () => {
        const mockData = [{ id: 1, name: 'User 1', email: 'u1@e.com' }];
        globalThis.fetch = createFetchMock({
          data: { users: paged(mockData) },
        });

        const { result, rerender } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
              virtualScroll: {
                enabled: true,
                rowHeight: 40,
                containerHeight: 400,
              },
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        const onScroll1 = result.current.virtualScroll.onScroll;
        const scrollToTop1 = result.current.virtualScroll.scrollToTop;

        rerender();

        // onScroll should maintain identity (no deps change)
        expect(result.current.virtualScroll.onScroll).toBe(onScroll1);
        // scrollToTop should maintain identity (deps don't change)
        expect(result.current.virtualScroll.scrollToTop).toBe(scrollToTop1);
      });

      it('search.setSearch maintains referential identity', async () => {
        globalThis.fetch = createFetchMock({ data: { users: paged([]) } });

        const { result, rerender } = renderHook(
          () =>
            useBifrostTable({
              table: 'users',
              columns: defaultColumns,
              urlSync: false,
            }),
          { wrapper: createWrapper() },
        );

        await waitFor(() => expect(result.current.loading).toBe(false));

        const setSearch1 = result.current.search.setSearch;

        rerender();

        expect(result.current.search.setSearch).toBe(setSearch1);
      });
    });
  });
});
