import { describe, it, expect } from 'vitest';
import {
  buildGraphqlQuery,
  buildSelection,
  buildSelectionSet,
  type SelectionArgument,
} from './query-builder';
import {
  fkLabelFields,
  gridColumnNames,
  multiJoinPreviewField,
  MULTI_JOIN_PREVIEW_LIMIT,
} from './grid-selection';

const flat = (text: string) => text.replace(/\s+/g, ' ').trim();

describe('buildSelectionSet: aliases and field arguments', () => {
  it('writes an alias as `alias: name`', () => {
    expect(buildSelectionSet(['id', { alias: 'label', name: 'title' }])).toBe(
      'id\n      label: title',
    );
  });

  it('writes literal arguments and a nested selection', () => {
    expect(
      flat(
        buildSelectionSet([
          {
            name: 'orders',
            args: { limit: 11, offset: 0, sort: [{ enum: 'id_desc' }] },
            fields: ['total', { name: 'data', fields: ['id'] }],
          },
        ]),
      ),
    ).toBe(
      'orders(limit: 11, offset: 0, sort: [id_desc]) { total data { id } }',
    );
  });

  it('writes booleans, null and input objects with validated keys', () => {
    expect(
      buildSelectionSet([
        { name: 'f', args: { a: true, b: null, c: { x: 1, y: [false] } } },
      ]),
    ).toBe('f(a: true, b: null, c: {x: 1, y: [false]})');
  });

  it('merges a dotted path into an object entry with the same name', () => {
    expect(
      flat(
        buildSelectionSet([{ name: 'client', fields: ['id'] }, 'client.name']),
      ),
    ).toBe('client { id name }');
  });

  it('selects one field twice under two aliases with different arguments', () => {
    expect(
      flat(
        buildSelectionSet([
          { alias: 'open', name: 'orders', args: { limit: 1 }, fields: ['id'] },
          { alias: 'all', name: 'orders', args: { limit: 5 }, fields: ['id'] },
        ]),
      ),
    ).toBe('open: orders(limit: 1) { id } all: orders(limit: 5) { id }');
  });

  it('refuses two entries under one response key with different arguments', () => {
    expect(() =>
      buildSelectionSet([
        { name: 'orders', args: { limit: 1 }, fields: ['id'] },
        { name: 'orders', args: { limit: 2 }, fields: ['id'] },
      ]),
    ).toThrow(/different names or arguments/);
    expect(() =>
      buildSelectionSet(['label', { alias: 'label', name: 'title' }]),
    ).toThrow(/different names or arguments/);
  });

  it.each([
    [{ name: 'a b' }, /selection field/],
    [{ name: 'a', alias: 'x:y' }, /selection alias/],
    [{ name: 'a', args: { 'l)': 1 } }, /field argument/],
    [{ name: 'a', args: { s: { enum: 'x y' } } }, /enum argument/],
    [{ name: 'a', args: { s: { 'k}': 1 } } }, /argument field/],
    [{ name: 'a', args: { n: Number.NaN } }, /argument value/],
    [{ name: 'a', fields: [] }, /empty nested selection/],
  ])('refuses %j', (field, message) => {
    expect(() => buildSelectionSet([field])).toThrow(message);
  });

  it('refuses a string argument written as literal text', () => {
    // Arrange: a value that would add a field if it were spliced in.
    const hostile = '1) secret { password } x(' as unknown as SelectionArgument;
    expect(() =>
      buildSelectionSet([{ name: 'orders', args: { limit: hostile } }]),
    ).toThrow(/pass a string as \{ variable, type, value \}/);
  });
});

describe('buildSelection: variable arguments', () => {
  it('declares the variable and carries the value outside the text', () => {
    const hostile = '"} } injected { "';
    const result = buildSelection([
      {
        name: 'orders',
        args: { status: { variable: 'st', type: 'String!', value: hostile } },
        fields: ['id'],
      },
    ]);
    expect(flat(result.text)).toBe('orders(status: $st) { id }');
    expect(result.variableDefinitions).toEqual(['$st: String!']);
    expect(result.variables).toEqual({ st: hostile });
    expect(result.text).not.toContain('injected');
  });

  it.each(['String) { x', 'Int = 3', '[[Int]]'])(
    'refuses the variable type %j',
    (type) => {
      expect(() =>
        buildSelection([
          { name: 'a', args: { v: { variable: 'v', type, value: 1 } } },
        ]),
      ).toThrow(/variable type/);
    },
  );

  it('refuses a variable reused with a different value, and a reserved name', () => {
    expect(() =>
      buildSelection([
        { name: 'a', args: { v: { variable: 'v', type: 'Int', value: 1 } } },
        { name: 'b', args: { v: { variable: 'v', type: 'Int', value: 2 } } },
      ]),
    ).toThrow(/bound twice/);
    expect(() =>
      buildSelection(
        [
          {
            name: 'a',
            args: { v: { variable: 'filter', type: 'Int', value: 1 } },
          },
        ],
        '',
        ['filter'],
      ),
    ).toThrow(/reserved/);
  });

  it('buildSelectionSet refuses a selection with variables instead of dropping them', () => {
    expect(() =>
      buildSelectionSet([
        { name: 'a', args: { v: { variable: 'v', type: 'Int', value: 1 } } },
      ]),
    ).toThrow(/cannot return variable bindings/);
  });

  it('buildGraphqlQuery declares selection variables next to $filter', () => {
    const { query, variables } = buildGraphqlQuery('customers', {
      filter: { name: 'Ann' },
      fields: [
        'id',
        {
          name: 'orders',
          args: {
            filter: {
              variable: 'of',
              type: 'TableFilterordersInput',
              value: { total: { _gt: 5 } },
            },
          },
          fields: ['id'],
        },
      ],
    });
    expect(flat(query)).toBe(
      'query ($filter: TableFiltercustomersInput, $of: TableFilterordersInput) { customers(filter: $filter) { total data { id orders(filter: $of) { id } } } }',
    );
    expect(variables).toEqual({
      filter: { name: { _eq: 'Ann' } },
      of: { total: { _gt: 5 } },
    });
  });
});

describe('grid selection helpers', () => {
  it('selects an FK label block as `col link { id: pk label: labelCol }`', () => {
    const { query } = buildGraphqlQuery('orders', {
      fields: [
        'id',
        ...fkLabelFields('client_id', 'client', ['client_id'], 'name'),
      ],
    });
    expect(flat(query)).toContain(
      'data { id client_id client { id: client_id label: name } }',
    );
  });

  it('elides the alias when the key column is already called id, and the label when it is a key', () => {
    expect(flat(buildSelectionSet(fkLabelFields('a', 'b', 'id', 'id')))).toBe(
      'a b { id }',
    );
  });

  it('selects every key column of a composite destination key', () => {
    expect(
      flat(
        buildSelectionSet(
          fkLabelFields('order_id', 'line', ['order_id', 'line_no'], 'sku'),
        ),
      ),
    ).toBe('order_id line { order_id line_no label: sku }');
  });

  it('refuses an FK block for a destination with no known key', () => {
    expect(() => fkLabelFields('a', 'b', [], 'name')).toThrow(
      /key columns are unknown/,
    );
  });

  it('selects a multi-join preview as `multi(limit: 11) { total data{…} }`', () => {
    expect(MULTI_JOIN_PREVIEW_LIMIT).toBe(11);
    expect(
      flat(
        buildSelectionSet([
          multiJoinPreviewField('orders', ['region', 'order_no'], 'title'),
        ]),
      ),
    ).toBe('orders(limit: 11) { total data { region order_no title } }');
    expect(() => multiJoinPreviewField('orders', 'id', undefined, 0)).toThrow(
      /preview limit/,
    );
  });

  it('leaves out large-value columns but keeps key columns', () => {
    const columns = [
      { name: 'id', isPrimaryKey: true, isLargeValue: true },
      { name: 'body', isLargeValue: true },
      { name: 'title', isLargeValue: false },
      { name: 'note' },
    ];
    expect(gridColumnNames(columns, { omitLargeValues: true })).toEqual([
      'id',
      'title',
      'note',
    ]);
    expect(gridColumnNames(columns)).toEqual(['id', 'body', 'title', 'note']);
  });
});
