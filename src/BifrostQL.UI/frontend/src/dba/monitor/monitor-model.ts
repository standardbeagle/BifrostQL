import type { DbaColumnSpec, DbaMonitorData, DbaMonitorSnapshot, DbaRow, DbaSection } from '../types';

/**
 * The monitor's delta and rate engine (spec 2g). The host returns raw cumulative counters
 * with `sampledAt`; this turns two samples into per-second rates. A counter key ending in
 * `Total` (or a row column ending in `Total`) is cumulative; anything else is a gauge.
 * A drop in a cumulative value is a reset (server restart, counters cleared): that rate is
 * unknown for this sample and the series starts again. History keeps 15 minutes.
 */

export const TOTAL_SUFFIX = 'Total';
export const HISTORY_MS = 15 * 60_000;

export interface SeriesPoint {
  at: number;
  value: number;
}

export interface MonitorState {
  /** The last snapshot and when it was sampled (ms since epoch). */
  last: { at: number; snapshot: DbaMonitorSnapshot } | null;
  /** Per-second rates of every cumulative counter and row column in the last interval. */
  rates: Record<string, number>;
  /** Rates per row (section → row key → column → per second). */
  rowRates: Record<string, Record<string, Record<string, number>>>;
  /** Named series over the last 15 minutes (sparklines, the waits-over-time grid). */
  series: Record<string, SeriesPoint[]>;
}

export const EMPTY_MONITOR: MonitorState = { last: null, rates: {}, rowRates: {}, series: {} };

export const isCumulative = (key: string) => key.endsWith(TOTAL_SUFFIX) && key.length > TOTAL_SUFFIX.length;

/** The per-second rate between two cumulative values, or null when unknown (first sample, reset, no time). */
export function rate(previous: number | undefined, next: number | undefined, seconds: number): number | null {
  if (previous === undefined || next === undefined || !(seconds > 0)) return null;
  const delta = next - previous;
  if (delta < 0) return null;
  return delta / seconds;
}

function rowKey(row: DbaRow): string | null {
  const key = row.values.key;
  return typeof key === 'string' || typeof key === 'number' ? String(key) : null;
}

function numeric(value: unknown): number | undefined {
  return typeof value === 'number' && Number.isFinite(value) ? value : undefined;
}

function data(section: DbaSection<DbaMonitorData> | undefined): DbaMonitorData | null {
  return section && section.status !== 'unavailable' ? section.data : null;
}

/** Waits over time: the series name of one wait type. */
export const waitSeries = (waitType: string) => `wait:${waitType}`;

/**
 * Folds a new snapshot into the state: rates against the previous sample, and history
 * points for every counter rate, every gauge counter, and each wait type's wait time per
 * second (or, for sampled waits, its waiting sessions). Pure: returns a new state.
 */
export function advance(state: MonitorState, snapshot: DbaMonitorSnapshot): MonitorState {
  const at = Date.parse(snapshot.sampledAt);
  const now = Number.isFinite(at) ? at : Date.now();
  const previous = state.last;
  const seconds = previous ? (now - previous.at) / 1000 : 0;
  const rates: Record<string, number> = {};
  const rowRates: MonitorState['rowRates'] = {};
  const series: Record<string, SeriesPoint[]> = {};
  const resets = new Set<string>();
  const points: Record<string, number> = {};

  for (const [name, section] of Object.entries(snapshot.sections)) {
    const current = data(section);
    if (!current) continue;
    const before = previous ? data(previous.snapshot.sections[name]) : null;
    for (const [key, value] of Object.entries(current.counters)) {
      const id = `${name}.${key}`;
      if (isCumulative(key)) {
        const r = rate(before?.counters[key], value, seconds);
        if (r !== null) { rates[id] = r; points[id] = r; }
        else if (before && before.counters[key] !== undefined && value < before.counters[key]) resets.add(id);
      } else {
        points[id] = value;
      }
    }
    if (current.rows.length > 0 && current.rows.some((row) => rowKey(row) !== null)) {
      const prevRows = new Map((before?.rows ?? []).map((row) => [rowKey(row), row.values]));
      const sectionRates: Record<string, Record<string, number>> = {};
      for (const row of current.rows) {
        const key = rowKey(row);
        if (key === null) continue;
        const prior = prevRows.get(key);
        const perColumn: Record<string, number> = {};
        for (const [column, value] of Object.entries(row.values)) {
          if (!isCumulative(column)) continue;
          const r = rate(numeric(prior?.[column]), numeric(value), seconds);
          if (r !== null) perColumn[column] = r;
          else if (name === 'waits' && prior && (numeric(value) ?? 0) < (numeric(prior[column]) ?? 0)) resets.add(waitSeries(key));
        }
        sectionRates[key] = perColumn;
        if (name === 'waits') {
          const waited = perColumn.waitTimeMsTotal;
          const sampled = numeric(row.values.sessions);
          if (waited !== undefined) points[waitSeries(key)] = waited;
          else if (sampled !== undefined) points[waitSeries(key)] = sampled;
        }
      }
      rowRates[name] = sectionRates;
    }
  }

  const cutoff = now - HISTORY_MS;
  for (const [id, history] of Object.entries(state.series)) {
    if (resets.has(id)) continue; // a reset restarts the series
    const kept = history.filter((point) => point.at >= cutoff && point.at < now);
    if (kept.length > 0) series[id] = kept;
  }
  for (const [id, value] of Object.entries(points)) series[id] = [...(series[id] ?? []), { at: now, value }];
  // A wait type that stopped waiting gets a zero point so its row in the grid shows the gap.
  for (const id of Object.keys(series)) {
    if (id.startsWith('wait:') && !(id in points) && previous) series[id] = [...series[id], { at: now, value: 0 }];
  }

  return { last: { at: now, snapshot }, rates, rowRates, series };
}

export interface WaitDelta {
  waitType: string;
  /** Milliseconds waited per second over the last interval, or the sessions waiting now (sampled engines). */
  value: number;
  /** True when the value is sessions waiting at this poll (Postgres), not time waited. */
  sampled: boolean;
  /** Waits per second (cumulative engines). */
  waitsPerSecond: number | null;
  /** Tasks waiting on this type right now: a wait counts in the cumulative views only when it ends. */
  waitingNow: number;
  /** The longest of those waits so far, in milliseconds. */
  waitingNowMs: number | null;
}

/** The top waits by delta wait time (spec: top 10); before the second sample, by cumulative time. */
export function topWaits(state: MonitorState, limit = 10): WaitDelta[] {
  const section = state.last ? data(state.last.snapshot.sections.waits) : null;
  if (!section) return [];
  const rates = state.rowRates.waits ?? {};
  const rows = section.rows.map((row) => {
    const key = rowKey(row) ?? String(row.values.waitType ?? '');
    const sampled = numeric(row.values.sessions);
    const perSecond = rates[key]?.waitTimeMsTotal;
    return {
      waitType: String(row.values.waitType ?? key),
      value: sampled ?? perSecond ?? 0,
      sampled: sampled !== undefined,
      waitsPerSecond: rates[key]?.waitsTotal ?? null,
      cumulative: numeric(row.values.waitTimeMsTotal) ?? 0,
      waitingNow: numeric(row.values.waitingNow) ?? 0,
      waitingNowMs: numeric(row.values.waitingNowMs) ?? null,
    };
  });
  const haveRates = Object.values(rates).some((perColumn) => perColumn.waitTimeMsTotal !== undefined);
  return rows
    .sort((a, b) => b.waitingNow - a.waitingNow
      || (haveRates || a.sampled ? b.value - a.value : b.cumulative - a.cumulative)
      || a.waitType.localeCompare(b.waitType))
    .filter((row) => !haveRates || row.sampled || row.value > 0 || row.waitingNow > 0)
    .slice(0, limit)
    .map(({ waitType, value, sampled, waitsPerSecond, waitingNow, waitingNowMs }) => ({ waitType, value, sampled, waitsPerSecond, waitingNow, waitingNowMs }));
}

export interface FileIo {
  key: string;
  label: string;
  readBytesPerSec: number | null;
  writeBytesPerSec: number | null;
  /** Average stall per read / write over the interval (ms), from the stall and count deltas. */
  avgReadStallMs: number | null;
  avgWriteStallMs: number | null;
  sizeBytes: number | null;
}

/** I/O by file: bytes per second and average stall per operation over the last interval, busiest first. */
/** The row values that name an I/O row, in the order its label joins them. */
const IO_LABEL_KEYS = ['database', 'file', 'path', 'backendType', 'object', 'context'] as const;

/**
 * The header over the I/O rows' names, from the columns the engine sent: "File" on SQL Server
 * and MySQL, "Backend · Object · Context" for Postgres pg_stat_io and "Schema · Table" for its
 * per-table fallback. It said "File" over pg_stat_io's backend types.
 */
export function ioLabelHeader(columns: readonly DbaColumnSpec[]): string {
  const labels = IO_LABEL_KEYS.map((k) => columns.find((c) => c.key === k)?.label).filter((l): l is string => !!l);
  return labels.length ? labels.join(' · ') : 'File';
}

export function fileIo(state: MonitorState): FileIo[] {
  const section = state.last ? data(state.last.snapshot.sections.io) : null;
  if (!section) return [];
  const rates = state.rowRates.io ?? {};
  const perOp = (stall: number | undefined, ops: number | undefined) =>
    stall !== undefined && ops !== undefined && ops > 0 ? stall / ops : null;
  return section.rows
    .map((row) => {
      const key = rowKey(row) ?? '';
      const r = rates[key] ?? {};
      const v = row.values;
      const label = IO_LABEL_KEYS.map((k) => v[k])
        .filter((part) => typeof part === 'string' && part.length > 0).join(' · ') || key;
      return {
        key,
        label,
        readBytesPerSec: r.readBytesTotal ?? null,
        writeBytesPerSec: r.writeBytesTotal ?? null,
        avgReadStallMs: perOp(r.readStallMsTotal, r.readsTotal),
        avgWriteStallMs: perOp(r.writeStallMsTotal, r.writesTotal),
        sizeBytes: numeric(v.sizeBytes) ?? null,
      };
    })
    .sort((a, b) => ((b.readBytesPerSec ?? 0) + (b.writeBytesPerSec ?? 0)) - ((a.readBytesPerSec ?? 0) + (a.writeBytesPerSec ?? 0)) || a.label.localeCompare(b.label));
}

/** The throughput headline per engine: the first cumulative counter the snapshot has, in this order. */
export const HEADLINE_COUNTERS = ['batchRequestsTotal', 'transactionsTotal', 'questionsTotal'] as const;

export const COUNTER_LABELS: Record<string, string> = {
  batchRequestsTotal: 'Batch requests/s',
  transactionsTotal: 'Transactions/s',
  questionsTotal: 'Statements/s',
  compilationsTotal: 'Compilations/s',
  recompilationsTotal: 'Recompilations/s',
  logFlushesTotal: 'Log flushes/s',
  fullScansTotal: 'Full scans/s',
  pageSplitsTotal: 'Page splits/s',
  lockWaitsTotal: 'Lock waits/s',
  deadlocksTotal: 'Deadlocks/s',
  commitsTotal: 'Commits/s',
  rollbacksTotal: 'Rollbacks/s',
  rowsReturnedTotal: 'Rows returned/s',
  rowsFetchedTotal: 'Rows fetched/s',
  rowsInsertedTotal: 'Rows inserted/s',
  rowsUpdatedTotal: 'Rows updated/s',
  rowsDeletedTotal: 'Rows deleted/s',
  conflictsTotal: 'Recovery conflicts/s',
  selectsTotal: 'Selects/s',
  insertsTotal: 'Inserts/s',
  updatesTotal: 'Updates/s',
  deletesTotal: 'Deletes/s',
  slowQueriesTotal: 'Slow queries/s',
  fullJoinsTotal: 'Joins without an index/s',
  rowLockWaitsTotal: 'Row lock waits/s',
  bytesReceivedTotal: 'Bytes received/s',
  bytesSentTotal: 'Bytes sent/s',
  userConnections: 'Connections',
  processesBlocked: 'Blocked processes',
  threadsRunning: 'Threads running',
  bufferHitPct: 'Buffer cache hit',
  pageLifeExpectancySec: 'Page life expectancy',
  pageReadsTotal: 'Page reads/s',
  pageWritesTotal: 'Page writes/s',
  lazyWritesTotal: 'Lazy writes/s',
  workfilesTotal: 'Workfiles (spills)/s',
  worktablesTotal: 'Worktables/s',
  blockHitsTotal: 'Block hits/s',
  blockReadsTotal: 'Block reads/s',
  tempFilesTotal: 'Temp files (spills)/s',
  tempBytesTotal: 'Temp bytes/s',
  bufferRequestsTotal: 'Buffer pool requests/s',
  bufferDiskReadsTotal: 'Buffer pool disk reads/s',
  bufferPoolFreePct: 'Buffer pool free',
  bufferPoolDirtyPct: 'Buffer pool dirty',
  tempTablesTotal: 'Temp tables/s',
  tempDiskTablesTotal: 'Temp tables on disk (spills)/s',
  sortMergePassesTotal: 'Sort merge passes/s',
  cacheBytes: 'Page cache',
};

/** The hit ratio over the last interval, from hit and read deltas, when the engine gives both. */
export function intervalHitPct(state: MonitorState): number | null {
  const hits = state.rates['cache.blockHitsTotal'];
  const reads = state.rates['cache.blockReadsTotal'];
  if (hits !== undefined && reads !== undefined && hits + reads > 0) return (100 * hits) / (hits + reads);
  const requests = state.rates['cache.bufferRequestsTotal'];
  const disk = state.rates['cache.bufferDiskReadsTotal'];
  if (requests !== undefined && disk !== undefined && requests > 0) return Math.max(0, 100 * (1 - disk / requests));
  return null;
}

/**
 * Waits over time for the shared heatmap: a row per wait (in `waits` order), a column per
 * minute of the history window (oldest left), each cell the mean of that wait's series in the
 * minute; a minute with no sample is empty, not zero.
 */
export function waitsOverTime(state: MonitorState, waits: readonly WaitDelta[], now: number, slices = 15) {
  const width = HISTORY_MS / slices;
  const start = now - HISTORY_MS;
  const columns = Array.from({ length: slices }, (_, i) => {
    const ago = Math.round((HISTORY_MS - i * width) / 60_000);
    return { key: String(i), label: ago === 0 ? 'now' : `−${ago} min` };
  });
  const cells = waits.flatMap((w) => {
    const sums = new Array<number>(slices).fill(0);
    const counts = new Array<number>(slices).fill(0);
    for (const p of state.series[waitSeries(w.waitType)] ?? []) {
      const i = Math.floor((p.at - start) / width);
      if (i < 0 || i >= slices) continue;
      sums[i] += p.value;
      counts[i] += 1;
    }
    return columns.map((c, i) => ({ row: w.waitType, column: c.key, value: counts[i] ? sums[i] / counts[i] : null }));
  });
  return { rows: waits.map((w) => ({ key: w.waitType, label: w.waitType })), columns, cells };
}
