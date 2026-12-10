/**
 * Pure helpers behind `Heatmap.tsx`: the value domain, a value's position in it, and the
 * colour that position paints. Kept apart from the component so other views (index usage,
 * waits over time, latency, partition rows, null maps) and tests can use them directly.
 */

/** One row or column of a heatmap. `key` joins cells to it; `label` is shown and read out. */
export interface HeatmapAxis {
  key: string;
  label: string;
}

/**
 * One cell. `value` null is an empty cell (no data), drawn blank and read as "no data".
 * `label` replaces the formatted value in the cell's text equivalent ("ix_orders_customer:
 * 120 reads, 4 writes"); `detail` is an extra line for the tooltip and the data table.
 */
export interface HeatmapCell {
  row: string;
  column: string;
  value: number | null;
  label?: string;
  detail?: string;
}

/** Sequential: low → high in one hue. Diverging: negative ← 0 → positive in two hues. */
export type HeatmapScale = 'sequential' | 'diverging';

/**
 * The [min, max] the colours span. Sequential: the values' own min and max (one value: 0 to
 * it). Diverging: symmetric around 0, so 0 is always the neutral middle.
 */
export function heatDomain(values: readonly (number | null)[], scale: HeatmapScale): [number, number] {
  const finite = values.filter((v): v is number => v !== null && Number.isFinite(v));
  if (finite.length === 0) return scale === 'diverging' ? [-1, 1] : [0, 1];
  if (scale === 'diverging') {
    const reach = Math.max(...finite.map(Math.abs)) || 1;
    return [-reach, reach];
  }
  const min = Math.min(...finite);
  const max = Math.max(...finite);
  if (min === max) return [Math.min(0, min), max === 0 ? 1 : Math.max(0, max)];
  return [min, max];
}

/**
 * Where `value` sits in `domain`: sequential 0..1, diverging -1..1 (0 = the middle). Values
 * outside the domain clamp to its ends; null and non-finite values give null.
 */
export function heatShare(value: number | null, domain: [number, number], scale: HeatmapScale): number | null {
  if (value === null || !Number.isFinite(value)) return null;
  const [lo, hi] = domain;
  if (scale === 'diverging') {
    const reach = Math.max(Math.abs(lo), Math.abs(hi)) || 1;
    return Math.max(-1, Math.min(1, value / reach));
  }
  if (hi === lo) return 1;
  return Math.max(0, Math.min(1, (value - lo) / (hi - lo)));
}

/** Theme tokens only, so both themes paint correctly: a share of the hue mixed into the card. */
const HIGH = 'var(--accent-action)';
const LOW = 'var(--accent-warning)';
const BASE = 'var(--ui-card)';
/** The weakest visible tint, so the lowest non-empty cell still differs from an empty one. */
const FLOOR = 12;

/** The CSS colour for a share from `heatShare` (null = the empty cell's colour). */
export function heatColor(share: number | null, scale: HeatmapScale): string {
  if (share === null) return 'transparent';
  const strength = (s: number) => Math.round(FLOOR + (100 - FLOOR) * Math.abs(s));
  if (scale === 'diverging') {
    if (share === 0) return `color-mix(in srgb, var(--ui-muted-foreground) ${FLOOR}%, ${BASE})`;
    return `color-mix(in srgb, ${share > 0 ? HIGH : LOW} ${strength(share)}%, ${BASE})`;
  }
  return `color-mix(in srgb, ${HIGH} ${strength(share)}%, ${BASE})`;
}

/** The default number format: thousands separators, at most one decimal. */
export function formatHeatValue(value: number): string {
  return value.toLocaleString(undefined, { maximumFractionDigits: 1 });
}

/** The cell's text equivalent: "<row>, <column>: <label or value>", or "no data". */
export function cellText(
  cell: HeatmapCell | undefined,
  row: HeatmapAxis,
  column: HeatmapAxis,
  format: (value: number) => string,
): string {
  const what = cell === undefined || cell.value === null ? 'no data' : (cell.label ?? format(cell.value));
  return `${row.label}, ${column.label}: ${what}`;
}
