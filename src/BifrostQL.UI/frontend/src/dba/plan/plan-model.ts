/**
 * Pure functions over a normalized `DbaPlan` (spec 2c), shared by the graph, the operator list
 * and the icicle: flattening, rows on each edge, edge width, the misestimate rule, the graph's
 * nodes and edges and their ELK layout (root at the left, data sources at the right, as SSMS
 * draws plans), and icicle rectangles. No React here, so each rule is unit-tested on its own.
 */
import ELK from 'elkjs/lib/elk.bundled.js';
import type { Edge, Node } from '@xyflow/react';
import type { DbaPlan, DbaPlanNode } from '../types';
import { plural } from '../../lib/plural';

/** Actual rows differing from the estimate by more than this factor are outlined. */
export const MISESTIMATE_FACTOR = 10;

export interface FlatPlanNode {
  node: DbaPlanNode;
  depth: number;
  parentId: string | null;
}

/** Every operator in pre-order with its depth and parent. */
export function flattenPlan(plan: DbaPlan): FlatPlanNode[] {
  const out: FlatPlanNode[] = [];
  const walk = (node: DbaPlanNode, depth: number, parentId: string | null) => {
    out.push({ node, depth, parentId });
    for (const child of node.children) walk(child, depth + 1, node.id);
  };
  walk(plan.root, 0, null);
  return out;
}

/** Rows an operator hands its parent: the actual count (all executions) when the plan ran, else the estimate. */
export function rowsOut(node: DbaPlanNode): number | null {
  if (node.actualRows !== null) return node.actualRows;
  if (node.estimatedRows === null) return null;
  return node.estimatedRows;
}

/** Stroke width of an edge carrying `rows` rows: 1 px for nothing, growing with log10, capped at 14 px. */
export function edgeWidth(rows: number | null): number {
  if (rows === null || !Number.isFinite(rows) || rows <= 0) return 1;
  return Math.min(14, 1 + Math.log10(rows + 1) * 2);
}

/**
 * True when actual rows per execution and the estimate differ by more than
 * {@link MISESTIMATE_FACTOR} in either direction. Both sides are floored at 1 row so an
 * estimate of 0.3 against 1 actual row is not a misestimate.
 */
export function isMisestimate(node: DbaPlanNode): boolean {
  if (node.actualRows === null || node.estimatedRows === null) return false;
  const executions = Math.max(node.actualExecutions ?? 1, 1);
  const actual = Math.max(node.actualRows / executions, 1);
  const estimated = Math.max(node.estimatedRows, 1);
  return Math.max(actual / estimated, estimated / actual) > MISESTIMATE_FACTOR;
}

/** The object an operator reads, as one line: `schema.table (index)`. */
export function objectLabel(node: DbaPlanNode): string | null {
  const o = node.object;
  if (!o || (!o.table && !o.index)) return null;
  const table = [o.schema, o.table].filter(Boolean).join('.');
  return o.index ? (table ? `${table} (${o.index})` : o.index) : table;
}

/** Every table and index the plan touches, once each, in plan order. */
/** An operator that changes its object: SQL Server "Clustered Index Insert", Postgres ModifyTable (Insert/Update/Delete). */
export function writesObject(node: DbaPlanNode): boolean {
  return node.operator === 'ModifyTable'
    || /\b(insert|update|delete|merge)\b/i.test(node.operator)
    || /^(insert|update|delete|merge)$/i.test(node.logicalOperator ?? '');
}

/**
 * The objects the plan touches, split by what it does to them. An INSERT…SELECT's target was
 * listed under "it reads" (H-17); an object read and written is in both lists.
 */
export function touchedObjects(plan: DbaPlan): { reads: string[]; writes: string[] } {
  const reads = new Set<string>();
  const writes = new Set<string>();
  for (const { node } of flattenPlan(plan)) {
    const label = objectLabel(node);
    if (label) (writesObject(node) ? writes : reads).add(label);
  }
  return { reads: [...reads], writes: [...writes] };
}

export interface PlanNodeData extends Record<string, unknown> {
  node: DbaPlanNode;
  costPct: number | null;
  misestimate: boolean;
  /** Without a cost model every operator gets an even share for sizing. */
  evenShare: number;
}

export type PlanFlowNode = Node<PlanNodeData, 'planOp'>;
export type PlanFlowEdge = Edge<{ rows: number | null }>;

export const NODE_WIDTH = 210;
export const NODE_HEIGHT = 84;

/** One xyflow node per plan operator, one edge per parent/child pair (parent at the source end). */
export function planGraph(plan: DbaPlan): { nodes: PlanFlowNode[]; edges: PlanFlowEdge[] } {
  const flat = flattenPlan(plan);
  const even = flat.length > 0 ? 100 / flat.length : 0;
  const nodes: PlanFlowNode[] = flat.map(({ node }) => ({
    id: node.id,
    type: 'planOp',
    position: { x: 0, y: 0 },
    data: { node, costPct: plan.hasCostModel ? node.selfCostPct : null, misestimate: isMisestimate(node), evenShare: even },
    width: NODE_WIDTH,
    height: NODE_HEIGHT,
  }));
  const edges: PlanFlowEdge[] = flat
    .filter((f) => f.parentId !== null)
    .map(({ node, parentId }) => {
      const rows = rowsOut(node);
      return {
        id: `${parentId}->${node.id}`,
        source: parentId!,
        target: node.id,
        data: { rows },
        style: { strokeWidth: edgeWidth(rows) },
        label: rows === null ? undefined : formatRows(rows),
      };
    });
  return { nodes, edges };
}

const elk = new ELK();

/** Layered placement, root at the left (ELK direction RIGHT), each subtree's operators kept together. */
export async function layoutPlan(graph: { nodes: PlanFlowNode[]; edges: PlanFlowEdge[] }): Promise<{ nodes: PlanFlowNode[]; edges: PlanFlowEdge[] }> {
  const layout = await elk.layout({
    id: 'plan',
    layoutOptions: {
      'elk.algorithm': 'layered',
      'elk.direction': 'RIGHT',
      'elk.spacing.nodeNode': '24',
      'elk.layered.spacing.nodeNodeBetweenLayers': '64',
      'elk.layered.nodePlacement.strategy': 'BRANDES_KOEPF',
      'elk.layered.considerModelOrder.strategy': 'NODES_AND_EDGES',
    },
    children: graph.nodes.map((n) => ({ id: n.id, width: NODE_WIDTH, height: NODE_HEIGHT })),
    edges: graph.edges.map((e) => ({ id: e.id, sources: [e.source], targets: [e.target] })),
  });
  const at = new Map((layout.children ?? []).map((c) => [c.id, { x: c.x ?? 0, y: c.y ?? 0 }]));
  return { nodes: graph.nodes.map((n) => ({ ...n, position: at.get(n.id) ?? n.position })), edges: graph.edges };
}

/** The smallest zoom at which an operator's text can be read. */
export const READABLE_ZOOM = 0.6;

/**
 * Where the graph opens: the whole plan when it fits at a readable zoom, else the root's end
 * (the left) at {@link READABLE_ZOOM}, with the rest a pan away. Fitting a 21-operator plan into
 * the dialog drew it at a tenth of its size, unreadable (H-17).
 */
export function initialViewport(nodes: readonly { position: { x: number; y: number } }[], width: number, height: number, pad = 24): { x: number; y: number; zoom: number } {
  if (nodes.length === 0 || width <= 0 || height <= 0) return { x: 0, y: 0, zoom: 1 };
  const minX = Math.min(...nodes.map((n) => n.position.x));
  const minY = Math.min(...nodes.map((n) => n.position.y));
  const maxX = Math.max(...nodes.map((n) => n.position.x)) + NODE_WIDTH;
  const maxY = Math.max(...nodes.map((n) => n.position.y)) + NODE_HEIGHT;
  const bw = maxX - minX;
  const bh = maxY - minY;
  const fit = Math.min((width - 2 * pad) / bw, (height - 2 * pad) / bh, 1);
  const zoom = Math.max(fit, READABLE_ZOOM);
  const x = bw * zoom <= width - 2 * pad ? (width - bw * zoom) / 2 - minX * zoom : pad - minX * zoom;
  const y = bh * zoom <= height - 2 * pad ? (height - bh * zoom) / 2 - minY * zoom : pad - minY * zoom;
  return { x, y, zoom };
}

export interface IcicleRect {
  node: DbaPlanNode;
  depth: number;
  /** Left edge and width as fractions of the whole (0..1). */
  x: number;
  width: number;
}

/**
 * Icicle rectangles: the root spans the width; each child's span is its share of the
 * parent's by subtree cost, or by operator count when the engine has no cost model or a
 * subtree costs nothing.
 */
export function icicle(plan: DbaPlan): IcicleRect[] {
  const out: IcicleRect[] = [];
  const count = (n: DbaPlanNode): number => 1 + n.children.reduce((s, c) => s + count(c), 0);
  const weight = (n: DbaPlanNode): number => (plan.hasCostModel && n.estimatedSubtreeCost !== null ? n.estimatedSubtreeCost : count(n));
  const walk = (node: DbaPlanNode, depth: number, x: number, width: number) => {
    out.push({ node, depth, x, width });
    if (node.children.length === 0) return;
    let weights = node.children.map(weight);
    let total = weights.reduce((s, w) => s + w, 0);
    if (!(total > 0)) {
      weights = node.children.map(count);
      total = weights.reduce((s, w) => s + w, 0);
    }
    let cursor = x;
    node.children.forEach((child, i) => {
      const w = (weights[i] / total) * width;
      walk(child, depth + 1, cursor, w);
      cursor += w;
    });
  };
  walk(plan.root, 0, 0, 1);
  return out;
}

/** Operators by self cost, highest first (ties in plan order); without a cost model, plan order. */
export function operatorRows(plan: DbaPlan): FlatPlanNode[] {
  const flat = flattenPlan(plan);
  if (!plan.hasCostModel) return flat;
  return flat
    .map((f, i) => ({ f, i }))
    .sort((a, b) => (b.f.node.selfCostPct ?? 0) - (a.f.node.selfCostPct ?? 0) || a.i - b.i)
    .map(({ f }) => f);
}

export function formatRows(rows: number): string {
  if (rows >= 1e9) return `${(rows / 1e9).toFixed(1)}G rows`;
  if (rows >= 1e6) return `${(rows / 1e6).toFixed(1)}M rows`;
  if (rows >= 1e4) return `${(rows / 1e3).toFixed(1)}k rows`;
  return plural(Math.round(rows * 100) / 100, 'row');
}

export function formatPct(pct: number | null): string {
  return pct === null ? '' : `${pct >= 10 ? Math.round(pct) : Math.round(pct * 10) / 10}%`;
}

/** The download name and extension for a raw plan (`.sqlplan` opens in SSMS). */
export function downloadName(rawFormat: string): string {
  switch (rawFormat) {
    case 'showplan-xml': return 'plan.sqlplan';
    case 'pg-json':
    case 'mysql-json': return 'plan.json';
    default: return 'plan.txt';
  }
}
