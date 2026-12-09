// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';

const notImplemented = (feature: string) => ({
  status: 'unavailable',
  data: null,
  unavailable: { code: 'notImplemented', sentence: 'This view is not implemented yet for this database engine.', remedy: null, feature },
  partial: [],
});

const calls: string[] = [];
vi.mock('./dba-bridge', () => {
  const track = <V,>(kind: string, value: V) => () => { calls.push(kind); return Promise.resolve(value); };
  return {
    dbaTreeChildren: track('tree', notImplemented('tree')),
    dbaIndexHealth: track('indexHealth', { physical: notImplemented('indexHealth'), usage: notImplemented('indexUsage'), overlap: notImplemented('indexHealth'), countersSince: null, columns: [] }),
    dbaTopQueries: track('topQueries', notImplemented('topQueries')),
    dbaCapabilities: track('capabilities', { recording: { serverCapture: notImplemented('recording'), mysqlHistoryLongLeftOn: null } }),
    // The Recording view also asks whether a recording is already running (not a data read).
    dbaRecordingList: () => Promise.resolve({ recordings: [] }),
    dbaIndexSuggestions: track('advisor', notImplemented('advisor')),
    dbaMonitorSnapshot: track('monitor', { sampledAt: '2026-12-09T10:00:00Z', sections: { waits: notImplemented('monitor') } }),
    dbaSpace: track('space', notImplemented('space')),
  };
});

const { DbaPane, DBA_TABS } = await import('./DbaPane');

afterEach(() => {
  cleanup();
  calls.length = 0;
});

describe('DbaPane', () => {
  it('lists every view as a tab and asks only the open view for data', async () => {
    render(<DbaPane />);
    expect(screen.getAllByRole('tab').map((t) => t.textContent)).toEqual(DBA_TABS.map(([, label]) => label));
    await screen.findByRole('note');
    expect(calls).toEqual(['tree']);
  });

  it('renders each view on its tab, keeping the ones already shown mounted but hidden', async () => {
    render(<DbaPane />);
    for (const [, label] of DBA_TABS) {
      fireEvent.click(screen.getByRole('tab', { name: label }));
      const panel = screen.getByRole('tabpanel', { name: label });
      await waitFor(() => expect(panel.querySelector('[role="note"]')).not.toBeNull());
      expect(screen.getAllByRole('tabpanel')).toHaveLength(1);
    }
    // The monitor asks for capabilities (its engine), then polls and loads its first flow
    // diagram (space) in effect order, so its three calls are compared as a set.
    expect(calls.slice(0, 5)).toEqual(['tree', 'indexHealth', 'topQueries', 'capabilities', 'advisor']);
    await waitFor(() => expect([...calls.slice(5)].sort()).toEqual(['capabilities', 'monitor', 'space']));
    expect(document.querySelectorAll('[role="tabpanel"]')).toHaveLength(DBA_TABS.length);
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('moves between tabs with the arrow keys, Home and End (roving tabindex)', () => {
    render(<DbaPane />);
    const tablist = screen.getByRole('tablist');
    fireEvent.keyDown(tablist, { key: 'ArrowRight' });
    expect(screen.getByRole('tab', { name: 'Index health' }).getAttribute('aria-selected')).toBe('true');
    expect(document.activeElement).toBe(screen.getByRole('tab', { name: 'Index health' }));
    fireEvent.keyDown(tablist, { key: 'End' });
    expect(screen.getByRole('tab', { name: 'Data issues' }).getAttribute('tabindex')).toBe('0');
    fireEvent.keyDown(tablist, { key: 'ArrowRight' });
    expect(screen.getByRole('tab', { name: 'Explorer' }).getAttribute('aria-selected')).toBe('true');
    fireEvent.keyDown(tablist, { key: 'ArrowLeft' });
    expect(screen.getByRole('tab', { name: 'Data issues' }).getAttribute('aria-selected')).toBe('true');
    expect(screen.getByRole('tab', { name: 'Explorer' }).getAttribute('tabindex')).toBe('-1');
  });
});
