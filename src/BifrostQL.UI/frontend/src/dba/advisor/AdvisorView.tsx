import { useId, useState } from 'react';
import { bridgeErrorText } from '../../lib/native-bridge';
import { dbaDdlPreview, dbaIndexSuggestions, dbaRecordingList } from '../dba-bridge';
import { DbaRequestStatus, DbaSectionView } from '../DbaUnavailableCard';
import { DdlPreviewDialog } from '../ddl/DdlPreviewDialog';
import { formatBytes } from '../bytes';
import { useDbaRequest } from '../useDbaRequest';
import type {
  DbaAdvisorSummary,
  DbaDdlApplyResponse,
  DbaDdlPreviewResponse,
  DbaDropCandidate,
  DbaIndexSuggestion,
  DbaIndexSuggestions,
  DbaNodeRef,
  DbaRecordingSummary,
} from '../types';
import './advisor.css';
import { formatTimestamp } from '../time';
import { plural } from '../../lib/plural';

type Level = 1 | 2 | 3;
type ReadMostlyChoice = 'auto' | 'on' | 'off';

export const ADVISOR_LEVELS: ReadonlyArray<readonly [Level, string, string]> = [
  [1, 'Engine advice', "The database's own missing-index advice (SQL Server DMVs, statement statistics)."],
  [2, 'From the workload', 'One index per family of statements from top queries or a recording.'],
  [3, 'Covering set', 'A small set of covering indexes for the whole workload, with what each costs.'],
];

interface Run {
  level: Level;
  recordingId: string | null;
  readMostly: ReadMostlyChoice;
}

interface Pending {
  preview: DbaDdlPreviewResponse;
  label: string;
  destructive: boolean;
}

const fmtNumber = (n: number) => (n >= 100 ? Math.round(n).toLocaleString() : n.toFixed(1));

/**
 * The index advisor (spec 2f, slice E): suggestions at three levels, each with its key and
 * INCLUDE columns, why, what it saves on reads and costs on writes and space, and a DDL
 * preview behind a confirm. The host renders create-index from its own stored suggestion
 * (only the id goes back), and says whether this login can apply it.
 */
export function AdvisorView() {
  const levelName = useId();
  const sourceId = useId();
  const readMostlyId = useId();
  const [level, setLevel] = useState<Level>(3);
  const [recordingId, setRecordingId] = useState<string | null>(null);
  const [readMostly, setReadMostly] = useState<ReadMostlyChoice>('auto');
  const [run, setRun] = useState<Run>({ level: 3, recordingId: null, readMostly: 'auto' });
  const [recordings, setRecordings] = useState<DbaRecordingSummary[] | null>(null);
  const [pending, setPending] = useState<Pending | null>(null);
  const [actionError, setActionError] = useState<string | null>(null);
  const [applied, setApplied] = useState<string | null>(null);
  const [leftover, setLeftover] = useState<{ index: DbaNodeRef; message: string } | null>(null);

  const { data, error, loading, reload } = useDbaRequest(
    (signal) =>
      dbaIndexSuggestions(
        {
          level: run.level,
          ...(run.recordingId ? { recordingId: run.recordingId } : { topQueries: true }),
          ...(run.readMostly === 'auto' ? {} : { readMostly: run.readMostly === 'on' }),
        },
        { signal },
      ),
    [run],
  );

  const loadRecordings = () => {
    if (recordings !== null) return;
    setRecordings([]);
    dbaRecordingList().then((r) => setRecordings(r.recordings), () => setRecordings([]));
  };

  const analyze = () => {
    setApplied(null);
    setActionError(null);
    const next = { level, recordingId, readMostly };
    if (next.level === run.level && next.recordingId === run.recordingId && next.readMostly === run.readMostly) reload();
    else setRun(next);
  };

  const preview = async (label: string, destructive: boolean, request: Parameters<typeof dbaDdlPreview>[0]) => {
    setActionError(null);
    try {
      const section = await dbaDdlPreview(request);
      if (section.data) setPending({ preview: section.data, label, destructive });
      else setActionError(section.unavailable ? `${section.unavailable.sentence}${section.unavailable.remedy ? ` ${section.unavailable.remedy}` : ''}` : 'The host could not preview this change.');
    } catch (err) {
      setActionError(bridgeErrorText(err));
    }
  };

  const onApplied = (result: DbaDdlApplyResponse) => {
    const what = pending?.label ?? 'Change';
    if (result.leftInvalid) {
      // A stopped build left its index (Postgres CONCURRENTLY: INVALID): say so and offer the drop.
      setApplied(null);
      setLeftover({ index: result.leftInvalid, message: result.messages[result.messages.length - 1] ?? 'The build left an invalid index.' });
    } else {
      setLeftover(null);
      setApplied(`${what} done in ${result.elapsedMs} ms.`);
    }
    reload();
  };

  return (
    <div className="dba-view dba-advisor">
      <form
        className="dba-advisor__controls"
        aria-label="Advisor options"
        onSubmit={(e) => {
          e.preventDefault();
          analyze();
        }}
      >
        <fieldset className="dba-advisor__levels">
          <legend>Level</legend>
          {ADVISOR_LEVELS.map(([value, label, hint]) => (
            <label key={value} title={hint}>
              <input type="radio" name={levelName} value={value} checked={level === value} onChange={() => setLevel(value)} />
              {label}
            </label>
          ))}
        </fieldset>
        <div className="dba-advisor__field">
          <label htmlFor={sourceId}>Statements from</label>
          <select
            id={sourceId}
            value={recordingId ?? ''}
            disabled={level === 1}
            onFocus={loadRecordings}
            onPointerDown={loadRecordings}
            onChange={(e) => setRecordingId(e.target.value || null)}
          >
            <option value="">Top queries</option>
            {recordingId && !recordings?.some((r) => r.recordingId === recordingId) && <option value={recordingId}>{recordingId}</option>}
            {(recordings ?? []).map((r) => (
              <option key={r.recordingId} value={r.recordingId}>
                Recording {formatTimestamp(r.startedAt)} ({plural(r.eventCount, 'event')})
              </option>
            ))}
          </select>
        </div>
        <div className="dba-advisor__field">
          <label htmlFor={readMostlyId}>Read-mostly</label>
          <select id={readMostlyId} value={readMostly} onChange={(e) => setReadMostly(e.target.value as ReadMostlyChoice)}>
            <option value="auto">Auto (from the workload)</option>
            <option value="on">On: reads first, writes are rare</option>
            <option value="off">Off: weigh write cost</option>
          </select>
        </div>
        <button type="submit" className="dba-advisor__analyze" disabled={loading}>Analyze</button>
      </form>

      <DbaRequestStatus loading={loading} error={error} onRetry={reload} />
      {actionError && <p className="dba-request-error" role="alert">{actionError}</p>}
      <p className="dba-status-line" role="status">{applied ?? ''}</p>
      {leftover && (
        <div className="dba-request-error" role="alert">
          <p>{leftover.message}</p>
          <button
            type="button"
            className="dba-link-button"
            onClick={() => void preview('Drop index', true, { action: 'drop-index', target: leftover.index })}
          >
            Preview drop of the invalid index
          </button>
        </div>
      )}

      {data && (
        <DbaSectionView section={data} title="Index suggestions">
          {(s) => (
            <AdvisorResult
              result={s}
              onCreate={(sg) =>
                void preview('Create index', false, { action: 'create-index', target: sg.table, suggestionId: sg.id })
              }
              onDrop={(d) => void preview('Drop index', true, { action: 'drop-index', target: d.index })}
            />
          )}
        </DbaSectionView>
      )}

      <DdlPreviewDialog
        preview={pending?.preview ?? null}
        actionLabel={pending?.label ?? ''}
        destructive={pending?.destructive}
        onClose={() => setPending(null)}
        onApplied={onApplied}
      />
    </div>
  );
}

function AdvisorResult({
  result,
  onCreate,
  onDrop,
}: {
  result: DbaIndexSuggestions;
  onCreate: (s: DbaIndexSuggestion) => void;
  onDrop: (d: DbaDropCandidate) => void;
}) {
  return (
    <>
      {result.summary && <TradeOff summary={result.summary} count={result.suggestions.length} />}
      {result.suggestions.length === 0 ? (
        <p className="dba-status-line">No index would help the statements analysed.</p>
      ) : (
        <div className="dba-advisor__table-wrap">
          <table className="dba-advisor__table">
            <caption>Suggested indexes</caption>
            <thead>
              <tr>
                <th scope="col">Table</th>
                <th scope="col">Index</th>
                <th scope="col">Key columns</th>
                <th scope="col">Covered (INCLUDE)</th>
                <th scope="col">Size</th>
                <th scope="col">Reads saved</th>
                <th scope="col">Writes added</th>
                <th scope="col"><span className="dba-advisor__sr">Actions</span></th>
              </tr>
            </thead>
            <tbody>
              {result.suggestions.map((s) => (
                <tr key={s.id}>
                  <td>{s.tableName}</td>
                  <td>
                    <code>{s.indexName}</code>
                    <span className="dba-advisor__basis"> {s.keyOnly ? 'key only' : s.includeColumns.length > 0 ? 'covering' : ''} · {s.basis}</span>
                    {s.rationale.length > 0 && (
                      <details className="dba-advisor__why">
                        <summary>Why</summary>
                        <ul>{s.rationale.map((r) => <li key={r}>{r}</li>)}</ul>
                      </details>
                    )}
                  </td>
                  <td>{s.keyColumns.map((k) => `${k.column}${k.desc ? ' DESC' : ''}`).join(', ')}</td>
                  <td>{s.includeColumns.length > 0 ? s.includeColumns.join(', ') : '—'}</td>
                  <td>{formatBytes(s.cost.estSizeBytes)}</td>
                  <td>{fmtNumber(s.readsSaved)}</td>
                  <td>{fmtNumber(s.extraWrites)}</td>
                  <td>
                    <button
                      type="button"
                      className="dba-link-button"
                      disabled={!s.ddlPreviewable}
                      aria-label={`Preview CREATE INDEX ${s.indexName}`}
                      onClick={() => onCreate(s)}
                    >
                      Preview DDL
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}

      {result.dropCandidates.length > 0 && (
        <section className="dba-advisor__drops" aria-label="Indexes you could drop">
          <h3 className="dba-panel__title">Indexes you could drop</h3>
          <ul>
            {result.dropCandidates.map((d) => (
              <li key={d.index.id}>
                <code>{d.indexName}</code>{' '}
                {d.reason === 'superseded' && d.supersededBy
                  ? `is a prefix of ${d.supersededBy}, which serves the same reads.`
                  : d.reason === 'invalid'
                    ? 'is INVALID (a cancelled or failed concurrent build): it is maintained on every write and never read.'
                    : d.reason}{' '}
                <button type="button" className="dba-link-button" aria-label={`Preview DROP INDEX ${d.indexName}`} onClick={() => onDrop(d)}>
                  Preview drop
                </button>
              </li>
            ))}
          </ul>
        </section>
      )}

      {result.notes.length > 0 && (
        <ul className="dba-advisor__notes" aria-label="Advisor notes">
          {result.notes.map((n) => <li key={n}>{n}</li>)}
        </ul>
      )}
    </>
  );
}

/** The set's trade-off in words and two bars: space against the tables, reads saved against writes added. */
function TradeOff({ summary, count }: { summary: DbaAdvisorSummary; count: number }) {
  const spaceShare = summary.tablesBytes ? Math.min(1, summary.totalSizeBytes / summary.tablesBytes) : null;
  const flow = summary.readsSaved + summary.extraWrites;
  const readShare = flow > 0 ? summary.readsSaved / flow : null;
  return (
    <section className="dba-advisor__summary" aria-label="Trade-off">
      <p>
        {summary.readMostlyReason}{' '}
        {plural(summary.statementsAnalyzed, 'statement')} analysed: {count} {count === 1 ? 'index serves' : 'indexes serve'}{' '}
        {summary.statementsServed}
        {summary.statementsAlreadyServed > 0 ? `, ${summary.statementsAlreadyServed.toLocaleString()} already ${summary.statementsAlreadyServed === 1 ? 'has' : 'have'} a good index` : ''}.
      </p>
      <dl className="dba-advisor__bars">
        <div>
          <dt>Space</dt>
          <dd>
            {spaceShare !== null && <span className="dba-advisor__bar" aria-hidden="true"><span style={{ width: `${spaceShare * 100}%` }} /></span>}
            {formatBytes(summary.totalSizeBytes)}
            {summary.tablesBytes ? ` (${Math.round((summary.totalSizeBytes / summary.tablesBytes) * 100)}% of the tables' ${formatBytes(summary.tablesBytes)})` : ''}
          </dd>
        </div>
        <div>
          <dt>Reads against writes</dt>
          <dd>
            {readShare !== null && <span className="dba-advisor__bar dba-advisor__bar--split" aria-hidden="true"><span style={{ width: `${readShare * 100}%` }} /></span>}
            {fmtNumber(summary.readsSaved)} page reads saved, {fmtNumber(summary.extraWrites)} page writes added per run of the workload
          </dd>
        </div>
      </dl>
    </section>
  );
}
