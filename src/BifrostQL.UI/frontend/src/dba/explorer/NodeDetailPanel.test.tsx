// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { DbaNode, DbaNodeMetrics, DbaSection } from '../types';

const metrics: DbaNodeMetrics = {
  rows: null, rowsEstimated: false, reservedBytes: null, usedBytes: null, dataBytes: null, indexBytes: null, lobBytes: null,
  freeBytes: null, fragmentationPct: null, compression: null, lastUsed: null,
};
const table = (id: string, name: string): DbaNode => ({ ref: { kind: 'table', id }, name, hasChildren: true, metrics, badges: [], disabledReason: null });
const ok = <V,>(data: V): DbaSection<V> => ({ status: 'ok', data, unavailable: null, partial: [] });

const detail = vi.fn((req: { node: { id: string } }) => Promise.resolve(ok({
  properties: [{ label: 'Rows (estimate)', value: req.node.id === 'pg:measurement' ? '20000' : '12', unit: 'count' as const }],
  ddl: null,
  openTable: { schema: 'public', name: req.node.id === 'pg:measurement' ? 'measurement' : 'employee' },
  children: [],
})));
const ddl = vi.fn((qualified: string) => Promise.resolve({ ddl: `CREATE TABLE ${qualified} (...)` }));

vi.mock('../dba-bridge', () => ({
  dbaNodeDetail: (req: { node: { id: string } }) => detail(req),
  dbaExactCount: () => Promise.resolve(ok({ rows: 0, elapsedMs: 1 })),
}));
vi.mock('../../lib/file-bridge', () => ({ getTableDdl: (q: string) => ddl(q) }));
vi.mock('../../lib/builder-bridge', () => ({ getBuilderSchema: () => Promise.resolve({ tables: [] }) }));

const { NodeDetailPanel } = await import('./NodeDetailPanel');

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

describe('NodeDetailPanel', () => {
  it("drops the previous table's DDL and properties when another table is selected (H-03)", async () => {
    const { rerender } = render(<NodeDetailPanel node={table('pg:measurement', 'measurement')} />);
    fireEvent.click(await screen.findByRole('button', { name: 'Show DDL' }));
    expect(await screen.findByText('CREATE TABLE public.measurement (...)')).toBeTruthy();

    rerender(<NodeDetailPanel node={table('pg:employee', 'employee')} />);
    // The new table's details arrive; its definition is not loaded yet, so it offers Show DDL.
    expect(await screen.findByText('12')).toBeTruthy();
    expect(screen.queryByText('CREATE TABLE public.measurement (...)')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Show DDL' }));
    expect(await screen.findByText('CREATE TABLE public.employee (...)')).toBeTruthy();
  });

  it("never shows the previous node's properties under the new node's title while its details load", async () => {
    const { rerender } = render(<NodeDetailPanel node={table('pg:measurement', 'measurement')} />);
    expect(await screen.findByText('20,000')).toBeTruthy();
    let release: (() => void) | undefined;
    detail.mockImplementationOnce((req) => new Promise((resolve) => {
      release = () => resolve(ok({ properties: [{ label: 'Rows (estimate)', value: '12', unit: 'count' as const }], ddl: null, openTable: { schema: 'public', name: req.node.id }, children: [] }));
    }));
    rerender(<NodeDetailPanel node={table('pg:employee', 'employee')} />);
    expect(screen.queryByText('20,000')).toBeNull();
    release?.();
    expect(await screen.findByText('12')).toBeTruthy();
  });
});
