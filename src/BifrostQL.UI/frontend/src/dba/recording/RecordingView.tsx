import { useEffect, useId, useMemo, useRef, useState } from 'react';
import { Heatmap } from '../viz/Heatmap';
import { bridgeErrorText } from '../../lib/native-bridge';
import {
  dbaCapabilities, dbaDdlPreview, dbaPlan, dbaRecordingList, dbaRecordingPoll, dbaRecordingStart, dbaRecordingStop,
} from '../dba-bridge';
import { DbaRequestStatus, DbaUnavailableCard } from '../DbaUnavailableCard';
import { DdlPreviewDialog } from '../ddl/DdlPreviewDialog';
import { PlanView } from '../plan/PlanView';
import type {
  DbaAggregateDelta, DbaCapturedStatement, DbaDdlPreviewResponse, DbaFlag, DbaRecordingStopResponse,
  DbaStopReason, DbaUnavailable,
} from '../types';
import { useDbaRequest } from '../useDbaRequest';
import { usePolling } from '../usePolling';
import {
  buildRows, filterRows, formatDuration, groupFamilies, LATENCY_BUCKETS, latencyGrid, NO_FILTER, STOP_REASON_TEXT,
  toSavedRecording, type RecordingFilter, type RecordingRow, type SavedRecording,
} from './recording-model';
import { deleteRecording, duplicateNameText, listRecordings, recordingStore, renameRecording, sameName, saveRecording, type SavedRecordingEntry } from './recording-store';
import './recording.css';
import { formatTimeOfDay, formatTimestamp } from '../time';
import { plural } from '../../lib/plural';
import { IntegerInput } from '../../lib/IntegerInput';

/** The newest rows the live table renders; the rest stay in memory for families, the heatmap and saving. */
export const TABLE_ROW_LIMIT = 500;
/** Events the view keeps (the host caps a recording at 50 000 too). */
export const CLIENT_EVENT_LIMIT = 50_000;
export const POLL_INTERVAL_MS = 1_000;

type Display = 'statements' | 'families' | 'latency';

interface Active {
  recordingId: string;
  startedAt: string;
  serverCapture: DbaFlag | null;
}

interface Captured {
  events: DbaCapturedStatement[];
  aggregates: DbaAggregateDelta[];
  nextSeq: number;
  dropped: number;
  warnings: DbaUnavailable[];
  running: boolean;
  stopReason: DbaStopReason | null;
}

const EMPTY: Captured = { events: [], aggregates: [], nextSeq: 0, dropped: 0, warnings: [], running: false, stopReason: null };

const CLEANUP_TEXT: Record<DbaRecordingStopResponse['cleanup'], string> = {
  dropped: 'What the recording put on the server was removed.',
  'nothing-to-drop': 'Nothing was left on the server.',
  failed: 'Removing the server session failed; it is removed the next time the pane checks this server.',
};

/**
 * Live recording (spec 2e): a start form, the live statement table (own statements merged with
 * the server's measurement of them), statement families, a latency heatmap, a plan per
 * statement, and saved recordings. Polling runs only while a recording runs and the pane is
 * showing; a hidden pane stops reading, and the host stops a recording nobody reads for 30 s.
 */
export function RecordingView() {
  const caps = useDbaRequest((signal) => dbaCapabilities({}, { signal }), []);
  const [minDurationMs, setMinDurationMs] = useState(0);
  const [scope, setScope] = useState<'current' | 'all'>('current');
  const [includeServer, setIncludeServer] = useState(true);
  const [includeOwn, setIncludeOwn] = useState(true);
  const [sampleIntervalMs, setSampleIntervalMs] = useState(200);

  const [active, setActive] = useState<Active | null>(null);
  const [captured, setCaptured] = useState<Captured>(EMPTY);
  const [opened, setOpened] = useState<SavedRecordingEntry | null>(null);
  const [busy, setBusy] = useState(false);
  const [actionError, setActionError] = useState<string | null>(null);
  const [stopNote, setStopNote] = useState<string | null>(null);
  const [preview, setPreview] = useState<{ response: DbaDdlPreviewResponse; label: string } | null>(null);

  const cursor = useRef(0);
  const ids = { form: useId(), filter: useId(), table: useId() };

  // A recording survives the view unmounting (a pane switch): pick it up again.
  useEffect(() => {
    const controller = new AbortController();
    dbaRecordingList({ signal: controller.signal }).then((list) => {
      const running = list.recordings.find((r) => r.state === 'running');
      if (!running) return;
      setActive((current) => current ?? { recordingId: running.recordingId, startedAt: running.startedAt, serverCapture: null });
      setCaptured((c) => ({ ...c, running: true }));
    }, () => { /* a failed list only means nothing is picked up */ });
    return () => controller.abort();
  }, []);

  // Reads run one at a time (the stop's last read waits for a polling tick in flight), so the
  // aggregates, which carry no seq, are never added twice.
  const reading = useRef<Promise<unknown>>(Promise.resolve());
  const tick = (signal: AbortSignal): Promise<void> => {
    const next = reading.current.catch(() => undefined).then(() => readOnce(signal));
    reading.current = next;
    return next;
  };

  const readOnce = async (signal: AbortSignal) => {
    if (!active || signal.aborted) return;
    const poll = await dbaRecordingPoll({ recordingId: active.recordingId, afterSeq: cursor.current, max: 2000 }, { signal });
    cursor.current = poll.nextSeq;
    setCaptured((c) => {
      const last = c.events.length ? c.events[c.events.length - 1].seq : 0;
      const fresh = poll.events.filter((e) => e.seq > last);
      const events = fresh.length ? [...c.events, ...fresh] : c.events;
      const aggregates = poll.aggregates.length ? [...c.aggregates, ...poll.aggregates] : c.aggregates;
      return {
        events: events.length > CLIENT_EVENT_LIMIT ? events.slice(events.length - CLIENT_EVENT_LIMIT) : events,
        aggregates: aggregates.length > CLIENT_EVENT_LIMIT ? aggregates.slice(aggregates.length - CLIENT_EVENT_LIMIT) : aggregates,
        nextSeq: poll.nextSeq,
        dropped: poll.dropped,
        warnings: poll.warnings,
        running: poll.state === 'running',
        stopReason: poll.stopReason,
      };
    });
  };

  const polling = usePolling(tick, { intervalMs: POLL_INTERVAL_MS, enabled: active !== null && captured.running });

  const start = async () => {
    setBusy(true);
    setActionError(null);
    setStopNote(null);
    setOpened(null);
    try {
      const started = await dbaRecordingStart({
        minDurationMs, databaseScope: scope, includeServer, includeOwn, sampleIntervalMs,
      });
      cursor.current = 0;
      setCaptured({ ...EMPTY, running: true });
      setActive({ recordingId: started.recordingId, startedAt: started.startedAt, serverCapture: started.serverCapture });
    } catch (err) {
      setActionError(bridgeErrorText(err));
    } finally {
      setBusy(false);
    }
  };

  const stop = async () => {
    if (!active) return;
    setBusy(true);
    setActionError(null);
    try {
      // One last read first, so statements captured just before the stop are kept.
      await tick(new AbortController().signal).catch(() => undefined);
      const result = await dbaRecordingStop({ recordingId: active.recordingId });
      setCaptured((c) => ({ ...c, running: false, stopReason: c.stopReason ?? 'user' }));
      setStopNote(CLEANUP_TEXT[result.cleanup]);
    } catch (err) {
      setActionError(bridgeErrorText(err));
    } finally {
      setBusy(false);
    }
  };

  const askHistoryLong = async (action: 'mysql-history-long-on' | 'mysql-history-long-restore') => {
    setActionError(null);
    try {
      const section = await dbaDdlPreview({ action, target: [], options: {} });
      if (section.data) setPreview({ response: section.data, label: action === 'mysql-history-long-on' ? 'Turn on full history' : 'Turn off full history' });
      else if (section.unavailable) setActionError(section.unavailable.sentence);
    } catch (err) {
      setActionError(bridgeErrorText(err));
    }
  };

  const shown: { events: DbaCapturedStatement[]; aggregates: DbaAggregateDelta[]; warnings: DbaUnavailable[]; dropped: number; stopReason: DbaStopReason | null; startedAt: string | null } =
    opened
      ? { ...opened.recording, startedAt: opened.recording.startedAt }
      : { ...captured, startedAt: active?.startedAt ?? null };

  const engine = caps.data?.engine ?? null;
  const capture = active?.serverCapture ?? caps.data?.recording.serverCapture ?? null;
  const running = active !== null && captured.running;
  // Without bifrostui's own statements only server capture fills a recording; where the engine
  // has none (SQLite) or it is unticked, the recording would stay empty. The host refuses it too.
  const serverCapture = caps.data?.recording.serverCapture ?? null;
  const nothingToRecord = includeOwn
    ? null
    : !includeServer
      ? 'Server capture is off.'
      : serverCapture?.status === 'unavailable'
        ? serverCapture.unavailable?.sentence ?? 'Server capture is unavailable.'
        : null;

  return (
    <div className="dba-view dba-recording">
      <DbaRequestStatus loading={caps.loading} error={caps.error} onRetry={caps.reload} />
      {capture?.unavailable && <DbaUnavailableCard reason={capture.unavailable} title="Server capture" />}
      {capture && capture.partial.length > 0 && (
        <ul className="dba-partial" aria-label="Server capture limits">
          {capture.partial.map((p, i) => <li key={`${p.code}-${i}`}>{p.sentence}{p.remedy ? ` ${p.remedy}` : ''}</li>)}
        </ul>
      )}
      {engine === 'mysql' && caps.data?.recording.mysqlHistoryLongLeftOn && !running && (
        <section role="note" className="dba-unavailable" aria-label="Full statement history left on">
          <p className="dba-unavailable__heading">Full statement history is still on</p>
          <p className="dba-unavailable__sentence">
            The events_statements_history_long consumer is on and no recording uses it. It costs memory and a little time on every statement.
          </p>
          <button type="button" className="dba-link-button" onClick={() => void askHistoryLong('mysql-history-long-restore')}>Turn it off…</button>
        </section>
      )}

      <form
        className="dba-recording__form"
        aria-labelledby={`${ids.form}-title`}
        onSubmit={(e) => { e.preventDefault(); if (!running && !busy && nothingToRecord === null) void start(); }}
      >
        <h4 id={`${ids.form}-title`} className="dba-recording__heading">New recording</h4>
        <div className="dba-recording__fields">
          <label>
            Slower than (ms)
            <IntegerInput fieldName="Slower than" min={0} max={600000} value={minDurationMs} disabled={running}
              onValueChange={(ms) => { if (ms !== null) setMinDurationMs(ms); }} />
          </label>
          <label>
            Databases
            <select value={scope} disabled={running} onChange={(e) => setScope(e.target.value as 'current' | 'all')}>
              <option value="current">This database</option>
              <option value="all">Every database on the server</option>
            </select>
          </label>
          <label>
            <input type="checkbox" checked={includeServer} disabled={running} onChange={(e) => setIncludeServer(e.target.checked)} />
            Statements from other applications (server capture)
          </label>
          <label>
            <input type="checkbox" checked={includeOwn} disabled={running} onChange={(e) => setIncludeOwn(e.target.checked)} />
            bifrostui's own statements (API, SQL console, query builder)
          </label>
          {engine === 'postgres' && (
            <label>
              Sample every (ms)
              <IntegerInput fieldName="Sample every" min={100} max={5000} step={50} value={sampleIntervalMs} disabled={running}
                onValueChange={(ms) => { if (ms !== null) setSampleIntervalMs(ms); }} />
            </label>
          )}
        </div>
        <div className="dba-recording__actions">
          {running
            ? <button type="button" className="bifrost-btn bifrost-btn--primary" onClick={() => void stop()} disabled={busy}>Stop recording</button>
            : (
              <button type="submit" className="bifrost-btn bifrost-btn--primary" disabled={busy || nothingToRecord !== null}
                aria-describedby={nothingToRecord !== null ? `${ids.form}-nothing` : undefined}>
                Start recording
              </button>
            )}
          {engine === 'mysql' && !running && (
            <button type="button" className="dba-link-button" onClick={() => void askHistoryLong('mysql-history-long-on')}>
              Enable full history…
            </button>
          )}
          <span role="status" className="dba-recording__status">
            {running
              ? `Recording${polling.paused ? ' (paused while the pane is hidden)' : ''}: ${plural(shown.events.length, 'statement')}`
              : active && !opened
                ? `Stopped: ${STOP_REASON_TEXT[captured.stopReason ?? 'user']}. ${stopNote ?? ''}`
                : ''}
          </span>
        </div>
        {nothingToRecord !== null && !running && (
          <p id={`${ids.form}-nothing`} role="note" className="dba-request-error">
            Nothing would be recorded: {nothingToRecord} Tick bifrostui&apos;s own statements to record what bifrostui runs.
          </p>
        )}
        {polling.error && <p className="dba-request-error">Reading the recording failed: {polling.error}. Retrying.</p>}
        {actionError && <p className="dba-request-error" role="alert">{actionError}</p>}
      </form>

      <p className="dba-recording__privacy">
        Recorded statements include the values in them. A saved recording is stored on this machine with your other saved queries.
      </p>

      {shown.warnings.length > 0 && (
        <ul className="dba-partial" aria-label="Recording warnings">
          {shown.warnings.map((w, i) => <li key={`${w.code}-${i}`}>{w.sentence}{w.remedy ? ` ${w.remedy}` : ''}</li>)}
        </ul>
      )}
      {shown.dropped > 0 && (
        <p className="dba-recording__dropped">The {shown.dropped} oldest statements were dropped: a recording holds the newest 50,000.</p>
      )}

      <SavedRecordings
        current={!running && captured.events.length > 0 && !opened ? { ...captured, startedAt: active?.startedAt ?? new Date().toISOString() } : null}
        opened={opened}
        onOpen={setOpened}
      />

      {(shown.events.length > 0 || shown.aggregates.length > 0) && (
        <RecordingResults events={shown.events} aggregates={shown.aggregates} live={running} labelId={ids.table} />
      )}

      <DdlPreviewDialog
        preview={preview?.response ?? null}
        actionLabel={preview?.label ?? ''}
        onClose={() => setPreview(null)}
        onApplied={() => caps.reload()}
      />
    </div>
  );
}

function SavedRecordings({ current, opened, onOpen }: {
  current: (Omit<SavedRecording, 'kind' | 'version' | 'totalEvents'> & { events: DbaCapturedStatement[] }) | null;
  opened: SavedRecordingEntry | null;
  onOpen: (entry: SavedRecordingEntry | null) => void;
}) {
  const [name, setName] = useState('');
  const [list, setList] = useState<SavedRecordingEntry[] | null>(null);
  const [note, setNote] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const nameId = useId();

  const load = async () => {
    setError(null);
    try { setList(await listRecordings(recordingStore)); } catch (err) { setError(bridgeErrorText(err)); }
  };

  const save = async () => {
    if (!current || !name.trim()) return;
    setError(null);
    try {
      // Names are how the list and the Advisor's picker tell recordings apart: one name, one recording.
      const existing = await listRecordings(recordingStore);
      setList(existing);
      if (sameName(existing, name)) {
        setError(duplicateNameText(name));
        return;
      }
      const saved = toSavedRecording(current);
      await saveRecording(recordingStore, name.trim(), saved);
      setNote(saved.events.length < saved.totalEvents
        ? `Saved the newest ${saved.events.length.toLocaleString()} of ${plural(saved.totalEvents, 'statement')} (a saved recording holds up to 240 KB).`
        : `Saved ${plural(saved.events.length, 'statement')}.`);
      setName('');
      if (list) void load();
    } catch (err) {
      setError(bridgeErrorText(err));
    }
  };

  return (
    <section className="dba-recording__saved" aria-label="Saved recordings">
      {current && (
        <form className="dba-recording__save" onSubmit={(e) => { e.preventDefault(); void save(); }}>
          <label htmlFor={nameId}>Save this recording as</label>
          <input id={nameId} value={name} maxLength={120} onChange={(e) => setName(e.target.value)} />
          <button type="submit" className="bifrost-btn bifrost-btn--primary" disabled={!name.trim()}>Save</button>
        </form>
      )}
      <div className="dba-recording__actions">
        <button type="button" className="dba-link-button" onClick={() => void load()}>
          {list ? 'Refresh saved recordings' : 'Show saved recordings'}
        </button>
        {opened && (
          <button type="button" className="dba-link-button" onClick={() => onOpen(null)}>Close “{opened.name}”</button>
        )}
      </div>
      {note && <p role="status">{note}</p>}
      {error && <p className="dba-request-error" role="alert">{error}</p>}
      {list && (list.length === 0
        ? <p>No saved recordings yet.</p>
        : (
          <ul className="dba-recording__saved-list">
            {list.map((entry) => (
              <SavedRecordingItem
                key={entry.id}
                entry={entry}
                list={list}
                opened={opened?.id === entry.id}
                onOpen={() => onOpen(entry)}
                onChanged={(message, closed) => {
                  setNote(message);
                  if (closed && opened?.id === entry.id) onOpen(null);
                  void load();
                }}
                onError={setError}
              />
            ))}
          </ul>
        ))}
    </section>
  );
}

/** One saved recording: open it, rename it (names stay unique), or delete it after a confirmation. */
function SavedRecordingItem({ entry, list, opened, onOpen, onChanged, onError }: {
  entry: SavedRecordingEntry;
  list: readonly SavedRecordingEntry[];
  opened: boolean;
  onOpen: () => void;
  onChanged: (message: string, closed: boolean) => void;
  onError: (message: string | null) => void;
}) {
  const [mode, setMode] = useState<'view' | 'rename' | 'confirm-delete'>('view');
  const [draft, setDraft] = useState(entry.name);
  const renameId = useId();

  const rename = async () => {
    const next = draft.trim();
    if (!next || next === entry.name) { setMode('view'); return; }
    if (sameName(list, next, entry.id)) { onError(duplicateNameText(next)); return; }
    onError(null);
    try {
      await renameRecording(recordingStore, entry, next);
      setMode('view');
      onChanged(`Renamed “${entry.name}” to “${next}”.`, false);
    } catch (err) {
      onError(bridgeErrorText(err));
    }
  };
  const remove = async () => {
    onError(null);
    try {
      await deleteRecording(recordingStore, entry);
      onChanged(`Deleted “${entry.name}”.`, true);
    } catch (err) {
      onError(bridgeErrorText(err));
      setMode('view');
    }
  };

  return (
    <li>
      {mode === 'rename' ? (
        <form className="dba-recording__rename" onSubmit={(e) => { e.preventDefault(); void rename(); }}>
          <label htmlFor={renameId} className="dba-visually-hidden">New name for {entry.name}</label>
          <input id={renameId} value={draft} maxLength={120} autoFocus onChange={(e) => setDraft(e.target.value)} />
          <button type="submit" className="bifrost-btn bifrost-btn--primary" disabled={!draft.trim()}>Rename</button>
          <button type="button" className="bifrost-btn" onClick={() => { setDraft(entry.name); setMode('view'); onError(null); }}>Cancel</button>
        </form>
      ) : (
        <>
          <button type="button" className="dba-link-button" aria-current={opened ? 'true' : undefined} onClick={onOpen}>
            {entry.name}
          </button>
          {` ${formatTimestamp(entry.recording.startedAt)} · ${plural(entry.recording.events.length, 'statement')} `}
          {mode === 'confirm-delete' ? (
            <span role="group" aria-label={`Delete ${entry.name}?`}>
              {`Delete “${entry.name}”? `}
              <button type="button" className="bifrost-btn bifrost-btn--danger" onClick={() => void remove()}>Delete</button>
              <button type="button" className="bifrost-btn" onClick={() => setMode('view')}>Keep</button>
            </span>
          ) : (
            <>
              <button type="button" className="dba-link-button" aria-label={`Rename ${entry.name}`} onClick={() => { setDraft(entry.name); setMode('rename'); }}>Rename</button>
              {' '}
              <button type="button" className="dba-link-button" aria-label={`Delete ${entry.name}`} onClick={() => setMode('confirm-delete')}>Delete</button>
            </>
          )}
        </>
      )}
    </li>
  );
}

function RecordingResults({ events, aggregates, live, labelId }: {
  events: DbaCapturedStatement[];
  aggregates: DbaAggregateDelta[];
  live: boolean;
  labelId: string;
}) {
  const [display, setDisplay] = useState<Display>('statements');
  const [filter, setFilter] = useState<RecordingFilter>(NO_FILTER);
  const [merge, setMerge] = useState(true);
  const [follow, setFollow] = useState(true);
  const [planFor, setPlanFor] = useState<RecordingRow | null>(null);
  const scroller = useRef<HTMLDivElement>(null);

  const rows = useMemo(() => buildRows(events, merge), [events, merge]);
  const filtered = useMemo(() => filterRows(rows, filter), [rows, filter]);
  const families = useMemo(() => (display === 'families' ? groupFamilies(filtered, aggregates) : []), [display, filtered, aggregates]);
  const grid = useMemo(() => (display === 'latency' ? latencyGrid(filtered) : null), [display, filtered]);
  const visible = filtered.length > TABLE_ROW_LIMIT ? filtered.slice(filtered.length - TABLE_ROW_LIMIT) : filtered;

  useEffect(() => {
    if (live && follow && display === 'statements' && scroller.current) scroller.current.scrollTop = scroller.current.scrollHeight;
  }, [visible, live, follow, display]);

  const set = <K extends keyof RecordingFilter>(key: K, value: RecordingFilter[K]) => setFilter((f) => ({ ...f, [key]: value }));

  return (
    <section className="dba-recording__results" aria-labelledby={labelId}>
      <h4 id={labelId} className="dba-recording__heading">Captured statements</h4>
      <div className="dba-recording__filters" role="group" aria-label="Filter statements">
        <label>Text contains <input type="search" value={filter.text} onChange={(e) => set('text', e.target.value)} /></label>
        <label>Application or user <input type="search" value={filter.app} onChange={(e) => set('app', e.target.value)} /></label>
        <label>At least (ms) <IntegerInput fieldName="At least" min={0} value={filter.minDurationMs} onValueChange={(ms) => { if (ms !== null) set('minDurationMs', ms); }} /></label>
        <label><input type="checkbox" checked={filter.own} onChange={(e) => set('own', e.target.checked)} /> bifrostui's own</label>
        <label><input type="checkbox" checked={filter.server} onChange={(e) => set('server', e.target.checked)} /> Server</label>
        <label><input type="checkbox" checked={merge} onChange={(e) => setMerge(e.target.checked)} /> Merge own statements with the server's measurement</label>
        {live && <label><input type="checkbox" checked={follow} onChange={(e) => setFollow(e.target.checked)} /> Follow new statements</label>}
      </div>
      <fieldset className="dba-recording__display">
        <legend>Show</legend>
        {([['statements', 'Statements'], ['families', 'Statement families'], ['latency', 'Latency over time']] as const).map(([value, label]) => (
          <label key={value}>
            <input type="radio" name={`${labelId}-display`} value={value} checked={display === value} onChange={() => setDisplay(value)} /> {label}
          </label>
        ))}
      </fieldset>

      {display === 'statements' && (
        <>
          <p className="dba-recording__count">
            {filtered.length > visible.length ? `Showing the newest ${visible.length.toLocaleString()} of ${plural(filtered.length, 'statement')}.` : `${plural(filtered.length, 'statement')}.`}
          </p>
          <div ref={scroller} className="dba-recording__table-wrap" tabIndex={0} role="region" aria-label="Statement table">
            <table className="dba-recording__table">
              <thead>
                <tr>
                  <th scope="col">Time</th><th scope="col">Source</th><th scope="col">Duration</th><th scope="col">Rows</th>
                  <th scope="col">Reads</th><th scope="col">Database</th><th scope="col">Application</th><th scope="col">Statement</th><th scope="col"><span className="dba-recording__sr-only">Actions</span></th>
                </tr>
              </thead>
              <tbody>
                {visible.map((r) => (
                  <tr key={r.key} data-source={r.source} data-error={r.error ? 'true' : undefined}>
                    <td>{formatTimeOfDay(r.at)}</td>
                    <td>{r.source}{r.sampled ? ' (sampled)' : ''}</td>
                    <td>
                      {formatDuration(r.durationUs)}
                      {r.ownDurationUs !== null && <span className="dba-recording__sub"> ({formatDuration(r.ownDurationUs)} in bifrostui)</span>}
                    </td>
                    <td>{r.rows ?? ''}{r.rowsExamined !== null ? <span className="dba-recording__sub"> / {r.rowsExamined} read</span> : null}</td>
                    <td>{r.logicalReads ?? ''}</td>
                    <td>{r.database ?? ''}</td>
                    <td>{r.app ?? r.user ?? ''}</td>
                    <td className="dba-recording__text">
                      {r.graphQlPath && <span className="dba-recording__path">{r.graphQlPath}</span>}
                      <code>{r.text}</code>
                      {r.textTruncated && <span className="dba-recording__sub"> (cut)</span>}
                      {r.noIndexUsed && <span className="dba-recording__flag"> no index used</span>}
                      {r.error && <span className="dba-recording__error"> {r.error}</span>}
                    </td>
                    <td>
                      <button type="button" className="dba-link-button" disabled={r.textTruncated}
                        aria-label={`Plan for statement at ${formatTimeOfDay(r.at)}`} onClick={() => setPlanFor(r)}>
                        Plan
                      </button>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
          {planFor && <StatementPlan row={planFor} onClose={() => setPlanFor(null)} />}
        </>
      )}

      {display === 'families' && (
        <div className="dba-recording__table-wrap" tabIndex={0} role="region" aria-label="Statement families">
          <table className="dba-recording__table">
            <thead>
              <tr>
                <th scope="col">Statement</th><th scope="col">Executions</th><th scope="col">Total</th><th scope="col">Average</th>
                <th scope="col">95th percentile</th><th scope="col">Max</th><th scope="col">Reads</th><th scope="col">Errors</th><th scope="col">Sources</th>
              </tr>
            </thead>
            <tbody>
              {families.map((f) => (
                <tr key={f.fingerprint}>
                  <td className="dba-recording__text"><code>{f.text}</code></td>
                  <td>{f.exactExecutions !== null && f.exactExecutions !== f.executions ? `${f.exactExecutions} (${f.executions} seen)` : f.executions}</td>
                  <td>{formatDuration(f.totalUs)}</td>
                  <td>{formatDuration(f.avgUs)}</td>
                  <td>{formatDuration(f.p95Us)}</td>
                  <td>{formatDuration(f.maxUs)}</td>
                  <td>{f.logicalReads ?? ''}</td>
                  <td>{f.errors || ''}</td>
                  <td>{f.sources.join(', ')}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}

      {display === 'latency' && grid && <LatencyHeatmap grid={grid} />}
    </section>
  );
}

/**
 * Statement count per time bucket (rows) and duration bucket (columns), on the shared heatmap:
 * one Tab stop with arrow keys, each cell read as its time, duration and count, and Show as
 * table for the plain numbers.
 */
function LatencyHeatmap({ grid }: { grid: ReturnType<typeof latencyGrid> }) {
  if (grid.times.length === 0) return <p>No timed statements yet.</p>;
  const cells = grid.times.flatMap((t, i) => grid.counts[i].map((count, j) => ({
    row: t,
    column: LATENCY_BUCKETS[j].label,
    value: count,
    label: `${count.toLocaleString()} ${count === 1 ? 'statement' : 'statements'}`,
  })));
  return (
    <div role="region" aria-label="Latency over time">
      <Heatmap
        title="Statements by time since the first one (rows) and duration (columns)"
        rows={grid.times.map((t) => ({ key: t, label: t }))}
        columns={LATENCY_BUCKETS.map((b) => ({ key: b.label, label: b.label }))}
        cells={cells}
        domain={[0, Math.max(1, grid.max)]}
        lowLabel="Fewer"
        highLabel="More statements"
        formatValue={(v) => Math.round(v).toLocaleString()}
        cellSize={28}
      />
    </div>
  );
}

function StatementPlan({ row, onClose }: { row: RecordingRow; onClose: () => void }) {
  const statement = row.text;
  const plan = useDbaRequest((signal) => dbaPlan({ statement, mode: 'estimated' }, { signal }), [statement]);
  const headingId = useId();
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => { heading.current?.focus(); }, [row]);
  return (
    <section className="dba-recording__plan" aria-labelledby={headingId}>
      <h4 id={headingId} ref={heading} tabIndex={-1} className="dba-recording__heading">Estimated plan</h4>
      <pre className="dba-ddl-preview__sql"><code>{statement}</code></pre>
      <DbaRequestStatus loading={plan.loading} error={plan.error} onRetry={plan.reload} />
      {plan.data && (plan.data.data
        ? <PlanView result={plan.data.data} />
        : plan.data.unavailable && <DbaUnavailableCard reason={plan.data.unavailable} title="Plan" />)}
      <button type="button" className="dba-link-button" onClick={onClose}>Close plan</button>
    </section>
  );
}

