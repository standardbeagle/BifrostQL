// @vitest-environment jsdom
/**
 * Browser Back and Forward in the shell, over the real editor: one history entry
 * per change, and the grid follows the address (table, sort, filters, grouping).
 * Only the server is faked, at `fetch`.
 */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import type { ConnectionInfo } from './connection/types';

const session = vi.hoisted(() => ({
  loadSession: vi.fn<() => ConnectionInfo | null>(() => null),
  saveSession: vi.fn(),
}));
vi.mock('./connection/session', () => session);

import { serializeColumnFilters } from '@standardbeagle/edit-db';
import App from './App';

const CONNECTED: ConnectionInfo = {
  id: 'conn-1', name: 'Test connection', connectionString: '', connectedAt: '2026-01-01T00:00:00.000Z',
  server: 'localhost', database: 'testdb', provider: 'sqlserver',
};

const column = (name: string, paramType: string, dbType: string, isPrimaryKey = false) => ({
  dbName: name, graphQlName: name, paramType, dbType, isPrimaryKey, isIdentity: false, isNullable: false,
  isReadOnly: false, isLargeValue: false, readable: true, writable: true, required: true, inputType: null, metadata: [],
});
const table = (name: string, columns: ReturnType<typeof column>[]) => ({
  schema: 'dbo', dbName: name, graphQlName: name, labelColumn: 'id', primaryKeys: ['id'], isEditable: true,
  allowedActions: ['read', 'create', 'update', 'delete'], metadata: [], columns,
  singleJoins: [], multiJoins: [], manyToManyJoins: [], indexes: [],
});
const SCHEMA = {
  _maxQueryRows: 5000,
  _dbSchema: [
    table('customers', [column('id', 'Int!', 'int', true)]),
    table('orders', [column('id', 'Int!', 'int', true), column('region', 'String!', 'nvarchar'), column('total', 'Int!', 'int')]),
  ],
};

interface Read { query: string; variables: Record<string, unknown> }
let reads: Read[] = [];

function answer(query: string): unknown {
  if (query.includes('_dbSchema')) return SCHEMA;
  if (query.startsWith('query GridGrouping')) return { ordersAggregate: [{ region: 'west', _count: 1 }] };
  if (query.startsWith('query Getorders')) return { orders: { data: [{ id: 7, region: 'west', total: 2 }], total: 1, offset: 0, limit: 50 } };
  if (query.startsWith('query Getcustomers')) return { customers: { data: [{ id: 1 }], total: 1, offset: 0, limit: 50 } };
  return {};
}

const orderReads = () => reads.filter((r) => r.query.startsWith('query Getorders'));
const lastOrderRead = () => orderReads().slice(-1)[0];
const address = () => decodeURIComponent(window.location.pathname + window.location.search);
const back = () => act(async () => { window.history.back(); });
const forward = () => act(async () => { window.history.forward(); });
const tableLink = (name: RegExp) => within(screen.getByRole('navigation', { name: 'Tables' })).getByRole('link', { name });

// jsdom has none of these; the grid and its menus only need them to exist.
class NoopResizeObserver {
  observe() {}
  unobserve() {}
  disconnect() {}
}

beforeEach(() => {
  reads = [];
  session.loadSession.mockReturnValue(CONNECTED);
  window.localStorage.clear();
  Element.prototype.hasPointerCapture ??= () => false;
  Element.prototype.scrollIntoView ??= () => undefined;
  vi.stubGlobal('ResizeObserver', NoopResizeObserver);
  vi.stubGlobal('fetch', vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
    if (!String(input).includes('/graphql')) {
      return Promise.resolve({ ok: false, status: 404, json: () => Promise.resolve({}) } as Response);
    }
    const body = JSON.parse(String(init?.body)) as Read;
    reads.push(body);
    return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve({ data: answer(body.query) }) } as Response);
  }));
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  window.localStorage.clear();
  window.history.replaceState(null, '', '/');
});

async function open(path: string) {
  // A push drops the entries an earlier test left ahead, so history.length counts this test's only.
  window.history.pushState(null, '', path);
  render(<App />);
  await screen.findByRole('navigation', { name: 'Tables' });
}

describe('browser Back and Forward over the grid', () => {
  it('makes one entry per sort, and Back and Forward restore the sort', async () => {
    await open('/orders');
    await waitFor(() => expect(orderReads().length).toBeGreaterThan(0));
    const entries = window.history.length;

    fireEvent.click(await screen.findByTitle(/^Sort by Total/));
    await waitFor(() => expect(address()).toBe('/orders?sort=total:asc'));
    fireEvent.click(screen.getByTitle(/^Sort by Region/));
    await waitFor(() => expect(address()).toBe('/orders?sort=region:asc'));
    await waitFor(() => expect(lastOrderRead().variables.sort).toEqual(['region_asc']));
    expect(window.history.length).toBe(entries + 2);

    reads = [];
    await back();
    await waitFor(() => expect(address()).toBe('/orders?sort=total:asc'));
    await waitFor(() => expect(screen.getByTitle(/^Sort by Total/).closest('th')?.getAttribute('aria-sort')).toBe('ascending'));
    expect(screen.getByTitle(/^Sort by Region/).closest('th')?.getAttribute('aria-sort')).not.toBe('ascending');

    await forward();
    await waitFor(() => expect(screen.getByTitle(/^Sort by Region/).closest('th')?.getAttribute('aria-sort')).toBe('ascending'));
  });

  it('brings a removed filter back', async () => {
    const cf = serializeColumnFilters([{ id: 'region', value: { operator: '_eq', value: 'west' } }]);
    await open(`/orders?cf=${encodeURIComponent(cf)}`);
    const remove = await waitFor(() => {
      const button = document.querySelector<HTMLButtonElement>('[data-chip-remove]');
      if (!button) throw new Error('no chip yet');
      return button;
    });
    const entries = window.history.length;

    fireEvent.click(remove);
    await waitFor(() => expect(address()).toBe('/orders'));
    expect(document.querySelector('[data-chip-remove]')).toBeNull();
    expect(window.history.length).toBe(entries + 1);

    await back();
    await waitFor(() => expect(document.querySelector('[data-chip-remove]')).not.toBeNull());
    expect(address()).toContain('/orders?cf=');
  });

  it('returns to the grouped table it left', async () => {
    await open('/orders?gb=region');
    await screen.findByRole('group', { name: 'Grouped by Region' });
    const entries = window.history.length;

    fireEvent.click(tableLink(/^customers\b/i));
    await waitFor(() => expect(address()).toBe('/customers'));
    expect(window.history.length).toBe(entries + 1);

    await back();
    await screen.findByRole('group', { name: 'Grouped by Region' });
    expect(address()).toBe('/orders?gb=region');
  });

  it('loads the rows when a grid that opened grouped leaves grouping', async () => {
    await open('/orders?gb=region');
    await screen.findByRole('group', { name: 'Grouped by Region' });
    expect(orderReads()).toEqual([]);

    fireEvent.keyDown(screen.getByRole('combobox', { name: 'Group grid by column' }), { key: 'ArrowDown' });
    fireEvent.keyDown(await screen.findByRole('option', { name: 'No grouping' }), { key: 'Enter' });

    await waitFor(() => expect(address()).toBe('/orders'));
    await waitFor(() => expect(orderReads().length).toBeGreaterThan(0));
    await within(screen.getByRole('grid')).findByText('west');
  });
});
