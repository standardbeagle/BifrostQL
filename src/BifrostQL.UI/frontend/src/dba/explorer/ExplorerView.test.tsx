// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { DbaNode, DbaNodeMetrics, DbaSection, DbaSpaceNode, DbaTreePage } from '../types';

const metrics = (m: Partial<DbaNodeMetrics> = {}): DbaNodeMetrics => ({
  rows: null, rowsEstimated: false, reservedBytes: null, usedBytes: null, dataBytes: null, indexBytes: null, lobBytes: null,
  freeBytes: null, fragmentationPct: null, compression: null, lastUsed: null, ...m,
});
const node = (kind: DbaNode['ref']['kind'], id: string, name: string, m: Partial<DbaNodeMetrics> = {}, hasChildren = true, badges: string[] = []): DbaNode => ({
  ref: { kind, id }, name, hasChildren, metrics: metrics(m), badges, disabledReason: null,
});
const ok = <V,>(data: V): DbaSection<V> => ({ status: 'ok', data, unavailable: null, partial: [] });
const page = (nodes: DbaNode[], extra: Partial<DbaTreePage> = {}): DbaSection<DbaTreePage> => ok({
  nodes,
  columns: [{ key: 'rows', label: 'Rows', unit: 'count', estimated: true }, { key: 'reservedBytes', label: 'Reserved', unit: 'bytes', estimated: null }],
  truncated: false,
  nextOffset: null,
  ...extra,
});

const LEVELS: Record<string, DbaSection<DbaTreePage>> = {
  '': page([node('server', 'sqlite', 'shop.db')]),
  sqlite: page([node('database', 'db:main', 'main', { reservedBytes: 4096 * 100 }, true, ['current'])]),
  'db:main': page([
    node('table', 't:orders', 'orders', { rows: 20000, rowsEstimated: true, reservedBytes: 4096 * 80 }),
    node('table', 't:customers', 'customers', { rows: 500, rowsEstimated: true, reservedBytes: 4096 * 20 }),
  ], { truncated: true, nextOffset: 2 }),
  't:orders': page([node('index', 'i:ix_orders_customer', 'ix_orders_customer', { reservedBytes: 4096 * 10 }, false, ['unused'])]),
};

const tree = vi.fn((req: { parent?: { id: string } | null; offset?: number }) => {
  const key = req.parent?.id ?? '';
  if (key === 'db:main' && req.offset === 2) return Promise.resolve(page([node('table', 't:lines', 'order_lines', { rows: 7 })]));
  return Promise.resolve(LEVELS[key]);
});
const detail = vi.fn(() => Promise.resolve(ok({
  properties: [{ label: 'Rows (estimate)', value: '20000', unit: 'count' as const }],
  ddl: 'CREATE TABLE orders (id INTEGER PRIMARY KEY)',
  openTable: { schema: 'main', name: 'orders' },
  children: [],
})));
const count = vi.fn(() => Promise.resolve(ok({ rows: 20000, elapsedMs: 12 })));
const spaceTree: DbaSpaceNode = {
  ref: null, name: 'main', kind: 'database', reservedBytes: 400, usedBytes: 300, fragmentationPct: null, unusedPct: 25,
  children: [
    { ref: null, name: 'orders', kind: 'table', reservedBytes: 300, usedBytes: 250, fragmentationPct: null, unusedPct: 16.7,
      children: [{ ref: null, name: 'table data', kind: 'data', reservedBytes: 300, usedBytes: 250, fragmentationPct: null, unusedPct: 16.7, children: [] }] },
    { ref: null, name: 'customers', kind: 'table', reservedBytes: 100, usedBytes: 50, fragmentationPct: null, unusedPct: 50, children: [] },
  ],
};
const space = vi.fn(() => Promise.resolve(ok({ tree: spaceTree })));

vi.mock('../dba-bridge', () => ({
  dbaTreeChildren: (req: never) => tree(req),
  dbaNodeDetail: () => detail(),
  dbaExactCount: () => count(),
  dbaSpace: () => space(),
}));
vi.mock('../../lib/builder-bridge', () => ({
  getBuilderSchema: () => Promise.resolve({ tables: [{ schema: 'main', name: 'orders', qualified: 'main.orders', graphQlName: 'orders' }] }),
}));

const { ExplorerView } = await import('./ExplorerView');
const { DbaNavigationContext } = await import('../dba-navigation');

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

const row = (name: string): HTMLElement => {
  const found = document.querySelector<HTMLElement>(`tr[data-node-name="${name}"]`);
  if (!found) throw new Error(`no row ${name}`);
  return found;
};

describe('ExplorerView', () => {
  it('opens the server and the current database on first visit and shows rows and sizes', async () => {
    render(<ExplorerView />);
    await screen.findByText('orders');
    const orders = row('orders');
    expect(orders.getAttribute('aria-level')).toBe('3');
    expect(orders.getAttribute('aria-expanded')).toBe('false');
    expect(within(orders).getByText('≈ 20,000')).toBeTruthy();
    expect(within(orders).getByText('320 KiB')).toBeTruthy();
    expect(within(orders).getByText('80 %')).toBeTruthy();
    expect(screen.getByRole('treegrid')).toBeTruthy();
    expect(tree.mock.calls.map(([r]) => r.parent?.id ?? '')).toEqual(['', 'sqlite', 'db:main']);
  });

  it('opens a node with the keyboard, loads its children once, and steps back to the parent', async () => {
    render(<ExplorerView />);
    await screen.findByText('orders');
    const orders = row('orders');
    orders.focus();
    fireEvent.keyDown(orders, { key: 'ArrowRight' });
    await screen.findByText('ix_orders_customer');
    expect(orders.getAttribute('aria-expanded')).toBe('true');
    fireEvent.keyDown(orders, { key: 'ArrowRight' });
    await waitFor(() => expect(document.activeElement).toBe(row('ix_orders_customer')));
    fireEvent.keyDown(row('ix_orders_customer'), { key: 'ArrowLeft' });
    await waitFor(() => expect(document.activeElement).toBe(row('orders')));
    fireEvent.keyDown(row('orders'), { key: 'ArrowLeft' });
    await waitFor(() => expect(screen.queryByText('ix_orders_customer')).toBeNull());
    fireEvent.keyDown(row('orders'), { key: 'ArrowRight' });
    await screen.findByText('ix_orders_customer');
    expect(tree.mock.calls.filter(([r]) => r.parent?.id === 't:orders')).toHaveLength(1);
  });

  it('loads the next page of a truncated level', async () => {
    render(<ExplorerView />);
    fireEvent.click(await screen.findByRole('button', { name: 'Load more' }));
    await screen.findByText('order_lines');
    expect(screen.queryByRole('button', { name: 'Load more' })).toBeNull();
  });

  it('Enter selects a node: details, definition, exact count and open in grid', async () => {
    const onOpenTable = vi.fn();
    render(<DbaNavigationContext.Provider value={{ openTable: onOpenTable }}><ExplorerView /></DbaNavigationContext.Provider>);
    await screen.findByText('orders');
    fireEvent.keyDown(row('orders'), { key: 'Enter' });
    const panel = await screen.findByRole('region', { name: 'Details of orders' });
    await within(panel).findByText('CREATE TABLE orders (id INTEGER PRIMARY KEY)');
    fireEvent.click(within(panel).getByRole('button', { name: 'Count rows' }));
    await within(panel).findByText('20,000 rows exactly (12 ms)');
    fireEvent.click(await within(panel).findByRole('button', { name: 'Open in grid' }));
    expect(onOpenTable).toHaveBeenCalledWith('orders');
  });

  it('the space map draws one rectangle per table and drills into one', async () => {
    const { container } = render(<ExplorerView />);
    fireEvent.click(screen.getByRole('button', { name: 'Space map' }));
    await screen.findByRole('img', { name: /Treemap of 2 objects/ });
    expect(container.querySelectorAll('[data-cell-kind="table"] rect')).toHaveLength(2);
    fireEvent.click(container.querySelector('[data-cell-name="orders"]')!);
    await waitFor(() => expect(container.querySelectorAll('[data-cell-kind="data"] rect')).toHaveLength(1));
    fireEvent.click(screen.getByRole('button', { name: 'main' }));
    await waitFor(() => expect(container.querySelectorAll('[data-cell-kind="table"] rect')).toHaveLength(2));
  });

  it('an unavailable root renders the host sentence as a note, not an alert', async () => {
    tree.mockImplementationOnce(() => Promise.resolve({
      status: 'unavailable', data: null, partial: [],
      unavailable: { code: 'notImplemented', sentence: 'This view is not implemented yet for this database engine.', remedy: null, feature: 'tree' },
    } as DbaSection<DbaTreePage>));
    render(<ExplorerView />);
    expect((await screen.findByRole('note')).textContent).toContain('not implemented yet');
    expect(screen.queryByRole('alert')).toBeNull();
  });
});
