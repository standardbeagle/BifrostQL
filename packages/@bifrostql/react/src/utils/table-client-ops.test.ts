import { describe, it, expect } from 'vitest';
import {
  clientFilterRows,
  clientSortRows,
  computeAggregateForRows,
  computeBuiltinAggregate,
  computeGroups,
  countActiveFilters,
  defaultCompare,
  estimateColumnWidth,
  formatAggregateValue,
  matchesFieldFilter,
  matchesTableFilter,
  mergeFiltersForQuery,
} from './table-client-ops';
import type { ColumnConfig } from '../hooks/use-bifrost-table.types';

const cols: ColumnConfig[] = [
  { field: 'name', header: 'Name' },
  { field: 'age', header: 'Age' },
];

describe('defaultCompare', () => {
  it('sorts nullish values to the end', () => {
    expect(defaultCompare(null, 1)).toBeGreaterThan(0);
    expect(defaultCompare(1, null)).toBeLessThan(0);
    expect(defaultCompare(null, null)).toBe(0);
  });

  it('compares numbers numerically and strings lexically', () => {
    expect(defaultCompare(2, 10)).toBeLessThan(0);
    expect(defaultCompare('b', 'a')).toBeGreaterThan(0);
  });

  // The server writes BigInt cells as decimal strings; text order sorted "10"
  // before "9" and could not tell 2^53+1 from 2^53.
  it('orders BigInt decimal strings by value', () => {
    expect(defaultCompare('9', '10')).toBeLessThan(0);
    expect(defaultCompare('-10', '-9')).toBeLessThan(0);
    expect(
      defaultCompare('9007199254740993', '9007199254740992'),
    ).toBeGreaterThan(0);
    expect(defaultCompare(9, '10')).toBeLessThan(0);
  });

  // Decimal cells are decimal strings too; text order put "10.5" before "9.25"
  // and Number() could not tell two 28-digit values apart.
  it('orders Decimal strings by value', () => {
    expect(defaultCompare('9.25', '10.5')).toBeLessThan(0);
    expect(defaultCompare('-10.5', '-9.25')).toBeLessThan(0);
    expect(defaultCompare('19.99', '19.990')).toBe(0);
    expect(
      defaultCompare(
        '123456789012345678.0123456789',
        '123456789012345678.0123456788',
      ),
    ).toBeGreaterThan(0);
    expect(defaultCompare(9, '10.5')).toBeLessThan(0);
  });

  it('keeps non-canonical digit text in text order', () => {
    expect(defaultCompare('007', '10')).toBeLessThan(0);
    expect(defaultCompare('10', '007')).toBeGreaterThan(0);
  });
});

describe('clientSortRows', () => {
  it('returns rows unchanged when there is no sort', () => {
    const rows = [{ age: 2 }, { age: 1 }];
    expect(clientSortRows(rows, [], cols)).toBe(rows);
  });

  it('sorts ascending and descending', () => {
    const rows = [{ age: 3 }, { age: 1 }, { age: 2 }];
    const asc = clientSortRows(
      rows,
      [{ field: 'age', direction: 'asc' }],
      cols,
    );
    expect(asc.map((r) => r.age)).toEqual([1, 2, 3]);
    const desc = clientSortRows(
      rows,
      [{ field: 'age', direction: 'desc' }],
      cols,
    );
    expect(desc.map((r) => r.age)).toEqual([3, 2, 1]);
  });

  it('sorts by a dotted column through the related object', () => {
    // A nested column (`client.name`) arrives as `{ client: { name } }`; the
    // server sort is not sent while client-side sort is on.
    const rows = [
      { id: 1, client: { name: 'Cora' } },
      { id: 2, client: { name: 'Abe' } },
      { id: 3, client: null },
      { id: 4, client: { name: 'Bea' } },
    ];
    const nested: ColumnConfig[] = [{ field: 'client.name', header: 'Client' }];
    const asc = clientSortRows(
      rows,
      [{ field: 'client.name', direction: 'asc' }],
      nested,
    );
    expect(asc.map((r) => r.id)).toEqual([2, 4, 1, 3]);
    const desc = clientSortRows(
      rows,
      [{ field: 'client.name', direction: 'desc' }],
      nested,
    );
    expect(desc.map((r) => r.id)).toEqual([3, 1, 4, 2]);
  });

  it('honors a column custom comparator', () => {
    const custom: ColumnConfig[] = [
      {
        field: 'age',
        header: 'Age',
        customSort: (a, b) => (a as number) - (b as number),
      },
    ];
    const rows = [{ age: 3 }, { age: 1 }];
    const sorted = clientSortRows(
      rows,
      [{ field: 'age', direction: 'desc' }],
      custom,
    );
    // custom comparator ignores direction here, so ascending result
    expect(sorted.map((r) => r.age)).toEqual([1, 3]);
  });
});

describe('matchesFieldFilter', () => {
  it('supports comparison, membership, and string operators', () => {
    expect(matchesFieldFilter(5, { _gt: 3 })).toBe(true);
    expect(matchesFieldFilter(5, { _lte: 4 })).toBe(false);
    expect(matchesFieldFilter('a', { _in: ['a', 'b'] })).toBe(true);
    expect(matchesFieldFilter('Hello', { _contains: 'ell' })).toBe(true);
    expect(matchesFieldFilter('Hello', { _starts_with: 'He' })).toBe(true);
    expect(matchesFieldFilter(null, { _null: true })).toBe(true);
    expect(matchesFieldFilter(5, { _between: [1, 10] })).toBe(true);
    expect(matchesFieldFilter(50, { _between: [1, 10] })).toBe(false);
  });
});

describe('matchesFieldFilter: case-sensitive string operators', () => {
  // `_contains` and its family are LIKE on the server: case-sensitive on
  // PostgreSQL, as @bifrostql/types documents. Only the `_i*` family folds case.
  it('does not fold case', () => {
    expect(matchesFieldFilter('Alice', { _contains: 'lic' })).toBe(true);
    expect(matchesFieldFilter('Alice', { _contains: 'ALI' })).toBe(false);
    expect(matchesFieldFilter('Alice', { _ncontains: 'ALI' })).toBe(true);
    expect(matchesFieldFilter('Alice', { _ncontains: 'Ali' })).toBe(false);
    expect(matchesFieldFilter('Alice', { _starts_with: 'al' })).toBe(false);
    expect(matchesFieldFilter('Alice', { _ends_with: 'CE' })).toBe(false);
    expect(matchesFieldFilter('Alice', { _ends_with: 'ce' })).toBe(true);
  });
});

describe('matchesFieldFilter: operators the schema accepts', () => {
  // Each operator the query builder sends must also filter client-side: an
  // operator the switch does not know matched every row.
  it('applies the case-insensitive family', () => {
    expect(matchesFieldFilter('Smith', { _icontains: 'MIT' })).toBe(true);
    expect(matchesFieldFilter('Jones', { _icontains: 'mit' })).toBe(false);
    expect(matchesFieldFilter('Smith', { _istarts_with: 'sm' })).toBe(true);
    expect(matchesFieldFilter('Jones', { _istarts_with: 'sm' })).toBe(false);
    expect(matchesFieldFilter('Smith', { _iends_with: 'TH' })).toBe(true);
    expect(matchesFieldFilter('Jones', { _iends_with: 'th' })).toBe(false);
    expect(matchesFieldFilter(null, { _icontains: 'x' })).toBe(false);
  });

  it('applies the negated prefix and suffix operators', () => {
    expect(matchesFieldFilter('Smith', { _nstarts_with: 'Sm' })).toBe(false);
    expect(matchesFieldFilter('Jones', { _nstarts_with: 'Sm' })).toBe(true);
    expect(matchesFieldFilter('Smith', { _nends_with: 'th' })).toBe(false);
    expect(matchesFieldFilter('Jones', { _nends_with: 'th' })).toBe(true);
    // NOT LIKE on the server: a NULL cell matches neither form.
    expect(matchesFieldFilter(null, { _nstarts_with: 'Sm' })).toBe(false);
  });

  it('applies _nbetween as NOT BETWEEN', () => {
    expect(matchesFieldFilter(5, { _nbetween: [1, 10] })).toBe(false);
    expect(matchesFieldFilter(10, { _nbetween: [1, 10] })).toBe(false);
    expect(matchesFieldFilter(50, { _nbetween: [1, 10] })).toBe(true);
    expect(matchesFieldFilter(0, { _nbetween: [1, 10] })).toBe(true);
    expect(matchesFieldFilter(null, { _nbetween: [1, 10] })).toBe(false);
  });

  it('applies _like and _nlike patterns', () => {
    expect(matchesFieldFilter('Smith', { _like: 'Sm%' })).toBe(true);
    expect(matchesFieldFilter('Smith', { _like: 'S_ith' })).toBe(true);
    expect(matchesFieldFilter('Smith', { _like: 'S_th' })).toBe(false);
    expect(matchesFieldFilter('Smith', { _like: 'sm%' })).toBe(false);
    expect(matchesFieldFilter('Smith', { _like: 'mit' })).toBe(false);
    expect(matchesFieldFilter('a.c', { _like: 'a.c' })).toBe(true);
    expect(matchesFieldFilter('abc', { _like: 'a.c' })).toBe(false);
    expect(matchesFieldFilter('100%', { _like: '100\\%' })).toBe(true);
    expect(matchesFieldFilter('1000', { _like: '100\\%' })).toBe(false);
    expect(matchesFieldFilter('Smith', { _nlike: 'Sm%' })).toBe(false);
    expect(matchesFieldFilter('Jones', { _nlike: 'Sm%' })).toBe(true);
    expect(matchesFieldFilter(null, { _nlike: 'Sm%' })).toBe(false);
  });

  it('refuses an operator it cannot evaluate instead of matching every row', () => {
    expect(() =>
      matchesFieldFilter('Smith', { _sounds_like: 'Smyth' } as never),
    ).toThrow(/_sounds_like/);
  });

  it('filters rows by _icontains instead of keeping every row', () => {
    const rows = [{ name: 'Smith' }, { name: 'Jones' }];
    expect(
      clientFilterRows(rows, { name: { _icontains: 'smi' } }, null),
    ).toEqual([{ name: 'Smith' }]);
  });
});

describe('matchesTableFilter', () => {
  it('matches equality, null, and nested field filters', () => {
    expect(matchesTableFilter({ a: 1 }, { a: 1 })).toBe(true);
    expect(matchesTableFilter({ a: null }, { a: null })).toBe(true);
    expect(matchesTableFilter({ a: 5 }, { a: { _gt: 3 } })).toBe(true);
    expect(matchesTableFilter({ a: 2 }, { a: { _gt: 3 } })).toBe(false);
  });
});

describe('clientFilterRows', () => {
  it('applies simple and compound filters', () => {
    const rows = [{ age: 1 }, { age: 5 }, { age: 9 }];
    expect(clientFilterRows(rows, { age: { _gte: 5 } }, null)).toEqual([
      { age: 5 },
      { age: 9 },
    ]);
    expect(
      clientFilterRows(rows, {}, { _or: [{ age: 1 }, { age: 9 }] }),
    ).toEqual([{ age: 1 }, { age: 9 }]);
  });
});

describe('aggregates', () => {
  it('computes builtin aggregates', () => {
    expect(computeBuiltinAggregate('sum', [1, 2, 3])).toBe(6);
    expect(computeBuiltinAggregate('avg', [2, 4])).toBe(3);
    expect(computeBuiltinAggregate('min', [3, 1, 2])).toBe(1);
    expect(computeBuiltinAggregate('max', [3, 1, 2])).toBe(3);
    expect(computeBuiltinAggregate('count', [3, 1])).toBe(2);
    expect(computeBuiltinAggregate('sum', [])).toBe(0);
  });

  it('computeAggregateForRows counts rows and reduces numeric fields', () => {
    const rows = [{ n: 1 }, { n: 3 }, { n: 'x' }];
    expect(computeAggregateForRows(rows, { field: 'n', fn: 'count' })).toBe(3);
    expect(computeAggregateForRows(rows, { field: 'n', fn: 'sum' })).toBe(4);
    expect(
      computeAggregateForRows(rows, {
        field: 'n',
        fn: (vals) => (vals as unknown[]).length,
      }),
    ).toBe(3);
  });

  // BigInt cells are decimal strings; the reducer used to drop every non-number,
  // so a BigInt column summed to 0.
  it('reduces BigInt decimal strings exactly', () => {
    const rows = [{ n: '9007199254740993' }, { n: '2' }, { n: null }];
    expect(computeAggregateForRows(rows, { field: 'n', fn: 'sum' })).toBe(
      '9007199254740995',
    );
    expect(computeAggregateForRows(rows, { field: 'n', fn: 'max' })).toBe(
      '9007199254740993',
    );
    expect(computeAggregateForRows(rows, { field: 'n', fn: 'min' })).toBe(2);
    expect(
      computeAggregateForRows([{ n: '10' }, { n: '20' }], {
        field: 'n',
        fn: 'sum',
      }),
    ).toBe(30);
    expect(
      computeAggregateForRows([{ n: '10' }, { n: '20' }], {
        field: 'n',
        fn: 'avg',
      }),
    ).toBe(15);
  });

  // Decimal cells are decimal strings; the reducer read only integers, so a
  // Decimal column summed to 0, and through Number() 28 digits would round.
  it('reduces Decimal strings exactly', () => {
    const rows = [
      { n: '123456789012345678.0123456789' },
      { n: '0.50' },
      { n: null },
    ];
    expect(computeAggregateForRows(rows, { field: 'n', fn: 'sum' })).toBe(
      '123456789012345678.5123456789',
    );
    expect(computeAggregateForRows(rows, { field: 'n', fn: 'max' })).toBe(
      '123456789012345678.0123456789',
    );
    expect(computeAggregateForRows(rows, { field: 'n', fn: 'min' })).toBe(
      '0.50',
    );
    expect(
      computeAggregateForRows([{ n: '-0.25' }, { n: '0.05' }], {
        field: 'n',
        fn: 'sum',
      }),
    ).toBe('-0.20');
    expect(
      computeAggregateForRows([{ n: '1.5' }, { n: '2.5' }], {
        field: 'n',
        fn: 'avg',
      }),
    ).toBe(2);
  });

  // An exact aggregate is a decimal string; it used to bypass the format and
  // print raw. Intl formats the string itself, so no digit is rounded.
  it('formats a Decimal string aggregate without rounding its digits', () => {
    const text = formatAggregateValue('123456789012345678.25', 'number')!;
    expect(text).toBe(
      new Intl.NumberFormat(undefined).format(
        '123456789012345678.25' as Intl.StringNumericLiteral,
      ),
    );
    expect(text.replace(/\D/g, '')).toBe('12345678901234567825');
  });

  it('formatAggregateValue handles formats and custom functions', () => {
    expect(formatAggregateValue(5, undefined)).toBeNull();
    expect(formatAggregateValue(1000, 'number')).toBe((1000).toLocaleString());
    expect(formatAggregateValue(5, (v) => `#${v}`)).toBe('#5');
  });
});

describe('computeGroups', () => {
  it('groups rows by field and computes aggregates', () => {
    const data = [
      { cat: 'a', n: 1 },
      { cat: 'a', n: 2 },
      { cat: 'b', n: 5 },
    ];
    const groups = computeGroups(data, {
      field: 'cat',
      aggregates: { total: { field: 'n', fn: 'sum' } },
    });
    expect(groups).toHaveLength(2);
    const a = groups.find((g) => g.groupKey === 'a')!;
    expect(a.rows).toHaveLength(2);
    expect(a.aggregates.total.value).toBe(3);
  });

  it('groups by a dotted field through the related object', () => {
    // useBifrostTable's groupBy must read `client.name` the way the cell and
    // BifrostTable's groupBy do, not as the flat key `row['client.name']`.
    const data = [
      { id: 1, client: { name: 'Acme' }, n: 1 },
      { id: 2, client: { name: 'Bolt' }, n: 2 },
      { id: 3, client: { name: 'Acme' }, n: 4 },
    ];
    const groups = computeGroups(data, {
      field: 'client.name',
      aggregates: { total: { field: 'n', fn: 'sum' } },
    });
    expect(groups.map((g) => g.groupKey)).toEqual(['Acme', 'Bolt']);
    expect(groups[0].rows.map((r) => r.id)).toEqual([1, 3]);
    expect(groups[0].aggregates.total.value).toBe(5);
  });

  it('refuses a dotted field that reads through a to-many relation', () => {
    const data = [
      { id: 1, contacts: [{ name: 'Ann' }] },
      { id: 2, contacts: [{ name: 'Ann' }] },
    ];
    expect(() =>
      computeGroups(data, { field: 'contacts.name', aggregates: {} }),
    ).toThrow(/groupBy field "contacts\.name" reads through a list/);
  });
});

describe('countActiveFilters', () => {
  it('counts simple filter keys plus compound clauses', () => {
    expect(countActiveFilters({ a: 1, b: 2 }, null)).toBe(2);
    expect(
      countActiveFilters({ a: 1 }, { _and: [{ b: 1 }], _or: [{ c: 1 }] }),
    ).toBe(3);
  });
});

describe('mergeFiltersForQuery', () => {
  it('returns undefined when nothing is set', () => {
    expect(mergeFiltersForQuery({}, null)).toBeUndefined();
  });

  it('returns filters or compound alone, or merges both under _and', () => {
    expect(mergeFiltersForQuery({ a: 1 }, null)).toEqual({ a: 1 });
    const compound = { _or: [{ b: 1 }] };
    expect(mergeFiltersForQuery({}, compound)).toBe(compound);
    expect(mergeFiltersForQuery({ a: 1 }, compound)).toEqual({
      _and: [{ a: 1 }, compound],
    });
  });
});

describe('estimateColumnWidth', () => {
  it('clamps to the min/max bounds based on content length', () => {
    expect(estimateColumnWidth('x', 'H', [])).toBe(50);
    const wide = estimateColumnWidth('x', 'H', [{ x: 'a'.repeat(200) }]);
    expect(wide).toBe(500);
  });
});
