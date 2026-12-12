import { useId, useState } from 'react';
import { dbaQueryDetail, dbaTopQueries } from '../dba-bridge';
import { DbaRequestStatus, DbaSectionView } from '../DbaUnavailableCard';
import type { DbaQueryDetail, DbaRuntimeSeries, DbaTopQueries, DbaTopQueryOrder, DbaTopQuerySource, DbaTopQueryWindow } from '../types';
import { useDbaRequest } from '../useDbaRequest';
import { PlanDialog, type PlanTarget } from '../plan/PlanDialog';
import { formatStat, isNumericColumn } from './format';
import './queries.css';
import { plural } from '../../lib/plural';

const WINDOWS: [DbaTopQueryWindow, string][] = [
  ['1h', 'Last hour'],
  ['24h', 'Last 24 hours'],
  ['7d', 'Last 7 days'],
];

/** Picks the engine's own statistics first; the server answers 'cache' with its native source. */
const FIRST_SOURCE: DbaTopQuerySource = 'cache';

/**
 * Top queries (spec 2c): the engine's statement statistics (plan cache or Query Store,
 * pg_stat_statements, the digest summary) or a recording, ranked by the order the user picks,
 * total or per execution. The engine names its own sources and orders, so the pickers list
 * only what this server can answer. Selecting a statement shows its full text, every
 * statistic, its plans and (Query Store) a runtime series; Open plan shows the stored plan
 * or, for a recording, the estimated plan of the recorded text.
 */
export function QueriesView() {
  const ids = useId();
  const [source, setSource] = useState<DbaTopQuerySource>(FIRST_SOURCE);
  const [orderBy, setOrderBy] = useState<DbaTopQueryOrder>('duration');
  const [perExecution, setPerExecution] = useState(false);
  const [window, setWindow] = useState<DbaTopQueryWindow>('24h');
  const [selected, setSelected] = useState<string | null>(null);
  const [planTarget, setPlanTarget] = useState<PlanTarget | null>(null);

  const top = useDbaRequest(
    (signal) => dbaTopQueries({ source, orderBy, perExecution, ...(source === 'querystore' ? { window } : {}) }, { signal }),
    [source, orderBy, perExecution, window],
  );
  const offered = top.data?.data ?? null;

  return (
    <div className="dba-view dba-queries">
      <div className="dba-queries__controls" role="group" aria-label="Top queries options">
        <label htmlFor={`${ids}-source`}>Source</label>
        <select
          id={`${ids}-source`}
          value={offered?.source ?? source}
          onChange={(e) => { setSource(e.target.value as DbaTopQuerySource); setSelected(null); }}
        >
          {(offered?.sources ?? [{ key: source, label: 'Statement statistics' }]).map((s) => (
            <option key={s.key} value={s.key}>{s.label}</option>
          ))}
        </select>
        <label htmlFor={`${ids}-order`}>Order by</label>
        <select id={`${ids}-order`} value={orderBy} onChange={(e) => setOrderBy(e.target.value as DbaTopQueryOrder)}>
          {(offered?.orders ?? [{ key: 'duration', label: 'Duration' }]).map((o) => (
            <option key={o.key} value={o.key}>{o.label}</option>
          ))}
        </select>
        <label className="dba-queries__check">
          <input type="checkbox" checked={perExecution} onChange={(e) => setPerExecution(e.target.checked)} />
          Per execution
        </label>
        {(offered?.source ?? source) === 'querystore' && (
          <>
            <label htmlFor={`${ids}-window`}>Window</label>
            <select id={`${ids}-window`} value={window} onChange={(e) => setWindow(e.target.value as DbaTopQueryWindow)}>
              {WINDOWS.map(([key, label]) => <option key={key} value={key}>{label}</option>)}
            </select>
          </>
        )}
        <button type="button" className="bifrost-btn" onClick={top.reload} disabled={top.loading}>Refresh</button>
      </div>
      <DbaRequestStatus loading={top.loading} error={top.error} onRetry={top.reload} />
      {top.data && (
        <DbaSectionView section={top.data} title="Top queries">
          {(data) => <TopQueriesTable data={data} selected={selected} onSelect={setSelected} />}
        </DbaSectionView>
      )}
      {selected && (
        <QueryDetailPanel
          queryRef={selected}
          onOpenPlan={(planRef, label) => setPlanTarget({ planRef, title: `Plan: ${label}` })}
        />
      )}
      <PlanDialog target={planTarget} onClose={() => setPlanTarget(null)} />
    </div>
  );
}

function TopQueriesTable({ data, selected, onSelect }: { data: DbaTopQueries; selected: string | null; onSelect: (ref: string) => void }) {
  if (data.rows.length === 0) {
    return <p className="dba-queries__empty">No statements yet. Run some queries, or pick another source.</p>;
  }
  return (
    <>
      <p className="dba-queries__since">
        {data.since ? `Statistics since ${formatStat(data.since, 'time')}.` : null}
        {data.truncated ? ` Showing the top ${data.rows.length}.` : ''}
      </p>
      <div className="dba-queries__table-wrap">
        <table className="dba-queries__table">
          <caption className="bifrost-sr-only">Top queries</caption>
          <thead>
            <tr>
              <th scope="col">Statement</th>
              {data.columns.map((c) => (
                <th key={c.key} scope="col" className={isNumericColumn(c) ? 'dba-queries__num' : undefined}>{c.label}</th>
              ))}
            </tr>
          </thead>
          <tbody>
            {data.rows.map((row) => (
              <tr key={row.queryRef} aria-selected={row.queryRef === selected}>
                <th scope="row" className="dba-queries__text">
                  <button type="button" className="dba-link-button" aria-pressed={row.queryRef === selected} onClick={() => onSelect(row.queryRef)}>
                    <code>{row.textPreview}</code>
                  </button>
                  {row.database && <span className="dba-queries__db">{row.database}</span>}
                </th>
                {data.columns.map((c) => (
                  <td key={c.key} className={isNumericColumn(c) ? 'dba-queries__num' : undefined}>{formatStat(row.values[c.key], c.unit)}</td>
                ))}
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </>
  );
}

function QueryDetailPanel({ queryRef, onOpenPlan }: { queryRef: string; onOpenPlan: (planRef: string, label: string) => void }) {
  const detail = useDbaRequest((signal) => dbaQueryDetail({ queryRef }, { signal }), [queryRef]);
  return (
    <section className="dba-queries__detail" aria-label="Selected statement">
      <DbaRequestStatus loading={detail.loading} error={detail.error} onRetry={detail.reload} />
      {detail.data && (
        <DbaSectionView section={detail.data} title="Statement detail">
          {(d) => <QueryDetailBody detail={d} onOpenPlan={onOpenPlan} />}
        </DbaSectionView>
      )}
    </section>
  );
}

function QueryDetailBody({ detail, onOpenPlan }: { detail: DbaQueryDetail; onOpenPlan: (planRef: string, label: string) => void }) {
  return (
    <>
      <h3 className="dba-queries__detail-title">Statement</h3>
      <pre className="dba-queries__statement" tabIndex={0} aria-label="Statement text"><code>{detail.text}</code></pre>
      <dl className="dba-queries__stats">
        {detail.statColumns.map((c) => (
          <div key={c.key}><dt>{c.label}</dt><dd>{formatStat(detail.stats[c.key], c.unit)}</dd></div>
        ))}
      </dl>
      {detail.plans.length > 0 && (
        <>
          <h4>Plans</h4>
          <ul className="dba-queries__plans">
            {detail.plans.map((p) => (
              <li key={p.planRef}>
                <span>{p.label}{p.forced ? ' (forced)' : ''}</span>{' '}
                <button type="button" className="bifrost-btn" onClick={() => onOpenPlan(p.planRef, p.label)}>Open plan</button>
                {detail.runtimeSeries?.filter((s) => s.planRef === p.planRef).map((s) => <Sparkline key={s.metric} series={s} />)}
              </li>
            ))}
          </ul>
        </>
      )}
    </>
  );
}

const SPARK_W = 160;
const SPARK_H = 32;

/** A runtime series as a small line, described in text for screen readers. */
export function Sparkline({ series }: { series: DbaRuntimeSeries }) {
  const values = series.points.map((p) => p.value);
  if (values.length === 0) return null;
  const min = Math.min(...values);
  const max = Math.max(...values);
  const span = max - min || 1;
  const step = values.length > 1 ? SPARK_W / (values.length - 1) : 0;
  const points = values.map((v, i) => `${(i * step).toFixed(1)},${(SPARK_H - 2 - ((v - min) / span) * (SPARK_H - 4)).toFixed(1)}`).join(' ');
  const label = series.metric === 'avgDurationMs' ? 'Average duration' : series.metric;
  const unit = series.metric.endsWith('Ms') ? 'ms' : 'count';
  return (
    <svg
      className="dba-queries__spark"
      width={SPARK_W}
      height={SPARK_H}
      viewBox={`0 0 ${SPARK_W} ${SPARK_H}`}
      role="img"
      aria-label={`${label} over ${plural(values.length, 'interval')}: from ${formatStat(values[0], unit)} to ${formatStat(values[values.length - 1], unit)}, peak ${formatStat(max, unit)}`}
    >
      <polyline points={points} fill="none" stroke="currentColor" strokeWidth={1.5} />
    </svg>
  );
}
