import { describe, it, expect } from 'vitest';
import {
  buildByIdRequest,
  buildDrillRequest,
  buildRowsByPkRequest,
  buildSingleRowRequest,
  readDrillPage,
  rowKeyFilter,
} from './row-queries';
import { fkLabelFields } from './grid-selection';

const flat = (text: string) => text.replace(/\s+/g, ' ').trim();

// Past Number.MAX_SAFE_INTEGER: a JS number would round it to ...992.
const BIG = '9007199254740993';

describe('rowKeyFilter', () => {
  it('matches a composite key on every column, keeping 0 and a BigInt string exact', () => {
    expect(
      rowKeyFilter('lines', ['order_id', 'line_no'], {
        order_id: BIG,
        line_no: 0,
      }),
    ).toEqual({
      _and: [{ order_id: { _eq: BIG } }, { line_no: { _eq: 0 } }],
    });
  });

  it('takes a scalar 0 for a single-column key', () => {
    expect(rowKeyFilter('t', 'id', 0)).toEqual({ id: { _eq: 0 } });
  });

  it('refuses a scalar for a composite key, a missing column and a null part', () => {
    expect(() => rowKeyFilter('lines', ['a', 'b'], 1)).toThrow(/composite/);
    expect(() => rowKeyFilter('lines', ['a', 'b'], { a: 1 })).toThrow(
      /missing primary-key column\(s\) b/,
    );
    expect(() => rowKeyFilter('lines', ['a', 'b'], { a: 1, b: null })).toThrow(
      /key column b has no value/,
    );
  });
});

describe('buildByIdRequest', () => {
  it('reads one row by composite key with the caller filter ANDed on, in $filter', () => {
    const { query, variables } = buildByIdRequest(
      'lines',
      ['order_id', 'line_no'],
      { order_id: BIG, line_no: 0 },
      { fields: ['sku'], filter: { sku: { _neq: 'x' } } },
    );
    expect(flat(query)).toBe(
      'query ($filter: TableFilterlinesInput) { lines(filter: $filter) { total data { sku } } }',
    );
    expect(variables.filter).toEqual({
      and: [
        { and: [{ order_id: { _eq: BIG } }, { line_no: { _eq: 0 } }] },
        { sku: { _neq: 'x' } },
      ],
    });
    // The BigInt survives JSON serialisation as the same digits.
    expect(JSON.stringify(variables)).toContain(`"${BIG}"`);
  });
});

describe('buildSingleRowRequest / buildRowsByPkRequest', () => {
  it('reads one row under the value alias', () => {
    const { query, variables } = buildSingleRowRequest(
      'lines',
      ['a', 'b'],
      { a: 0, b: BIG },
      ['a', 'b', 'note'],
    );
    expect(flat(query)).toBe(
      'query ($filter: TableFilterlinesInput) { value: lines(filter: $filter) { data { a b note } } }',
    );
    expect(variables).toEqual({
      filter: { and: [{ a: { _eq: 0 } }, { b: { _eq: BIG } }] },
    });
  });

  it('reads several composite-keyed rows in one or, capped at the key count', () => {
    const request = buildRowsByPkRequest(
      'lines',
      ['a', 'b'],
      [
        { a: 0, b: BIG },
        { a: 1, b: '2' },
      ],
      ['a', 'b'],
    );
    expect(flat(request!.query)).toBe(
      'query ($filter: TableFilterlinesInput) { value: lines(filter: $filter, limit: 2) { data { a b } } }',
    );
    expect(request!.variables.filter).toEqual({
      or: [
        { and: [{ a: { _eq: 0 } }, { b: { _eq: BIG } }] },
        { and: [{ a: { _eq: 1 } }, { b: { _eq: '2' } }] },
      ],
    });
  });

  it('returns null for no keys, and refuses a keyless table or an empty selection', () => {
    expect(buildRowsByPkRequest('t', 'id', [], ['id'])).toBeNull();
    expect(() => buildRowsByPkRequest('t', [], [1], ['id'])).toThrow(
      /no key columns/,
    );
    expect(() => buildSingleRowRequest('t', 'id', 1, [])).toThrow(
      /at least one field/,
    );
  });
});

describe('buildDrillRequest', () => {
  it('refuses an unscoped drill', () => {
    expect(() => buildDrillRequest('orders', undefined)).toThrow(
      /Refusing an unscoped drill into "orders"/,
    );
    expect(() => buildDrillRequest('orders', null)).toThrow(/unscoped/);
  });

  it('drills by a composite flat FK, pairing every column and keeping key values exact', () => {
    const request = buildDrillRequest(
      'shipments',
      {
        kind: 'foreignKey',
        childColumns: ['ord_region', 'ord_no'],
        parentColumns: ['region', 'order_no'],
        parentRow: { region: 0, order_no: BIG, name: 'ignored' },
      },
      {
        fields: ['id'],
        sort: [{ field: 'id', direction: 'desc' }],
        pagination: { limit: 25, offset: 50 },
        filter: { id: { _gt: 3 } },
      },
    );
    expect(flat(request.query)).toBe(
      'query ($filter: TableFiltershipmentsInput) { shipments(filter: $filter, sort: [id_desc], limit: 25, offset: 50) { total data { id } } }',
    );
    expect(request.variables.filter).toEqual({
      and: [
        { and: [{ ord_region: { _eq: 0 } }, { ord_no: { _eq: BIG } }] },
        { id: { _gt: 3 } },
      ],
    });
    expect(request.path).toEqual(['shipments']);
  });

  it('refuses a flat FK drill whose columns do not pair or whose parent value is missing', () => {
    expect(() =>
      buildDrillRequest('s', {
        kind: 'foreignKey',
        childColumns: ['a'],
        parentColumns: ['x', 'y'],
        parentRow: { x: 1, y: 2 },
      }),
    ).toThrow(/same number of columns/);
    expect(() =>
      buildDrillRequest('s', {
        kind: 'foreignKey',
        childColumns: ['a', 'b'],
        parentColumns: ['x', 'y'],
        parentRow: { x: 1, y: null },
      }),
    ).toThrow(/key column y has no value/);
  });

  it('drills through the parent with a composite parent key and the child grid own options', () => {
    const request = buildDrillRequest(
      'lines',
      {
        kind: 'parent',
        parentTable: 'orders',
        parentKeyColumns: ['region', 'order_no'],
        parentKey: { region: 0, order_no: BIG },
        childField: 'order_lines',
      },
      {
        fields: ['id', ...fkLabelFields('sku_id', 'sku', 'id', 'name')],
        filter: { qty: { _gt: 1 } },
        sort: [{ field: 'id', direction: 'asc' }],
        pagination: { limit: 10, offset: 0 },
      },
    );
    expect(flat(request.query)).toBe(
      'query ($filter: TableFilterordersInput, $childFilter: TableFilterlinesInput) { orders(filter: $filter) { data { order_lines(filter: $childFilter, sort: [id_asc], limit: 10, offset: 0) { total data { id sku_id sku { id label: name } } } } } }',
    );
    expect(request.variables).toEqual({
      filter: { and: [{ region: { _eq: 0 } }, { order_no: { _eq: BIG } }] },
      childFilter: { qty: { _gt: 1 } },
    });
    expect(request.path).toEqual(['orders', 'data', 0, 'order_lines']);
  });

  it('refuses a parent drill with a scalar for a composite parent key', () => {
    expect(() =>
      buildDrillRequest('lines', {
        kind: 'parent',
        parentTable: 'orders',
        parentKeyColumns: ['region', 'order_no'],
        parentKey: 7,
        childField: 'order_lines',
      }),
    ).toThrow(/composite primary key/);
  });

  it('reads the child page out of either answer shape', () => {
    const rows = [{ id: 1 }];
    expect(
      readDrillPage(
        { orders: { data: [{ order_lines: { total: 9, data: rows } }] } },
        { path: ['orders', 'data', 0, 'order_lines'] },
      ),
    ).toEqual({ total: 9, data: rows });
    expect(
      readDrillPage(
        { orders: { data: [] } },
        { path: ['orders', 'data', 0, 'x'] },
      ),
    ).toEqual({ total: 0, data: [] });
    expect(
      readDrillPage({ s: { total: 1, data: rows } }, { path: ['s'] }),
    ).toEqual({ total: 1, data: rows });
  });
});
