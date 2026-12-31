/** A stored chart or form opened and saved without an edit keeps every field. */
import { describe, expect, it } from 'vitest';
import { parseChartDefinition, storedChartDefinition } from '../charts/chart-model';
import { parseFormDefinition } from '../forms/forms-storage';

describe('saved definitions survive open and save', () => {
  it('a version 1 chart keeps its sort, limit and unknown fields', () => {
    const chart = { kind: 'bifrost.chart', version: 1, source: { kind: 'table', table: 'orders' }, dimensions: ['status'], measures: [{ op: 'count' }], chartType: 'bar', sort: 'desc', limit: 10, note: 'kept' };
    expect(storedChartDefinition(parseChartDefinition(chart)!)).toEqual(chart);
  });

  it('a form keeps fields the builder does not know', () => {
    const form = {
      table: 'dbo.orders', title: 'Orders', columns: 1, note: 'kept',
      fields: [{ column: 'id', label: 'Id', control: 'number', readOnly: true, required: false, include: true, hint: 'kept' }],
      subforms: [{ relationship: 'dbo.lines:order_id', childTable: 'dbo.lines', parentColumns: ['id'], childColumns: ['order_id'], label: 'Lines', mode: 'grid', note: 'kept' }],
    };
    expect(parseFormDefinition(form)).toEqual(form);
  });
});
