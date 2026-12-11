// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { DbaQueryDetail, DbaSection, DbaTopQueries } from '../types';
import { formatStat } from './format';

const top = vi.fn();
const detail = vi.fn();
const plan = vi.fn();
vi.mock('../dba-bridge', () => ({
  dbaTopQueries: (...args: unknown[]) => top(...args),
  dbaQueryDetail: (...args: unknown[]) => detail(...args),
  dbaPlan: (...args: unknown[]) => plan(...args),
}));

const { QueriesView } = await import('./QueriesView');

const ok = <V,>(data: V): DbaSection<V> => ({ status: 'ok', data, partial: [], unavailable: null });

const topQueries = (over: Partial<DbaTopQueries> = {}): DbaTopQueries => ({
  rows: [
    { queryRef: 'mq:AA', textPreview: 'SELECT * FROM orders WHERE status = @p', database: 'shop', values: { executions: 1200, durationMs: 98_000 } },
    { queryRef: 'mq:BB', textPreview: 'UPDATE customers SET name = @p', database: 'shop', values: { executions: 3, durationMs: 400 } },
  ],
  columns: [
    { key: 'executions', label: 'Executions', unit: 'count', estimated: null },
    { key: 'durationMs', label: 'Duration', unit: 'ms', estimated: null },
  ],
  since: null,
  truncated: true,
  source: 'querystore',
  sources: [{ key: 'cache', label: 'Plan cache' }, { key: 'querystore', label: 'Query Store' }, { key: 'recording', label: 'A recording' }],
  orders: [{ key: 'duration', label: 'Duration' }, { key: 'cpu', label: 'CPU time' }],
  ...over,
});

const queryDetail: DbaQueryDetail = {
  text: 'SELECT * FROM orders WHERE status = @p',
  stats: { executions: 1200, durationMs: 98_000 },
  statColumns: [
    { key: 'executions', label: 'Executions', unit: 'count', estimated: null },
    { key: 'durationMs', label: 'Duration', unit: 'ms', estimated: null },
  ],
  plans: [{ planRef: 'mqp:P1', label: 'Plan 7', forced: true }],
  runtimeSeries: [{ planRef: 'mqp:P1', metric: 'avgDurationMs', points: [{ at: '2026-12-09T10:00:00Z', value: 20 }, { at: '2026-12-09T11:00:00Z', value: 80 }] }],
};

// Braces: a function returned from beforeEach is run as its teardown, and mockReset returns the mock.
beforeEach(() => {
  top.mockReset();
  detail.mockReset();
  plan.mockReset();
});
afterEach(cleanup);

describe('QueriesView', () => {
  it('lists the engine-named sources and orders and the statements with formatted statistics', async () => {
    top.mockResolvedValue(ok(topQueries()));
    render(<QueriesView />);

    const table = await screen.findByRole('table', { name: 'Top queries' });
    const rows = within(table).getAllByRole('row');
    expect(rows).toHaveLength(3);
    expect(rows[1].textContent).toContain('1,200');
    expect(rows[1].textContent).toContain('1.6 min');
    const source = screen.getByLabelText('Source') as HTMLSelectElement;
    expect([...source.options].map((o) => o.text)).toEqual(['Plan cache', 'Query Store', 'A recording']);
    expect(source.value).toBe('querystore');
    expect([...(screen.getByLabelText('Order by') as HTMLSelectElement).options].map((o) => o.text)).toEqual(['Duration', 'CPU time']);
    expect(screen.getByText(/Showing the top 2/)).toBeTruthy();
    // Query Store answered, so its window picker is offered.
    expect(screen.getByLabelText('Window')).toBeTruthy();
  });

  it('asks again with the chosen order and per-execution averaging', async () => {
    top.mockResolvedValue(ok(topQueries()));
    render(<QueriesView />);
    await screen.findByRole('table', { name: 'Top queries' });

    fireEvent.change(screen.getByLabelText('Order by'), { target: { value: 'cpu' } });
    await waitFor(() => expect(top).toHaveBeenLastCalledWith(expect.objectContaining({ orderBy: 'cpu', perExecution: false }), expect.anything()));
    fireEvent.click(screen.getByLabelText('Per execution'));
    await waitFor(() => expect(top).toHaveBeenLastCalledWith(expect.objectContaining({ orderBy: 'cpu', perExecution: true }), expect.anything()));
  });

  it('opens a statement\'s detail, its runtime series and its stored plan', async () => {
    top.mockResolvedValue(ok(topQueries()));
    detail.mockResolvedValue(ok(queryDetail));
    plan.mockReturnValue(new Promise(() => {}));
    render(<QueriesView />);

    fireEvent.click(await screen.findByRole('button', { name: 'SELECT * FROM orders WHERE status = @p' }));
    const panel = await screen.findByRole('region', { name: 'Selected statement' });
    await waitFor(() => expect(within(panel).getByLabelText('Statement text').textContent).toBe(queryDetail.text));
    expect(detail).toHaveBeenCalledWith({ queryRef: 'mq:AA' }, expect.anything());
    expect(panel.textContent).toContain('Plan 7 (forced)');
    expect(within(panel).getByRole('img').getAttribute('aria-label')).toBe('Average duration over 2 intervals: from 20 ms to 80 ms, peak 80 ms');

    fireEvent.click(within(panel).getByRole('button', { name: 'Open plan' }));
    expect(await screen.findByRole('dialog', { name: 'Plan: Plan 7' })).toBeTruthy();
    expect(plan).toHaveBeenCalledWith({ planRef: 'mqp:P1' }, expect.anything());
  });

  it('shows the unavailable card in place of the table', async () => {
    top.mockResolvedValue({
      status: 'unavailable',
      data: null,
      partial: [],
      unavailable: { code: 'extensionMissing', sentence: 'pg_stat_statements is not loaded.', remedy: "shared_preload_libraries = 'pg_stat_statements'", feature: 'topQueries' },
    });
    render(<QueriesView />);
    const note = await screen.findByRole('note');
    expect(note.textContent).toContain('pg_stat_statements is not loaded.');
    expect(screen.queryByRole('table')).toBeNull();
  });
});

describe('formatStat', () => {
  it('formats each unit', () => {
    expect(formatStat(null, 'ms')).toBe('');
    expect(formatStat(12.345, 'ms')).toBe('12.35 ms');
    expect(formatStat(1500, 'ms')).toBe('1.50 s');
    expect(formatStat(2500, 'µs')).toBe('2.5 ms');
    expect(formatStat(2048, 'bytes')).toBe('2.00 KiB');
    expect(formatStat(99.5, 'pct')).toBe('99.5%');
    expect(formatStat(true, 'count')).toBe('Yes');
  });
});
