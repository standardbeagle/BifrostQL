// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import { installFlowMeasurement } from '../../erd/flow-test-env';
import { PaneActiveScope } from '../../PaneDeck';
import type { DbaCapturedStatement, DbaRecordingPollResponse } from '../types';

const ok = { status: 'ok', data: {}, unavailable: null, partial: [] };

function ev(seq: number, over: Partial<DbaCapturedStatement> = {}): DbaCapturedStatement {
  return {
    seq, at: '2026-12-09T10:00:00Z', source: 'server', durationUs: 1500, text: `SELECT ${seq}`, textTruncated: false, cpuUs: null,
    logicalReads: null, physicalReads: null, writes: null, rows: null, database: 'shop', user: null, app: null, sessionId: null,
    fingerprint: `f:${seq}`, graphQlPath: null, error: null, sampled: null, correlatedSeq: null, rowsExamined: null, noIndexUsed: null, ...over,
  };
}

const poll = (events: DbaCapturedStatement[], state: 'running' | 'stopped' = 'running'): DbaRecordingPollResponse => ({
  events, aggregates: [], nextSeq: events.length ? events[events.length - 1].seq : 0, state, stopReason: state === 'stopped' ? 'lease' : null, dropped: 0, warnings: [],
});

const { bridge, store } = vi.hoisted(() => ({
  bridge: {
    dbaCapabilities: vi.fn(),
    dbaRecordingList: vi.fn(),
    dbaRecordingStart: vi.fn(),
    dbaRecordingPoll: vi.fn(),
    dbaRecordingStop: vi.fn(),
    dbaDdlPreview: vi.fn(),
    dbaDdlApply: vi.fn(),
    dbaPlan: vi.fn(),
  },
  store: { list: vi.fn(), put: vi.fn(), get: vi.fn(), remove: vi.fn() },
}));
vi.mock('../dba-bridge', () => bridge);
// The plan viewer draws with @xyflow/react, which measures nodes (jsdom has no layout).
beforeAll(() => { installFlowMeasurement(); });

vi.mock('./recording-store', async (importOriginal) => {
  const actual = await importOriginal<typeof import('./recording-store')>();
  return { ...actual, recordingStore: store };
});

const { RecordingView, POLL_INTERVAL_MS } = await import('./RecordingView');

/** A saved recording as the saved-objects endpoint returns it. */
function savedObject(id: string, name: string, version = 1) {
  return {
    id, type: 'query', name, version,
    definition: { kind: 'bifrost.dba-recording', version: 1, startedAt: '2026-12-09T10:00:00Z', stoppedAt: null, engine: 'sqlserver', totalEvents: 1, events: [ev(1)], aggregates: [] },
  };
}

function caps(engine: string, leftOn: boolean | null = null) {
  return { engine, version: '', edition: null, features: {}, canWriteDdl: 'yes', readOnlyReason: null, recording: { serverCapture: ok, mysqlHistoryLongLeftOn: leftOn } };
}

beforeEach(() => {
  for (const fn of Object.values(bridge)) fn.mockReset();
  for (const fn of Object.values(store)) fn.mockReset();
  bridge.dbaCapabilities.mockResolvedValue(caps('sqlserver'));
  bridge.dbaRecordingList.mockResolvedValue({ recordings: [] });
  bridge.dbaRecordingStart.mockResolvedValue({ recordingId: 'r1', serverCapture: ok, startedAt: '2026-12-09T10:00:00Z' });
  bridge.dbaRecordingStop.mockResolvedValue({ stopped: true, cleanup: 'dropped', cleanupDetail: null });
  store.list.mockResolvedValue([]);
});

afterEach(() => {
  cleanup();
  vi.useRealTimers();
});

describe('RecordingView', () => {
  it('starts with the form values, shows own statements merged with the server measurement, and stops', async () => {
    bridge.dbaRecordingPoll
      .mockResolvedValueOnce(poll([
        ev(1, { source: 'api', text: 'SELECT id FROM orders', graphQlPath: 'orders', correlatedSeq: 2, durationUs: 9000 }),
        ev(2, { text: "exec sp_executesql N'SELECT id FROM orders'", correlatedSeq: 1, durationUs: 4000, logicalReads: 7 }),
        ev(3, { text: 'UPDATE stock SET n = n - 1', app: 'billing-worker' }),
      ]))
      .mockResolvedValue(poll([]));
    render(<RecordingView />);
    await screen.findByRole('button', { name: 'Start recording' });
    fireEvent.change(screen.getByLabelText('Slower than (ms)'), { target: { value: '25' } });
    fireEvent.change(screen.getByLabelText('Databases'), { target: { value: 'all' } });
    fireEvent.click(screen.getByRole('button', { name: 'Start recording' }));

    await waitFor(() => expect(bridge.dbaRecordingStart).toHaveBeenCalledWith(
      expect.objectContaining({ minDurationMs: 25, databaseScope: 'all', includeServer: true, includeOwn: true })));
    const table = await screen.findByRole('region', { name: 'Statement table' });
    await waitFor(() => expect(within(table).getAllByRole('row')).toHaveLength(3));
    const merged = within(table).getByText('api + server').closest('tr')!;
    expect(merged.textContent).toContain('SELECT id FROM orders');
    expect(merged.textContent).toContain('orders');
    expect(merged.textContent).toContain('4.00 ms');
    expect(merged.textContent).toContain('in bifrostui');
    expect(within(table).getByText('billing-worker')).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: 'Stop recording' }));
    await waitFor(() => expect(bridge.dbaRecordingStop).toHaveBeenCalledWith({ recordingId: 'r1' }));
    await screen.findByText(/Stopped: you stopped it\. What the recording put on the server was removed\./);
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('does not poll while its pane is hidden, and resumes when shown', async () => {
    bridge.dbaRecordingPoll.mockResolvedValue(poll([]));
    const { rerender } = render(<PaneActiveScope active><RecordingView /></PaneActiveScope>);
    fireEvent.click(await screen.findByRole('button', { name: 'Start recording' }));
    await waitFor(() => expect(bridge.dbaRecordingPoll).toHaveBeenCalledTimes(1));

    vi.useFakeTimers();
    rerender(<PaneActiveScope active={false}><RecordingView /></PaneActiveScope>);
    await act(async () => { vi.advanceTimersByTime(POLL_INTERVAL_MS * 10); });
    expect(bridge.dbaRecordingPoll).toHaveBeenCalledTimes(1);
    expect(screen.getByText(/paused while the pane is hidden/)).toBeTruthy();

    rerender(<PaneActiveScope active><RecordingView /></PaneActiveScope>);
    await act(async () => { await Promise.resolve(); });
    expect(bridge.dbaRecordingPoll).toHaveBeenCalledTimes(2);
  });

  it('picks up a recording that is already running', async () => {
    bridge.dbaRecordingList.mockResolvedValue({ recordings: [{ recordingId: 'r9', state: 'running', startedAt: '2026-12-09T09:00:00Z', eventCount: 1 }] });
    bridge.dbaRecordingPoll.mockResolvedValue(poll([ev(1)]));
    render(<RecordingView />);
    await waitFor(() => expect(bridge.dbaRecordingPoll).toHaveBeenCalledWith(expect.objectContaining({ recordingId: 'r9', afterSeq: 0 }), expect.anything()));
    expect(await screen.findByRole('button', { name: 'Stop recording' })).toBeTruthy();
  });

  it('says why a recording stopped on its own', async () => {
    bridge.dbaRecordingPoll.mockResolvedValue(poll([ev(1)], 'stopped'));
    render(<RecordingView />);
    fireEvent.click(await screen.findByRole('button', { name: 'Start recording' }));
    await screen.findByText(/nothing read it for 30 s/);
    expect(bridge.dbaRecordingStop).not.toHaveBeenCalled();
  });

  it('offers full history on MySQL through the DDL preview, and turning it off when it was left on', async () => {
    bridge.dbaCapabilities.mockResolvedValue(caps('mysql', true));
    bridge.dbaDdlPreview.mockResolvedValue({
      status: 'ok', unavailable: null, partial: [],
      data: { previewToken: 't', action: 'mysql-history-long-restore', statements: ["UPDATE performance_schema.setup_consumers SET ENABLED = 'NO' WHERE NAME = 'events_statements_history_long'"], runsInTransaction: false, warnings: [], canApply: true, cannotApplyReason: null, estimate: { sizeBytes: null, buildClass: 'seconds' } },
    });
    render(<RecordingView />);
    const note = await screen.findByRole('note', { name: 'Full statement history left on' });
    expect(screen.getByRole('button', { name: 'Enable full history…' })).toBeTruthy();
    expect(screen.queryByLabelText('Sample every (ms)')).toBeNull();
    fireEvent.click(within(note).getByRole('button', { name: 'Turn it off…' }));
    await waitFor(() => expect(bridge.dbaDdlPreview).toHaveBeenCalledWith({ action: 'mysql-history-long-restore', target: [], options: {} }));
    expect(await screen.findByRole('dialog')).toBeTruthy();
    expect(screen.getByLabelText('Statements to run').textContent).toContain("SET ENABLED = 'NO'");
  });

  it('saves a stopped recording as a query saved object with its own kind', async () => {
    bridge.dbaRecordingPoll.mockResolvedValueOnce(poll([ev(1), ev(2)])).mockResolvedValue(poll([]));
    store.put.mockImplementation(async (o: unknown) => o);
    render(<RecordingView />);
    fireEvent.click(await screen.findByRole('button', { name: 'Start recording' }));
    await screen.findByText('SELECT 2');
    fireEvent.click(screen.getByRole('button', { name: 'Stop recording' }));
    const name = await screen.findByLabelText('Save this recording as');
    fireEvent.change(name, { target: { value: 'Lunch peak' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(store.put).toHaveBeenCalledTimes(1));
    const saved = store.put.mock.calls[0][0];
    expect(saved).toMatchObject({ type: 'query', name: 'Lunch peak', version: 0, definition: { kind: 'bifrost.dba-recording', version: 1, totalEvents: 2 } });
    expect(await screen.findByText('Saved 2 statements.')).toBeTruthy();
  });

  it('refuses to save a second recording under a name already taken (H-10)', async () => {
    store.list.mockResolvedValue([savedObject('a', 'Lunch peak')]);
    bridge.dbaRecordingPoll.mockResolvedValueOnce(poll([ev(1)])).mockResolvedValue(poll([]));
    render(<RecordingView />);
    fireEvent.click(await screen.findByRole('button', { name: 'Start recording' }));
    await screen.findByText('SELECT 1');
    fireEvent.click(screen.getByRole('button', { name: 'Stop recording' }));
    fireEvent.change(await screen.findByLabelText('Save this recording as'), { target: { value: ' lunch PEAK ' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    expect((await screen.findByRole('alert')).textContent).toBe('A saved recording is already called “lunch PEAK”. Choose another name, or rename or delete that one.');
    expect(store.put).not.toHaveBeenCalled();
  });

  it('renames and deletes a saved recording, the delete only after a confirmation (H-10)', async () => {
    store.list.mockResolvedValue([savedObject('a', 'Lunch peak', 3), savedObject('b', 'Night batch')]);
    store.put.mockImplementation(async (o: unknown) => o);
    store.remove.mockResolvedValue(undefined);
    render(<RecordingView />);
    fireEvent.click(await screen.findByRole('button', { name: 'Show saved recordings' }));

    fireEvent.click(await screen.findByRole('button', { name: 'Rename Lunch peak' }));
    fireEvent.change(screen.getByLabelText('New name for Lunch peak'), { target: { value: 'Night batch' } });
    fireEvent.click(screen.getByRole('button', { name: 'Rename' }));
    expect((await screen.findByRole('alert')).textContent).toContain('already called “Night batch”');
    expect(store.put).not.toHaveBeenCalled();
    fireEvent.change(screen.getByLabelText('New name for Lunch peak'), { target: { value: 'Lunch rush' } });
    fireEvent.click(screen.getByRole('button', { name: 'Rename' }));
    await waitFor(() => expect(store.put).toHaveBeenCalledTimes(1));
    expect(store.put.mock.calls[0][0]).toMatchObject({ id: 'a', type: 'query', name: 'Lunch rush', version: 3, definition: { kind: 'bifrost.dba-recording' } });

    fireEvent.click(await screen.findByRole('button', { name: 'Delete Night batch' }));
    expect(store.remove).not.toHaveBeenCalled();
    fireEvent.click(within(screen.getByRole('group', { name: 'Delete Night batch?' })).getByRole('button', { name: 'Delete' }));
    await waitFor(() => expect(store.remove).toHaveBeenCalledWith('query', 'b'));
    expect(await screen.findByText('Deleted “Night batch”.')).toBeTruthy();
  });

  it('opens an estimated plan for a statement', async () => {
    bridge.dbaRecordingPoll.mockResolvedValueOnce(poll([ev(1, { text: 'SELECT * FROM orders WHERE total > 5' })])).mockResolvedValue(poll([]));
    bridge.dbaPlan.mockResolvedValue({
      status: 'ok', unavailable: null, partial: [],
      data: { raw: '', rawFormat: 'xml', plan: { hasCostModel: true, isActual: false, warnings: [], missingIndexes: [], root: {
        id: '0', operator: 'Clustered Index Scan', logicalOperator: null, object: { database: null, schema: 'dbo', table: 'orders', index: null }, estimatedRows: 20,
        actualRows: null, actualExecutions: null, estimatedSubtreeCost: 1, selfCostPct: 100, actualTimeMs: null, predicates: [], outputColumns: [], warnings: [], properties: {}, children: [],
      } } },
    });
    render(<RecordingView />);
    fireEvent.click(await screen.findByRole('button', { name: 'Start recording' }));
    const table = await screen.findByRole('region', { name: 'Statement table' });
    fireEvent.click(await within(table).findByRole('button', { name: /^Plan for statement/ }));
    await waitFor(() => expect(bridge.dbaPlan).toHaveBeenCalledWith({ statement: 'SELECT * FROM orders WHERE total > 5', mode: 'estimated' }, expect.anything()));
    // The plan viewer (dba/plan/PlanView): the operator as a graph button naming its object, cost and rows.
    expect(await screen.findByRole('button', { name: 'Clustered Index Scan, on dbo.orders, 100% of the cost, 20 rows' })).toBeTruthy();
    expect(document.activeElement?.textContent).toBe('Estimated plan');
  });

  it('on SQLite will not start a recording without its own statements, and says why', async () => {
    const sentence = "SQLite runs inside bifrostui, so only bifrostui's own statements are recorded.";
    bridge.dbaCapabilities.mockResolvedValue({
      ...caps('sqlite'),
      recording: { serverCapture: { status: 'unavailable', data: null, unavailable: { code: 'notApplicable', sentence, remedy: null, feature: 'recording' }, partial: [] }, mysqlHistoryLongLeftOn: null },
    });
    render(<RecordingView />);
    const start = await screen.findByRole('button', { name: 'Start recording' });
    await screen.findByText(sentence);
    expect(start).toHaveProperty('disabled', false);
    expect(screen.queryByText(/Nothing would be recorded/)).toBeNull();

    fireEvent.click(screen.getByLabelText(/bifrostui's own statements/));
    expect(start).toHaveProperty('disabled', true);
    const why = screen.getByText(/Nothing would be recorded/);
    expect(why.textContent).toContain(sentence);
    expect(start.getAttribute('aria-describedby')).toBe(why.id);
    fireEvent.submit(start.closest('form')!);
    expect(bridge.dbaRecordingStart).not.toHaveBeenCalled();

    fireEvent.click(screen.getByLabelText(/bifrostui's own statements/));
    expect(start).toHaveProperty('disabled', false);
    expect(screen.queryByText(/Nothing would be recorded/)).toBeNull();
  });

  it('with server capture available, unticking own statements alone still records; unticking both does not', async () => {
    render(<RecordingView />);
    const start = await screen.findByRole('button', { name: 'Start recording' });
    fireEvent.click(screen.getByLabelText(/bifrostui's own statements/));
    expect(start).toHaveProperty('disabled', false);
    fireEvent.click(screen.getByLabelText(/Statements from other applications/));
    expect(start).toHaveProperty('disabled', true);
    expect(screen.getByText(/Nothing would be recorded: Server capture is off\./)).toBeTruthy();
  });
});

// A-15/A-17 sibling: "Slower than" turned "-5" into 0 and "Sample every" clamped
// each keystroke ("1" on the way to "150" became 100). Refused text keeps the
// last valid value.
describe('RecordingView number fields', () => {
  it('starts with the last valid threshold when the box holds refused text', async () => {
    bridge.dbaRecordingPoll.mockResolvedValue(poll([]));
    render(<RecordingView />);
    await screen.findByRole('button', { name: 'Start recording' });
    const slower = screen.getByRole('spinbutton', { name: /^Slower than/ }) as HTMLInputElement;
    fireEvent.change(slower, { target: { value: '25' } });
    fireEvent.change(slower, { target: { value: '-5' } });
    expect(slower.getAttribute('aria-invalid')).toBe('true');
    // A pointer on Start leaves the box first (jsdom's click does not).
    fireEvent.blur(slower);
    expect(slower.value).toBe('25');
    fireEvent.click(screen.getByRole('button', { name: 'Start recording' }));
    await waitFor(() => expect(bridge.dbaRecordingStart).toHaveBeenCalledWith(expect.objectContaining({ minDurationMs: 25 })));
  });

  it('keeps what is typed in the sample interval, and starts with the last valid one', async () => {
    bridge.dbaCapabilities.mockResolvedValue(caps('postgres'));
    bridge.dbaRecordingPoll.mockResolvedValue(poll([]));
    render(<RecordingView />);
    const sample = await screen.findByRole('spinbutton', { name: /^Sample every/ }) as HTMLInputElement;
    for (const text of ['1', '15']) fireEvent.change(sample, { target: { value: text } });
    expect(sample.value).toBe('15');
    expect(sample.getAttribute('aria-invalid')).toBe('true');
    fireEvent.blur(sample);
    expect(sample.value).toBe('200');
    fireEvent.click(screen.getByRole('button', { name: 'Start recording' }));
    await waitFor(() => expect(bridge.dbaRecordingStart).toHaveBeenCalledWith(expect.objectContaining({ sampleIntervalMs: 200 })));
  });
});
