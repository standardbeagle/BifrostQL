import { describe, it, expect } from 'vitest';
import { readField } from './field-path';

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
