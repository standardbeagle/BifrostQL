// @vitest-environment jsdom
/**
 * Stored reports the editor did not make (API, hand-written, an older build):
 * what the pane runs and saves must be what was stored.
 */
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import type { SavedObject } from '@standardbeagle/edit-db';
import { ReportsPane } from './ReportsPane';
import { parseReportDefinition, type ReportDefinition } from './report-definition';

afterEach(cleanup);

function memoryStore(initial: SavedObject[]) {
  const objects = [...initial];
  return {
    list: vi.fn(async (type: string) => objects.filter((object) => object.type === type)),
    get: vi.fn(),
    put: vi.fn(async (object: SavedObject) => ({ ...object, version: (object.version ?? 0) + 1 })),
    remove: vi.fn(),
  };
}

const column = (name: string) => ({ dbName: name, graphQlName: name });
const schema = { _dbSchema: [
  { schema: 'dbo', dbName: 'orders', graphQlName: 'orders', columns: ['id', 'status', 'region', 'total'].map(column) },
  { schema: 'dbo', dbName: 'customers', graphQlName: 'customers', columns: ['id', 'name'].map(column) },
] };
const liveFetcher = () => ({ query: vi.fn(async (query: string, _variables?: Record<string, unknown>) => {
  if (query.includes('PaneSchema')) return schema as never;
  if (query.includes('ReportPage')) return { orders: { total: 0, data: [] } } as never;
  return {} as never;
}) });

const rich: ReportDefinition = {
  source: { kind: 'table', table: 'orders', filterType: 'TableFilterordersInput', filter: { status: { _eq: 'open' } } },
  columns: [{ column: 'id', label: 'Order' }, { column: 'total' }],
  groupBands: [{ column: 'status', sortDir: 'desc', totals: [{ op: 'sum', column: 'total' }] }, { column: 'region' }],
  grandTotals: [{ op: 'sum', column: 'total' }],
  pageHeader: { title: 'Open orders, all regions', timestamp: false },
  pageFooter: { title: 'Internal report' },
  pageSize: 25,
};
const report = (definition: unknown, name = 'Open orders'): SavedObject => ({ id: 'r1', type: 'report', name, version: 1, definition: definition as never });

async function edit(store: ReturnType<typeof memoryStore>, name = 'Open orders') {
  render(<ReportsPane fetcher={liveFetcher() as never} store={store as never} />);
  fireEvent.click(await screen.findByRole('button', { name }));
  fireEvent.click(await screen.findByRole('button', { name: 'Edit report' }));
  const editor = screen.getByRole('form', { name: 'Report editor' });
  await within(editor).findByRole('option', { name: 'Customers' });
  return editor;
}
async function save(store: ReturnType<typeof memoryStore>, editor: HTMLElement) {
  fireEvent.click(within(editor).getByRole('button', { name: 'Save report' }));
  await waitFor(() => expect(store.put).toHaveBeenCalledTimes(1));
  return store.put.mock.calls[0][0].definition as ReportDefinition;
}

describe('saving an edited report', () => {
  it('keeps everything the editor has no control for', async () => {
    const store = memoryStore([report(rich)]);
    const editor = await edit(store);
    expect(await save(store, editor)).toEqual(rich);
  });

  it('keeps the totals, direction and deeper group bands when the group column changes', async () => {
    const store = memoryStore([report(rich)]);
    const editor = await edit(store);
    fireEvent.change(within(editor).getByLabelText('Report group by'), { target: { value: 'id' } });
    expect((await save(store, editor)).groupBands).toEqual([{ column: 'id', sortDir: 'desc', totals: [{ op: 'sum', column: 'total' }] }, { column: 'region' }]);
  });

  it('adds row counts beside the stored totals', async () => {
    const store = memoryStore([report(rich)]);
    const editor = await edit(store);
    fireEvent.click(within(editor).getByRole('checkbox', { name: 'Row counts' }));
    expect((await save(store, editor)).grandTotals).toEqual([{ op: 'sum', column: 'total' }, { op: 'count' }]);
  });

  it('says what a change of table removes, and saves a report that fits the new table', async () => {
    const store = memoryStore([report(rich)]);
    const editor = await edit(store);
    fireEvent.change(within(editor).getByLabelText('Report table'), { target: { value: 'customers' } });
    fireEvent.click(within(editor).getByRole('checkbox', { name: 'Name' }));
    expect(editor.textContent).toContain('Saving removes from this report: the filter, Sum of Total, the further group levels.');
    const saved = await save(store, editor);
    expect(parseReportDefinition(saved)).toEqual({
      source: { kind: 'table', table: 'customers' },
      columns: [{ column: 'name' }],
      pageHeader: rich.pageHeader,
      pageFooter: rich.pageFooter,
      pageSize: 25,
    });
  });

  it('says that removing the grouping removes its totals', async () => {
    const store = memoryStore([report(rich)]);
    const editor = await edit(store);
    fireEvent.change(within(editor).getByLabelText('Report group by'), { target: { value: '' } });
    expect(editor.textContent).toContain('Saving removes from this report: the Sum of Total group subtotal, the further group levels.');
    const saved = await save(store, editor);
    expect(saved.groupBands).toBeUndefined();
    expect(saved.source).toEqual(rich.source);
  });

  it('renames the printed title only when it was the report name', async () => {
    const store = memoryStore([report({ ...rich, pageHeader: { title: 'Open orders' } })]);
    const editor = await edit(store);
    fireEvent.change(within(editor).getByLabelText('Report name'), { target: { value: 'Renamed' } });
    expect((await save(store, editor)).pageHeader).toEqual({ title: 'Renamed' });
  });
});

const savedQuery = (state: Record<string, unknown>): SavedObject => ({ id: 'q1', type: 'query', name: 'Shipped', version: 1, definition: { kind: 'bifrost.visual-query', version: 1, state: { tables: [{ table: 'dbo.orders', alias: null }], columns: [], joins: [], filter: null, rowLimit: null, ...state } } as never });
const shipped = { op: 'leaf', children: null, criterion: { table: 'dbo.orders', column: 'status', operator: '_eq', value: 'shipped' } };
const queryReport = report({ source: { kind: 'saved-query', id: 'q1', table: 'orders' }, columns: [{ column: 'id' }] });

async function open(objects: SavedObject[]) {
  const fetcher = liveFetcher();
  render(<ReportsPane fetcher={fetcher as never} store={memoryStore(objects) as never} />);
  fireEvent.click(await screen.findByRole('button', { name: 'Open orders' }));
  const pages = () => fetcher.query.mock.calls.filter(([query]) => query.includes('ReportPage'));
  return { fetcher, pages };
}

describe('a report over a saved query', () => {
  it('runs with the saved query\'s filter', async () => {
    const { pages } = await open([queryReport, savedQuery({ filter: shipped })]);
    await waitFor(() => expect(pages()).toHaveLength(1));
    expect(pages()[0][0]).toContain('filter: $filter');
    expect(pages()[0][1]).toMatchObject({ filter: { status: { _eq: 'shipped' } } });
  });

  it.each([
    ['joins tables', [savedQuery({ tables: [{ table: 'dbo.orders', alias: null }, { table: 'dbo.customers', alias: null }], joins: [{ leftTable: 'dbo.orders', leftColumns: ['id'], rightTable: 'dbo.customers', rightColumns: ['id'], type: 'inner' }] })], 'one table with no joins'],
    ['reads another table', [savedQuery({ tables: [{ table: 'dbo.customers', alias: null }] })], 'reads customers'],
    ['is gone', [], 'no longer exists'],
  ])('shows no rows and says why when the saved query %s', async (_case, queries, message) => {
    const { pages } = await open([queryReport, ...queries]);
    expect((await screen.findByRole('alert')).textContent).toContain(message);
    expect(pages()).toEqual([]);
  });
});

describe('a stored report that is not valid', () => {
  it('says what is wrong and offers to delete it', async () => {
    await open([report({ source: { kind: 'table' }, columns: [{ column: 'id' }] })]);
    expect((await screen.findByRole('alert')).textContent).toContain('"Open orders" can\'t be opened: source.table must be a table name.');
    expect(screen.getByRole('button', { name: 'Delete report' })).toBeTruthy();
  });
});
