import { formatBytes } from '../bytes';
/**
 * Pure shaping of the `dba-index-health` answer for the Index health view: one row per
 * index (or partition) joining the physical and usage sections, the filters, the heatmap of
 * reads against writes, the fragmentation histogram, and value formatting by unit. The host
 * decides every engine difference (columns, labels, actions); nothing here branches on engine.
 */
import type { DbaColumnSpec, DbaIndexHealthResponse, DbaNodeRef, DbaRow, DbaUnit, DbaValue } from '../types';
import type { HeatmapAxis, HeatmapCell } from '../viz/heatmap-model';
import { formatTimestamp } from '../time';
import { plural } from '../../lib/plural';

/** One displayed row: the ref to act on and the joined values. */
export interface IndexHealthRow {
  ref: DbaNodeRef | null;
  values: Record<string, DbaValue>;
}

export type IndexHealthFilter = 'all' | 'attention' | 'unused' | 'overlap';

/** The value keys the host's rows carry besides the column keys (IndexHealthAssembler). */
export const KEY = {
  indexKey: 'indexKey',
  tableId: 'tableId',
  index: 'index',
  table: 'table',
  actions: 'actions',
  badges: 'badges',
  recommendedAction: 'recommendedAction',
  unused: 'unused',
  reads: 'reads',
  writes: 'writes',
  pages: 'pages',
  sizeBytes: 'sizeBytes',
  fragmentationPct: 'fragmentationPct',
  densityPct: 'densityPct',
} as const;

const text = (v: DbaValue | undefined): string => (v === null || v === undefined ? '' : String(v));
const num = (v: DbaValue | undefined): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null);

/** Comma-separated machine lists (actions, badges) as arrays. */
export function list(v: DbaValue | undefined): string[] {
  return text(v).split(',').map((s) => s.trim()).filter(Boolean);
}

/**
 * Physical rows (one per index, or per partition) with each index's usage values merged in by
 * `indexKey`; indexes with usage but no physical row (physical unavailable) keep their usage
 * row. Badges are the union of both sides.
 */
export function joinRows(health: DbaIndexHealthResponse): IndexHealthRow[] {
  const physical = health.physical.data?.rows ?? [];
  const usage = health.usage.data?.rows ?? [];
  const byIndex = new Map<string, DbaRow>();
  for (const row of usage) byIndex.set(text(row.values[KEY.indexKey]), row);

  const joined: IndexHealthRow[] = [];
  const seen = new Set<string>();
  for (const row of physical) {
    const key = text(row.values[KEY.indexKey]);
    const use = byIndex.get(key);
    seen.add(key);
    const values: Record<string, DbaValue> = { ...(use?.values ?? {}), ...stripNulls(row.values) };
    if (use) values[KEY.badges] = [...new Set([...list(row.values[KEY.badges]), ...list(use.values[KEY.badges])])].join(',');
    joined.push({ ref: row.ref, values });
  }
  for (const row of usage) {
    if (!seen.has(text(row.values[KEY.indexKey]))) joined.push({ ref: row.ref, values: { ...row.values } });
  }
  return joined;
}

function stripNulls(values: Record<string, DbaValue>): Record<string, DbaValue> {
  const out: Record<string, DbaValue> = {};
  for (const [k, v] of Object.entries(values)) if (v !== null) out[k] = v;
  return out;
}

/** Replaces the rows of one table (a rescan of it in a heavier mode) and keeps the rest. */
export function replaceTableRows(rows: IndexHealthRow[], tableId: string, fresh: IndexHealthRow[]): IndexHealthRow[] {
  const at = rows.findIndex((r) => text(r.values[KEY.tableId]) === tableId);
  const kept = rows.filter((r) => text(r.values[KEY.tableId]) !== tableId);
  const merged = fresh.map((row) => {
    const old = rows.find((r) => text(r.values[KEY.indexKey]) === text(row.values[KEY.indexKey]));
    return { ref: row.ref, values: { ...(old?.values ?? {}), ...stripNulls(row.values) } };
  });
  kept.splice(at < 0 ? kept.length : at, 0, ...merged);
  return kept;
}

export function isUnused(row: IndexHealthRow): boolean {
  return row.values[KEY.unused] === true;
}

export function overlaps(row: IndexHealthRow): boolean {
  return list(row.values[KEY.badges]).some((b) => b === 'duplicate' || b === 'duplicate (keep)' || b === 'redundant' || b === 'overlapping');
}

export function needsAttention(row: IndexHealthRow): boolean {
  return text(row.values[KEY.recommendedAction]) !== '' || isUnused(row) || overlaps(row);
}

export function filterRows(rows: IndexHealthRow[], filter: IndexHealthFilter): IndexHealthRow[] {
  switch (filter) {
    case 'attention': return rows.filter(needsAttention);
    case 'unused': return rows.filter(isUnused);
    case 'overlap': return rows.filter(overlaps);
    default: return rows;
  }
}

/** Sorts by one column; nulls last either way, numbers numerically, text by locale. */
export function sortRows(rows: IndexHealthRow[], key: string, direction: 'ascending' | 'descending'): IndexHealthRow[] {
  const sign = direction === 'ascending' ? 1 : -1;
  return [...rows].sort((a, b) => {
    const x = a.values[key];
    const y = b.values[key];
    if (x === null || x === undefined) return y === null || y === undefined ? 0 : 1;
    if (y === null || y === undefined) return -1;
    if (typeof x === 'number' && typeof y === 'number') return sign * (x - y);
    return sign * String(x).localeCompare(String(y));
  });
}

/** The columns worth showing: those with a value in some row (the host lists every column it may fill). */
export function visibleColumns(columns: DbaColumnSpec[], rows: IndexHealthRow[]): DbaColumnSpec[] {
  return columns.filter((c) => c.key === KEY.index || rows.some((r) => r.values[c.key] !== null && r.values[c.key] !== undefined));
}


/** A value as the column's unit says, "≈"-prefixed when the column is an estimate. */
export function formatValue(value: DbaValue | undefined, unit: DbaUnit, estimated: boolean | null = null): string {
  if (value === null || value === undefined || value === '') return '';
  const approx = estimated ? '≈ ' : '';
  if (typeof value === 'boolean') return value ? 'yes' : 'no';
  if (typeof value === 'number') {
    switch (unit) {
      case 'bytes': return approx + formatBytes(value);
      case 'pct': return `${approx}${value.toLocaleString(undefined, { maximumFractionDigits: 1 })} %`;
      case 'ms': return `${approx}${value.toLocaleString(undefined, { maximumFractionDigits: 1 })} ms`;
      case 'µs': return `${approx}${value.toLocaleString(undefined, { maximumFractionDigits: 0 })} µs`;
      default: return approx + value.toLocaleString(undefined, { maximumFractionDigits: 2 });
    }
  }
  if (unit === 'time') return formatTimestamp(value);
  return value;
}

/** Totals for the summary tiles. */
/**
 * A log axis over values stored as `value + 1` (so zero plots): ticks at the round values
 * 0, 1, base, base², … (shifted by one) up to the first one above the largest point, which is
 * also the domain's top. Recharts' `[1, 'auto']` ended the axis at the largest point, which cut
 * its bubble in half, and put ticks at powers of ten that read "9.8 KB" (H-16).
 */
export function logAxis(maxShifted: number, base: number): { domain: [number, number]; ticks: number[] } {
  const ticks = [1, 2];
  let round = 1;
  while (round + 1 <= maxShifted) {
    round *= base;
    ticks.push(round + 1);
  }
  return { domain: [1, ticks[ticks.length - 1]], ticks };
}

export function summarize(rows: IndexHealthRow[], overlapGroups: number) {
  const indexes = new Set(rows.map((r) => text(r.values[KEY.indexKey]))).size;
  return {
    indexes,
    attention: rows.filter((r) => text(r.values[KEY.recommendedAction]) !== '').length,
    unused: rows.filter(isUnused).length,
    overlapGroups,
    totalBytes: rows.reduce((sum, r) => sum + (num(r.values[KEY.sizeBytes]) ?? 0), 0),
    totalPages: rows.reduce((sum, r) => sum + (num(r.values[KEY.pages]) ?? 0), 0),
  };
}

/**
 * The usage heatmap (spec 2d): a row per table, a cell per index (most-read first), coloured
 * on a diverging scale from write-only (-1) through balanced (0) to read-only (+1). Unread,
 * unwritten indexes sit at 0. Tables with the most index traffic come first.
 */
export function usageHeatmap(rows: IndexHealthRow[], maxTables = 40): { rows: HeatmapAxis[]; columns: HeatmapAxis[]; cells: HeatmapCell[] } | null {
  const usage = new Map<string, { table: string; tableId: string; index: string; reads: number; writes: number }>();
  for (const row of rows) {
    const reads = num(row.values[KEY.reads]);
    if (reads === null) continue;
    const key = text(row.values[KEY.indexKey]);
    if (!usage.has(key)) {
      usage.set(key, {
        table: text(row.values[KEY.table]),
        tableId: text(row.values[KEY.tableId]),
        index: text(row.values[KEY.index]),
        reads,
        writes: num(row.values[KEY.writes]) ?? 0,
      });
    }
  }
  if (usage.size === 0) return null;
  const byTable = new Map<string, { label: string; items: { index: string; key: string; reads: number; writes: number }[] }>();
  for (const [key, u] of usage) {
    const entry = byTable.get(u.tableId) ?? { label: u.table, items: [] };
    entry.items.push({ index: u.index, key, reads: u.reads, writes: u.writes });
    byTable.set(u.tableId, entry);
  }
  const tables = [...byTable.entries()]
    .map(([id, t]) => ({ id, ...t, traffic: t.items.reduce((s, i) => s + i.reads + i.writes, 0) }))
    .sort((a, b) => b.traffic - a.traffic || a.label.localeCompare(b.label))
    .slice(0, maxTables);
  const width = Math.max(...tables.map((t) => t.items.length));
  const columns = Array.from({ length: width }, (_, i) => ({ key: String(i), label: `Index ${i + 1}` }));
  const cells: HeatmapCell[] = [];
  for (const t of tables) {
    t.items.sort((a, b) => b.reads - a.reads || a.index.localeCompare(b.index));
    t.items.forEach((item, i) => {
      const total = item.reads + item.writes;
      cells.push({
        row: t.id,
        column: String(i),
        value: total === 0 ? 0 : (item.reads - item.writes) / total,
        label: `${item.index}: ${plural(item.reads, 'read')}, ${plural(item.writes, 'write')}`,
        detail: total === 0 ? 'not used since the counters started' : undefined,
      });
    });
  }
  return { rows: tables.map((t) => ({ key: t.id, label: t.label })), columns, cells };
}

/** Fragmentation bucket edges (percent) for the histogram. */
export const FRAGMENTATION_BUCKETS = [0, 5, 10, 20, 30, 50, 80, 100] as const;

/** How many indexes (or partitions) fall in each fragmentation bucket, with their pages. */
export function fragmentationHistogram(rows: IndexHealthRow[]): { bucket: string; indexes: number; pages: number }[] {
  const out = FRAGMENTATION_BUCKETS.slice(0, -1).map((lo, i) => ({
    lo,
    hi: FRAGMENTATION_BUCKETS[i + 1],
    bucket: `${lo}–${FRAGMENTATION_BUCKETS[i + 1]} %`,
    indexes: 0,
    pages: 0,
  }));
  for (const row of rows) {
    const f = num(row.values[KEY.fragmentationPct]);
    if (f === null) continue;
    const slot = out.find((b, i) => f < b.hi || i === out.length - 1)!;
    slot.indexes += 1;
    slot.pages += num(row.values[KEY.pages]) ?? 0;
  }
  return out.map(({ bucket, indexes, pages }) => ({ bucket, indexes, pages }));
}

/** Size against reads for the scatter: one point per index with both known. */
export function sizeUsagePoints(rows: IndexHealthRow[]): { name: string; sizeBytes: number; reads: number; writes: number }[] {
  const seen = new Set<string>();
  const points: { name: string; sizeBytes: number; reads: number; writes: number }[] = [];
  for (const row of rows) {
    const key = text(row.values[KEY.indexKey]);
    const size = num(row.values[KEY.sizeBytes]);
    const reads = num(row.values[KEY.reads]);
    if (seen.has(key) || size === null || reads === null) continue;
    seen.add(key);
    points.push({ name: `${text(row.values[KEY.table])}.${text(row.values[KEY.index])}`, sizeBytes: size, reads, writes: num(row.values[KEY.writes]) ?? 0 });
  }
  return points;
}

/** The label an action reads as on a button ("rebuild" → "Rebuild"). */
export function actionLabel(action: string): string {
  if (action === 'update-statistics') return 'Update statistics';
  return action.charAt(0).toUpperCase() + action.slice(1);
}

/**
 * Page density by table: a row per table (largest first), a cell per index or partition
 * (largest first), coloured from empty pages (0 %) to full ones (100 %). The table's own
 * storage is a cell like any index. Null when nothing measured density.
 */
export function densityHeatmap(rows: IndexHealthRow[], maxTables = 40): { rows: HeatmapAxis[]; columns: HeatmapAxis[]; cells: HeatmapCell[] } | null {
  const byTable = new Map<string, { label: string; bytes: number; items: { name: string; density: number; pages: number; fragmentation: number | null }[] }>();
  for (const row of rows) {
    const density = num(row.values[KEY.densityPct]);
    if (density === null) continue;
    const id = text(row.values[KEY.tableId]);
    const entry = byTable.get(id) ?? { label: text(row.values[KEY.table]), bytes: 0, items: [] };
    const partition = row.values.partition;
    entry.items.push({
      name: text(row.values[KEY.index]) + (partition === null || partition === undefined ? '' : ` (partition ${String(partition)})`),
      density,
      pages: num(row.values[KEY.pages]) ?? 0,
      fragmentation: num(row.values[KEY.fragmentationPct]),
    });
    entry.bytes += num(row.values[KEY.sizeBytes]) ?? 0;
    byTable.set(id, entry);
  }
  if (byTable.size === 0) return null;
  const tables = [...byTable.entries()].sort((a, b) => b[1].bytes - a[1].bytes || a[1].label.localeCompare(b[1].label)).slice(0, maxTables);
  const width = Math.max(...tables.map(([, t]) => t.items.length));
  const cells: HeatmapCell[] = [];
  for (const [id, t] of tables) {
    t.items.sort((a, b) => b.pages - a.pages || a.name.localeCompare(b.name));
    t.items.forEach((item, i) => cells.push({
      row: id,
      column: String(i),
      value: item.density,
      label: `${item.name}: pages ${item.density.toLocaleString(undefined, { maximumFractionDigits: 1 })} % full`,
      detail: `${plural(item.pages, 'page')}${item.fragmentation === null ? '' : `, ${item.fragmentation.toLocaleString(undefined, { maximumFractionDigits: 1 })} % fragmented`}`,
    }));
  }
  return {
    rows: tables.map(([id, t]) => ({ key: id, label: t.label })),
    columns: Array.from({ length: width }, (_, i) => ({ key: String(i), label: `Index ${i + 1}` })),
    cells,
  };
}
