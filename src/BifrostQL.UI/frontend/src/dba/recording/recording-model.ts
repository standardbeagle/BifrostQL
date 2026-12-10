/**
 * Pure model of a live recording (spec 2e): merging the server's measurement into the row of
 * the bifrostui statement that sent it (the host pairs them through `correlatedSeq`), the live
 * table's client-side filters, the statement families, the latency distribution, and the
 * saved-object shape a recording is kept in. Nothing here branches on the engine.
 */
import type { DbaAggregateDelta, DbaCapturedStatement, DbaStopReason, DbaUnavailable } from '../types';

/** One row of the live table: an own statement, a server statement, or a merged pair. */
export interface RecordingRow {
  /** The row's key: the first-arrived half's seq. */
  key: number;
  at: string;
  /** api, console, builder, server, or `api + server` for a merged pair. */
  source: string;
  /** The own source of a merged pair (api/console/builder), else null. */
  ownSource: string | null;
  durationUs: number;
  /** The in-process duration of a merged pair's own half (the server's is `durationUs`). */
  ownDurationUs: number | null;
  cpuUs: number | null;
  logicalReads: number | null;
  rowsExamined: number | null;
  rows: number | null;
  database: string | null;
  user: string | null;
  app: string | null;
  text: string;
  /** The server's text of a merged pair, when it differs from the generated SQL. */
  serverText: string | null;
  textTruncated: boolean;
  fingerprint: string | null;
  graphQlPath: string | null;
  error: string | null;
  sampled: boolean;
  noIndexUsed: boolean;
  merged: boolean;
}

const OWN_SOURCES = new Set(['api', 'console', 'builder']);

export const isOwnSource = (source: string) => OWN_SOURCES.has(source);

function rowOf(e: DbaCapturedStatement): RecordingRow {
  return {
    key: e.seq,
    at: e.at,
    source: e.source,
    ownSource: null,
    durationUs: e.durationUs,
    ownDurationUs: null,
    cpuUs: e.cpuUs,
    logicalReads: e.logicalReads,
    rowsExamined: e.rowsExamined,
    rows: e.rows,
    database: e.database,
    user: e.user,
    app: e.app,
    text: e.text,
    serverText: null,
    textTruncated: e.textTruncated,
    fingerprint: e.fingerprint,
    graphQlPath: e.graphQlPath,
    error: e.error,
    sampled: e.sampled === true,
    noIndexUsed: e.noIndexUsed === true,
    merged: false,
  };
}

/** Merges a server event and the own event it measured into one row: the generated SQL and path, the server's numbers. */
function merge(own: DbaCapturedStatement, server: DbaCapturedStatement, key: number): RecordingRow {
  return {
    ...rowOf(server),
    key,
    at: own.at,
    source: `${own.source} + server`,
    ownSource: own.source,
    ownDurationUs: own.durationUs,
    rows: server.rows ?? own.rows,
    text: own.text,
    serverText: server.text === own.text ? null : server.text,
    textTruncated: own.textTruncated,
    fingerprint: own.fingerprint ?? server.fingerprint,
    graphQlPath: own.graphQlPath,
    error: own.error ?? server.error,
    merged: true,
  };
}

/**
 * The rows of a recording in arrival order, with each correlated pair merged into the row of
 * its first-arrived half. `mergePairs: false` shows every event on its own (the raw view).
 */
export function buildRows(events: readonly DbaCapturedStatement[], mergePairs = true): RecordingRow[] {
  if (!mergePairs) return events.map(rowOf);
  const bySeq = new Map(events.map((e) => [e.seq, e]));
  const consumed = new Set<number>();
  const rows: RecordingRow[] = [];
  const rowIndex = new Map<number, number>();
  for (const e of events) {
    if (consumed.has(e.seq)) continue;
    const partner = e.correlatedSeq !== null ? bySeq.get(e.correlatedSeq) : undefined;
    if (partner && !consumed.has(partner.seq) && rowIndex.has(partner.seq)) {
      // The partner arrived first and already has a row: merge into it.
      const own = isOwnSource(e.source) ? e : partner;
      const server = isOwnSource(e.source) ? partner : e;
      rows[rowIndex.get(partner.seq)!] = merge(own, server, partner.seq);
      consumed.add(e.seq);
      consumed.add(partner.seq);
      continue;
    }
    rowIndex.set(e.seq, rows.length);
    rows.push(rowOf(e));
  }
  return rows;
}

export interface RecordingFilter {
  text: string;
  app: string;
  minDurationMs: number;
  /** Sources shown: 'own' (api, console, builder) and 'server'. */
  own: boolean;
  server: boolean;
}

export const NO_FILTER: RecordingFilter = { text: '', app: '', minDurationMs: 0, own: true, server: true };

/** The client-side filters of the live table (they never reach the server). */
export function filterRows(rows: readonly RecordingRow[], f: RecordingFilter): RecordingRow[] {
  const text = f.text.trim().toLowerCase();
  const app = f.app.trim().toLowerCase();
  const minUs = Math.max(0, f.minDurationMs) * 1000;
  return rows.filter((r) => {
    const own = r.merged || isOwnSource(r.source);
    const server = r.merged || r.source === 'server';
    if (!((f.own && own) || (f.server && server))) return false;
    if (r.durationUs < minUs) return false;
    if (app && !(r.app ?? '').toLowerCase().includes(app) && !(r.user ?? '').toLowerCase().includes(app)) return false;
    if (text && !r.text.toLowerCase().includes(text) && !(r.serverText ?? '').toLowerCase().includes(text)
      && !(r.graphQlPath ?? '').toLowerCase().includes(text)) return false;
    return true;
  });
}

/** A statement family: every row sharing a fingerprint, plus exact aggregate counts where the server keeps them. */
export interface StatementFamily {
  fingerprint: string;
  text: string;
  sources: string[];
  executions: number;
  /** Executions counted by the server's statement statistics (pg_stat_statements, MySQL digests). */
  exactExecutions: number | null;
  totalUs: number;
  avgUs: number;
  maxUs: number;
  p95Us: number;
  logicalReads: number | null;
  errors: number;
}

function percentile(sorted: readonly number[], p: number): number {
  if (sorted.length === 0) return 0;
  const i = Math.min(sorted.length - 1, Math.max(0, Math.ceil((p / 100) * sorted.length) - 1));
  return sorted[i];
}

export function groupFamilies(rows: readonly RecordingRow[], aggregates: readonly DbaAggregateDelta[] = []): StatementFamily[] {
  const groups = new Map<string, RecordingRow[]>();
  for (const r of rows) {
    const key = r.fingerprint ?? r.text;
    const list = groups.get(key);
    if (list) list.push(r); else groups.set(key, [r]);
  }
  const exact = new Map<string, { calls: number; text: string; totalUs: number }>();
  for (const a of aggregates) {
    const e = exact.get(a.fingerprint);
    if (e) { e.calls += a.calls; e.totalUs += a.totalTimeUs; } else exact.set(a.fingerprint, { calls: a.calls, text: a.text, totalUs: a.totalTimeUs });
  }
  const families: StatementFamily[] = [];
  for (const [fingerprint, list] of groups) {
    const durations = list.map((r) => r.durationUs).sort((a, b) => a - b);
    const total = durations.reduce((s, d) => s + d, 0);
    const reads = list.filter((r) => r.logicalReads !== null);
    const agg = exact.get(fingerprint);
    families.push({
      fingerprint,
      text: list[0].text,
      sources: [...new Set(list.map((r) => r.source))].sort(),
      executions: list.length,
      exactExecutions: agg?.calls ?? null,
      totalUs: Math.max(total, agg?.totalUs ?? 0),
      avgUs: Math.round(total / list.length),
      maxUs: durations[durations.length - 1],
      p95Us: percentile(durations, 95),
      logicalReads: reads.length ? reads.reduce((s, r) => s + (r.logicalReads ?? 0), 0) : null,
      errors: list.filter((r) => r.error !== null).length,
    });
    exact.delete(fingerprint);
  }
  // Families only the server's statistics saw (too fast for sampling).
  for (const [fingerprint, agg] of exact) {
    families.push({
      fingerprint, text: agg.text, sources: ['server'], executions: 0, exactExecutions: agg.calls,
      totalUs: agg.totalUs, avgUs: agg.calls ? Math.round(agg.totalUs / agg.calls) : 0, maxUs: 0, p95Us: 0, logicalReads: null, errors: 0,
    });
  }
  return families.sort((a, b) => b.totalUs - a.totalUs || b.executions - a.executions);
}

/** Duration buckets of the latency distribution, upper bounds in microseconds (the last is open). */
export const LATENCY_BUCKETS: readonly { label: string; maxUs: number }[] = [
  { label: '< 1 ms', maxUs: 1_000 },
  { label: '1–10 ms', maxUs: 10_000 },
  { label: '10–100 ms', maxUs: 100_000 },
  { label: '100 ms–1 s', maxUs: 1_000_000 },
  { label: '1–10 s', maxUs: 10_000_000 },
  { label: '≥ 10 s', maxUs: Number.POSITIVE_INFINITY },
];

export function latencyBucket(durationUs: number): number {
  return LATENCY_BUCKETS.findIndex((b) => durationUs < b.maxUs);
}

export interface LatencyGrid {
  /** Time bucket labels (rows), oldest first. */
  times: string[];
  /** counts[time][bucket]. */
  counts: number[][];
  max: number;
}

/**
 * The latency heatmap's data: time buckets (rows) × duration buckets (columns), counting rows.
 * The time bucket width grows with the recording so there are at most `maxTimeBuckets` rows.
 */
export function latencyGrid(rows: readonly RecordingRow[], maxTimeBuckets = 12): LatencyGrid {
  const stamped = rows.map((r) => ({ t: Date.parse(r.at), d: r.durationUs })).filter((x) => Number.isFinite(x.t));
  if (stamped.length === 0) return { times: [], counts: [], max: 0 };
  const start = Math.min(...stamped.map((x) => x.t));
  const end = Math.max(...stamped.map((x) => x.t));
  const steps = [1_000, 5_000, 10_000, 30_000, 60_000, 300_000, 600_000, 1_800_000, 3_600_000];
  const width = steps.find((s) => (end - start) / s < maxTimeBuckets) ?? steps[steps.length - 1];
  const n = Math.floor((end - start) / width) + 1;
  const counts = Array.from({ length: n }, () => LATENCY_BUCKETS.map(() => 0));
  for (const x of stamped) counts[Math.floor((x.t - start) / width)][latencyBucket(x.d)] += 1;
  const times = counts.map((_, i) => `+${formatOffset(i * width)}`);
  return { times, counts, max: Math.max(0, ...counts.flat()) };
}

function formatOffset(ms: number): string {
  if (ms < 60_000) return `${Math.round(ms / 1000)} s`;
  if (ms < 3_600_000) return `${Math.round(ms / 60_000)} min`;
  return `${(ms / 3_600_000).toFixed(1)} h`;
}

export function formatDuration(us: number | null): string {
  if (us === null) return '';
  if (us < 1_000) return `${us} µs`;
  if (us < 1_000_000) return `${(us / 1_000).toFixed(us < 10_000 ? 2 : 1)} ms`;
  return `${(us / 1_000_000).toFixed(2)} s`;
}

// ---- saved recordings -----------------------------------------------------------------

export const SAVED_RECORDING_KIND = 'bifrost.dba-recording' as const;

/** The saved-object store's definition cap is 256 KiB; leave room for the envelope. */
export const SAVE_BUDGET_BYTES = 240 * 1024;

/** Each saved statement's text is cut to this many characters. */
export const SAVED_TEXT_CHARS = 4_000;

export interface SavedRecording {
  kind: typeof SAVED_RECORDING_KIND;
  version: 1;
  startedAt: string;
  stopReason: DbaStopReason | null;
  /** Events the recording held; `events.length` is how many fit the saved object. */
  totalEvents: number;
  dropped: number;
  events: DbaCapturedStatement[];
  aggregates: DbaAggregateDelta[];
  warnings: DbaUnavailable[];
}

const byteLength = (value: unknown) => new TextEncoder().encode(JSON.stringify(value)).length;

/**
 * A recording as a saved-object definition that fits the store's cap: texts cut to
 * `SAVED_TEXT_CHARS`, then the newest events kept (halving until it fits).
 */
export function toSavedRecording(input: Omit<SavedRecording, 'kind' | 'version' | 'totalEvents'>, budget = SAVE_BUDGET_BYTES): SavedRecording {
  const cut = (s: string) => (s.length > SAVED_TEXT_CHARS ? s.slice(0, SAVED_TEXT_CHARS) : s);
  const events = input.events.map((e) => (e.text.length > SAVED_TEXT_CHARS ? { ...e, text: cut(e.text), textTruncated: true } : e));
  const aggregates = input.aggregates.slice(-500).map((a) => ({ ...a, text: cut(a.text) }));
  let saved: SavedRecording = {
    kind: SAVED_RECORDING_KIND, version: 1, startedAt: input.startedAt, stopReason: input.stopReason,
    totalEvents: input.events.length, dropped: input.dropped, events, aggregates, warnings: input.warnings,
  };
  let keep = events.length;
  while (byteLength(saved) > budget && keep > 0) {
    keep = Math.floor(keep / 2);
    saved = { ...saved, events: events.slice(events.length - keep), aggregates: keep === 0 ? [] : saved.aggregates };
  }
  return saved;
}

/** A saved recording's definition, or null when it is something else (a chart, a query). */
export function parseSavedRecording(value: unknown): SavedRecording | null {
  if (!value || typeof value !== 'object' || Array.isArray(value)) return null;
  const v = value as Partial<SavedRecording>;
  if (v.kind !== SAVED_RECORDING_KIND || v.version !== 1) return null;
  if (typeof v.startedAt !== 'string' || !Array.isArray(v.events) || !Array.isArray(v.aggregates)) return null;
  const okEvent = (e: unknown) => {
    if (!e || typeof e !== 'object') return false;
    const x = e as Partial<DbaCapturedStatement>;
    return typeof x.seq === 'number' && typeof x.text === 'string' && typeof x.source === 'string' && typeof x.durationUs === 'number';
  };
  if (!v.events.every(okEvent)) return null;
  // Older saves and hand-edited files may lack the newer fields; fill them so every field is present.
  const events = (v.events as Partial<DbaCapturedStatement>[]).map((e) => ({
    cpuUs: null, logicalReads: null, physicalReads: null, writes: null, rows: null, database: null, user: null, app: null,
    sessionId: null, fingerprint: null, graphQlPath: null, error: null, sampled: null, correlatedSeq: null, rowsExamined: null,
    noIndexUsed: null, textTruncated: false, at: '', ...e,
  })) as DbaCapturedStatement[];
  return {
    kind: SAVED_RECORDING_KIND, version: 1, startedAt: v.startedAt, stopReason: v.stopReason ?? null,
    totalEvents: typeof v.totalEvents === 'number' ? v.totalEvents : events.length, dropped: typeof v.dropped === 'number' ? v.dropped : 0,
    events, aggregates: v.aggregates as DbaAggregateDelta[], warnings: Array.isArray(v.warnings) ? v.warnings as DbaUnavailable[] : [],
  };
}

export const STOP_REASON_TEXT: Record<DbaStopReason, string> = {
  user: 'you stopped it',
  lease: 'nothing read it for 30 s (the pane was closed or hidden)',
  'connection-changed': 'the connection changed',
  'max-duration': 'it reached the 60-minute limit',
  shutdown: 'bifrostui shut down',
  error: 'the server capture failed',
};
