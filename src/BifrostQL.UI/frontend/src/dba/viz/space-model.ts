/**
 * The space treemap's pure model (spec 2d): drilling through a `dba-space` tree by path,
 * the cells of the current level (area = used or reserved bytes), their colour, the
 * breadcrumb back up, and the data-table / CSV equivalents. No React, no engine knowledge.
 */
import type { DbaSpaceNode } from '../types';

export type SpaceMeasure = 'reserved' | 'used';
export type SpaceColour = 'unused' | 'fragmentation';

/** The node at `path` (child indexes from the root); the deepest valid prefix when the tree changed. */
export function nodeAt(root: DbaSpaceNode, path: readonly number[]): { node: DbaSpaceNode; path: number[] } {
  let node = root;
  const valid: number[] = [];
  for (const i of path) {
    const next = node.children[i];
    if (!next) break;
    node = next;
    valid.push(i);
  }
  return { node, path: valid };
}

/** The breadcrumb from the root down to `path`: one entry per level, with the path that returns there. */
export function breadcrumb(root: DbaSpaceNode, path: readonly number[]): { name: string; kind: string; path: number[] }[] {
  const trail = [{ name: root.name, kind: root.kind, path: [] as number[] }];
  let node = root;
  const at: number[] = [];
  for (const i of path) {
    const next = node.children[i];
    if (!next) break;
    at.push(i);
    trail.push({ name: next.name, kind: next.kind, path: [...at] });
    node = next;
  }
  return trail;
}

export interface SpaceCell {
  /** Index in the parent's children: the drill step. */
  index: number;
  name: string;
  kind: string;
  value: number;
  reservedBytes: number;
  usedBytes: number;
  unusedPct: number | null;
  fragmentationPct: number | null;
  /** 0..1 for the colour scale, null when the measure is unknown for this cell. */
  heat: number | null;
  /** Share of the level's total, 0..100. */
  share: number;
  drillable: boolean;
}

/** The current level's cells, largest first; zero-sized cells are left out of the map (not the table). */
export function cells(node: DbaSpaceNode, measure: SpaceMeasure, colour: SpaceColour): SpaceCell[] {
  const value = (n: DbaSpaceNode) => (measure === 'used' ? n.usedBytes : n.reservedBytes);
  const total = node.children.reduce((sum, c) => sum + value(c), 0);
  return node.children
    .map((c, index) => {
      const v = value(c);
      const raw = colour === 'fragmentation' ? c.fragmentationPct : c.unusedPct;
      return {
        index,
        name: c.name,
        kind: c.kind,
        value: v,
        reservedBytes: c.reservedBytes,
        usedBytes: c.usedBytes,
        unusedPct: c.unusedPct,
        fragmentationPct: c.fragmentationPct,
        heat: raw === null ? null : Math.max(0, Math.min(1, raw / 100)),
        share: total > 0 ? (100 * v) / total : 0,
        drillable: c.children.length > 0,
      };
    })
    .sort((a, b) => b.value - a.value || a.name.localeCompare(b.name));
}

/** Whether any cell at this level knows its fragmentation (the colour toggle offers it only then). */
export function hasFragmentation(node: DbaSpaceNode): boolean {
  return node.children.some((c) => c.fragmentationPct !== null);
}

/**
 * The fill for a heat: a mix of the calm accent and the danger accent by share, through
 * theme tokens so both themes stay right. Unknown heat is the muted surface.
 */
export function heatFill(heat: number | null): string {
  if (heat === null) return 'var(--ui-muted)';
  const pct = Math.round(heat * 100);
  return `color-mix(in srgb, var(--accent-danger) ${pct}%, var(--accent-action))`;
}

const csvCell = (v: string | number | null) => {
  const s = v === null ? '' : String(v);
  return /[",\n\r]/.test(s) ? `"${s.replace(/"/g, '""')}"` : s;
};

/** The level as CSV (name, kind, reserved, used, unused %, fragmentation %). */
export function toCsv(rows: readonly SpaceCell[]): string {
  const head = ['name', 'kind', 'reserved_bytes', 'used_bytes', 'unused_pct', 'fragmentation_pct'];
  const body = rows.map((r) => [r.name, r.kind, r.reservedBytes, r.usedBytes, r.unusedPct, r.fragmentationPct].map(csvCell).join(','));
  return [head.join(','), ...body].join('\n') + '\n';
}

export interface Rect {
  x: number;
  y: number;
  w: number;
  h: number;
}

/**
 * Squarified treemap layout (Bruls, Huizing, van Wijk): rows of cells along the shorter side,
 * each row closed when adding the next cell would worsen its worst aspect ratio. Values must
 * be sorted largest first; zero and negative values get no rectangle. Returns one rect per
 * input value, in input order (null for the skipped ones).
 */
export function squarify(values: readonly number[], box: Rect): (Rect | null)[] {
  const out: (Rect | null)[] = values.map(() => null);
  const items = values.map((v, i) => ({ v, i })).filter((it) => it.v > 0);
  const total = items.reduce((s, it) => s + it.v, 0);
  if (total <= 0 || box.w <= 0 || box.h <= 0) return out;
  const scale = (box.w * box.h) / total;
  let free = { ...box };
  let row: { a: number; i: number }[] = [];

  const worst = (r: { a: number }[], side: number) => {
    const sum = r.reduce((s, x) => s + x.a, 0);
    const max = Math.max(...r.map((x) => x.a));
    const min = Math.min(...r.map((x) => x.a));
    return Math.max((side * side * max) / (sum * sum), (sum * sum) / (side * side * min));
  };

  const layRow = () => {
    const sum = row.reduce((s, x) => s + x.a, 0);
    if (free.w >= free.h) {
      const w = Math.min(free.w, sum / free.h);
      let y = free.y;
      for (const x of row) {
        const h = x.a / w;
        out[x.i] = { x: free.x, y, w, h };
        y += h;
      }
      free = { x: free.x + w, y: free.y, w: free.w - w, h: free.h };
    } else {
      const h = Math.min(free.h, sum / free.w);
      let x0 = free.x;
      for (const x of row) {
        const w = x.a / h;
        out[x.i] = { x: x0, y: free.y, w, h };
        x0 += w;
      }
      free = { x: free.x, y: free.y + h, w: free.w, h: free.h - h };
    }
    row = [];
  };

  for (const it of items) {
    const cell = { a: it.v * scale, i: it.i };
    const side = Math.min(free.w, free.h);
    if (row.length === 0 || worst([...row, cell], side) <= worst(row, side)) {
      row.push(cell);
    } else {
      layRow();
      row.push(cell);
    }
  }
  if (row.length) layRow();
  return out;
}
