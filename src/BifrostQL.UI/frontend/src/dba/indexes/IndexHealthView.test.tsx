// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { DbaIndexHealthResponse } from '../types';
import indexCss from './index-health.css?raw';

const indexHealth = vi.fn();
const ddlPreview = vi.fn();
const ddlApply = vi.fn();
vi.mock('../dba-bridge', () => ({
  dbaIndexHealth: (...args: unknown[]) => indexHealth(...args),
  dbaDdlPreview: (...args: unknown[]) => ddlPreview(...args),
  dbaDdlApply: (...args: unknown[]) => ddlApply(...args),
}));

const { IndexHealthView } = await import('./IndexHealthView');

const ok = <V,>(data: V) => ({ status: 'ok' as const, data, unavailable: null, partial: [] });
const ref = { kind: 'index' as const, id: 'sqlite:smain:torders:iix' };

const answer = (): DbaIndexHealthResponse => ({
  physical: ok({
    rows: [{
      ref,
      values: {
        indexKey: ref.id, tableId: 'sqlite:smain:torders', index: 'ix_orders_customer', table: 'main.orders', type: 'INDEX',
        pages: 1200, sizeBytes: 4915200, fragmentationPct: 61.5, densityPct: 52, recommendedAction: 'reindex',
        recommendation: 'Reindex: 61.5 % fragmented', actions: 'reindex,analyze', badges: 'duplicate',
      },
    }],
    truncated: false,
  }),
  usage: {
    status: 'unavailable', data: null, partial: [],
    unavailable: { code: 'notApplicable', sentence: 'SQLite keeps no usage counters.', remedy: null, feature: 'indexUsage' },
  },
  overlap: ok([{
    kind: 'exact-duplicate', table: { kind: 'table', id: 'sqlite:smain:torders' },
    indexes: [ref, { kind: 'index', id: 'sqlite:smain:torders:iother' }], indexNames: ['ix_orders_customer', 'ix_other'],
    suggestion: 'ix_orders_customer duplicates ix_other: drop it.',
  }]),
  countersSince: null,
  columns: [
    { key: 'index', label: 'Index', unit: 'text', estimated: null },
    { key: 'pages', label: 'Pages', unit: 'count', estimated: null },
    { key: 'fragmentationPct', label: 'Fragmentation', unit: 'pct', estimated: null },
    { key: 'densityPct', label: 'Page density', unit: 'pct', estimated: null },
    { key: 'recommendation', label: 'Recommendation', unit: 'text', estimated: null },
  ],
});

beforeEach(() => {
  indexHealth.mockReset();
  ddlPreview.mockReset();
  ddlApply.mockReset();
});
afterEach(cleanup);

describe('IndexHealthView', () => {
  it('scans quick on open and lists each index with its measures, badges and the usage note', async () => {
    indexHealth.mockResolvedValue(answer());
    render(<IndexHealthView />);
    const table = await screen.findByRole('region', { name: 'Indexes' });
    const row = within(table).getByRole('row', { name: /ix_orders_customer/ });
    expect(row.textContent).toContain('61.5 %');
    expect(row.textContent).toContain('Reindex: 61.5 % fragmented');
    expect(row.textContent).toContain('duplicate');
    expect(indexHealth).toHaveBeenCalledWith({ mode: 'quick' }, expect.anything());
    expect(screen.getByRole('note').textContent).toContain('SQLite keeps no usage counters.');
    expect(screen.queryByRole('alert')).toBeNull();
    expect(screen.getByText('ix_orders_customer duplicates ix_other: drop it.')).toBeTruthy();
  });

  it('wraps the text columns and keeps Maintenance in view, so the table fits its pane (H-15)', async () => {
    indexHealth.mockResolvedValue(answer());
    render(<IndexHealthView />);
    const table = await screen.findByRole('region', { name: 'Indexes' });
    const row = within(table).getByRole('row', { name: /ix_orders_customer/ });
    const recommendation = within(row).getByText('Reindex: 61.5 % fragmented');
    expect(recommendation.className).toBe('dba-indexes__text');
    expect(within(table).getByRole('columnheader', { name: 'Maintenance' }).className).toBe('dba-indexes__actions');
    const css = indexCss.replace(/\/\*[\s\S]*?\*\//g, '');
    expect(css).toMatch(/\.dba-indexes__table td\.dba-indexes__text\s*\{[^}]*white-space:\s*normal[^}]*max-width:\s*22rem/);
    expect(css).toMatch(/\.dba-indexes__table \.dba-indexes__actions\s*\{[^}]*position:\s*sticky[^}]*right:\s*0/);
  });

  it('keeps the Maintenance cell a table cell, so it covers a tall row to its full height', () => {
    // As a flex box the cell was as high as its buttons, and the text scrolled under it showed below them.
    const css = indexCss.replace(/\/\*[\s\S]*?\*\//g, '');
    for (const [, selector, body] of css.matchAll(/([^{}]+)\{([^{}]*)\}/g))
      if (/\.dba-indexes__actions\s*$/.test(selector.trim())) expect(body).not.toMatch(/display:/);
  });

  it('previews the suggested action for a row and applies it through the token dialog', async () => {
    indexHealth.mockResolvedValue(answer());
    ddlPreview.mockResolvedValue(ok({
      previewToken: 't1', statements: ['REINDEX "main"."ix_orders_customer"'], runsInTransaction: true, warnings: [],
      canApply: true, cannotApplyReason: null, estimate: { sizeBytes: null, buildClass: 'seconds' },
    }));
    ddlApply.mockResolvedValue({ elapsedMs: 42, messages: [], leftInvalid: null });
    render(<IndexHealthView />);

    fireEvent.click(await screen.findByRole('button', { name: 'Preview reindex of ix_orders_customer' }));
    await waitFor(() => expect(ddlPreview).toHaveBeenCalledWith({ action: 'reindex', target: ref }));
    expect((await screen.findByLabelText('Statements to run')).textContent).toBe('REINDEX "main"."ix_orders_customer";');
    fireEvent.click(screen.getByRole('button', { name: 'Reindex ix_orders_customer' }));
    expect(await screen.findByText('Reindex ix_orders_customer finished in 42 ms.')).toBeTruthy();
    expect(ddlApply).toHaveBeenCalledWith({ previewToken: 't1' });
    await waitFor(() => expect(indexHealth).toHaveBeenCalledTimes(2));
  });

  it('shows a refusal from the host as a note, not an error', async () => {
    indexHealth.mockResolvedValue(answer());
    ddlPreview.mockResolvedValue({
      status: 'unavailable', data: null, partial: [],
      unavailable: { code: 'notApplicable', sentence: 'Reorganize is not a maintenance action on this database engine.', remedy: null, feature: 'maintenance' },
    });
    render(<IndexHealthView />);
    const select = await screen.findByLabelText('Maintenance for ix_orders_customer');
    fireEvent.change(select, { target: { value: 'analyze' } });
    fireEvent.click(screen.getByRole('button', { name: 'Preview analyze of ix_orders_customer' }));
    expect(await screen.findByText('Reorganize is not a maintenance action on this database engine.')).toBeTruthy();
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('asks before a detailed scan, naming how much it reads', async () => {
    indexHealth.mockResolvedValue(answer());
    render(<IndexHealthView />);
    await screen.findByRole('region', { name: 'Indexes' });
    fireEvent.click(screen.getByRole('radio', { name: 'Detailed' }));
    fireEvent.click(screen.getByRole('button', { name: 'Scan' }));
    const dialog = await screen.findByRole('dialog');
    expect(dialog.textContent).toContain('4.69 MiB of indexes (1,200 pages)');
    fireEvent.click(within(dialog).getByRole('button', { name: 'Scan every page' }));
    await waitFor(() => expect(indexHealth).toHaveBeenLastCalledWith({ mode: 'detailed' }, expect.anything()));
  });
});
