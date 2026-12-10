import { describe, expect, it } from 'vitest';
import {
  downloadName,
  edgeWidth,
  flattenPlan,
  icicle,
  isMisestimate,
  layoutPlan,
  objectLabel,
  operatorRows,
  planGraph,
  touchedObjects,
} from './plan-model';
import { joinPlan, node, sqlitePlan } from './plan-fixtures.test-util';

describe('planGraph', () => {
  it('draws one node per operator and one parent-to-child edge per child', () => {
    const plan = joinPlan();
    const { nodes, edges } = planGraph(plan);
    expect(nodes.map((n) => n.id)).toEqual(['n0', 'n1', 'n2', 'n3', 'n4']);
    expect(edges.map((e) => [e.source, e.target])).toEqual([['n0', 'n1'], ['n1', 'n2'], ['n2', 'n3'], ['n2', 'n4']]);
    expect(nodes.find((n) => n.id === 'n3')!.data.costPct).toBe(60);
  });

  it('gives no cost share without a cost model', () => {
    const { nodes } = planGraph(sqlitePlan());
    expect(nodes).toHaveLength(3);
    expect(nodes.every((n) => n.data.costPct === null)).toBe(true);
  });

  it('labels each edge with the rows the child hands up, actual when the plan ran', () => {
    const { edges } = planGraph(joinPlan());
    expect(edges.find((e) => e.target === 'n3')!.data!.rows).toBe(40);
  });

  it('lays the root out to the left of its children', async () => {
    const { nodes } = await layoutPlan(planGraph(joinPlan()));
    const x = (id: string) => nodes.find((n) => n.id === id)!.position.x;
    expect(x('n0')).toBeLessThan(x('n1'));
    expect(x('n1')).toBeLessThan(x('n2'));
    expect(x('n2')).toBeLessThan(x('n3'));
  });
});

describe('edgeWidth', () => {
  it('grows with the row count and never shrinks, from 1 px to a cap', () => {
    const counts = [null, 0, 1, 10, 100, 1e4, 1e6, 1e9, 1e15];
    const widths = counts.map(edgeWidth);
    expect(widths[0]).toBe(1);
    expect(widths[1]).toBe(1);
    for (let i = 2; i < widths.length; i++) expect(widths[i]).toBeGreaterThanOrEqual(widths[i - 1]);
    expect(widths[3]).toBeGreaterThan(widths[2]);
    expect(widths[6]).toBeGreaterThan(widths[5]);
    expect(Math.max(...widths)).toBeLessThanOrEqual(14);
  });
});

describe('isMisestimate', () => {
  it('flags actual rows per execution more than 10 times the estimate, either way', () => {
    expect(isMisestimate(node('a', { estimatedRows: 2, actualRows: 40, actualExecutions: 1 }))).toBe(true);
    expect(isMisestimate(node('b', { estimatedRows: 500, actualRows: 40, actualExecutions: 1 }))).toBe(true);
    expect(isMisestimate(node('c', { estimatedRows: 5, actualRows: 40, actualExecutions: 1 }))).toBe(false);
  });

  it('compares per execution, so a lookup run 40 times for 1 row each is on estimate', () => {
    expect(isMisestimate(node('a', { estimatedRows: 1, actualRows: 40, actualExecutions: 40 }))).toBe(false);
    expect(isMisestimate(node('b', { estimatedRows: 1, actualRows: 40, actualExecutions: 1 }))).toBe(true);
  });

  it('floors both sides at one row and is never true for an estimated plan', () => {
    expect(isMisestimate(node('a', { estimatedRows: 0.05, actualRows: 1, actualExecutions: 1 }))).toBe(false);
    expect(isMisestimate(node('b', { estimatedRows: 2, actualRows: null }))).toBe(false);
  });

  it('marks the misestimated seek in the graph data', () => {
    const { nodes } = planGraph(joinPlan());
    expect(nodes.filter((n) => n.data.misestimate).map((n) => n.id)).toEqual(['n0', 'n1', 'n2', 'n3']);
  });
});

describe('operators and icicle', () => {
  it('lists operators by self cost, highest first, or in plan order without a cost model', () => {
    expect(operatorRows(joinPlan()).map((r) => r.node.id)).toEqual(['n3', 'n4', 'n1', 'n2', 'n0']);
    expect(operatorRows(sqlitePlan()).map((r) => r.node.id)).toEqual(['n0', 'n1', 'n2']);
  });

  it('flattens with depth and parent', () => {
    expect(flattenPlan(joinPlan()).map((f) => [f.node.id, f.depth, f.parentId])).toEqual([
      ['n0', 0, null], ['n1', 1, 'n0'], ['n2', 2, 'n1'], ['n3', 3, 'n2'], ['n4', 3, 'n2'],
    ]);
  });

  it('splits each parent among its children by subtree cost', () => {
    const rects = icicle(joinPlan());
    const seek = rects.find((r) => r.node.id === 'n3')!;
    const lookup = rects.find((r) => r.node.id === 'n4')!;
    expect(rects.find((r) => r.node.id === 'n0')!.width).toBe(1);
    expect(seek.width / lookup.width).toBeCloseTo(0.6 / 0.25);
    expect(seek.x + seek.width).toBeCloseTo(lookup.x);
    expect(lookup.depth).toBe(3);
  });

  it('splits by operator count when there is no cost model', () => {
    const rects = icicle(sqlitePlan());
    expect(rects.filter((r) => r.depth === 1).map((r) => r.width)).toEqual([0.5, 0.5]);
  });
});

describe('labels', () => {
  it('names an object as schema.table (index)', () => {
    expect(objectLabel(joinPlan().root.children[0].children[0].children[0])).toBe('dbo.orders (ix_orders_customer)');
    expect(touchedObjects(joinPlan())).toEqual(['dbo.orders (ix_orders_customer)', 'dbo.orders (PK_orders)']);
  });

  it('downloads SQL Server plans as .sqlplan so SSMS opens them', () => {
    expect(downloadName('showplan-xml')).toBe('plan.sqlplan');
    expect(downloadName('pg-json')).toBe('plan.json');
    expect(downloadName('mysql-tree')).toBe('plan.txt');
  });
});
