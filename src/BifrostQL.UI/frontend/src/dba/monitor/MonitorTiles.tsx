import { useId, useState, type ReactNode } from 'react';
import { DbaSectionView } from '../DbaUnavailableCard';
import { Heatmap } from '../viz/Heatmap';
import type { DbaColumnSpec, DbaMonitorData, DbaRow, DbaSection } from '../types';
import { formatBytes } from '../bytes';
import { SessionActionButtons, type SessionActionsApi } from './SessionActions';
import { formatCount, formatMs, formatPct, formatRate, formatValue } from './format';
import {
  COUNTER_LABELS, fileIo, ioLabelHeader, HEADLINE_COUNTERS, intervalHitPct, isCumulative, topWaits, waitsOverTime,
  type MonitorState, type SeriesPoint,
} from './monitor-model';
import { plural } from '../../lib/plural';

/** A tile: a titled region holding one snapshot section (or its unavailable card). */
export function Tile({ title, section, wide, children }: {
  title: string;
  section: DbaSection<DbaMonitorData> | undefined;
  wide?: boolean;
  children: (data: DbaMonitorData) => ReactNode;
}) {
  const id = useId();
  return (
    <section className={`dba-mon-tile${wide ? ' dba-mon-tile--wide' : ''}`} aria-labelledby={id}>
      <h3 id={id} className="dba-mon-tile__title">{title}</h3>
      {section ? <DbaSectionView section={section} title={title}>{children}</DbaSectionView> : <p className="dba-mon-muted">Waiting for the first sample…</p>}
    </section>
  );
}

/** A sparkline with its numbers as the accessible name (the text equivalent). */
export function Sparkline({ points, label, format }: { points: SeriesPoint[] | undefined; label: string; format: (v: number) => string }) {
  const data = points ?? [];
  if (data.length < 2) return <span className="dba-mon-muted dba-mon-spark-empty">collecting…</span>;
  const values = data.map((p) => p.value);
  const min = Math.min(...values);
  const max = Math.max(...values);
  const t0 = data[0].at;
  const span = Math.max(1, data[data.length - 1].at - t0);
  const w = 120;
  const h = 28;
  const y = (v: number) => (max === min ? h / 2 : h - 2 - ((v - min) / (max - min)) * (h - 4));
  const path = data.map((p, i) => `${i === 0 ? 'M' : 'L'}${(((p.at - t0) / span) * w).toFixed(1)},${y(p.value).toFixed(1)}`).join(' ');
  return (
    <svg className="dba-mon-spark" width={w} height={h} viewBox={`0 0 ${w} ${h}`} role="img"
      aria-label={`${label}: now ${format(values[values.length - 1])}, low ${format(min)}, high ${format(max)} over ${Math.round(span / 1000)} s`}>
      <path d={path} fill="none" stroke="var(--accent-action)" strokeWidth={1.5} />
    </svg>
  );
}

/** A row set as a table, columns by spec, cut at `limit` rows with a count of the rest. */
export function RowTable({ columns, rows, caption, limit = 50, rowClass, actions }: {
  columns: DbaColumnSpec[];
  rows: DbaRow[];
  caption: string;
  limit?: number;
  rowClass?: (row: DbaRow) => string | undefined;
  /** A last column of per-row buttons (the sessions' cancel / end). */
  actions?: (row: DbaRow) => ReactNode;
}) {
  if (rows.length === 0) return <p className="dba-mon-muted">None right now.</p>;
  const shown = rows.slice(0, limit);
  return (
    <div className="dba-mon-table-wrap">
      <table className="dba-mon-table">
        <caption className="dba-mon-sr">{caption}</caption>
        <thead><tr>{columns.map((c) => <th key={c.key} scope="col">{c.label}{c.estimated ? ' ≈' : ''}</th>)}{actions && <th scope="col">Actions</th>}</tr></thead>
        <tbody>
          {shown.map((row, i) => (
            <tr key={i} className={rowClass?.(row)}>
              {columns.map((c) => (
                <td key={c.key} className={c.unit === 'text' || c.unit === 'time' ? undefined : 'dba-num'}>
                  {formatValue(row.values[c.key], c.unit)}
                </td>
              ))}
              {actions && <td>{actions(row)}</td>}
            </tr>
          ))}
        </tbody>
      </table>
      {rows.length > shown.length && <p className="dba-mon-muted">{rows.length - shown.length} more not shown.</p>}
    </div>
  );
}

function Truncated({ data }: { data: DbaMonitorData }) {
  return data.counters.truncated ? <p className="dba-mon-muted">Showing the first 500; more exist.</p> : null;
}

const label = (key: string) => COUNTER_LABELS[key] ?? key;

export function ThroughputTile({ state }: { state: MonitorState }) {
  const section = state.last?.snapshot.sections.throughput;
  return (
    <Tile title="Throughput" section={section}>
      {(data) => {
        const headline = HEADLINE_COUNTERS.find((key) => key in data.counters);
        const rate = headline ? state.rates[`throughput.${headline}`] : undefined;
        const others = Object.keys(data.counters).filter((key) => key !== headline && key !== 'truncated');
        return (
          <>
            {headline && (
              <div className="dba-mon-headline">
                <span className="dba-mon-big">{rate === undefined ? '…' : formatCount(rate)}</span>
                <span>{label(headline)}</span>
                <Sparkline points={state.series[`throughput.${headline}`]} label={label(headline)} format={formatCount} />
              </div>
            )}
            <dl className="dba-mon-pairs">
              {others.map((key) => {
                const value = isCumulative(key) ? state.rates[`throughput.${key}`] : data.counters[key];
                return (
                  <div key={key}>
                    <dt>{label(key)}</dt>
                    <dd>{value === undefined ? '…' : isCumulative(key) ? formatRate(key, value) : formatCount(value)}</dd>
                  </div>
                );
              })}
            </dl>
          </>
        );
      }}
    </Tile>
  );
}

export function CacheTile({ state }: { state: MonitorState }) {
  const section = state.last?.snapshot.sections.cache;
  return (
    <Tile title="Cache" section={section}>
      {(data) => {
        const interval = intervalHitPct(state);
        const hit = data.counters.bufferHitPct;
        return (
          <>
            {hit !== undefined && (
              <div className="dba-mon-headline">
                <span className="dba-mon-big">{formatPct(interval ?? hit)}</span>
                <span>Buffer hit{interval !== null ? ' (last interval)' : ' (since start)'}</span>
                <Sparkline points={state.series['cache.bufferHitPct']} label="Buffer hit since start" format={formatPct} />
              </div>
            )}
            <dl className="dba-mon-pairs">
              {Object.keys(data.counters).filter((key) => key !== 'bufferHitPct' && key !== 'truncated').map((key) => {
                const value = isCumulative(key) ? state.rates[`cache.${key}`] : data.counters[key];
                const shown = value === undefined ? '…'
                  : isCumulative(key) ? formatRate(key, value)
                    : key.endsWith('Pct') ? formatPct(value)
                      : key.endsWith('Sec') ? formatMs(value * 1000)
                        : key.endsWith('Bytes') ? formatBytes(value) : formatCount(value);
                return <div key={key}><dt>{label(key)}</dt><dd>{shown}</dd></div>;
              })}
            </dl>
          </>
        );
      }}
    </Tile>
  );
}

export function SessionsTile({ state, sessionActions = null }: { state: MonitorState; sessionActions?: SessionActionsApi | null }) {
  const section = state.last?.snapshot.sections.sessions;
  const [open, setOpen] = useState(false);
  return (
    <Tile title="Sessions" section={section} wide={open}>
      {(data) => (
        <>
          <dl className="dba-mon-pairs dba-mon-pairs--row">
            <div><dt>Active</dt><dd>{formatCount(data.counters.active ?? 0)}</dd></div>
            <div><dt>Idle</dt><dd>{formatCount(data.counters.idle ?? 0)}</dd></div>
            <div><dt>Idle in transaction</dt><dd>{formatCount(data.counters.idleInTransaction ?? 0)}</dd></div>
            <div className={data.counters.blocked ? 'dba-mon-warn' : undefined}><dt>Blocked</dt><dd>{formatCount(data.counters.blocked ?? 0)}</dd></div>
          </dl>
          <Sparkline points={state.series['sessions.active']} label="Active sessions" format={formatCount} />
          <button type="button" className="dba-link-button" aria-expanded={open} onClick={() => setOpen((v) => !v)}>
            {open ? 'Hide sessions' : `Show ${plural(data.rows.length, 'session')}`}
          </button>
          {open && <RowTable columns={data.columns} rows={data.rows} caption="Sessions" limit={200}
            actions={sessionActions ? (row) => <SessionActionButtons api={sessionActions} sessionId={row.values.sessionId} /> : undefined}
            rowClass={(row) => (row.values.blockedBy ? 'dba-mon-row--blocked' : undefined)} />}
          <Truncated data={data} />
        </>
      )}
    </Tile>
  );
}

/** The blocking chain as a tree (head blockers at the roots); a ring is a deadlock in progress. */
export function BlockingTile({ state, sessionActions = null }: { state: MonitorState; sessionActions?: SessionActionsApi | null }) {
  const section = state.last?.snapshot.sections.blocking;
  return (
    <Tile title="Blocking chain" section={section} wide={!!section?.data?.rows.length}>
      {(data) => {
        if (data.rows.length === 0) return <p className="dba-mon-ok">No session is blocked.</p>;
        const deadlock = (data.counters.deadlock ?? 0) > 0;
        return (
          <>
            {deadlock && (
              <p className="dba-mon-deadlock" role="status">
                Deadlock in progress: sessions are waiting on each other in a ring. The engine's deadlock monitor normally ends one of them within seconds.
              </p>
            )}
            <p className="dba-mon-muted">
              {formatCount(data.counters.blocked ?? 0)} blocked behind {formatCount(data.counters.headBlockers ?? 0)} head blocker{data.counters.headBlockers === 1 ? '' : 's'}.
            </p>
            <ul className="dba-mon-chain" aria-label="Blocking chain">
              {data.rows.map((row, i) => {
                const v = row.values;
                const head = v.head === true;
                return (
                  <li key={i} className={`dba-mon-chain__node${head ? ' dba-mon-chain__node--head' : ''}${v.inCycle ? ' dba-mon-chain__node--cycle' : ''}`}
                    style={{ marginInlineStart: `${Number(v.depth ?? 0) * 1.25}rem` }}>
                    <span className="dba-mon-chain__who">
                      {head ? 'Head blocker ' : v.inCycle ? 'In a deadlock ring: ' : 'Waits: '}session {String(v.sessionId)}
                      {v.blockedBy ? ` (blocked by ${String(v.blockedBy)})` : ''}
                    </span>
                    <span className="dba-mon-chain__meta">
                      {[v.login, v.program, v.database, v.state].filter((x) => typeof x === 'string' && x).join(' · ')}
                      {v.waitType ? ` · ${String(v.waitType)}` : ''}
                      {typeof v.waitMs === 'number' ? ` · ${formatMs(v.waitMs)}` : ''}
                      {typeof v.blockedCount === 'number' && v.blockedCount > 0 ? ` · ${v.blockedCount} waiting on it` : ''}
                    </span>
                    {typeof v.statement === 'string' && v.statement && <code className="dba-mon-chain__sql">{v.statement}</code>}
                    {/* The head blocker is the one to end; any waiter can be too. */}
                    <SessionActionButtons api={sessionActions} sessionId={v.sessionId} />
                  </li>
                );
              })}
            </ul>
          </>
        );
      }}
    </Tile>
  );
}

export function WaitsTile({ state }: { state: MonitorState }) {
  const section = state.last?.snapshot.sections.waits;
  return (
    <Tile title="Waits" section={section} wide>
      {() => {
        const waits = topWaits(state, 10);
        if (waits.length === 0) return <p className="dba-mon-ok">Nothing is waiting.</p>;
        const sampled = waits.some((w) => w.sampled);
        const max = Math.max(...waits.map((w) => w.value), 1e-9);
        const overTime = waitsOverTime(state, waits, state.last?.at ?? 0);
        return (
          <>
          <table className="dba-mon-table dba-mon-waits">
            <caption className="dba-mon-sr">Top waits</caption>
            <thead>
              <tr>
                <th scope="col">Wait</th>
                <th scope="col">{sampled ? 'Sessions waiting' : 'Waited per second'}</th>
                {!sampled && <th scope="col">Waits/s</th>}
              </tr>
            </thead>
            <tbody>
              {waits.map((w) => (
                <tr key={w.waitType}>
                  <th scope="row" className="dba-mon-waits__name">
                    {w.waitType}
                    {w.waitingNow > 0 && (
                      <span className="dba-mon-waits__now">
                        {` · ${formatCount(w.waitingNow)} waiting now`}{w.waitingNowMs !== null ? ` (${formatMs(w.waitingNowMs)})` : ''}
                      </span>
                    )}
                  </th>
                  <td className="dba-num">
                    <span className="dba-mon-bar" aria-hidden="true"><span style={{ width: `${(100 * w.value) / max}%` }} /></span>
                    {sampled ? formatCount(w.value) : formatMs(w.value)}
                  </td>
                  {!sampled && <td className="dba-num">{w.waitsPerSecond === null ? '…' : formatCount(w.waitsPerSecond)}</td>}
                </tr>
              ))}
            </tbody>
          </table>
          <Heatmap
            title="Waits over the last 15 minutes"
            rows={overTime.rows}
            columns={overTime.columns}
            cells={overTime.cells}
            formatValue={sampled ? formatCount : formatMs}
            lowLabel={sampled ? 'Fewer sessions' : 'Less waiting'}
            highLabel={sampled ? 'More sessions' : 'More waiting'}
          />
          </>
        );
      }}
    </Tile>
  );
}

export function IoTile({ state, sqlite }: { state: MonitorState; sqlite: boolean }) {
  const section = state.last?.snapshot.sections.io;
  return (
    <Tile title={sqlite ? 'Database files' : 'I/O'} section={section} wide>
      {(data) => {
        if (sqlite) return <RowTable columns={data.columns} rows={data.rows} caption="Database files" />;
        const files = fileIo(state).slice(0, 15);
        return (
          <>
            <table className="dba-mon-table">
              <caption className="dba-mon-sr">I/O</caption>
              <thead>
                <tr>
                  <th scope="col">{ioLabelHeader(data.columns)}</th><th scope="col">Read/s</th><th scope="col">Written/s</th>
                  <th scope="col">Avg read stall</th><th scope="col">Avg write stall</th>
                  {files.some((f) => f.sizeBytes !== null) && <th scope="col">Size</th>}
                </tr>
              </thead>
              <tbody>
                {files.map((f) => (
                  <tr key={f.key}>
                    <th scope="row" className="dba-mon-io__name">{f.label}</th>
                    <td className="dba-num">{f.readBytesPerSec === null ? '…' : `${formatBytes(f.readBytesPerSec)}/s`}</td>
                    <td className="dba-num">{f.writeBytesPerSec === null ? '…' : `${formatBytes(f.writeBytesPerSec)}/s`}</td>
                    <td className="dba-num">{f.avgReadStallMs === null ? '–' : formatMs(f.avgReadStallMs)}</td>
                    <td className="dba-num">{f.avgWriteStallMs === null ? '–' : formatMs(f.avgWriteStallMs)}</td>
                    {files.some((x) => x.sizeBytes !== null) && <td className="dba-num">{f.sizeBytes === null ? '–' : formatBytes(f.sizeBytes)}</td>}
                  </tr>
                ))}
              </tbody>
            </table>
            <Truncated data={data} />
          </>
        );
      }}
    </Tile>
  );
}

export function RunningTile({ state }: { state: MonitorState }) {
  const section = state.last?.snapshot.sections.running;
  return (
    <Tile title="Running now" section={section} wide>
      {(data) => (
        <>
          <RowTable columns={data.columns} rows={data.rows} caption="Requests running now" limit={25}
            rowClass={(row) => (row.values.blockedBy ? 'dba-mon-row--blocked' : undefined)} />
          <Truncated data={data} />
        </>
      )}
    </Tile>
  );
}
