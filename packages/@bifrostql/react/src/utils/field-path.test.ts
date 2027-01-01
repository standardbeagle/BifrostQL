import { describe, it, expect } from 'vitest';
import { readField, readGroupField } from './field-path';

describe('readField', () => {
  it('reads a column and a dotted path', () => {
    const row = { id: 1, client: { name: 'Acme' }, _can: { update: false } };
    expect(readField(row, 'id')).toBe(1);
    expect(readField(row, 'client.name')).toBe('Acme');
    expect(readField(row, '_can.update')).toBe(false);
  });

  it('is undefined through a missing or null object', () => {
    expect(readField({ client: null }, 'client.name')).toBeUndefined();
    expect(readField({}, 'client.name')).toBeUndefined();
  });

  it('prefers a key that contains the dot as written', () => {
    expect(readField({ 'a.b': 1, a: { b: 2 } }, 'a.b')).toBe(1);
  });

  it('reads each element through a list', () => {
    expect(readField({ tags: [{ n: 'x' }, { n: 'y' }] }, 'tags.n')).toEqual([
      'x',
      'y',
    ]);
  });
});

describe('readGroupField', () => {
  it('reads one value through to-one links', () => {
    expect(readGroupField({ client: { name: 'Acme' } }, 'client.name')).toBe(
      'Acme',
    );
  });

  it('refuses a to-many link as the server answers it: a page of rows', () => {
    const row = { id: 1, contacts: { total: 2, data: [{ name: 'Ann' }] } };
    expect(() => readGroupField(row, 'contacts.name')).toThrow(
      /reads through a list/,
    );
    expect(() => readGroupField(row, 'contacts.data')).toThrow(
      /reads through a list/,
    );
    // A to-many link's count is one value per row.
    expect(readGroupField(row, 'contacts.total')).toBe(2);
  });
});
