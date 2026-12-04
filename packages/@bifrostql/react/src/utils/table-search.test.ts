import { describe, it, expect } from 'vitest';
import {
  andFilters,
  buildSearchViaRequest,
  buildTableSearchFilter,
  collectSearchKeys,
  isSearchViaTruncated,
  resolveSearchParentKey,
  type SearchViaConfig,
} from './table-search';

const VIA: SearchViaConfig = {
  table: 'contacts',
  fields: ['name', 'email'],
  key: 'client_id',
};

describe('resolveSearchParentKey', () => {
  it('uses a single-column rowKey, whatever it is named', () => {
    expect(resolveSearchParentKey('client_no', VIA)).toBe('client_no');
    expect(resolveSearchParentKey(['client_no'], VIA)).toBe('client_no');
  });

  it('refuses a composite rowKey with no parentKey instead of taking its first column', () => {
    expect(() =>
      resolveSearchParentKey(['account_id', 'client_no'], VIA),
    ).toThrow(/needs `parentKey`.*composite/);
  });

  it('lets parentKey name the column, also beside a composite rowKey', () => {
    expect(
      resolveSearchParentKey(['account_id', 'client_no'], {
        ...VIA,
        parentKey: 'uid',
      }),
    ).toBe('uid');
  });
});

describe('buildSearchViaRequest', () => {
  it('reads the key of child rows matching any field, one row past the limit', () => {
    const { query, variables } = buildSearchViaRequest(
      { ...VIA, limit: 50 },
      'ann',
    );
    expect(query).toContain('contacts(filter: $filter, limit: 51)');
    expect(query).toMatch(/data \{\s*client_id\s*\}/);
    expect(query).toContain('total');
    expect(variables).toEqual({
      filter: {
        or: [{ name: { _contains: 'ann' } }, { email: { _contains: 'ann' } }],
      },
    });
  });

  it('defaults the limit to 1000', () => {
    expect(buildSearchViaRequest(VIA, 'x').query).toContain('limit: 1001');
  });

  it('sends a single field without an or', () => {
    expect(
      buildSearchViaRequest({ ...VIA, fields: ['name'] }, 'ann').variables,
    ).toEqual({ filter: { name: { _contains: 'ann' } } });
  });

  it('refuses a searchVia with no fields', () => {
    expect(() => buildSearchViaRequest({ ...VIA, fields: [] }, 'x')).toThrow(
      /at least one field/,
    );
  });
});

describe('collectSearchKeys', () => {
  it('de-duplicates keys and drops nulls, keeping first-seen order', () => {
    expect(
      collectSearchKeys(
        [
          { client_id: 3 },
          { client_id: 1 },
          { client_id: 3 },
          { client_id: null },
          {},
          { client_id: 1 },
        ],
        'client_id',
      ),
    ).toEqual([3, 1]);
  });

  it('keeps BigInt keys as the strings the server sent', () => {
    expect(
      collectSearchKeys(
        [{ k: '9007199254740993' }, { k: '9007199254740993' }],
        'k',
      ),
    ).toEqual(['9007199254740993']);
  });
});

describe('isSearchViaTruncated', () => {
  it('is truncated when the extra row came back', () => {
    expect(isSearchViaTruncated(11, 11, 10)).toBe(true);
    expect(isSearchViaTruncated(10, 10, 10)).toBe(false);
  });

  it('is truncated when the server counted more than it returned (its own ceiling)', () => {
    expect(isSearchViaTruncated(5, 9, 10)).toBe(true);
    expect(isSearchViaTruncated(5, undefined, 10)).toBe(false);
  });
});

describe('buildTableSearchFilter', () => {
  it('ORs the own fields with the child keys', () => {
    expect(
      buildTableSearchFilter('ann', ['name'], {
        parentKey: 'id',
        keys: [3, 1],
      }),
    ).toEqual({
      _or: [{ name: { _contains: 'ann' } }, { id: { _in: [3, 1] } }],
    });
  });

  it('leaves out the _in branch when no child matched', () => {
    const filter = buildTableSearchFilter('ann', ['name', 'code'], {
      parentKey: 'id',
      keys: [],
    });
    expect(filter).toEqual({
      _or: [{ name: { _contains: 'ann' } }, { code: { _contains: 'ann' } }],
    });
    expect(JSON.stringify(filter)).not.toContain('_in');
  });

  it('matches nothing, not everything, with no own fields and no child match', () => {
    expect(
      buildTableSearchFilter('ann', [], { parentKey: 'id', keys: [] }),
    ).toEqual({ id: { _null: true } });
  });

  it('filters only by the keys with no own fields', () => {
    expect(
      buildTableSearchFilter('ann', [], { parentKey: 'id', keys: [7] }),
    ).toEqual({ id: { _in: [7] } });
  });

  it('is absent for an empty term, or with nothing to search', () => {
    expect(
      buildTableSearchFilter('', ['name'], { parentKey: 'id', keys: [1] }),
    ).toBeUndefined();
    expect(buildTableSearchFilter('ann', [])).toBeUndefined();
  });
});

describe('andFilters', () => {
  it('combines two filters and passes one through', () => {
    const a = { status: 'open' };
    const b = { name: { _contains: 'x' } };
    expect(andFilters(a, b)).toEqual({ _and: [a, b] });
    expect(andFilters(a, undefined)).toBe(a);
    expect(andFilters(undefined, b)).toBe(b);
    expect(andFilters(undefined, undefined)).toBeUndefined();
  });
});
