/**
 * The grid behaviours edit-db's `useDataTable` has that `useBifrostTable`
 * took over (plan step R6). Every request goes through a transport double
 * (`BifrostConfig.transport`), so these tests see exactly what is sent.
 */
import { describe, it, expect, vi } from 'vitest';
import { act, renderHook, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ReactNode } from 'react';
import { BifrostProvider } from '../components/bifrost-provider';
import { useBifrostTable } from './use-bifrost-table';
import type { ColumnConfig } from './use-bifrost-table';
import type {
  BifrostTransportRequest,
  BifrostTransportResponse,
} from '../utils/graphql-client';

type Handler = (
  request: BifrostTransportRequest,
) => BifrostTransportResponse | Promise<BifrostTransportResponse>;

interface TableSchemaFixture {
  graphQlName: string;
  primaryKeys?: string[] | null;
  columns?: string[];
}

function projection({ graphQlName, primaryKeys, columns }: TableSchemaFixture) {
  return {
    graphQlName,
    allowedActions: ['read', 'create', 'update', 'delete'],
    ...(primaryKeys !== undefined ? { primaryKeys } : {}),
    columns: (columns ?? ['id', 'name', 'qty']).map((name) => ({
      graphQlName: name,
      readable: true,
      writable: true,
    })),
  };
}

/**
 * A transport that answers the schema reads from `tables` and hands every
 * other request to `data`. Records every request.
 */
function harness(
  tables: TableSchemaFixture[],
  data: Handler,
  maxQueryRows?: number,
) {
  const requests: BifrostTransportRequest[] = [];
  const transport = vi.fn(async (request: BifrostTransportRequest) => {
    requests.push(request);
    if (request.query.includes('_dbSchema')) {
      const name = request.variables.table as string | undefined;
      const list = tables
        .filter((t) => name === undefined || t.graphQlName === name)
        .map(projection);
      return {
        data: {
          _grants: [],
          ...(maxQueryRows !== undefined ? { _maxQueryRows: maxQueryRows } : {}),
          _dbSchema: list,
        },
      };
    }
    return data(request);
  });
  const queryClient = new QueryClient({
    defaultOptions: { queries: { retry: false, gcTime: Infinity } },
  });
  function Wrapper({ children }: { children: ReactNode }) {
    return (
      <QueryClientProvider client={queryClient}>
        <BifrostProvider config={{ endpoint: 'http://test/graphql', transport }}>
          {children}
        </BifrostProvider>
      </QueryClientProvider>
    );
  }
  const dataRequests = () =>
    requests.filter((r) => !r.query.includes('_dbSchema'));
  return { transport, requests, dataRequests, Wrapper, queryClient };
}

function page(table: string, rows: unknown[], total = rows.length) {
  return { data: { [table]: { total, data: rows } } };
}

const COLUMNS: ColumnConfig[] = [
  { field: 'id', header: 'ID', sortable: true },
  { field: 'name', header: 'Name', sortable: true },
];

describe('placeholder rows while the next page loads', () => {
  it('keeps the previous page on screen, flagged, until the next answers', async () => {
    let release: (() => void) | undefined;
    const h = harness(
      [{ graphQlName: 'items', primaryKeys: ['id'] }],
      (request) => {
        const offset = /offset: (\d+)/.exec(request.query)?.[1] ?? '0';
        if (offset === '0') return page('items', [{ id: 1, name: 'a' }], 2);
        return new Promise((resolve) => {
          release = () => resolve(page('items', [{ id: 2, name: 'b' }], 2));
        });
      },
    );
    const { result } = renderHook(
      () =>
        useBifrostTable({
          table: 'items',
          columns: COLUMNS,
          pagination: { pageSize: 1 },
          urlSync: false,
        }),
      { wrapper: h.Wrapper },
    );
    await waitFor(() => expect(result.current.data).toHaveLength(1));
    expect(result.current.isPlaceholderData).toBe(false);

    act(() => result.current.pagination.nextPage());
    await waitFor(() => expect(release).toBeDefined());
    // The second page is in flight: page one's row stays, flagged.
    expect(result.current.data).toEqual([{ id: 1, name: 'a' }]);
    expect(result.current.isPlaceholderData).toBe(true);
    expect(result.current.totalRows).toBe(2);

    act(() => release!());
    await waitFor(() =>
      expect(result.current.data).toEqual([{ id: 2, name: 'b' }]),
    );
    expect(result.current.isPlaceholderData).toBe(false);
  });

  it('does not show another table’s rows while a new table loads', async () => {
    let releaseOther: (() => void) | undefined;
    const h = harness(
      [
        { graphQlName: 'items', primaryKeys: ['id'] },
        { graphQlName: 'others', primaryKeys: ['id'] },
      ],
      (request) => {
        if (request.query.includes('others')) {
          return new Promise((resolve) => {
            releaseOther = () => resolve(page('others', [{ id: 9, name: 'z' }]));
          });
        }
        return page('items', [{ id: 1, name: 'a' }]);
      },
    );
    const { result, rerender } = renderHook(
      ({ table }: { table: string }) =>
        useBifrostTable({ table, columns: COLUMNS, urlSync: false }),
      { wrapper: h.Wrapper, initialProps: { table: 'items' } },
    );
    await waitFor(() => expect(result.current.data).toHaveLength(1));
    rerender({ table: 'others' });
    await waitFor(() => expect(releaseOther).toBeDefined());
    expect(result.current.data).toEqual([]);
    expect(result.current.isPlaceholderData).toBe(false);
    act(() => releaseOther!());
    await waitFor(() =>
      expect(result.current.data).toEqual([{ id: 9, name: 'z' }]),
    );
  });

  it('empties the rows while loading with keepPreviousRows: false', async () => {
    let release: (() => void) | undefined;
    const h = harness(
      [{ graphQlName: 'items', primaryKeys: ['id'] }],
      (request) => {
        if (!/offset: 1\b/.test(request.query)) {
          return page('items', [{ id: 1, name: 'a' }], 2);
        }
        return new Promise((resolve) => {
          release = () => resolve(page('items', [{ id: 2, name: 'b' }], 2));
        });
      },
    );
    const { result } = renderHook(
      () =>
        useBifrostTable({
          table: 'items',
          columns: COLUMNS,
          pagination: { pageSize: 1 },
          urlSync: false,
          keepPreviousRows: false,
        }),
      { wrapper: h.Wrapper },
    );
    await waitFor(() => expect(result.current.data).toHaveLength(1));
    act(() => result.current.pagination.nextPage());
    await waitFor(() => expect(release).toBeDefined());
    expect(result.current.data).toEqual([]);
    act(() => release!());
    await waitFor(() => expect(result.current.data).toHaveLength(1));
  });
});
