import { useEffect, useId, useMemo, useState } from 'react';
import { ConfirmDialog } from '@standardbeagle/edit-db';
import { Bar, BarChart, CartesianGrid, ResponsiveContainer, Scatter, ScatterChart, Tooltip, XAxis, YAxis, ZAxis } from 'recharts';
import { bridgeErrorText } from '../../lib/native-bridge';
import { dbaDdlPreview, dbaIndexHealth } from '../dba-bridge';
import { DbaRequestStatus, DbaSectionView, DbaUnavailableCard } from '../DbaUnavailableCard';
import { DdlPreviewDialog } from '../ddl/DdlPreviewDialog';
import type { DbaColumnSpec, DbaDdlAction, DbaDdlApplyResponse, DbaDdlPreviewResponse, DbaIndexHealthResponse, DbaOverlapGroup, DbaScanMode, DbaUnavailable } from '../types';
import { useDbaRequest } from '../useDbaRequest';
import { Heatmap } from '../viz/Heatmap';
import {
  actionLabel,
  densityHeatmap,
  filterRows,
  formatValue,
  fragmentationHistogram,
  joinRows,
  KEY,
  list,
  replaceTableRows,
  logAxis,
  sizeUsagePoints,
  sortRows,
  summarize,
  usageHeatmap,
  visibleColumns,
  type IndexHealthFilter,
  type IndexHealthRow,
} from './index-health-model';
import './index-health.css';
import { formatBytes, formatByteTick } from '../bytes';
import { formatTimestamp } from '../time';
import { plural } from '../../lib/plural';

const MODES: [DbaScanMode, string, string][] = [
  ['quick', 'Quick', 'Reads allocation metadata only: seconds, even on large databases.'],
  ['sampled', 'Sampled', 'Reads a sample of leaf pages: measures page density.'],
  ['detailed', 'Detailed', 'Reads every page of every index: exact, and slow on large databases.'],
];

const FILTERS: [IndexHealthFilter, string][] = [
  ['all', 'All'],
  ['attention', 'Needs attention'],
  ['unused', 'Unused'],
  ['overlap', 'Overlapping'],
];

interface Pending {
  action: string;
  label: string;
  preview: DbaDdlPreviewResponse;
}

/**
 * Index health (spec 2b): fragmentation, page density, usage, unused and overlapping indexes for
 * the connected database, with a maintenance action per row that opens the DDL preview and runs
 * only on confirm. A quick scan runs when the tab opens; Sampled and Detailed are a choice (and
 * Detailed asks first, naming how much it reads). One table can be rescanned in a heavier mode
 * without rescanning the rest.
 */
export function IndexHealthView() {
  const [mode, setMode] = useState<DbaScanMode>('quick');
  const [scanMode, setScanMode] = useState<DbaScanMode>('quick');
  const [askDetailed, setAskDetailed] = useState(false);
  const health = useDbaRequest((signal) => dbaIndexHealth({ mode: scanMode }, { signal }), [scanMode]);
  const [rows, setRows] = useState<IndexHealthRow[]>([]);
  const [filter, setFilter] = useState<IndexHealthFilter>('all');
  const [sort, setSort] = useState<{ key: string; direction: 'ascending' | 'descending' }>({ key: KEY.pages, direction: 'descending' });
  const [pending, setPending] = useState<Pending | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [refusal, setRefusal] = useState<DbaUnavailable | null>(null);
  const [busy, setBusy] = useState<string | null>(null);

  useEffect(() => {
    if (health.data) setRows(joinRows(health.data));
  }, [health.data]);

  const data = health.data;
  const columns = useMemo(() => (data ? visibleColumns(data.columns, rows) : []), [data, rows]);
  const shown = useMemo(() => sortRows(filterRows(rows, filter), sort.key, sort.direction), [rows, filter, sort]);
  const totals = useMemo(() => summarize(rows, data?.overlap.data?.length ?? 0), [rows, data]);

  const scan = () => {
    if (mode === 'detailed') {
      setAskDetailed(true);
      return;
    }
    if (mode === scanMode) health.reload();
    else setScanMode(mode);
  };

  const preview = async (action: string, row: { ref: IndexHealthRow['ref']; name: string }) => {
    if (!row.ref) return;
    setNotice(null);
    setRefusal(null);
    setBusy(`${action}:${row.ref.id}`);
    try {
      const section = await dbaDdlPreview({ action: action as DbaDdlAction, target: row.ref });
      if (section.data) setPending({ action, label: `${actionLabel(action)} ${row.name}`, preview: section.data });
      else setRefusal(section.unavailable);
    } catch (err) {
      setNotice(bridgeErrorText(err));
    } finally {
      setBusy(null);
    }
  };

  const rescanTable = async (tableId: string, name: string) => {
    setBusy(`rescan:${tableId}`);
    setNotice(null);
    try {
      const fresh = await dbaIndexHealth({ scope: { kind: 'table', id: tableId }, mode: 'sampled', include: ['physical', 'usage'] });
      setRows((current) => replaceTableRows(current, tableId, joinRows(fresh)));
      setNotice(`${name} rescanned in Sampled mode.`);
    } catch (err) {
      setNotice(bridgeErrorText(err));
    } finally {
      setBusy(null);
    }
  };

  const applied = (result: DbaDdlApplyResponse) => {
    const label = pending?.label ?? 'The change';
    setNotice(`${label} finished in ${result.elapsedMs.toLocaleString()} ms.${result.messages.length ? ` ${result.messages.join(' ')}` : ''}`);
    health.reload();
  };

  return (
    <div className="dba-view dba-indexes">
      <div className="dba-indexes__toolbar" role="group" aria-label="Scan">
        <fieldset className="dba-indexes__modes">
          <legend>Scan mode</legend>
          {MODES.map(([value, label, hint]) => (
            <label key={value} title={hint}>
              <input type="radio" name="dba-index-mode" value={value} checked={mode === value} onChange={() => setMode(value)} />
              {label}
            </label>
          ))}
        </fieldset>
        <button type="button" className="dba-indexes__button" onClick={scan} disabled={health.loading}>
          {health.loading ? 'Scanning…' : 'Scan'}
        </button>
        {health.loading && (
          <button type="button" className="dba-indexes__button" onClick={health.cancel}>Cancel</button>
        )}
        <span className="dba-status-line">
          {data ? `Last scan: ${MODES.find(([m]) => m === scanMode)?.[1]}.` : ''}
          {data?.countersSince ? ` Usage counted since ${formatTimestamp(data.countersSince)}.` : ''}
        </span>
      </div>

      <DbaRequestStatus loading={health.loading && !data} error={health.error} onRetry={health.reload} />
      {notice && <p className="dba-status-line dba-indexes__notice" role="status">{notice}</p>}
      {refusal && <DbaUnavailableCard reason={refusal} title="Maintenance" />}

      {data && (
        <>
          <ul className="dba-indexes__tiles" aria-label="Summary">
            <li><span className="dba-indexes__tile-value">{totals.indexes.toLocaleString()}</span> indexes</li>
            <li><span className="dba-indexes__tile-value">{formatBytes(totals.totalBytes)}</span> in indexes</li>
            <li><span className="dba-indexes__tile-value">{totals.attention.toLocaleString()}</span> need maintenance</li>
            <li><span className="dba-indexes__tile-value">{totals.unused.toLocaleString()}</span> unused</li>
            <li><span className="dba-indexes__tile-value">{totals.overlapGroups.toLocaleString()}</span> overlapping groups</li>
          </ul>

          <SectionNotes health={data} />

          <div className="dba-indexes__filters" role="radiogroup" aria-label="Show">
            {FILTERS.map(([value, label]) => (
              <button
                key={value}
                type="button"
                role="radio"
                aria-checked={filter === value}
                className="dba-indexes__chip"
                onClick={() => setFilter(value)}
              >
                {label}
              </button>
            ))}
          </div>

          {rows.length > 0 ? (
            <IndexTable
              columns={columns}
              rows={shown}
              sort={sort}
              onSort={(key) => setSort((s) => ({ key, direction: s.key === key && s.direction === 'descending' ? 'ascending' : 'descending' }))}
              busy={busy}
              canRescan={scanMode === 'quick'}
              onPreview={(action, row) => void preview(action, row)}
              onRescan={(tableId, name) => void rescanTable(tableId, name)}
            />
          ) : (
            !health.loading && <p className="dba-status-line">No indexes to show.</p>
          )}
          {(data.physical.data?.truncated || data.usage.data?.truncated) && (
            <p className="dba-status-line">Only the largest indexes are listed; scope the scan to a table to see the rest.</p>
          )}

          <DbaSectionView section={data.overlap} title="Overlapping indexes">
            {(groups) => <OverlapList groups={groups} busy={busy} onPreview={(action, row) => void preview(action, row)} />}
          </DbaSectionView>

          <Charts rows={rows} />
        </>
      )}

      <DdlPreviewDialog
        preview={pending?.preview ?? null}
        actionLabel={pending?.label ?? ''}
        destructive={pending?.action === 'drop-index'}
        onClose={() => setPending(null)}
        onApplied={applied}
      />
      <ConfirmDialog
        open={askDetailed}
        onOpenChange={(open) => { if (!open) setAskDetailed(false); }}
        title="Run a detailed scan?"
        confirmLabel="Scan every page"
        onConfirm={() => {
          setAskDetailed(false);
          if (scanMode === 'detailed') health.reload();
          else setScanMode('detailed');
        }}
        description={
          <p>
            {totals.totalPages > 0
              ? `This reads every page of ${formatBytes(totals.totalBytes)} of indexes (${plural(totals.totalPages, 'page')}). On a busy server it competes with other work while it runs.`
              : 'This reads every page of every index. On a large database it can take a long time.'}
          </p>
        }
      />
    </div>
  );
}

/** One line per section that is missing or partial, so a reader knows what the numbers leave out. */
function SectionNotes({ health }: { health: DbaIndexHealthResponse }) {
  const parts: [string, typeof health.physical | typeof health.usage][] = [['Fragmentation and density', health.physical], ['Usage', health.usage]];
  return (
    <>
      {parts.map(([title, section]) =>
        section.status === 'unavailable' && section.unavailable && section.unavailable.sentence !== 'Not requested.'
          ? <DbaUnavailableCard key={title} reason={section.unavailable} title={title} />
          : section.partial.length > 0
            ? (
              <ul key={title} className="dba-partial" aria-label={`${title}: notes`}>
                {section.partial.map((p, i) => (
                  <li key={`${p.code}-${i}`}>{p.sentence}{p.remedy ? <> <code>{p.remedy}</code></> : null}</li>
                ))}
              </ul>
            )
            : null,
      )}
    </>
  );
}

interface IndexTableProps {
  columns: DbaColumnSpec[];
  rows: IndexHealthRow[];
  sort: { key: string; direction: 'ascending' | 'descending' };
  onSort: (key: string) => void;
  busy: string | null;
  canRescan: boolean;
  onPreview: (action: string, row: { ref: IndexHealthRow['ref']; name: string }) => void;
  onRescan: (tableId: string, name: string) => void;
}

function IndexTable({ columns, rows, sort, onSort, busy, canRescan, onPreview, onRescan }: IndexTableProps) {
  return (
    <div className="dba-indexes__scroll" role="region" aria-label="Indexes" tabIndex={0}>
      <table className="dba-indexes__table">
        <thead>
          <tr>
            {columns.map((c) => (
              <th key={c.key} scope="col" aria-sort={sort.key === c.key ? sort.direction : 'none'}>
                <button type="button" className="dba-indexes__sort" onClick={() => onSort(c.key)}>
                  {c.label}{c.estimated ? ' ≈' : ''}
                </button>
              </th>
            ))}
            <th scope="col">Badges</th>
            <th scope="col" className="dba-indexes__actions">Maintenance</th>
          </tr>
        </thead>
        <tbody>
          {rows.map((row, i) => (
            <IndexRow key={`${row.ref?.id ?? 'row'}-${i}`} row={row} columns={columns} busy={busy} canRescan={canRescan} onPreview={onPreview} onRescan={onRescan} />
          ))}
        </tbody>
      </table>
    </div>
  );
}

function IndexRow({ row, columns, busy, canRescan, onPreview, onRescan }: Omit<IndexTableProps, 'rows' | 'sort' | 'onSort'> & { row: IndexHealthRow }) {
  const actions = list(row.values[KEY.actions]);
  const recommended = String(row.values[KEY.recommendedAction] ?? '');
  const [action, setAction] = useState(recommended || actions[0] || '');
  const name = String(row.values[KEY.index] ?? '');
  const tableId = String(row.values[KEY.tableId] ?? '');
  const selectId = useId();
  const badges = list(row.values[KEY.badges]);
  const working = busy === `${action}:${row.ref?.id ?? ''}`;

  return (
    <tr data-index={name} className={recommended ? 'dba-indexes__row--attention' : undefined}>
      {columns.map((c, i) => {
        const value = formatValue(row.values[c.key], c.unit, c.estimated);
        return i === 0
          ? <th key={c.key} scope="row">{value}</th>
          : <td key={c.key} className={c.unit === 'text' ? 'dba-indexes__text' : c.unit === 'time' ? undefined : 'dba-indexes__num'}>{value}</td>;
      })}
      <td>
        {badges.map((b) => (
          <span key={b} className={`dba-indexes__badge dba-indexes__badge--${b.split(' ')[0]}`}>{b}</span>
        ))}
      </td>
      <td className="dba-indexes__actions">
        <div className="dba-indexes__action-row">
          {actions.length > 0 && row.ref && (
            <>
              <label className="dba-sr-only" htmlFor={selectId}>Maintenance for {name}</label>
              <select id={selectId} value={action} onChange={(e) => setAction(e.target.value)}>
                {actions.map((a) => (
                  <option key={a} value={a}>{actionLabel(a)}{a === recommended ? ' (suggested)' : ''}</option>
                ))}
              </select>
              <button
                type="button"
                className="dba-indexes__button"
                aria-label={`Preview ${actionLabel(action).toLowerCase()} of ${name}`}
                disabled={working}
                aria-busy={working}
                onClick={() => onPreview(action, { ref: row.ref, name })}
              >
                Preview…
              </button>
            </>
          )}
          {canRescan && tableId && (
            <button
              type="button"
              className="dba-link-button"
              disabled={busy === `rescan:${tableId}`}
              onClick={() => onRescan(tableId, String(row.values[KEY.table] ?? ''))}
              aria-label={`Rescan ${String(row.values[KEY.table] ?? '')} in Sampled mode`}
            >
              Rescan
            </button>
          )}
        </div>
      </td>
    </tr>
  );
}

const KIND_LABEL: Record<string, string> = {
  'exact-duplicate': 'Exact duplicate',
  'left-prefix': 'Redundant prefix',
  'include-overlap': 'Overlapping includes',
};

/** The overlap groups with their suggestion; a group that names an index to drop offers its preview. */
function OverlapList({ groups, busy, onPreview }: { groups: DbaOverlapGroup[]; busy: string | null; onPreview: (action: string, row: { ref: IndexHealthRow['ref']; name: string }) => void }) {
  if (groups.length === 0) return <p className="dba-status-line">No duplicate or overlapping indexes.</p>;
  return (
    <section aria-label="Overlapping indexes" className="dba-indexes__overlap">
      <h4>Duplicate and overlapping indexes</h4>
      <ul>
        {groups.map((g, i) => {
          const drop = g.kind === 'exact-duplicate' ? g.indexes.slice(0, -1).map((ref, k) => ({ ref, name: g.indexNames[k] }))
            : g.kind === 'left-prefix' ? [{ ref: g.indexes[0], name: g.indexNames[0] }]
              : [];
          return (
            <li key={`${g.kind}-${i}`}>
              <span className="dba-indexes__badge">{KIND_LABEL[g.kind] ?? g.kind}</span>{' '}
              <strong>{g.indexNames.join(', ')}</strong>
              <p>{g.suggestion}</p>
              {drop.map((d) => (
                <button
                  key={d.ref.id}
                  type="button"
                  className="dba-indexes__button"
                  disabled={busy === `drop-index:${d.ref.id}`}
                  onClick={() => onPreview('drop-index', d)}
                >
                  Preview drop of {d.name}…
                </button>
              ))}
            </li>
          );
        })}
      </ul>
    </section>
  );
}

/** Usage heatmap, size against reads, and the fragmentation histogram; each with a table view. */
function Charts({ rows }: { rows: IndexHealthRow[] }) {
  const heat = useMemo(() => usageHeatmap(rows), [rows]);
  const density = useMemo(() => densityHeatmap(rows), [rows]);
  const histogram = useMemo(() => fragmentationHistogram(rows), [rows]);
  const points = useMemo(() => sizeUsagePoints(rows), [rows]);
  const readsAxis = useMemo(() => logAxis(Math.max(1, ...points.map((p) => p.reads + 1)), 10), [points]);
  const sizeAxis = useMemo(() => logAxis(Math.max(1, ...points.map((p) => p.sizeBytes + 1)), 1024), [points]);
  const [scatterTable, setScatterTable] = useState(false);
  const [histogramTable, setHistogramTable] = useState(false);
  const hasFragmentation = histogram.some((b) => b.indexes > 0);

  return (
    <div className="dba-indexes__charts">
      {density && (
        <Heatmap
          title="Page density by table"
          rows={density.rows}
          columns={density.columns}
          cells={density.cells}
          domain={[0, 100]}
          lowLabel="Empty pages"
          highLabel="Full pages"
          formatValue={(v) => `${Math.round(v)} %`}
          hideColumnHeaders
        />
      )}
      {heat && (
        <Heatmap
          title="Index usage by table: reads against writes"
          rows={heat.rows}
          columns={heat.columns}
          cells={heat.cells}
          scale="diverging"
          domain={[-1, 1]}
          lowLabel="Write-only"
          highLabel="Read-only"
          formatValue={(v) => `${Math.round(v * 100)} %`}
          hideColumnHeaders
        />
      )}
      {points.length > 0 && (
        <figure className="dba-indexes__chart">
          <figcaption>
            Size against reads{' '}
            <button type="button" className="dba-link-button" aria-pressed={scatterTable} onClick={() => setScatterTable((v) => !v)}>
              {scatterTable ? 'Show as chart' : 'Show as table'}
            </button>
          </figcaption>
          {scatterTable ? (
            <table className="dba-heatmap__table">
              <thead><tr><th scope="col">Index</th><th scope="col">Size</th><th scope="col">Reads</th><th scope="col">Writes</th></tr></thead>
              <tbody>{points.map((p) => <tr key={p.name}><th scope="row">{p.name}</th><td>{formatBytes(p.sizeBytes)}</td><td>{p.reads.toLocaleString()}</td><td>{p.writes.toLocaleString()}</td></tr>)}</tbody>
            </table>
          ) : (
            <div className="dba-indexes__chart-box" role="img" aria-label={`Scatter of ${plural(points.length, 'index', 'indexes')}: size against reads. Show as table for the values.`}>
              <ResponsiveContainer width="100%" height={260}>
                {/* The top and right margins leave room for the largest bubble's radius. */}
                <ScatterChart margin={{ top: 24, right: 28, bottom: 24, left: 16 }}>
                  <CartesianGrid stroke="var(--ui-border)" />
                  <XAxis type="number" dataKey="reads1" name="Reads" scale="log" domain={readsAxis.domain} ticks={readsAxis.ticks} allowDataOverflow={false} stroke="var(--text-secondary)"
                    tickFormatter={(v: number) => (v - 1).toLocaleString()} label={{ value: 'Reads', position: 'insideBottom', offset: -12, fill: 'var(--text-secondary)' }} />
                  <YAxis type="number" dataKey="size1" name="Size" scale="log" domain={sizeAxis.domain} ticks={sizeAxis.ticks} stroke="var(--text-secondary)"
                    tickFormatter={(v: number) => formatByteTick(v - 1)} width={72} />
                  <ZAxis type="number" dataKey="writes" range={[30, 400]} name="Writes" />
                  <Tooltip formatter={(value, name) => {
                    const n = Number(value);
                    return name === 'Size' ? formatBytes(n - 1) : name === 'Reads' ? (n - 1).toLocaleString() : n.toLocaleString();
                  }} />
                  <Scatter data={points.map((p) => ({ ...p, reads1: p.reads + 1, size1: p.sizeBytes + 1 }))} fill="var(--accent-action)" fillOpacity={0.6} />
                </ScatterChart>
              </ResponsiveContainer>
            </div>
          )}
        </figure>
      )}
      {hasFragmentation && (
        <figure className="dba-indexes__chart">
          <figcaption>
            Fragmentation distribution{' '}
            <button type="button" className="dba-link-button" aria-pressed={histogramTable} onClick={() => setHistogramTable((v) => !v)}>
              {histogramTable ? 'Show as chart' : 'Show as table'}
            </button>
          </figcaption>
          {histogramTable ? (
            <table className="dba-heatmap__table">
              <thead><tr><th scope="col">Fragmentation</th><th scope="col">Indexes</th><th scope="col">Pages</th></tr></thead>
              <tbody>{histogram.map((b) => <tr key={b.bucket}><th scope="row">{b.bucket}</th><td>{b.indexes}</td><td>{b.pages.toLocaleString()}</td></tr>)}</tbody>
            </table>
          ) : (
            <div className="dba-indexes__chart-box" role="img"
              aria-label={`Fragmentation histogram: ${histogram.filter((b) => b.indexes > 0).map((b) => `${b.indexes} in ${b.bucket}`).join(', ')}.`}>
              <ResponsiveContainer width="100%" height={220}>
                <BarChart data={histogram} margin={{ top: 8, right: 16, bottom: 8, left: 0 }}>
                  <CartesianGrid stroke="var(--ui-border)" />
                  <XAxis dataKey="bucket" stroke="var(--text-secondary)" />
                  <YAxis allowDecimals={false} stroke="var(--text-secondary)" />
                  <Tooltip />
                  <Bar dataKey="indexes" name="Indexes" fill="var(--accent-action)" />
                </BarChart>
              </ResponsiveContainer>
            </div>
          )}
        </figure>
      )}
    </div>
  );
}
