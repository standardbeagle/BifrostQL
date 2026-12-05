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
import { useDbSchema } from './use-db-schema';
import {
  fkLabelFields,
  gridColumnNames,
  multiJoinPreviewField,
} from '../utils/grid-selection';
import { readField } from '../utils/field-path';
import type { UrlStateCodec, UrlTableState } from '../utils/url-state';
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
  /** GraphQL scalar per column (`paramType`); default `String`. */
  types?: Record<string, string>;
}

function projection({
  graphQlName,
  primaryKeys,
  columns,
  types,
}: TableSchemaFixture) {
  return {
    graphQlName,
    allowedActions: ['read', 'create', 'update', 'delete'],
    ...(primaryKeys !== undefined ? { primaryKeys } : {}),
    columns: (columns ?? ['id', 'name', 'qty']).map((name) => ({
      graphQlName: name,
      paramType: types?.[name] ?? 'String',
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
          ...(maxQueryRows !== undefined
            ? { _maxQueryRows: maxQueryRows }
            : {}),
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
        <BifrostProvider
          config={{ endpoint: 'http://test/graphql', transport }}
        >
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
            releaseOther = () =>
              resolve(page('others', [{ id: 9, name: 'z' }]));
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

describe('row identity without an implicit id key', () => {
  const LINE_COLUMNS: ColumnConfig[] = [{ field: 'qty', header: 'Qty' }];

  it('takes a composite key from the schema, selects it, and keeps 0 and BigInt strings exact', async () => {
    const rows = [
      { order_id: '9007199254740993', line_no: 0, qty: 1 },
      { order_id: '9007199254740993', line_no: 1, qty: 2 },
      { order_id: '9007199254740992', line_no: 0, qty: 3 },
    ];
    const h = harness(
      [
        {
          graphQlName: 'lines',
          primaryKeys: ['order_id', 'line_no'],
          columns: ['order_id', 'line_no', 'qty'],
        },
      ],
      () => page('lines', rows),
    );
    const { result } = renderHook(
      () =>
        useBifrostTable({
          table: 'lines',
          columns: LINE_COLUMNS,
          urlSync: false,
        }),
      { wrapper: h.Wrapper },
    );
    await waitFor(() => expect(result.current.keyPending).toBe(false));
    await waitFor(() => expect(result.current.data).toHaveLength(3));
    // The key columns are read although no column shows them.
    const last = h.dataRequests().at(-1)!.query;
    expect(last).toMatch(/\border_id\b/);
    expect(last).toMatch(/\bline_no\b/);
    expect(result.current.rowKey).toEqual(['order_id', 'line_no']);
    expect(result.current.keyless).toBe(false);
    expect(result.current.data.map((r) => result.current.rowId(r))).toEqual([
      '["9007199254740993",0]',
      '["9007199254740993",1]',
      '["9007199254740992",0]',
    ]);
    act(() => result.current.selection.toggleRow(result.current.data[0]));
    act(() => result.current.selection.toggleRow(result.current.data[2]));
    expect(result.current.selection.selectedRows).toEqual([rows[0], rows[2]]);
    expect(result.current.rowCan(result.current.data[0], 'update')).toBe(false);
    expect(result.current.rowCan(result.current.data[0], 'delete')).toBe(true);
  });

  it('identifies a keyless table’s rows by position and refuses keyed writes before sending', async () => {
    const rows = [
      { message: 'a', qty: 1 },
      { message: 'a', qty: 1 },
    ];
    const onRowUpdate = vi.fn(async () => {});
    const h = harness(
      [
        {
          graphQlName: 'audit_log',
          primaryKeys: [],
          columns: ['message', 'qty'],
        },
      ],
      () => page('audit_log', rows),
    );
    const { result } = renderHook(
      () =>
        useBifrostTable({
          table: 'audit_log',
          columns: [
            { field: 'message', header: 'Message' },
            { field: 'qty', header: 'Qty' },
          ],
          urlSync: false,
          onRowUpdate,
        }),
      { wrapper: h.Wrapper },
    );
    await waitFor(() => expect(result.current.keyPending).toBe(false));
    await waitFor(() => expect(result.current.data).toHaveLength(2));
    // No `id` is guessed into the query.
    expect(h.dataRequests().every((r) => !/\bid\b/.test(r.query))).toBe(true);
    expect(result.current.keyless).toBe(true);
    const ids = result.current.data.map((r) => result.current.rowId(r));
    expect(ids).toEqual(['row-0', 'row-1']);

    // Two identical rows stay two rows for selection.
    act(() => result.current.selection.toggleRow(result.current.data[1]));
    expect(result.current.selection.selectedRows).toHaveLength(1);
    expect(result.current.selection.selectedRows[0]).toBe(
      result.current.data[1],
    );

    expect(result.current.editable).toBe(false);
    expect(result.current.rowCan(result.current.data[0], 'update')).toBe(false);
    expect(result.current.rowCan(result.current.data[0], 'delete')).toBe(false);

    act(() => result.current.editing.startEditing('row-1', 'qty'));
    act(() => result.current.editing.setCellValue('row-1', 'qty', 5));
    let saved: boolean | undefined;
    await act(async () => {
      saved = await result.current.editing.saveRow('row-1');
    });
    expect(saved).toBe(false);
    expect(onRowUpdate).not.toHaveBeenCalled();
    expect(result.current.editing.getRowSaveError('row-1')?.message).toMatch(
      /no primary key/,
    );
    let batch: { saved: number; failed: number } | undefined;
    await act(async () => {
      batch = await result.current.editing.saveAllDirty();
    });
    expect(batch).toEqual({ saved: 0, failed: 1 });
    expect(onRowUpdate).not.toHaveBeenCalled();
  });

  it('prefers an explicit rowKey over the schema key', async () => {
    const h = harness(
      [{ graphQlName: 'items', primaryKeys: ['id'], columns: ['id', 'sku'] }],
      () => page('items', [{ id: 1, sku: 'A' }]),
    );
    const { result } = renderHook(
      () =>
        useBifrostTable({
          table: 'items',
          columns: [{ field: 'id', header: 'ID' }],
          rowKey: 'sku',
          urlSync: false,
        }),
      { wrapper: h.Wrapper },
    );
    await waitFor(() => expect(result.current.data).toHaveLength(1));
    expect(result.current.rowKey).toBe('sku');
    expect(result.current.rowId(result.current.data[0])).toBe('A');
    expect(h.dataRequests().at(-1)!.query).toMatch(/\bsku\b/);
  });
});

/** Answers a table read by its limit/offset, clamped to `ceiling` rows. */
function pagedServer(table: string, all: unknown[], ceiling = Infinity) {
  return (request: BifrostTransportRequest) => {
    const limit = Number(/limit: (\d+)/.exec(request.query)?.[1] ?? 100);
    const offset = Number(/offset: (\d+)/.exec(request.query)?.[1] ?? 0);
    const size = Math.min(limit, ceiling);
    return page(table, all.slice(offset, offset + size), all.length);
  };
}

function windows(h: ReturnType<typeof harness>, table: string) {
  return h
    .dataRequests()
    .filter((r) => r.query.includes(`${table}(`))
    .map((r) => ({
      limit: Number(/limit: (\d+)/.exec(r.query)?.[1]),
      offset: Number(/offset: (\d+)/.exec(r.query)?.[1]),
    }));
}

describe('paged export', () => {
  const lines = Array.from({ length: 7 }, (_, i) => ({
    order_id: '9007199254740993',
    line_no: i,
    qty: i,
  }));
  const LINE_SCHEMA = {
    graphQlName: 'lines',
    primaryKeys: ['order_id', 'line_no'],
    columns: ['order_id', 'line_no', 'qty'],
  };

  it('pages below the server row ceiling from useDbSchema, in key order, exactly', async () => {
    const h = harness([LINE_SCHEMA], pagedServer('lines', lines), 3);
    const { result } = renderHook(
      () => ({
        schema: useDbSchema(),
        table: useBifrostTable({
          table: 'lines',
          columns: [{ field: 'qty', header: 'Qty' }],
          urlSync: false,
          pagination: { pageSize: 2 },
        }),
      }),
      { wrapper: h.Wrapper },
    );
    await waitFor(() => expect(result.current.schema.maxQueryRows).toBe(3));
    await waitFor(() => expect(result.current.table.data).toHaveLength(2));
    const before = h.dataRequests().length;
    const progress: Array<[number, number | undefined]> = [];

    let all: Awaited<ReturnType<typeof result.current.table.export.fetchAll>>;
    await act(async () => {
      all = await result.current.table.export.fetchAll(undefined, {
        onProgress: (n, total) => progress.push([n, total]),
      });
    });

    const exportReads = h.dataRequests().slice(before);
    expect(
      exportReads.map((r) =>
        /limit: (\d+), offset: (\d+)/.exec(r.query)?.slice(1),
      ),
    ).toEqual([
      ['3', '0'],
      ['3', '3'],
      ['3', '6'],
    ]);
    // No sort on the table: the pages go in key order, so none overlap.
    expect(exportReads[0].query).toContain('sort: [order_id_asc, line_no_asc]');
    expect(all!.truncated).toBe(false);
    expect(all!.rows).toEqual(lines);
    expect(progress).toEqual([
      [3, 7],
      [6, 7],
      [7, 7],
    ]);
  });

  it('reads on from the rows a clamped page returned, losing none', async () => {
    const h = harness([LINE_SCHEMA], pagedServer('lines', lines, 2));
    const { result } = renderHook(
      () =>
        useBifrostTable({
          table: 'lines',
          columns: [{ field: 'qty', header: 'Qty' }],
          urlSync: false,
          export: { pageSize: 4 },
        }),
      { wrapper: h.Wrapper },
    );
    await waitFor(() => expect(result.current.keyPending).toBe(false));
    await waitFor(() => expect(result.current.data.length).toBeGreaterThan(0));
    const before = windows(h, 'lines').length;
    let all: Awaited<ReturnType<typeof result.current.export.fetchAll>>;
    await act(async () => {
      all = await result.current.export.fetchAll();
    });
    expect(windows(h, 'lines').slice(before)).toEqual([
      { limit: 4, offset: 0 },
      { limit: 4, offset: 2 },
      { limit: 4, offset: 4 },
      { limit: 4, offset: 6 },
    ]);
    expect(all!.rows.map((r) => r.line_no)).toEqual([0, 1, 2, 3, 4, 5, 6]);
    expect(all!.truncated).toBe(false);
  });

  it('stops at maxRows and reports the cut', async () => {
    const h = harness([LINE_SCHEMA], pagedServer('lines', lines));
    const { result } = renderHook(
      () =>
        useBifrostTable({
          table: 'lines',
          columns: [{ field: 'qty', header: 'Qty' }],
          urlSync: false,
          export: { pageSize: 3, maxRows: 4 },
        }),
      { wrapper: h.Wrapper },
    );
    await waitFor(() => expect(result.current.data.length).toBeGreaterThan(0));
    const before = windows(h, 'lines').length;
    let all: Awaited<ReturnType<typeof result.current.export.fetchAll>>;
    await act(async () => {
      all = await result.current.export.fetchAll();
    });
    // The last page asks for one row past the cap: the sentinel.
    expect(windows(h, 'lines').slice(before)).toEqual([
      { limit: 3, offset: 0 },
      { limit: 2, offset: 3 },
    ]);
    expect(all!.rows).toHaveLength(4);
    expect(all!.truncated).toBe(true);
    expect(all!.total).toBe(7);
  });
});

describe('drill scope', () => {
  const LINE_SCHEMA = {
    graphQlName: 'lines',
    primaryKeys: ['order_region', 'order_no', 'line_no'],
    columns: ['order_region', 'order_no', 'line_no', 'qty'],
  };
  const LINE_COLUMNS: ColumnConfig[] = [{ field: 'qty', header: 'Qty' }];

  it('scopes a flat-FK drill to every column of a composite parent key, exactly', async () => {
    const h = harness([LINE_SCHEMA], () =>
      page('lines', [
        {
          order_region: 'eu',
          order_no: '9007199254740993',
          line_no: 0,
          qty: 4,
        },
      ]),
    );
    const { result } = renderHook(
      () =>
        useBifrostTable({
          table: 'lines',
          columns: LINE_COLUMNS,
          urlSync: false,
          drill: {
            kind: 'foreignKey',
            childColumns: ['order_region', 'order_no'],
            parentColumns: ['region', 'order_no'],
            parentRow: { region: 'eu', order_no: '9007199254740993' },
          },
        }),
      { wrapper: h.Wrapper },
    );
    await waitFor(() => expect(result.current.data).toHaveLength(1));
    const read = h.dataRequests().at(-1)!;
    expect(read.query).toMatch(/^query \(\$filter: TableFilterlinesInput\)/);
    expect(read.variables.filter).toEqual({
      and: [
        { order_region: { _eq: 'eu' } },
        { order_no: { _eq: '9007199254740993' } },
      ],
    });
    expect(result.current.totalRows).toBe(1);
  });

  it('reads a parent drill through the parent row and pages its children', async () => {
    const h = harness(
      [LINE_SCHEMA, { graphQlName: 'orders', primaryKeys: ['id'] }],
      () => ({
        data: {
          orders: {
            data: [
              {
                lines: {
                  total: 3,
                  data: [
                    { order_region: 'eu', order_no: '1', line_no: 0, qty: 1 },
                  ],
                },
              },
            ],
          },
        },
      }),
    );
    const { result } = renderHook(
      () =>
        useBifrostTable({
          table: 'lines',
          columns: LINE_COLUMNS,
          urlSync: false,
          pagination: { pageSize: 1 },
          drill: {
            kind: 'parent',
            parentTable: 'orders',
            parentKeyColumns: 'id',
            parentKey: 0,
            childField: 'lines',
          },
        }),
      { wrapper: h.Wrapper },
    );
    await waitFor(() => expect(result.current.data).toHaveLength(1));
    expect(result.current.totalRows).toBe(3);
    const read = h.dataRequests().at(-1)!;
    expect(read.query).toContain('orders(filter: $filter) { data { lines(');
    expect(read.query).toContain('limit: 1, offset: 0');
    // A key value of 0 is a key.
    expect(read.variables.filter).toEqual({ id: { _eq: 0 } });
  });

  it('refuses an unscoped drill without sending a row read', async () => {
    const h = harness([LINE_SCHEMA], () => page('lines', [{ qty: 1 }]));
    const { result } = renderHook(
      () =>
        useBifrostTable({
          table: 'lines',
          columns: LINE_COLUMNS,
          urlSync: false,
          drill: null,
        }),
      { wrapper: h.Wrapper },
    );
    await waitFor(() =>
      expect(result.current.error?.message).toMatch(/unscoped drill/),
    );
    expect(result.current.data).toEqual([]);
    expect(result.current.loading).toBe(false);
    let all: Awaited<ReturnType<typeof result.current.export.fetchAll>>;
    await act(async () => {
      all = await result.current.export.fetchAll();
    });
    expect(all!.rows).toEqual([]);
    expect(h.dataRequests().map((r) => r.query)).toEqual([]);
  });

  it('exports a drill page by page inside the parent scope', async () => {
    const children = Array.from({ length: 3 }, (_, i) => ({
      order_region: 'eu',
      order_no: '1',
      line_no: i,
      qty: i,
    }));
    const h = harness(
      [LINE_SCHEMA, { graphQlName: 'orders', primaryKeys: ['id'] }],
      (request) => {
        const limit = Number(/limit: (\d+)/.exec(request.query)?.[1] ?? 100);
        const offset = Number(/offset: (\d+)/.exec(request.query)?.[1] ?? 0);
        return {
          data: {
            orders: {
              data: [
                {
                  lines: {
                    total: children.length,
                    data: children.slice(offset, offset + limit),
                  },
                },
              ],
            },
          },
        };
      },
    );
    const { result } = renderHook(
      () =>
        useBifrostTable({
          table: 'lines',
          columns: LINE_COLUMNS,
          urlSync: false,
          export: { pageSize: 2 },
          drill: {
            kind: 'parent',
            parentTable: 'orders',
            parentKeyColumns: 'id',
            parentKey: '9007199254740993',
            childField: 'lines',
          },
        }),
      { wrapper: h.Wrapper },
    );
    await waitFor(() => expect(result.current.data).toHaveLength(3));
    const before = h.dataRequests().length;
    let all: Awaited<ReturnType<typeof result.current.export.fetchAll>>;
    await act(async () => {
      all = await result.current.export.fetchAll();
    });
    const reads = h.dataRequests().slice(before);
    expect(reads).toHaveLength(2);
    for (const read of reads) {
      expect(read.variables.filter).toEqual({
        id: { _eq: '9007199254740993' },
      });
    }
    expect(all!.rows).toEqual(children);
  });

  it('does not keep another parent’s children on screen', async () => {
    let releaseSecond: (() => void) | undefined;
    const h = harness([LINE_SCHEMA], (request) => {
      const filter = request.variables.filter as {
        and: Array<Record<string, { _eq: unknown }>>;
      };
      const parent = filter.and[1].order_no._eq;
      const rows = [
        { order_region: 'eu', order_no: parent, line_no: 0, qty: 1 },
      ];
      if (parent === '2') {
        return new Promise((resolve) => {
          releaseSecond = () => resolve(page('lines', rows));
        });
      }
      return page('lines', rows);
    });
    const scope = (orderNo: string) => ({
      kind: 'foreignKey' as const,
      childColumns: ['order_region', 'order_no'],
      parentColumns: ['region', 'order_no'],
      parentRow: { region: 'eu', order_no: orderNo },
    });
    const { result, rerender } = renderHook(
      ({ orderNo }: { orderNo: string }) =>
        useBifrostTable({
          table: 'lines',
          columns: LINE_COLUMNS,
          urlSync: false,
          drill: scope(orderNo),
        }),
      { wrapper: h.Wrapper, initialProps: { orderNo: '1' } },
    );
    await waitFor(() => expect(result.current.data).toHaveLength(1));
    rerender({ orderNo: '2' });
    await waitFor(() => expect(releaseSecond).toBeDefined());
    expect(result.current.data).toEqual([]);
    expect(result.current.isPlaceholderData).toBe(false);
    act(() => releaseSecond!());
    await waitFor(() =>
      expect(result.current.data[0]).toMatchObject({ order_no: '2' }),
    );
  });
});

describe('FK labels and multi-join previews in the grid', () => {
  it('selects a column’s FK label block and multi-join preview, and the cells read them', async () => {
    const h = harness(
      [
        {
          graphQlName: 'invoices',
          primaryKeys: ['id'],
          columns: ['id', 'client_id', 'region', 'notes'],
        },
      ],
      () =>
        page('invoices', [
          {
            id: 0,
            client_id: '9007199254740993',
            region: 'eu',
            client: {
              region: 'eu',
              client_no: '9007199254740993',
              label: 'Acme',
            },
            lines: { total: 42, data: [{ id: 1, sku: 'A' }] },
          },
        ]),
    );
    const columns = gridColumnNames(
      [
        { name: 'id', isPrimaryKey: true },
        { name: 'notes', isLargeValue: true },
      ],
      { omitLargeValues: true },
    ).map((field) => ({ field, header: field }));
    const { result } = renderHook(
      () =>
        useBifrostTable({
          table: 'invoices',
          urlSync: false,
          columns: [
            ...columns,
            {
              field: 'client.label',
              header: 'Client',
              // A composite destination key: every key column is selected.
              selection: [
                'region',
                ...fkLabelFields(
                  'client_id',
                  'client',
                  ['region', 'client_no'],
                  'name',
                ),
              ],
            },
            {
              field: 'lines.total',
              header: 'Lines',
              selection: [multiJoinPreviewField('lines', ['id'], 'sku')],
            },
          ],
        }),
      { wrapper: h.Wrapper },
    );
    await waitFor(() => expect(result.current.data).toHaveLength(1));
    const flat = h.dataRequests().at(-1)!.query.replace(/\s+/g, ' ');
    expect(flat).toContain('client { region client_no label: name }');
    expect(flat).toContain('lines(limit: 11) { total data { id sku } }');
    expect(flat).toMatch(/\bclient_id\b/);
    // The cell paths are not selected as fields of their own.
    expect(flat).not.toContain('client { label }');
    expect(flat).not.toMatch(/\bnotes\b/);
    expect(result.current.serverQuery.fields).toContainEqual(
      multiJoinPreviewField('lines', ['id'], 'sku'),
    );
    const row = result.current.data[0] as Record<string, unknown>;
    expect(readField(row, 'client.label')).toBe('Acme');
    expect(readField(row, 'lines.total')).toBe(42);
  });
});

describe('server grouping', () => {
  const SALES = {
    graphQlName: 'sales',
    primaryKeys: ['id'],
    columns: ['id', 'account', 'region', 'amount'],
    types: {
      id: 'Int!',
      account: 'BigInt',
      region: 'String',
      amount: 'Decimal',
    },
  };
  const SALES_COLUMNS: ColumnConfig[] = [
    { field: 'id', header: 'ID' },
    { field: 'region', header: 'Region', filterable: true },
  ];
  const aggregates = (h: ReturnType<typeof harness>) =>
    h.dataRequests().filter((r) => r.query.includes('salesAggregate'));

  function groupingServer(buckets: unknown[]) {
    return (request: BifrostTransportRequest) =>
      request.query.includes('salesAggregate')
        ? { data: { salesAggregate: buckets } }
        : page('sales', [{ id: 0, region: 'eu' }]);
  }

  it('counts and sums on the server, sized below the row ceiling, keys ordered exactly', async () => {
    const h = harness(
      [SALES],
      groupingServer([
        { account: '9007199254740993', _count: 1, _sum: { amount: '1.50' } },
        { account: '10', _count: 5, _sum: { amount: '2' } },
        { account: '9', _count: 2, _sum: { amount: '3' } },
        { account: null, _count: 7, _sum: { amount: null } },
      ]),
      4,
    );
    const { result } = renderHook(
      () =>
        useBifrostTable({
          table: 'sales',
          columns: SALES_COLUMNS,
          urlSync: false,
          filterDebounceMs: 0,
          defaultFilter: { region: { _eq: 'eu' } },
          serverGrouping: { groupBy: 'account', sumBy: 'amount' },
        }),
      { wrapper: h.Wrapper },
    );
    await waitFor(() =>
      expect(result.current.serverGrouping?.rows.length).toBe(3),
    );
    const read = aggregates(h).at(-1)!;
    expect(read.query).toBe(
      'query ($filter: TableFiltersalesInput) { salesAggregate(filter: $filter, groupBy: [account], limit: 4) { account _count _sum { amount } } }',
    );
    expect(read.variables).toEqual({ filter: { region: { _eq: 'eu' } } });
    const grouping = result.current.serverGrouping!;
    // Ceiling 4: three buckets shown, the fourth is the sentinel.
    expect(grouping.truncated).toBe(true);
    expect(grouping.rows).toEqual([
      { value: '9', count: 2, sum: '3' },
      { value: '10', count: 5, sum: '2' },
      { value: '9007199254740993', count: 1, sum: '1.50' },
    ]);

    act(() => grouping.setSort({ field: 'count', desc: true }));
    await waitFor(() =>
      expect(result.current.serverGrouping!.rows.map((r) => r.count)).toEqual([
        5, 2, 1,
      ]),
    );
  });

  it('builds a bucket’s member read inside the grid filter, null bucket included', async () => {
    const h = harness([SALES], groupingServer([]), 100);
    const { result } = renderHook(
      () =>
        useBifrostTable({
          table: 'sales',
          columns: SALES_COLUMNS,
          urlSync: false,
          defaultFilter: { region: { _eq: 'eu' } },
          serverGrouping: { groupBy: 'account' },
        }),
      { wrapper: h.Wrapper },
    );
    await waitFor(() =>
      expect(result.current.serverGrouping?.groupBy).toBe('account'),
    );
    const member = result.current.serverGrouping!.memberRequest(
      '9007199254740993',
      { fields: ['id'] },
    );
    expect(member.variables.filter).toEqual({
      and: [
        { region: { _eq: 'eu' } },
        { account: { _eq: '9007199254740993' } },
      ],
    });
    const nulls = result.current.serverGrouping!.memberRequest(null);
    expect(nulls.variables.filter).toEqual({
      and: [{ region: { _eq: 'eu' } }, { account: { _null: true } }],
    });
  });

  it('ignores a column the schema does not have, and a sum column that is not numeric', async () => {
    const h = harness([SALES], groupingServer([]), 100);
    const { result } = renderHook(
      () =>
        useBifrostTable({
          table: 'sales',
          columns: SALES_COLUMNS,
          urlSync: false,
          serverGrouping: { groupBy: 'nope', sumBy: 'region' },
        }),
      { wrapper: h.Wrapper },
    );
    await waitFor(() => expect(result.current.data).toHaveLength(1));
    await waitFor(() => expect(result.current.policy.isLoading).toBe(false));
    expect(result.current.serverGrouping?.groupBy).toBeNull();
    expect(aggregates(h)).toEqual([]);

    act(() => result.current.serverGrouping!.setGroupBy('region'));
    await waitFor(() => expect(aggregates(h)).toHaveLength(1));
    expect(result.current.serverGrouping?.sumBy).toBeNull();
    expect(aggregates(h)[0].query).not.toContain('_sum');
  });

  it('is off without opting in, and refused inside a parent drill', async () => {
    const h = harness(
      [SALES, { graphQlName: 'accounts', primaryKeys: ['id'] }],
      groupingServer([]),
      100,
    );
    const { result } = renderHook(
      () => ({
        plain: useBifrostTable({
          table: 'sales',
          columns: SALES_COLUMNS,
          urlSync: false,
        }),
        drilled: useBifrostTable({
          table: 'sales',
          columns: SALES_COLUMNS,
          urlSync: false,
          serverGrouping: { groupBy: 'region' },
          drill: {
            kind: 'parent',
            parentTable: 'accounts',
            parentKeyColumns: 'id',
            parentKey: 1,
            childField: 'sales',
          },
        }),
      }),
      { wrapper: h.Wrapper },
    );
    await waitFor(() =>
      expect(result.current.drilled.serverGrouping?.error?.message).toMatch(
        /flat foreign-key drill/,
      ),
    );
    expect(result.current.plain.serverGrouping).toBeNull();
    expect(aggregates(h)).toEqual([]);
    // Neither table read the full schema model for a grouping it is not doing.
    expect(
      h.requests.filter((r) => r.query.startsWith('query DbSchema')),
    ).toEqual([]);
  });
});

describe('pluggable URL codec', () => {
  /**
   * edit-db's grid URL format, as a codec: `cf` (column filters, JSON with
   * key values as strings), `filter` (the search term), `gb` (group-by),
   * `sort` (`col:dir`), `page` (one-based). No `<prefix>_` parameters.
   */
  const editDbCodec: UrlStateCodec = {
    read(params) {
      const state: UrlTableState = {};
      const cf = params.get('cf');
      if (cf) state.filter = JSON.parse(cf) as UrlTableState['filter'];
      const term = params.get('filter');
      if (term) state.search = term;
      const gb = params.get('gb');
      if (gb) state.groupBy = gb;
      const sort = params.get('sort');
      if (sort) {
        const [field, direction] = sort.split(':');
        state.sort = [{ field, direction: direction as 'asc' | 'desc' }];
      }
      const page = params.get('page');
      if (page) state.page = Number(page) - 1;
      return state;
    },
    write(state, params) {
      const set = (name: string, value: string | undefined) =>
        value ? params.set(name, value) : params.delete(name);
      if ('filter' in state) {
        set(
          'cf',
          state.filter && Object.keys(state.filter).length > 0
            ? JSON.stringify(state.filter)
            : undefined,
        );
      }
      if ('search' in state) set('filter', state.search);
      if ('groupBy' in state) set('gb', state.groupBy);
      if ('sort' in state) {
        const first = state.sort?.[0];
        set('sort', first ? `${first.field}:${first.direction}` : undefined);
      }
      if ('page' in state) {
        set('page', state.page ? String(state.page + 1) : undefined);
      }
    },
  };

  const SALES = {
    graphQlName: 'sales',
    primaryKeys: ['id'],
    columns: ['id', 'account', 'region'],
    types: { id: 'Int!', account: 'BigInt', region: 'String' },
  };
  const SALES_COLUMNS: ColumnConfig[] = [
    { field: 'id', header: 'ID', sortable: true },
    { field: 'account', header: 'Account', filterable: true },
    { field: 'region', header: 'Region' },
  ];
  const server = (request: BifrostTransportRequest) =>
    request.query.includes('salesAggregate')
      ? { data: { salesAggregate: [] } }
      : page('sales', [{ id: 0, account: '9007199254740993', region: 'eu' }]);

  it('reads and writes edit-db’s cf / gb / sort parameters, a BigInt key exact both ways', async () => {
    window.history.replaceState(
      null,
      '',
      `/grid?${new URLSearchParams({
        cf: JSON.stringify({ account: { _eq: '9007199254740993' } }),
        gb: 'region',
        sort: 'id:desc',
        keep: 'me',
      }).toString()}`,
    );
    try {
      const h = harness([SALES], server, 100);
      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'sales',
            columns: SALES_COLUMNS,
            filterDebounceMs: 0,
            urlSync: { codec: editDbCodec, debounceMs: 0 },
            serverGrouping: true,
          }),
        { wrapper: h.Wrapper },
      );
      await waitFor(() => expect(result.current.data).toHaveLength(1));
      const read = h
        .dataRequests()
        .find(
          (r) => r.query.includes('sales(') || r.query.includes('sales {'),
        )!;
      expect(read.variables.filter).toEqual({
        account: { _eq: '9007199254740993' },
      });
      expect(read.query).toContain('id_desc');
      await waitFor(() =>
        expect(
          h.dataRequests().some((r) => r.query.includes('groupBy: [region]')),
        ).toBe(true),
      );

      act(() => result.current.serverGrouping!.setGroupBy('account'));
      act(() =>
        result.current.filters.setColumnFilter('account', {
          _eq: '9007199254740995',
        }),
      );
      await waitFor(() => {
        const params = new URLSearchParams(window.location.search);
        expect(params.get('gb')).toBe('account');
        expect(JSON.parse(params.get('cf')!)).toEqual({
          account: { _eq: '9007199254740995' },
        });
      });
      const params = new URLSearchParams(window.location.search);
      // Exact text in the URL: the digits survived, no number rounding.
      expect(params.get('cf')).toContain('"9007199254740995"');
      expect(params.get('sort')).toBe('id:desc');
      expect(params.get('keep')).toBe('me');
      expect([...params.keys()].filter((k) => k.startsWith('table_'))).toEqual(
        [],
      );
    } finally {
      window.history.replaceState(null, '', '/');
    }
  });

  it('still checks what a codec read: a field that is not a GraphQL name is dropped', async () => {
    window.history.replaceState(
      null,
      '',
      `/grid?${new URLSearchParams({
        cf: JSON.stringify({
          'id) { secret': { _eq: 1 },
          region: { _eq: 'eu' },
        }),
        gb: 'region { x }',
      }).toString()}`,
    );
    try {
      const h = harness([SALES], server, 100);
      const { result } = renderHook(
        () =>
          useBifrostTable({
            table: 'sales',
            columns: SALES_COLUMNS,
            urlSync: { codec: editDbCodec },
            serverGrouping: true,
          }),
        { wrapper: h.Wrapper },
      );
      await waitFor(() => expect(result.current.data).toHaveLength(1));
      expect(h.dataRequests()[0].variables.filter).toEqual({
        region: { _eq: 'eu' },
      });
      expect(result.current.serverGrouping!.groupBy).toBeNull();
    } finally {
      window.history.replaceState(null, '', '/');
    }
  });
});
