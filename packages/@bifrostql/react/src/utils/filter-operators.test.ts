import { describe, it, expect } from 'vitest';
import {
  dayBoundary,
  filterOperatorsFor,
  FILTER_MENU_OPERATORS,
  isFilterOperatorFor,
  toWireFilter,
  widenDateOnlyFilter,
} from './filter-operators';
import { buildGraphqlQuery } from './query-builder';
import { isFilterOperator } from './graphql-identifiers';

describe('per-scalar filter operators', () => {
  it('offers edit-db menu sets per scalar', () => {
    expect(filterOperatorsFor('String')).toEqual([
      '_eq',
      '_neq',
      '_contains',
      '_starts_with',
      '_ends_with',
      '_null',
    ]);
    expect(filterOperatorsFor('Int!')).toEqual([
      '_eq',
      '_neq',
      '_gt',
      '_gte',
      '_lt',
      '_lte',
      '_between',
      '_null',
    ]);
    expect(filterOperatorsFor('Boolean')).toEqual(['_eq', '_null']);
    expect(filterOperatorsFor('JSON')).toEqual(['_null']);
  });

  it.each([
    'Int',
    'Float',
    'Short',
    'Byte',
    'BigInt',
    'Decimal',
    'DateTime',
    'DateTimeOffset',
  ])('offers %s the range set and no string operator', (scalar) => {
    expect(isFilterOperatorFor(scalar, '_between')).toBe(true);
    expect(isFilterOperatorFor(scalar, '_contains')).toBe(false);
    expect(isFilterOperatorFor(scalar, '_contains', { extended: true })).toBe(
      false,
    );
    expect(isFilterOperatorFor(scalar, '_in', { extended: true })).toBe(true);
  });

  it('falls back to the String menu for an unknown scalar, as edit-db does', () => {
    expect(filterOperatorsFor('Geography')).toEqual(
      FILTER_MENU_OPERATORS.String,
    );
  });

  it('keeps every react operator available for String in the extended set', () => {
    const extended = filterOperatorsFor('String', { extended: true });
    for (const op of [
      '_icontains',
      '_istarts_with',
      '_iends_with',
      '_in',
      '_nin',
      '_nbetween',
      '_like',
      '_nnull',
      '_ncontains',
    ]) {
      expect(extended).toContain(op);
    }
    expect(extended.every(isFilterOperator)).toBe(true);
  });

  it('every menu operator is one buildFilterInput accepts', () => {
    for (const ops of Object.values(FILTER_MENU_OPERATORS)) {
      expect(ops.every(isFilterOperator)).toBe(true);
    }
  });
});

describe('date-only filters on timestamp columns', () => {
  it('widens _eq to the day _between and _neq to _nbetween', () => {
    expect(toWireFilter('_eq', '2024-02-01', 'DateTime')).toEqual({
      operator: '_between',
      value: ['2024-02-01T00:00:00.000', '2024-02-01T23:59:59.999'],
    });
    expect(toWireFilter('_neq', '2024-02-01', 'DateTimeOffset', -780)).toEqual({
      operator: '_nbetween',
      value: ['2024-02-01T00:00:00.000+13:00', '2024-02-01T23:59:59.999+13:00'],
    });
  });

  it('takes the edge of the day that keeps each comparison true for the whole day', () => {
    expect(toWireFilter('_gt', '2024-02-01', 'DateTime').value).toBe(
      '2024-02-01T23:59:59.999',
    );
    expect(toWireFilter('_lte', '2024-02-01', 'DateTime').value).toBe(
      '2024-02-01T23:59:59.999',
    );
    expect(toWireFilter('_gte', '2024-02-01', 'DateTime').value).toBe(
      '2024-02-01T00:00:00.000',
    );
    expect(toWireFilter('_lt', '2024-02-01', 'DateTime').value).toBe(
      '2024-02-01T00:00:00.000',
    );
    expect(
      toWireFilter('_between', ['2024-02-01', '2024-02-03'], 'DateTime').value,
    ).toEqual(['2024-02-01T00:00:00.000', '2024-02-03T23:59:59.999']);
  });

  it('leaves non-timestamp columns and full timestamps alone', () => {
    expect(toWireFilter('_eq', '2024-02-01', 'String')).toEqual({
      operator: '_eq',
      value: '2024-02-01',
    });
    expect(toWireFilter('_eq', '2024-02-01T10:00:00', 'DateTime')).toEqual({
      operator: '_eq',
      value: '2024-02-01T10:00:00',
    });
  });

  it('formats a west-of-UTC offset', () => {
    expect(dayBoundary('2024-07-01', 'start', 'DateTimeOffset', 300)).toBe(
      '2024-07-01T00:00:00.000-05:00',
    );
  });

  it('widens inside the $filter variable and keeps the document unchanged', () => {
    const filter = widenDateOnlyFilter(
      {
        _or: [{ created: '2024-02-01' }, { updated: { _neq: '2024-03-01' } }],
        name: 'x',
      } as never,
      { created: 'DateTime', updated: 'DateTime', name: 'String' },
    );
    const { query, variables } = buildGraphqlQuery('orders', {
      filter,
      fields: ['id'],
    });
    expect(query).not.toContain('2024');
    expect(variables.filter).toEqual({
      or: [
        {
          created: {
            _gte: '2024-02-01T00:00:00.000',
            _lte: '2024-02-01T23:59:59.999',
          },
        },
        {
          updated: {
            _nbetween: ['2024-03-01T00:00:00.000', '2024-03-01T23:59:59.999'],
          },
        },
      ],
    });
  });

  it('splits a column into an _and when a widened operator would collide with another', () => {
    const filter = widenDateOnlyFilter(
      { created: { _eq: '2024-02-01', _gte: '2024-01-01T00:00:00' }, id: 3 },
      { created: 'DateTime' },
    );
    expect(filter).toEqual({
      _and: [
        { id: 3 },
        {
          created: {
            _between: ['2024-02-01T00:00:00.000', '2024-02-01T23:59:59.999'],
          },
        },
        { created: { _gte: '2024-01-01T00:00:00' } },
      ],
    });
  });

  it('passes relationship sub-filters and unnamed columns through', () => {
    const input = {
      client: { created: '2024-02-01' },
      other: '2024-02-01',
    } as never;
    expect(widenDateOnlyFilter(input, { created: 'DateTime' })).toEqual(input);
  });
});
