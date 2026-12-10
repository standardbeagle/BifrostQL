// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { DbaIndexSuggestions, DbaNodeRef, DbaSection } from '../types';

const suggestions = vi.fn();
const preview = vi.fn();
const recordings = vi.fn();
const apply = vi.fn();
vi.mock('../dba-bridge', () => ({
  dbaIndexSuggestions: (...args: unknown[]) => suggestions(...args),
  dbaDdlPreview: (...args: unknown[]) => preview(...args),
  dbaRecordingList: (...args: unknown[]) => recordings(...args),
  dbaDdlApply: (...args: unknown[]) => apply(...args),
}));

const { AdvisorView } = await import('./AdvisorView');

const table: DbaNodeRef = { kind: 'table', id: 'sqlite:smain:torders' };
const result: DbaIndexSuggestions = {
  suggestions: [
    {
      id: 'sg_0123456789abcdef',
      level: 3,
      table,
      tableName: 'main.orders',
      keyColumns: [{ column: 'customer_id', desc: false }, { column: 'created_at', desc: true }],
      includeColumns: ['total'],
      filter: null,
      unique: false,
      basis: 'workload',
      benefit: { score: 1, readsSavedPerHour: null, costBefore: null, costAfter: null, queries: ['q1'] },
      cost: { estSizeBytes: 2048, writeAmplificationPerHour: null, buildClass: 'seconds' },
      supersedes: [],
      ddlPreviewable: true,
      indexName: 'ix_orders_customer_id_created_at_cov',
      rationale: ['Covering: the statements read every column they need from the index.'],
      keyOnly: false,
      readsSaved: 5120.5,
      extraWrites: 12.25,
    },
  ],
  dropCandidates: [{ index: { kind: 'index', id: 'sqlite:smain:torders:iix_old' }, indexName: 'ix_old', reason: 'superseded', supersededBy: 'ix_orders_customer_id_created_at_cov' }],
  notes: ['created_at alone would cost more in writes than it saves.'],
  summary: {
    readMostly: true,
    readMostlyReason: 'Read-mostly is on: writes are 0.4% of the workload.',
    statementsAnalyzed: 6,
    statementsServed: 4,
    statementsAlreadyServed: 1,
    writeShare: 0.004,
    totalSizeBytes: 2048,
    tablesBytes: 8192,
    readsSaved: 5120.5,
    extraWrites: 12.25,
  },
};
const ok = (data: DbaIndexSuggestions): DbaSection<DbaIndexSuggestions> => ({ status: 'ok', data, unavailable: null, partial: [] });
const okPreview = <V,>(data: V): DbaSection<V> => ({ status: 'ok', data, unavailable: null, partial: [] });
const ddl = (canApply: boolean) => ({
  previewToken: 'tok',
  statements: ['CREATE INDEX "main"."ix_orders_customer_id_created_at_cov" ON "orders" ("customer_id", "created_at" DESC, "total")'],
  runsInTransaction: true,
  warnings: [],
  canApply,
  cannotApplyReason: canApply ? null : 'This connection is read-only.',
  estimate: { sizeBytes: 2048, buildClass: 'seconds' },
});

beforeEach(() => {
  suggestions.mockReset();
  preview.mockReset();
  recordings.mockReset();
  apply.mockReset();
  suggestions.mockResolvedValue(ok(result));
  recordings.mockResolvedValue({ recordings: [{ recordingId: 'rec_1', state: 'stopped', startedAt: '2026-12-09T10:00:00Z', eventCount: 12 }] });
});
afterEach(cleanup);

describe('AdvisorView', () => {
  it('asks for the covering set from top queries on open and shows keys, covered columns and the trade-off', async () => {
    render(<AdvisorView />);
    const row = (await screen.findByText('ix_orders_customer_id_created_at_cov')).closest('tr')!;
    expect(suggestions).toHaveBeenCalledWith({ level: 3, topQueries: true }, expect.anything());
    expect(within(row).getByText('customer_id, created_at DESC')).toBeTruthy();
    expect(within(row).getByText('total')).toBeTruthy();
    const tradeOff = screen.getByRole('region', { name: 'Trade-off' });
    expect(tradeOff.textContent).toContain('Read-mostly is on');
    expect(tradeOff.textContent).toContain('25% of the tables');
    expect(screen.getByRole('list', { name: 'Advisor notes' }).textContent).toContain('cost more in writes');
    // The recordings are listed only when the user goes to choose one.
    expect(recordings).not.toHaveBeenCalled();
  });

  it('sends the chosen level, recording and read-mostly answer when Analyze is pressed', async () => {
    render(<AdvisorView />);
    await screen.findByText('ix_orders_customer_id_created_at_cov');
    fireEvent.click(screen.getByRole('radio', { name: 'From the workload' }));
    const source = screen.getByRole('combobox', { name: 'Statements from' });
    fireEvent.focus(source);
    await screen.findByRole('option', { name: /Recording .*12 events/ });
    fireEvent.change(source, { target: { value: 'rec_1' } });
    fireEvent.change(screen.getByRole('combobox', { name: 'Read-mostly' }), { target: { value: 'off' } });
    fireEvent.click(screen.getByRole('button', { name: 'Analyze' }));
    await waitFor(() => expect(suggestions).toHaveBeenCalledTimes(2));
    expect(suggestions.mock.calls[1][0]).toEqual({ level: 2, recordingId: 'rec_1', readMostly: false });
  });

  it('previews CREATE INDEX by suggestion id only, and a read-only login gets an aria-disabled Apply', async () => {
    preview.mockResolvedValue(okPreview(ddl(false)));
    render(<AdvisorView />);
    fireEvent.click(await screen.findByRole('button', { name: 'Preview CREATE INDEX ix_orders_customer_id_created_at_cov' }));
    const dialog = await screen.findByRole('dialog');
    expect(preview).toHaveBeenCalledWith({ action: 'create-index', target: table, suggestionId: 'sg_0123456789abcdef' });
    expect(within(dialog).getByLabelText('Statements to run').textContent).toContain('CREATE INDEX "main"."ix_orders_customer_id_created_at_cov"');
    const applyButton = within(dialog).getByRole('button', { name: 'Create index' });
    expect(applyButton.getAttribute('aria-disabled')).toBe('true');
    expect(dialog.textContent).toContain('This connection is read-only.');
  });

  it('previews a superseded index drop as a destructive change', async () => {
    preview.mockResolvedValue(okPreview({ ...ddl(true), statements: ['DROP INDEX "main"."ix_old"'] }));
    render(<AdvisorView />);
    const drops = await screen.findByRole('region', { name: 'Indexes you could drop' });
    expect(drops.textContent).toContain('is a prefix of ix_orders_customer_id_created_at_cov');
    fireEvent.click(within(drops).getByRole('button', { name: 'Preview DROP INDEX ix_old' }));
    await screen.findByRole('dialog');
    expect(preview).toHaveBeenCalledWith({ action: 'drop-index', target: { kind: 'index', id: 'sqlite:smain:torders:iix_old' } });
    expect(screen.getByRole('button', { name: 'Drop index' })).toBeTruthy();
  });

  it('reports a failed preview as an alert and keeps the suggestions', async () => {
    preview.mockRejectedValue(new Error('The table changed since this advice was made.'));
    render(<AdvisorView />);
    fireEvent.click(await screen.findByRole('button', { name: /Preview CREATE INDEX/ }));
    expect((await screen.findByRole('alert')).textContent).toContain('The table changed');
    expect(screen.getByText('ix_orders_customer_id_created_at_cov')).toBeTruthy();
  });

  it('says when a stopped build left an INVALID index and offers its drop', async () => {
    const left: DbaNodeRef = { kind: 'index', id: 'pg:d5:r10:i99' };
    const message = 'The build was cancelled and left the index ix_orders_customer_id_created_at_cov INVALID: it is kept up to date on every write and never used. Drop it, then build it again.';
    preview.mockResolvedValueOnce(okPreview(ddl(true))).mockResolvedValueOnce(okPreview({ ...ddl(true), statements: ['DROP INDEX CONCURRENTLY "public"."ix_orders_customer_id_created_at_cov"'] }));
    apply.mockResolvedValue({ elapsedMs: 40, messages: [message], leftInvalid: left });
    render(<AdvisorView />);
    fireEvent.click(await screen.findByRole('button', { name: /Preview CREATE INDEX/ }));
    fireEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Create index' }));

    const alert = await screen.findByRole('alert');
    expect(alert.textContent).toContain(message);
    expect(screen.queryByText(/done in/)).toBeNull();
    fireEvent.click(within(alert).getByRole('button', { name: 'Preview drop of the invalid index' }));
    await waitFor(() => expect(preview).toHaveBeenLastCalledWith({ action: 'drop-index', target: left }));
    expect(await screen.findByRole('button', { name: 'Drop index' })).toBeTruthy();
  });
});
