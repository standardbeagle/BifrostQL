/**
 * The Explorer tree's pure state (spec 2a): the nodes loaded so far, keyed by their opaque
 * ref id, the children each expanded node has loaded (one page at a time), and the rows a
 * treegrid shows in order. No engine knowledge: everything comes from the host's pages.
 */
import { formatNumberForDisplay } from '@bifrostql/react';
import type { DbaColumnSpec, DbaNode, DbaNodeMetrics, DbaTreePage, DbaUnavailable, DbaUnit } from '../types';

/** The key of the root level (the tree's `parent: null` page). */
export const ROOT = '';

export interface ChildList {
  ids: string[];
  columns: DbaColumnSpec[];
  truncated: boolean;
  nextOffset: number | null;
  /** What the host left out (a permission, an extension), worded by it. */
  partial: DbaUnavailable[];
}

export interface TreeState {
  nodes: Record<string, DbaNode>;
  parentOf: Record<string, string>;
  children: Record<string, ChildList>;
  expanded: Record<string, boolean>;
  /** A level the host could not give (the whole page unavailable), keyed by parent. */
  unavailable: Record<string, DbaUnavailable>;
}

export const emptyTree = (): TreeState => ({ nodes: {}, parentOf: {}, children: {}, expanded: {}, unavailable: {} });

/** Adds a loaded page under `parent` (ROOT for the top). A page with offset > 0 appends. */
export function addPage(state: TreeState, parent: string, page: DbaTreePage, partial: DbaUnavailable[], append: boolean): TreeState {
  const nodes = { ...state.nodes };
  const parentOf = { ...state.parentOf };
  const previous = append ? state.children[parent]?.ids ?? [] : [];
  const ids = [...previous];
  for (const node of page.nodes) {
    nodes[node.ref.id] = node;
    parentOf[node.ref.id] = parent;
    if (!ids.includes(node.ref.id)) ids.push(node.ref.id);
  }
  const { [parent]: _dropped, ...unavailable } = state.unavailable;
  return {
    ...state,
    nodes,
    parentOf,
    unavailable,
    children: {
      ...state.children,
      [parent]: { ids, columns: page.columns, truncated: page.truncated, nextOffset: page.nextOffset, partial },
    },
  };
}

export function markUnavailable(state: TreeState, parent: string, reason: DbaUnavailable): TreeState {
  return { ...state, unavailable: { ...state.unavailable, [parent]: reason } };
}

export function setExpanded(state: TreeState, id: string, open: boolean): TreeState {
  return { ...state, expanded: { ...state.expanded, [id]: open } };
}

/** One visible row: a node, the "load more" row of a truncated level, or a level's notice. */
export type TreeRow =
  | { type: 'node'; id: string; node: DbaNode; level: number; parent: string; posInSet: number; setSize: number }
  | { type: 'more'; id: string; parent: string; level: number; nextOffset: number }
  | { type: 'notice'; id: string; parent: string; level: number; reason: DbaUnavailable }
  | { type: 'loading'; id: string; parent: string; level: number };

/** The rows a treegrid shows, depth first, expanded levels open. Levels start at 1 (aria-level). */
export function visibleRows(state: TreeState, loading: Record<string, boolean> = {}): TreeRow[] {
  const rows: TreeRow[] = [];
  const walk = (parent: string, level: number) => {
    const list = state.children[parent];
    const reason = state.unavailable[parent];
    if (reason && parent !== ROOT) rows.push({ type: 'notice', id: `notice:${parent}`, parent, level, reason });
    if (!list) {
      if (loading[parent] && parent !== ROOT) rows.push({ type: 'loading', id: `loading:${parent}`, parent, level });
      return;
    }
    list.ids.forEach((id, i) => {
      const node = state.nodes[id];
      if (!node) return;
      rows.push({ type: 'node', id, node, level, parent, posInSet: i + 1, setSize: list.truncated ? -1 : list.ids.length });
      if (state.expanded[id]) walk(id, level + 1);
    });
    if (list.truncated && list.nextOffset !== null) {
      rows.push({ type: 'more', id: `more:${parent}`, parent, level, nextOffset: list.nextOffset });
    }
  };
  walk(ROOT, 1);
  return rows;
}

/** The columns a tree shows: the union of the loaded levels' columns, in first-seen order. */
export function treeColumns(state: TreeState): DbaColumnSpec[] {
  const seen = new Map<string, DbaColumnSpec>();
  const visit = (parent: string) => {
    const list = state.children[parent];
    if (!list) return;
    for (const c of list.columns) {
      const known = seen.get(c.key);
      if (!known) seen.set(c.key, c);
      else if (c.estimated && !known.estimated) seen.set(c.key, { ...known, estimated: true });
    }
    for (const id of list.ids) if (state.expanded[id]) visit(id);
  };
  visit(ROOT);
  return [...seen.values()];
}

/** A metric by column key (the host's column keys are DbaNodeMetrics field names). */
export function metricValue(metrics: DbaNodeMetrics, key: string): string | number | null {
  const value = (metrics as unknown as Record<string, unknown>)[key];
  return typeof value === 'number' || typeof value === 'string' ? value : null;
}

/** The node's share of its parent's reserved bytes, 0..100, or null when either is unknown. */
export function shareOfParent(state: TreeState, id: string): number | null {
  const node = state.nodes[id];
  const parent = state.nodes[state.parentOf[id] ?? ''];
  const mine = node?.metrics.reservedBytes;
  const total = parent?.metrics.reservedBytes;
  if (mine == null || total == null || total <= 0) return null;
  return Math.max(0, Math.min(100, (100 * mine) / total));
}

const BYTE_UNITS = ['B', 'KB', 'MB', 'GB', 'TB', 'PB'];

export function formatBytes(bytes: number): string {
  let v = bytes;
  let u = 0;
  while (Math.abs(v) >= 1024 && u < BYTE_UNITS.length - 1) {
    v /= 1024;
    u += 1;
  }
  return u === 0 ? `${bytes} B` : `${v >= 100 ? v.toFixed(0) : v.toFixed(1)} ${BYTE_UNITS[u]}`;
}

/** Grouped digits in the reader's locale, through the shared @bifrostql/react formatter. */
const count = (value: number): string => formatNumberForDisplay(value) ?? String(value);

/** A value in its unit, "≈" first when estimated; "" for null. */
export function formatValue(unit: DbaUnit | null, value: string | number | null, estimated = false): string {
  if (value === null || value === '') return '';
  const approx = estimated ? '≈ ' : '';
  if (typeof value === 'number') {
    switch (unit) {
      case 'bytes': return approx + formatBytes(value);
      case 'pct': return `${approx}${value.toFixed(1)} %`;
      case 'ms': return `${approx}${count(value)} ms`;
      case 'µs': return `${approx}${count(value)} µs`;
      default: return approx + count(value);
    }
  }
  if (unit === 'time') return formatTime(value);
  if ((unit === 'bytes' || unit === 'count') && /^-?\d+$/.test(value)) return formatValue(unit, Number(value), estimated);
  if (unit === 'pct' && /^-?\d+(\.\d+)?$/.test(value)) return formatValue(unit, Number(value), estimated);
  return value;
}

/** "2026-12-09 10:04" from an ISO time; unparseable text as it came. */
export function formatTime(iso: string): string {
  const m = /^(\d{4}-\d{2}-\d{2})T(\d{2}:\d{2})/.exec(iso);
  return m ? `${m[1]} ${m[2]}` : iso;
}

export interface ModelTable {
  schema: string;
  name: string;
  graphQlName: string;
}

/**
 * The loaded model's table for a node's `openTable`: schema and name both match, ignoring
 * case (as the model's own schema-qualified lookup does). Null when the model has no such
 * table, so "Open in grid" is not offered rather than opening the wrong one.
 */
export function modelTableFor(openTable: { schema: string; name: string } | null, tables: readonly ModelTable[]): ModelTable | null {
  if (!openTable) return null;
  const s = openTable.schema.toLowerCase();
  const n = openTable.name.toLowerCase();
  const matches = tables.filter((t) => t.schema.toLowerCase() === s && t.name.toLowerCase() === n);
  return matches.length === 1 ? matches[0] : null;
}

/** Expand-all-siblings (`*`): the collapsed siblings of `id` that have children. */
export function expandableSiblings(state: TreeState, id: string): string[] {
  const parent = state.parentOf[id] ?? ROOT;
  return (state.children[parent]?.ids ?? []).filter((sib) => {
    const node = state.nodes[sib];
    return node?.hasChildren && !node.disabledReason && !state.expanded[sib];
  });
}

/**
 * The state with every level's children ordered by `key` (a metric key, or "name"), nulls
 * last; the host's own order when `sort` is null. Sorting stays within a level: a child
 * never leaves its parent.
 */
export function sortTree(state: TreeState, sort: { key: string; dir: 'asc' | 'desc' } | null): TreeState {
  if (!sort) return state;
  const sign = sort.dir === 'asc' ? 1 : -1;
  const value = (id: string): string | number | null => {
    const node = state.nodes[id];
    if (!node) return null;
    return sort.key === 'name' ? node.name : metricValue(node.metrics, sort.key);
  };
  const children: Record<string, ChildList> = {};
  for (const [parent, list] of Object.entries(state.children)) {
    const ids = [...list.ids].sort((a, b) => {
      const va = value(a);
      const vb = value(b);
      if (va === null && vb === null) return 0;
      if (va === null) return 1;
      if (vb === null) return -1;
      if (typeof va === 'number' && typeof vb === 'number') return sign * (va - vb);
      return sign * String(va).localeCompare(String(vb));
    });
    children[parent] = { ...list, ids };
  }
  return { ...state, children };
}
