export type AggregateOp = 'count' | 'sum' | 'avg' | 'min' | 'max' | 'countDistinct';

const opNames: Record<AggregateOp, string> = { count: 'Count', sum: 'Sum', avg: 'Average', min: 'Minimum', max: 'Maximum', countDistinct: 'Distinct count' };

/**
 * What a reader sees for one aggregate: "Count", "Sum of amount". The one
 * place reports (subtotals, grand totals) and charts (legend, tooltip) name an
 * aggregate; they printed internal keys before ("_count.count", "sum:total").
 */
/** An aggregate's own name, for a picker of aggregates: "Sum", "Average". */
export function aggregateOpName(op: AggregateOp): string {
  return opNames[op];
}

export function aggregateLabel(op: AggregateOp, column?: string, columnLabel: (column: string) => string = (name) => name): string {
  return op === 'count' || !column ? opNames.count : `${opNames[op]} of ${columnLabel(column)}`;
}
