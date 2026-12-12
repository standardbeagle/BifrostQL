import { describe, expect, it } from 'vitest';
import type { DbaPlanNode, DbaSpaceNode } from '../types';
import { accessType, fkFlow, flowCsv, flowRows, planAccesses, spaceFlow, workloadFlow, type FkEdge, type Flow } from './flows';

const space = (name: string, kind: string, reservedBytes: number, children: DbaSpaceNode[] = []): DbaSpaceNode =>
  ({ ref: null, name, kind, reservedBytes, usedBytes: reservedBytes / 2, fragmentationPct: null, unusedPct: null, children });

const edge = (parentTable: string, childTable: string, childRows: number | null, schema = 'dbo'): FkEdge =>
  ({ parentSchema: schema, parentTable, childSchema: schema, childTable, childRows });

/** True when the flow's links form no cycle (recharts' sankey layout requires a DAG). */
function acyclic(flow: Flow): boolean {
  const out = new Map<number, number[]>();
  for (const link of flow.links) out.set(link.source, [...(out.get(link.source) ?? []), link.target]);
  const state = new Map<number, 1 | 2>();
  const visit = (n: number): boolean => {
    if (state.get(n) === 1) return false;
    if (state.get(n) === 2) return true;
    state.set(n, 1);
    const fine = (out.get(n) ?? []).every(visit);
    state.set(n, 2);
    return fine;
  };
  return flow.nodes.every((_, i) => visit(i));
}

describe('spaceFlow', () => {
  it('flows from the root through each level by bytes', () => {
    const tree = space('shop', 'database', 300, [
      space('PRIMARY', 'filegroup', 300, [
        space('dbo.orders', 'table', 200, [space('pk_orders', 'index', 150), space('ix_orders_customer', 'index', 50)]),
        space('dbo.customers', 'table', 100),
      ]),
    ]);
    const flow = spaceFlow(tree, { depth: 3 });
    expect(flowRows(flow)).toEqual([
      { from: 'shop', to: 'PRIMARY', value: 300 },
      { from: 'PRIMARY', to: 'dbo.orders', value: 200 },
      { from: 'dbo.orders', to: 'pk_orders', value: 150 },
      { from: 'dbo.orders', to: 'ix_orders_customer', value: 50 },
      { from: 'PRIMARY', to: 'dbo.customers', value: 100 },
    ]);
    expect(flow.unit).toBe('bytes');
    expect(acyclic(flow)).toBe(true);
  });

  it('stops at the requested depth and can use used bytes', () => {
    const tree = space('shop', 'database', 300, [space('t', 'table', 300, [space('i', 'index', 300)])]);
    expect(flowRows(spaceFlow(tree, { depth: 1, metric: 'used' }))).toEqual([{ from: 'shop', to: 't', value: 150 }]);
  });

  it('folds the smaller children into "n more" and says so, and skips empty objects', () => {
    const tables = Array.from({ length: 15 }, (_, i) => space(`t${i}`, 'table', (i + 1) * 10));
    const flow = spaceFlow(space('main', 'database', 1200, [...tables, space('empty', 'table', 0)]), { maxChildren: 12, depth: 1 });
    const rows = flowRows(flow);
    expect(rows).toHaveLength(13);
    expect(rows[0]).toEqual({ from: 'main', to: 't14', value: 150 });
    expect(rows[rows.length - 1]).toEqual({ from: 'main', to: '4 more', value: 10 + 20 + 30 + 0 });
    expect(flow.notes.join(' ')).toContain('4 smaller objects');
    expect(rows.some((r) => r.to === 'empty')).toBe(false);
  });

  it('keeps two indexes with the same name under different tables apart', () => {
    const tree = space('db', 'database', 20, [
      space('a', 'table', 10, [space('PRIMARY', 'index', 10)]),
      space('b', 'table', 10, [space('PRIMARY', 'index', 10)]),
    ]);
    const flow = spaceFlow(tree, { depth: 2 });
    expect(flow.nodes.filter((n) => n.name === 'PRIMARY')).toHaveLength(2);
    expect(acyclic(flow)).toBe(true);
  });
});

describe('fkFlow', () => {
  it('draws parent → child by the child row estimate', () => {
    const flow = fkFlow([edge('customers', 'orders', 120_000), edge('orders', 'order_lines', 240_000)]);
    expect(flowRows(flow)).toEqual([
      { from: 'orders', to: 'order_lines', value: 240_000 },
      { from: 'customers', to: 'orders', value: 120_000 },
    ]);
    expect(flow.notes).toContain("Band widths are the child tables' estimated row counts.");
  });

  it('drops self-references and the edge that closes a cycle, naming both', () => {
    const flow = fkFlow([
      edge('employees', 'employees', 50),
      edge('a', 'b', 30),
      edge('b', 'c', 20),
      edge('c', 'a', 10),
    ]);
    expect(acyclic(flow)).toBe(true);
    expect(flow.nodes.some((n) => n.name === 'employees')).toBe(false);
    expect(flowRows(flow)).toEqual([{ from: 'a', to: 'b', value: 30 }, { from: 'b', to: 'c', value: 20 }]);
    expect(flow.notes).toContain('Self-references are not drawn: employees.');
    expect(flow.notes).toContain('Foreign keys that close a cycle are not drawn: c → a.');
  });

  it('breaks a cycle with no root without losing the other edges', () => {
    const flow = fkFlow([edge('x', 'y', 5), edge('y', 'x', 4)]);
    expect(acyclic(flow)).toBe(true);
    expect(flow.links).toHaveLength(1);
    expect(flow.notes.some((n) => n.startsWith('Foreign keys that close a cycle'))).toBe(true);
  });

  it('qualifies names when more than one schema is involved and merges repeated keys', () => {
    const flow = fkFlow([
      { parentSchema: 'sales', parentTable: 'orders', childSchema: 'audit', childTable: 'orders', childRows: 7 },
      { parentSchema: 'sales', parentTable: 'orders', childSchema: 'audit', childTable: 'orders', childRows: 7 },
    ]);
    expect(flowRows(flow)).toEqual([{ from: 'sales.orders', to: 'audit.orders', value: 7 }]);
  });

  it('draws equal widths when no table has an estimate, and says so', () => {
    const flow = fkFlow([edge('customers', 'orders', null), edge('orders', 'order_lines', null)]);
    expect(flow.links.map((l) => l.value)).toEqual([1, 1]);
    expect(flow.notes).toContain('No row estimates are available, so every band has the same width.');
  });

  it('keeps the widest edges when there are too many', () => {
    const edges = Array.from({ length: 10 }, (_, i) => edge('p', `c${i}`, i + 1));
    const flow = fkFlow(edges, { maxEdges: 3 });
    expect(flowRows(flow).map((r) => r.to)).toEqual(['c9', 'c8', 'c7']);
    expect(flow.notes).toContain('The 3 widest of 10 foreign keys are drawn.');
  });
});

describe('workload flow', () => {
  const node = (operator: string, table: string | null, index: string | null, children: DbaPlanNode[] = []): DbaPlanNode => ({
    id: operator, operator, logicalOperator: null, object: table ? { database: null, schema: 'dbo', table, index } : null,
    estimatedRows: null, actualRows: null, actualExecutions: null, estimatedSubtreeCost: null, selfCostPct: null, actualTimeMs: null,
    predicates: [], outputColumns: [], warnings: [], properties: {}, children,
  });

  it('classifies access types per engine', () => {
    expect(accessType('Clustered Index Seek', 'sqlserver')).toBe('seek');
    expect(accessType('Index Scan', 'sqlserver')).toBe('scan');
    expect(accessType('Key Lookup', 'sqlserver')).toBe('lookup');
    expect(accessType('Index Scan', 'postgres')).toBe('seek');
    expect(accessType('Seq Scan', 'postgres')).toBe('scan');
    expect(accessType('Bitmap Heap Scan', 'postgres')).toBe('lookup');
    expect(accessType('ALL', 'mysql')).toBe('scan');
    expect(accessType('ref', 'mysql')).toBe('seek');
    expect(accessType('SEARCH', 'sqlite')).toBe('seek');
    expect(accessType('SCAN', 'sqlite')).toBe('scan');
    expect(accessType('Hash Match', 'sqlserver')).toBe('other');
  });

  it('reads the tables, indexes and access types a plan touches, once each', () => {
    const plan = node('Nested Loops', null, null, [
      node('Index Seek', 'orders', 'ix_orders_customer'),
      node('Key Lookup', 'orders', 'pk_orders'),
      node('Index Seek', 'orders', 'ix_orders_customer'),
    ]);
    expect(planAccesses(plan, 'sqlserver')).toEqual([
      { table: 'dbo.orders', index: 'ix_orders_customer', access: 'seek' },
      { table: 'dbo.orders', index: 'pk_orders', access: 'lookup' },
    ]);
  });

  it('flows source → table → index → access, weighted by executions or reads', () => {
    const items = [
      { source: 'api', executions: 40, reads: 400, accesses: [{ table: 'dbo.orders', index: 'ix_orders_customer', access: 'seek' as const }] },
      { source: 'console', executions: 2, reads: 9000, accesses: [{ table: 'dbo.orders', index: null, access: 'scan' as const }] },
      { source: 'reporting-app', executions: 5, reads: null, accesses: [] },
    ];
    const byExec = workloadFlow(items, 'executions');
    expect(acyclic(byExec)).toBe(true);
    expect(flowRows(byExec)).toEqual([
      { from: 'api', to: 'dbo.orders', value: 40 },
      { from: 'dbo.orders', to: 'ix_orders_customer', value: 40 },
      { from: 'ix_orders_customer', to: 'seek', value: 40 },
      { from: 'console', to: 'dbo.orders', value: 2 },
      { from: 'dbo.orders', to: '(no index)', value: 2 },
      { from: '(no index)', to: 'scan', value: 2 },
      { from: 'reporting-app', to: '(plan not read)', value: 5 },
    ]);
    expect(byExec.notes[0]).toContain('1 statement has no plan read yet; it flows to');

    const byReads = workloadFlow(items, 'reads');
    expect(flowRows(byReads).find((r) => r.from === 'console')?.value).toBe(9000);
    expect(byReads.notes).toContain('1 statement reports no logical reads and is not drawn by reads.');
  });
});

describe('flowCsv', () => {
  it('writes one row per link with quoted labels where needed', () => {
    const flow = fkFlow([edge('a,b', 'c"d', 3)]);
    expect(flowCsv(flow)).toBe('from,to,rows\n"a,b","c""d",3\n');
  });
});
