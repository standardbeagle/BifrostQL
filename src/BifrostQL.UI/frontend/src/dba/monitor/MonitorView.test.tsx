// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { DbaMonitorData, DbaSection } from '../types';

const ok = (data: Partial<DbaMonitorData>): DbaSection<DbaMonitorData> =>
  ({ status: 'ok', data: { columns: [], rows: [], counters: {}, ...data }, unavailable: null, partial: [] });
const notApplicable = (sentence: string): DbaSection<DbaMonitorData> =>
  ({ status: 'unavailable', data: null, unavailable: { code: 'notApplicable', sentence, remedy: null, feature: 'monitor' }, partial: [] });

const bridge = vi.hoisted(() => ({
  dbaCapabilities: vi.fn(),
  dbaMonitorSnapshot: vi.fn(),
  dbaSpace: vi.fn(),
  dbaRecordingList: vi.fn(),
  dbaRecordingPoll: vi.fn(),
  dbaPlan: vi.fn(),
}));
vi.mock('../dba-bridge', () => bridge);

const { MonitorView } = await import('./MonitorView');

beforeEach(() => {
  for (const fn of Object.values(bridge)) { fn.mockReset(); }
  bridge.dbaSpace.mockResolvedValue({ status: 'ok', data: { tree: { ref: null, name: 'main', kind: 'database', reservedBytes: 0, usedBytes: 0, fragmentationPct: null, unusedPct: null, children: [] } }, unavailable: null, partial: [] });
});
afterEach(() => { cleanup(); });

describe('MonitorView', () => {
  it('on SQLite samples once: the server tiles explain themselves and the files tile lists the files', async () => {
    bridge.dbaCapabilities.mockResolvedValue({ engine: 'sqlite' });
    // The snapshot lands a tick after the capabilities: the files region already shows
    // "Waiting for the first sample" in between, so the test waits for the files, not the region.
    bridge.dbaMonitorSnapshot.mockImplementation(() => new Promise((resolve) => setTimeout(() => resolve({
      sampledAt: '2026-12-09T10:00:00Z',
      sections: {
        throughput: notApplicable('Not applicable: SQLite runs inside bifrostui, so there is no server to watch.'),
        waits: notApplicable('Not applicable: SQLite has no wait statistics; it runs inside bifrostui.'),
        sessions: notApplicable('Not applicable: SQLite has no server sessions; only bifrostui uses this file.'),
        io: ok({
          columns: [{ key: 'database', label: 'Database', unit: 'text', estimated: null }, { key: 'sizeBytes', label: 'Size', unit: 'bytes', estimated: null }],
          rows: [{ ref: null, values: { key: 'main', database: 'main', sizeBytes: 3 * 1024 * 1024 } }],
        }),
      },
    }), 20)));
    render(<MonitorView />);
    const files = await screen.findByRole('region', { name: 'Database files' });
    expect(await within(files).findByText('3.00 MiB')).toBeTruthy();
    expect(within(screen.getByRole('region', { name: 'Sessions' })).getByRole('note').textContent).toContain('no server sessions');
    expect(screen.queryByRole('alert')).toBeNull();
    expect(screen.queryByLabelText('Refresh every')).toBeNull();
    expect(bridge.dbaMonitorSnapshot).toHaveBeenCalledTimes(1);
  });

  it('draws the blocking chain with its head blocker and a deadlock ring', async () => {
    bridge.dbaCapabilities.mockResolvedValue({ engine: 'sqlserver' });
    bridge.dbaMonitorSnapshot.mockResolvedValue({
      sampledAt: '2026-12-09T10:00:00Z',
      sections: {
        blocking: ok({
          counters: { blocked: 2, headBlockers: 1, deadlock: 1 },
          rows: [
            { ref: null, values: { sessionId: '52', blockedBy: null, depth: 0, head: true, headBlocker: '52', inCycle: false, blockedCount: 1, login: 'app', state: 'idle in transaction', statement: 'UPDATE orders SET status = @s WHERE id = @id' } },
            { ref: null, values: { sessionId: '60', blockedBy: '52', depth: 1, head: false, headBlocker: '52', inCycle: false, blockedCount: 0, waitType: 'LCK_M_X', waitMs: 4200 } },
          ],
        }),
      },
    });
    render(<MonitorView />);
    const tile = await screen.findByRole('region', { name: 'Blocking chain' });
    const items = await within(tile).findAllByRole('listitem');
    expect(items[0].textContent).toContain('Head blocker session 52');
    expect(items[0].textContent).toContain('UPDATE orders');
    expect(items[1].textContent).toContain('Waits: session 60 (blocked by 52)');
    expect(items[1].textContent).toContain('LCK_M_X · 4.2 s');
    expect(within(tile).getByRole('status').textContent).toContain('Deadlock in progress');
  });

  it('polls until paused and shows the interval it polls at', async () => {
    bridge.dbaCapabilities.mockResolvedValue({ engine: 'postgres' });
    bridge.dbaMonitorSnapshot.mockResolvedValue({ sampledAt: '2026-12-09T10:00:00Z', sections: { throughput: ok({ counters: { transactionsTotal: 10 } }) } });
    render(<MonitorView />);
    await screen.findByText(/Live, every 2 s/);
    fireEvent.click(screen.getByRole('button', { name: 'Pause' }));
    expect(await screen.findByText('Paused.')).toBeTruthy();
    const calls = bridge.dbaMonitorSnapshot.mock.calls.length;
    expect(bridge.dbaMonitorSnapshot.mock.calls[0][0]).toEqual({ include: ['throughput', 'cache', 'waits', 'sessions', 'blocking', 'io', 'running'] });
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(bridge.dbaMonitorSnapshot.mock.calls.length).toBe(calls);
  });
});
