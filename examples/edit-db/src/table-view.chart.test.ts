import { describe, expect, it } from 'vitest';
import { chartFilter } from './table-view';
import type { Table } from './types/schema';

const table = { graphQlName: 'orders', name: 'orders', columns: [
  { name: 'status', graphQlName: 'status', paramType: 'String' },
  { name: 'amount', graphQlName: 'amount', paramType: 'Decimal' },
] } as unknown as Table;

describe('chartFilter', () => {
  it('retains active grid filters as aggregate-query variables', () => {
    expect(chartFilter([{ id: 'status', value: { operator: '_eq', value: 'paid' } }], table)).toEqual({ status: { _eq: 'paid' } });
  });

  // UI-018: Visualize charted the whole table when the grid was narrowed by
  // the header quick search.
  it('carries the header quick search with the column filters', () => {
    expect(chartFilter([{ id: 'amount', value: { operator: '_gt', value: '5' } }], table, JSON.stringify(['status', '_contains', 'pa', 'String'])))
      .toEqual({ and: [{ status: { _contains: 'pa' } }, { amount: { _gt: '5' } }] });
    expect(chartFilter([], table, JSON.stringify(['status', '_contains', 'pa', 'String']))).toEqual({ status: { _contains: 'pa' } });
  });

  it('drops unknown columns rather than turning user strings into GraphQL fields', () => {
    expect(chartFilter([{ id: 'status) { evil', value: { operator: '_eq', value: 'paid' } }], table)).toBeUndefined();
  });

  it('carries a composite FK tuple filter into the aggregate filter as an AND of every column', () => {
    const lines = { graphQlName: 'orderLines', name: 'order_lines', columns: [
      { name: 'order_region', graphQlName: 'order_region', paramType: 'String' },
      { name: 'order_no', graphQlName: 'order_no', paramType: 'BigInt' },
    ] } as unknown as Table;
    expect(chartFilter([{ id: 'order_region', value: { operator: '_fk_tuple', value: [['order_region', 'eu'], ['order_no', '9007199254740993']] } }], lines))
      .toEqual({ and: [{ order_region: { _eq: 'eu' } }, { order_no: { _eq: '9007199254740993' } }] });
  });

  it('sends the values the grid sends: coerced to the column scalar, a date-only day widened', () => {
    const dated = { graphQlName: 'orders', name: 'orders', columns: [
      { name: 'amount', graphQlName: 'amount', paramType: 'Int' },
      { name: 'placed', graphQlName: 'placed', paramType: 'DateTime' },
    ] } as unknown as Table;
    expect(chartFilter([
      { id: 'amount', value: { operator: '_gte', value: '10' } },
      { id: 'placed', value: { operator: '_eq', value: '2024-02-01' } },
    ], dated)).toEqual({ and: [
      { amount: { _gte: 10 } },
      { placed: { _gte: '2024-02-01T00:00:00.000', _lte: '2024-02-01T23:59:59.999' } },
    ] });
  });

  // A chart of a drill or by-key grid is a chart of its rows, not of the table.
  it('keeps the grid scope ANDed with the grid filters', () => {
    const scope = { status: { _eq: 'open' } };
    expect(chartFilter([], table, '', scope)).toEqual(scope);
    expect(chartFilter([{ id: 'amount', value: { operator: '_gt', value: '5' } }], table, '', scope))
      .toEqual({ and: [scope, { amount: { _gt: '5' } }] });
  });
});
