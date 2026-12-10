import type { DbaPlan, DbaPlanNode, DbaPlanResult } from '../types';

/** A plan node with every field present (the wire keeps them all), overridable per test. */
export function node(id: string, over: Partial<DbaPlanNode> = {}): DbaPlanNode {
  return {
    id,
    operator: `Op ${id}`,
    logicalOperator: null,
    object: null,
    estimatedRows: null,
    actualRows: null,
    actualExecutions: null,
    estimatedSubtreeCost: null,
    selfCostPct: null,
    actualTimeMs: null,
    predicates: [],
    outputColumns: [],
    warnings: [],
    properties: {},
    children: [],
    ...over,
  };
}

/**
 * SELECT over Sort over Nested Loops over a seek (40 rows, estimated 2: a misestimate) and a
 * key lookup that warns: five operators, costs 0/10/5/60/25 percent.
 */
export function joinPlan(): DbaPlan {
  const seek = node('n3', {
    operator: 'Index Seek',
    object: { database: null, schema: 'dbo', table: 'orders', index: 'ix_orders_customer' },
    estimatedRows: 2,
    actualRows: 40,
    actualExecutions: 1,
    estimatedSubtreeCost: 0.6,
    selfCostPct: 60,
    predicates: [{ kind: 'seek', text: '[o].[customer_id] = 7' }],
  });
  const lookup = node('n4', {
    operator: 'Key Lookup',
    object: { database: null, schema: 'dbo', table: 'orders', index: 'PK_orders' },
    estimatedRows: 1,
    actualRows: 40,
    actualExecutions: 40,
    estimatedSubtreeCost: 0.25,
    selfCostPct: 25,
    warnings: ['Implicit conversion on total'],
  });
  const loops = node('n2', { operator: 'Nested Loops', estimatedRows: 2, actualRows: 40, actualExecutions: 1, estimatedSubtreeCost: 0.9, selfCostPct: 5, children: [seek, lookup] });
  const sort = node('n1', { operator: 'Sort', estimatedRows: 2, actualRows: 40, actualExecutions: 1, estimatedSubtreeCost: 1, selfCostPct: 10, children: [loops] });
  const root = node('n0', { operator: 'SELECT', estimatedRows: 2, actualRows: 40, estimatedSubtreeCost: 1, selfCostPct: 0, children: [sort] });
  return { root, hasCostModel: true, isActual: true, warnings: [], missingIndexes: [] };
}

/** SQLite's shape: no cost model, a SEARCH and a SCAN under QUERY PLAN. */
export function sqlitePlan(): DbaPlan {
  return {
    root: node('n0', {
      operator: 'QUERY PLAN',
      children: [
        node('n1', { operator: 'SEARCH (index)', object: { database: null, schema: null, table: 'o', index: 'ix_orders_customer' } }),
        node('n2', { operator: 'SCAN', object: { database: null, schema: null, table: 'customers', index: null } }),
      ],
    }),
    hasCostModel: false,
    isActual: false,
    warnings: [],
    missingIndexes: [],
  };
}

export function result(plan: DbaPlan, rawFormat = 'showplan-xml'): DbaPlanResult {
  return { plan, raw: '<ShowPlanXML/>', rawFormat };
}
