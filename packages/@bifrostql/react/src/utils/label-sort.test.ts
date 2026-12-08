import { describe, it, expect } from 'vitest';
import {
  labelSortTokens,
  readSortMembers,
  sortEnumTypeName,
} from './label-sort';
import * as publicApi from '../index';

const link = {
  link: 'customer',
  labelColumn: 'name',
  keyColumns: ['customer_id'],
};

describe('labelSortTokens', () => {
  it('sorts by the server label member, then the key, in one direction', () => {
    const members = new Set(['customer__name_asc', 'customer__name_desc']);
    expect(labelSortTokens(link, 'desc', members)).toEqual([
      'customer__name_desc',
      'customer_id_desc',
    ]);
    expect(
      labelSortTokens({ ...link, keyColumns: ['a', 'b'] }, 'asc', members),
    ).toEqual(['customer__name_asc', 'a_asc', 'b_asc']);
  });

  it('keeps the key order when the server offers no such member', () => {
    expect(labelSortTokens(link, 'asc', null)).toEqual(['customer_id_asc']);
    expect(labelSortTokens(link, 'asc', new Set(['customer_id_asc']))).toEqual([
      'customer_id_asc',
    ]);
    // A name that is not a GraphQL name never becomes a member, even if listed.
    expect(
      labelSortTokens(
        { ...link, labelColumn: 'na me' },
        'asc',
        new Set(['customer__na me_asc']),
      ),
    ).toEqual(['customer_id_asc']);
  });

  it('reads members from an introspection answer and names the enum', () => {
    expect(
      readSortMembers({ __type: { enumValues: [{ name: 'a_asc' }] } }),
    ).toEqual(new Set(['a_asc']));
    expect(readSortMembers({ __type: null })).toBeNull();
    expect(sortEnumTypeName('orders')).toBe('ordersSortEnum');
    expect(sortEnumTypeName('bad name')).toBeNull();
  });

  it('is public API', () => {
    expect(publicApi.labelSortTokens).toBe(labelSortTokens);
    expect(typeof publicApi.SORT_MEMBERS_QUERY).toBe('string');
  });
});
