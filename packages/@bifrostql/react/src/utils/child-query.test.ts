import { describe, it, expect } from 'vitest';
import {
  buildChildBatchRequest,
  groupChildRows,
  isChildReadTruncated,
  keyTupleId,
  resolveChildJoin,
} from './child-query';

describe('child-query', () => {
  it('always reads the child key columns, after the requested fields', () => {
    const join = resolveChildJoin(
      { table: 'lines', fields: ['sku'], childFilterField: ['ord', 'line'] },
      ['order_id', 'line_no'],
    );
    expect(join.fields).toEqual(['sku', 'ord', 'line']);
  });

  it('batches a single-column key as one _in, without nulls or repeats', () => {
    const join = resolveChildJoin(
      { table: 'orders', childFilterField: 'user_id', limit: 50 },
      'id',
    );
    const { query, variables } = buildChildBatchRequest(join, [
      { id: 1 },
      { id: 2 },
      { id: null },
      { id: 1 },
    ]);
    expect(variables).toEqual({ filter: { user_id: { _in: [1, 2] } } });
    expect(query).toContain('limit: 51');
  });

  it('batches a composite key as an OR of every key column', () => {
    const join = resolveChildJoin(
      { table: 'lines', childFilterField: ['ord', 'line'] },
      ['order_id', 'line_no'],
    );
    const { variables } = buildChildBatchRequest(join, [
      { order_id: 7, line_no: 1 },
      { order_id: 7, line_no: 2 },
    ]);
    expect(variables).toEqual({
      filter: {
        or: [
          { and: [{ ord: { _eq: 7 } }, { line: { _eq: 1 } }] },
          { and: [{ ord: { _eq: 7 } }, { line: { _eq: 2 } }] },
        ],
      },
    });
  });

  it('splits child rows by the full key tuple', () => {
    const groups = groupChildRows(
      [
        { ord: 7, line: 1, sku: 'a' },
        { ord: 7, line: 2, sku: 'b' },
        { ord: 71, line: 1, sku: 'c' },
        { ord: 7, line: 1, sku: 'd' },
      ],
      ['ord', 'line'],
    );
    const parent = keyTupleId({ order_id: 7, line_no: 1 }, [
      'order_id',
      'line_no',
    ]);
    expect(groups.get(parent)?.map((r) => r.sku)).toEqual(['a', 'd']);
    expect(groups.size).toBe(3);
  });

  it('keeps a BigInt key sent as a decimal string exact', () => {
    const big = '9007199254740993';
    expect(keyTupleId({ id: big }, ['id'])).toBe(
      keyTupleId({ user_id: big }, ['user_id']),
    );
    expect(keyTupleId({ id: big }, ['id'])).not.toBe(
      keyTupleId({ user_id: '9007199254740992' }, ['user_id']),
    );
  });

  it('is truncated past the limit or when the server counted more', () => {
    expect(isChildReadTruncated(3, 3, 2)).toBe(true);
    expect(isChildReadTruncated(2, 5, 2)).toBe(true);
    expect(isChildReadTruncated(2, 2, 2)).toBe(false);
  });

  it('refuses a batch whose one child column is paired with a composite parent key', () => {
    // A composite rowKey with a single childFilterField: the batch used to
    // read the first parent column alone, matching children of other parents.
    const join = resolveChildJoin(
      { table: 'lines', childFilterField: 'order_no' },
      ['region', 'order_no'],
    );
    expect(() =>
      buildChildBatchRequest(join, [{ region: 1, order_no: 7 }]),
    ).toThrow(/must name the same number of columns/);
  });

  it('refuses a limit that is not a positive integer', () => {
    expect(() => resolveChildJoin({ table: 'orders', limit: 0 }, 'id')).toThrow(
      /positive integer/,
    );
  });
});
