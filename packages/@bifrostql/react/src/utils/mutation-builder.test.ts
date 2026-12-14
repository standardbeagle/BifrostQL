import { describe, it, expect } from 'vitest';
import {
  buildMutation,
  buildInsertMutation,
  buildInsertWithFilesMutation,
  buildUpdateMutation,
  buildDeleteMutation,
  buildBatchMutation,
  buildDeltaMutation,
  buildDeltaVariables,
} from './mutation-builder';

describe('buildInsertWithFilesMutation', () => {
  it("names the table's insertWithFiles argument and input type", () => {
    expect(buildInsertWithFilesMutation('invoice_attachments')).toBe(
      'mutation InsertWithFiles($detail: invoice_attachments_insert_with_files) { invoice_attachments(insertWithFiles: $detail) }',
    );
  });

  it('refuses a name that is not a GraphQL name', () => {
    expect(() => buildInsertWithFilesMutation('a) { b')).toThrow();
  });
});

describe('buildMutation', () => {
  it('builds an insert mutation for a table', () => {
    const result = buildMutation('users', 'insert');
    expect(result).toBe(
      'mutation Insert($detail: Insert_users) { users(insert: $detail) }',
    );
  });

  it('builds an update mutation for a table', () => {
    const result = buildMutation('users', 'update');
    expect(result).toBe(
      'mutation Update($detail: Update_users) { users(update: $detail) }',
    );
  });

  it('builds a delete mutation for a table', () => {
    const result = buildMutation('users', 'delete');
    expect(result).toBe(
      'mutation Delete($detail: Delete_users) { users(delete: $detail) }',
    );
  });

  it('rejects unsafe table names', () => {
    expect(() => buildMutation('users) { injected', 'insert')).toThrow(
      /Invalid GraphQL table/,
    );
  });
});

describe('buildInsertMutation', () => {
  it('generates the correct insert mutation string', () => {
    const result = buildInsertMutation('orders');
    expect(result).toContain('Insert_orders');
    expect(result).toContain('orders(insert: $detail)');
    expect(result).toContain('mutation Insert');
  });

  it('preserves table name exactly as given', () => {
    const result = buildInsertMutation('order_items');
    expect(result).toContain('Insert_order_items');
    expect(result).toContain('order_items(insert: $detail)');
  });
});

describe('buildUpdateMutation', () => {
  it('generates the correct update mutation string', () => {
    const result = buildUpdateMutation('products');
    expect(result).toContain('Update_products');
    expect(result).toContain('products(update: $detail)');
    expect(result).toContain('mutation Update');
  });
});

describe('buildDeleteMutation', () => {
  it('generates the correct delete mutation string', () => {
    const result = buildDeleteMutation('sessions');
    expect(result).toContain('Delete_sessions');
    expect(result).toContain('sessions(delete: $detail)');
    expect(result).toContain('mutation Delete');
  });
});

describe('buildBatchMutation', () => {
  it('targets the table batch field with the server action input type', () => {
    expect(buildBatchMutation('users')).toBe(
      'mutation Batch($actions: [batch_users!]!) { users_batch(actions: $actions) }',
    );
  });

  it('refuses a table name that is not a GraphQL name', () => {
    expect(() => buildBatchMutation('users) { evil')).toThrow();
  });
});

describe('buildDeltaMutation', () => {
  it("targets the table's delta argument with the server's delta input type", () => {
    // The document edit-db's useDeltaMutation sends: `$delta: <t>_delta` into
    // `<t>(delta: $delta)`, not the `_batch` field.
    expect(buildDeltaMutation('orders')).toBe(
      'mutation Delta($delta: orders_delta) { orders(delta: $delta) }',
    );
  });

  it('refuses a table name that is not a GraphQL name', () => {
    expect(() => buildDeltaMutation('orders){x} mutation{')).toThrow(
      /Invalid GraphQL table/,
    );
  });
});

describe('buildDeltaVariables', () => {
  it('sends a single-key update and delete by that key', () => {
    expect(
      buildDeltaVariables(
        {
          updated: [{ id: 7, name: 'renamed' }],
          deleted: [{ id: 8, name: 'stale' }],
        },
        ['id'],
      ),
    ).toEqual({
      delta: {
        updated: [{ id: 7, name: 'renamed' }],
        deleted: [{ id: 8 }],
      },
    });
  });

  it('carries every column of a composite key, BigInt values as strings', () => {
    const { delta } = buildDeltaVariables(
      {
        updated: [{ order_id: '9007199254740993', line_no: 2, status: 'paid' }],
        deleted: [{ order_id: '9007199254740993', line_no: 3, status: 'gone' }],
      },
      ['order_id', 'line_no'],
    );

    expect(delta.updated).toEqual([
      { order_id: '9007199254740993', line_no: 2, status: 'paid' },
    ]);
    expect(delta.deleted).toEqual([
      { order_id: '9007199254740993', line_no: 3 },
    ]);
  });

  it('refuses a composite-key row missing any key column, naming it', () => {
    // A predicate with SOME of a composite key spans every row sharing it.
    expect(() =>
      buildDeltaVariables({ deleted: [{ order_id: 1 }] }, [
        'order_id',
        'line_no',
      ]),
    ).toThrow("Delta row deleted[0] is missing primary-key column 'line_no'.");
    expect(() =>
      buildDeltaVariables(
        {
          updated: [
            { order_id: 1, line_no: 1 },
            { line_no: 2, x: 1 },
          ],
        },
        ['order_id', 'line_no'],
      ),
    ).toThrow("Delta row updated[1] is missing primary-key column 'order_id'.");
    expect(() =>
      buildDeltaVariables({ deleted: [{ order_id: 1, line_no: null }] }, [
        'order_id',
        'line_no',
      ]),
    ).toThrow("Delta row deleted[0] is missing primary-key column 'line_no'.");
  });

  it('treats a key value of 0 as a key', () => {
    expect(
      buildDeltaVariables(
        {
          updated: [{ order_id: 0, line_no: 0, status: 'zero' }],
          deleted: [{ order_id: 1, line_no: 0 }],
        },
        ['order_id', 'line_no'],
      ),
    ).toEqual({
      delta: {
        updated: [{ order_id: 0, line_no: 0, status: 'zero' }],
        deleted: [{ order_id: 1, line_no: 0 }],
      },
    });
  });

  it('keeps every verb of a mixed delta in its own list', () => {
    expect(
      buildDeltaVariables(
        {
          deleted: [{ id: 3 }],
          inserted: [{ name: 'new' }, { name: 'newer' }],
          updated: [{ id: 1, name: 'renamed' }],
        },
        ['id'],
      ),
    ).toEqual({
      delta: {
        inserted: [{ name: 'new' }, { name: 'newer' }],
        updated: [{ id: 1, name: 'renamed' }],
        deleted: [{ id: 3 }],
      },
    });
  });

  it('leaves out empty lists and copies rows rather than sharing them', () => {
    const row = { id: 1, name: 'a' };
    const { delta } = buildDeltaVariables({ inserted: [], updated: [row] }, [
      'id',
    ]);
    expect(delta).toEqual({ updated: [{ id: 1, name: 'a' }] });
    expect(delta.updated?.[0]).not.toBe(row);
  });

  it('refuses a row with no columns', () => {
    expect(() =>
      buildDeltaVariables({ inserted: [{ name: 'a' }, {}] }, ['id']),
    ).toThrow('Delta row inserted[1] has no columns.');
  });

  it('lets a keyless table insert, and refuses it an update or delete', () => {
    expect(buildDeltaVariables({ inserted: [{ msg: 'hi' }] }, [])).toEqual({
      delta: { inserted: [{ msg: 'hi' }] },
    });
    expect(() =>
      buildDeltaVariables({ updated: [{ msg: 'bye' }] }, []),
    ).toThrow(
      'Delta row updated[0] needs a primary key, and the table has none: a keyless table takes only inserted rows.',
    );
    expect(() => buildDeltaVariables({ deleted: [{ msg: 'hi' }] }, [])).toThrow(
      /keyless table takes only inserted rows/,
    );
  });
});
