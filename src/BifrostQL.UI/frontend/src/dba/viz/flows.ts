import type { DbaPlanNode, DbaSpaceNode } from '../types';
import { plural } from '../../lib/plural';

/**
 * The Performance pane's sankey inputs (spec 2d): space (database → filegroup/tablespace →
 * table → index, by bytes), foreign-key row flow (parent → child, by the child's row
 * estimate) and workload (source → table → index → access type, by executions or reads).
 * Each builder returns a DAG recharts can lay out: nodes are told apart by their place in
 * the diagram (`key`), links with no value are dropped, and anything left out is said in
 * `notes` so the diagram never silently differs from the data.
 */

export interface FlowNode {
  /** The label drawn beside the bar. */
  name: string;
  /** Unique within the flow: the column and path that make this node. */
  key: string;
}

export interface FlowLink {
  source: number;
  target: number;
  value: number;
}

export interface Flow {
  nodes: FlowNode[];
  links: FlowLink[];
  /** What the diagram leaves out or estimates, as sentences for the reader. */
  notes: string[];
  /** The unit of `value`, for the tooltip and the data table. */
  unit: 'bytes' | 'rows' | 'executions' | 'reads';
}

/** The text equivalent of a flow: one row per link, with its endpoints' labels. */
export function flowRows(flow: Flow): { from: string; to: string; value: number }[] {
  return flow.links.map((link) => ({ from: flow.nodes[link.source].name, to: flow.nodes[link.target].name, value: link.value }));
}

/** A flow as CSV (from, to, value), for copy and save. */
export function flowCsv(flow: Flow): string {
  const cell = (text: string) => (/[",\n]/.test(text) ? `"${text.replace(/"/g, '""')}"` : text);
  return ['from,to,' + flow.unit, ...flowRows(flow).map((row) => `${cell(row.from)},${cell(row.to)},${row.value}`)].join('\n') + '\n';
}

class FlowBuilder {
  readonly nodes: FlowNode[] = [];
  readonly links: FlowLink[] = [];
  private readonly index = new Map<string, number>();
  private readonly linkIndex = new Map<string, number>();

  node(key: string, name: string): number {
    let i = this.index.get(key);
    if (i === undefined) {
      i = this.nodes.length;
      this.nodes.push({ name, key });
      this.index.set(key, i);
    }
    return i;
  }

  /** Adds `value` to the link source → target (merging repeats). Non-positive values draw nothing. */
  link(source: number, target: number, value: number): void {
    if (!(value > 0) || !Number.isFinite(value)) return;
    const id = `${source}>${target}`;
    const existing = this.linkIndex.get(id);
    if (existing !== undefined) this.links[existing].value += value;
    else {
      this.linkIndex.set(id, this.links.length);
      this.links.push({ source, target, value });
    }
  }

  /** Drops nodes no link touches (a recharts sankey draws them as stray bars at the edge). */
  build(notes: string[], unit: Flow['unit']): Flow {
    const used = new Set<number>();
    for (const link of this.links) { used.add(link.source); used.add(link.target); }
    const remap = new Map<number, number>();
    const nodes: FlowNode[] = [];
    this.nodes.forEach((node, i) => { if (used.has(i)) { remap.set(i, nodes.length); nodes.push(node); } });
    const links = this.links.map((link) => ({ source: remap.get(link.source)!, target: remap.get(link.target)!, value: link.value }));
    return { nodes, links, notes, unit };
  }
}

export interface SpaceFlowOptions {
  /** Reserved (allocated) or used bytes. */
  metric?: 'reserved' | 'used';
  /** Children kept per parent, largest first; the rest merge into one "n more" node. */
  maxChildren?: number;
  /** Levels below the root to draw (1–4). */
  depth?: number;
}

/**
 * Space flow: the root (a database or the whole server) through each level of the
 * `dba-space` tree, by bytes. A level of more than `maxChildren` keeps the largest and
 * folds the rest into "n more", so 300 tables stay legible.
 */
export function spaceFlow(tree: DbaSpaceNode, options: SpaceFlowOptions = {}): Flow {
  const metric = options.metric ?? 'reserved';
  const maxChildren = options.maxChildren ?? 12;
  const depth = Math.max(1, Math.min(4, options.depth ?? 3));
  const bytes = (node: DbaSpaceNode) => (metric === 'used' ? node.usedBytes : node.reservedBytes);
  const builder = new FlowBuilder();
  const notes: string[] = [];
  let folded = 0;
  let empty = 0;

  const walk = (node: DbaSpaceNode, key: string, level: number) => {
    if (level >= depth || node.children.length === 0) return;
    const from = builder.node(key, node.name);
    const sorted = [...node.children].sort((a, b) => bytes(b) - bytes(a) || a.name.localeCompare(b.name));
    const kept = sorted.slice(0, maxChildren);
    const rest = sorted.slice(maxChildren);
    kept.forEach((child, i) => {
      if (!(bytes(child) > 0)) { empty += 1; return; }
      const childKey = `${key}/${i}:${child.kind}:${child.name}`;
      builder.link(from, builder.node(childKey, child.name), bytes(child));
      walk(child, childKey, level + 1);
    });
    const restBytes = rest.reduce((sum, child) => sum + Math.max(0, bytes(child)), 0);
    if (rest.length > 0) {
      folded += rest.length;
      builder.link(from, builder.node(`${key}/more`, `${rest.length} more`), restBytes);
    }
  };
  walk(tree, `root:${tree.kind}:${tree.name}`, 0);
  if (folded > 0) notes.push(`${folded} smaller objects are folded into "n more" nodes; the data table lists what is drawn.`);
  if (empty > 0) notes.push(`${empty} empty objects take no space and are not drawn.`);
  return builder.build(notes, 'bytes');
}

/** One foreign key's edge: the referenced (parent) table and the referencing (child) table. */
export interface FkEdge {
  parentSchema: string;
  parentTable: string;
  childSchema: string;
  childTable: string;
  /** The child's row estimate; null when the engine has none (SQLite before ANALYZE). */
  childRows: number | null;
}

/**
 * Foreign-key row flow: parent → child, each band as wide as the child's row estimate.
 * A sankey cannot draw a loop, so self-references are dropped and, of a cycle, the edge
 * that closes it (found depth-first from the tables with the most rows) is dropped; both
 * are named in the notes. With no estimates every band has width 1.
 */
export function fkFlow(edges: readonly FkEdge[], options: { maxEdges?: number } = {}): Flow {
  const maxEdges = options.maxEdges ?? 60;
  const schemas = new Set(edges.flatMap((e) => [e.parentSchema, e.childSchema]));
  const qualify = schemas.size > 1;
  const name = (schema: string, table: string) => (qualify ? `${schema}.${table}` : table);
  const id = (schema: string, table: string) => `${schema}\u0000${table}`;
  const notes: string[] = [];

  const unique = new Map<string, FkEdge>();
  const selfRefs: string[] = [];
  for (const edge of edges) {
    const from = id(edge.parentSchema, edge.parentTable);
    const to = id(edge.childSchema, edge.childTable);
    if (from === to) { selfRefs.push(name(edge.childSchema, edge.childTable)); continue; }
    if (!unique.has(`${from}>${to}`)) unique.set(`${from}>${to}`, edge);
  }
  if (selfRefs.length > 0) notes.push(`Self-references are not drawn: ${[...new Set(selfRefs)].sort().join(', ')}.`);

  const withRows = [...unique.values()];
  const estimated = withRows.some((e) => e.childRows !== null && e.childRows > 0);
  const width = (edge: FkEdge) => (estimated ? edge.childRows ?? 0 : 1);
  const sorted = withRows.sort((a, b) => width(b) - width(a) || `${a.parentTable}>${a.childTable}`.localeCompare(`${b.parentTable}>${b.childTable}`));
  const kept = sorted.slice(0, maxEdges);
  if (sorted.length > kept.length) notes.push(`The ${kept.length} widest of ${sorted.length} foreign keys are drawn.`);

  // Cycle breaking: walk from heaviest roots; an edge to a node on the current path closes a loop.
  const out = new Map<string, FkEdge[]>();
  for (const edge of kept) {
    const from = id(edge.parentSchema, edge.parentTable);
    out.set(from, [...(out.get(from) ?? []), edge]);
  }
  const state = new Map<string, 'open' | 'done'>();
  const backEdges = new Set<FkEdge>();
  const visit = (node: string) => {
    state.set(node, 'open');
    for (const edge of out.get(node) ?? []) {
      const to = id(edge.childSchema, edge.childTable);
      const s = state.get(to);
      if (s === 'open') backEdges.add(edge);
      else if (s === undefined) visit(to);
    }
    state.set(node, 'done');
  };
  const incoming = new Set(kept.map((e) => id(e.childSchema, e.childTable)));
  const starts = [...new Set(kept.map((e) => id(e.parentSchema, e.parentTable)))];
  for (const start of [...starts.filter((s) => !incoming.has(s)), ...starts]) if (!state.has(start)) visit(start);
  if (backEdges.size > 0) {
    notes.push(`Foreign keys that close a cycle are not drawn: ${[...backEdges].map((e) => `${name(e.parentSchema, e.parentTable)} → ${name(e.childSchema, e.childTable)}`).sort().join(', ')}.`);
  }

  const builder = new FlowBuilder();
  let zero = 0;
  for (const edge of kept) {
    if (backEdges.has(edge)) continue;
    const value = width(edge);
    if (!(value > 0)) { zero += 1; continue; }
    builder.link(
      builder.node(id(edge.parentSchema, edge.parentTable), name(edge.parentSchema, edge.parentTable)),
      builder.node(id(edge.childSchema, edge.childTable), name(edge.childSchema, edge.childTable)),
      value);
  }
  if (!estimated && kept.length > 0) notes.push('No row estimates are available, so every band has the same width.');
  else notes.push('Band widths are the child tables\' estimated row counts.');
  if (zero > 0) notes.push(`${zero} foreign keys whose child table is empty are not drawn.`);
  return builder.build(notes, 'rows');
}

export type AccessType = 'seek' | 'scan' | 'lookup' | 'other';

/** One statement's (or query's) share of the workload, with what its plan touched. */
export interface WorkloadItem {
  /** Where it came from: api, console, builder, or another application's name. */
  source: string;
  executions: number;
  reads: number | null;
  /** The tables, indexes and access types its plan reads; empty when no plan was resolved. */
  accesses: { table: string; index: string | null; access: AccessType }[];
}

/**
 * Classifies a plan operator as seek, scan or lookup, by engine: a Postgres "Index Scan" is
 * a range access through the index (a seek), a SQL Server "Index Scan" reads the whole index.
 */
export function accessType(operator: string, engine: string): AccessType {
  const op = operator.toLowerCase();
  if (/lookup|bitmap heap/.test(op)) return 'lookup';
  if (/seek|^search|\bsearch\b|eq_ref|\bref\b|\brange\b|\bconst\b|index range|index lookup|single-row/.test(op)) return 'seek';
  if (engine === 'postgres' && /index (only )?scan|bitmap index scan/.test(op)) return 'seek';
  if (/scan|^all$|full/.test(op)) return 'scan';
  return 'other';
}

/** The tables, indexes and access types a plan touches, from its operators' objects. */
export function planAccesses(root: DbaPlanNode, engine: string): WorkloadItem['accesses'] {
  const found: WorkloadItem['accesses'] = [];
  const seen = new Set<string>();
  const walk = (node: DbaPlanNode) => {
    if (node.object?.table) {
      const table = node.object.schema ? `${node.object.schema}.${node.object.table}` : node.object.table;
      const access = accessType(node.operator, engine);
      const id = `${table}\u0000${node.object.index ?? ''}\u0000${access}`;
      if (!seen.has(id)) { seen.add(id); found.push({ table, index: node.object.index, access }); }
    }
    node.children.forEach(walk);
  };
  walk(root);
  return found;
}

/**
 * Workload flow: source → table → index → access type, each band the executions (or
 * logical reads) of the statements behind it. A statement that touches three tables adds
 * its weight to each. Statements with no resolved plan flow to "(plan not read)".
 */
export function workloadFlow(items: readonly WorkloadItem[], measure: 'executions' | 'reads' = 'executions'): Flow {
  const builder = new FlowBuilder();
  const notes: string[] = [];
  let unresolved = 0;
  let noReads = 0;
  for (const item of items) {
    const weight = measure === 'executions' ? item.executions : item.reads;
    if (weight === null) { noReads += 1; continue; }
    const source = builder.node(`source:${item.source}`, item.source);
    if (item.accesses.length === 0) {
      unresolved += 1;
      builder.link(source, builder.node('table:(plan not read)', '(plan not read)'), weight);
      continue;
    }
    for (const access of item.accesses) {
      const table = builder.node(`table:${access.table}`, access.table);
      const indexName = access.index ?? `${access.table} (heap)`;
      const index = builder.node(`index:${access.table}\u0000${indexName}`, access.index ?? '(no index)');
      const kind = builder.node(`access:${access.access}`, access.access);
      builder.link(source, table, weight);
      builder.link(table, index, weight);
      builder.link(index, kind, weight);
    }
  }
  if (unresolved > 0) notes.push(`${plural(unresolved, 'statement')} ${unresolved === 1 ? 'has' : 'have'} no plan read yet; ${unresolved === 1 ? 'it flows' : 'they flow'} to "(plan not read)".`);
  if (noReads > 0) notes.push(`${plural(noReads, 'statement')} ${noReads === 1 ? 'reports no logical reads and is' : 'report no logical reads and are'} not drawn by reads.`);
  return builder.build(notes, measure);
}
