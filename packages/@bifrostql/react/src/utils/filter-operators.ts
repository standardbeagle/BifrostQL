import type { AdvancedFilter, CompoundFilter } from '@bifrostql/types';
import { isFilterOperator } from './graphql-identifiers';

/** The operators a grid offers for a number or a timestamp. */
const RANGE_MENU = [
  '_eq',
  '_neq',
  '_gt',
  '_gte',
  '_lt',
  '_lte',
  '_between',
  '_null',
] as const;

/**
 * The operators a column-filter menu offers per GraphQL scalar, ported from
 * edit-db (`columnFilterOperators`). Every scalar the server's type mapper
 * produces has an entry: a scalar that fell through to the String set would
 * offer `_contains`, which the server's `FilterType<T>Input` for that scalar
 * does not have, and the whole query would fail.
 *
 * `JSON` differs from edit-db, which offered it the String set: the server's
 * `FilterTypeJSONInput` has no string operators, so it offers `_null` only.
 */
export const FILTER_MENU_OPERATORS: Readonly<
  Record<string, readonly string[]>
> = {
  String: ['_eq', '_neq', '_contains', '_starts_with', '_ends_with', '_null'],
  Int: RANGE_MENU,
  Float: RANGE_MENU,
  Short: RANGE_MENU,
  Byte: RANGE_MENU,
  BigInt: RANGE_MENU,
  Decimal: RANGE_MENU,
  Boolean: ['_eq', '_null'],
  DateTime: RANGE_MENU,
  DateTimeOffset: RANGE_MENU,
  JSON: ['_null'],
};

/** Operators the server's filter input has for String columns only. */
const STRING_ONLY = new Set([
  '_contains',
  '_ncontains',
  '_starts_with',
  '_nstarts_with',
  '_ends_with',
  '_nends_with',
  '_icontains',
  '_istarts_with',
  '_iends_with',
  '_like',
  '_nlike',
]);

/** Every operator `buildFilterInput` accepts, in a stable order. */
const ALL_OPERATORS = [
  '_eq',
  '_neq',
  '_gt',
  '_gte',
  '_lt',
  '_lte',
  '_in',
  '_nin',
  '_between',
  '_nbetween',
  '_contains',
  '_ncontains',
  '_starts_with',
  '_nstarts_with',
  '_ends_with',
  '_nends_with',
  '_icontains',
  '_istarts_with',
  '_iends_with',
  '_like',
  '_nlike',
  '_null',
  '_nnull',
].filter(isFilterOperator);

/** A scalar name without its non-null `!`. */
function baseScalar(scalar: string): string {
  return scalar.endsWith('!') ? scalar.slice(0, -1) : scalar;
}

/**
 * The filter operators to offer for a column of GraphQL scalar `scalar`
 * (`Int`, `String!`, `DateTimeOffset`, …).
 *
 * By default this is the column-filter menu edit-db offers
 * ({@link FILTER_MENU_OPERATORS}); an unknown scalar gets the String menu, as
 * in edit-db. With `extended`, it is every operator the server's
 * `FilterType<T>Input` accepts for the scalar plus react's `_nnull`
 * convenience: the string operators (`_contains`, `_i*`, `_like`, …) for
 * `String` only, and the comparison, `_in`/`_nin` and `_between`/`_nbetween`
 * operators for every scalar.
 */
export function filterOperatorsFor(
  scalar: string,
  options: { extended?: boolean } = {},
): readonly string[] {
  const base = baseScalar(scalar);
  if (!options.extended) {
    return FILTER_MENU_OPERATORS[base] ?? FILTER_MENU_OPERATORS.String;
  }
  const known = base in FILTER_MENU_OPERATORS;
  const isString = base === 'String' || !known;
  return ALL_OPERATORS.filter((op) => isString || !STRING_ONLY.has(op));
}

/** Whether `operator` is offered for `scalar` (see {@link filterOperatorsFor}). */
export function isFilterOperatorFor(
  scalar: string,
  operator: string,
  options: { extended?: boolean } = {},
): boolean {
  return filterOperatorsFor(scalar, options).includes(operator);
}

/** Scalars whose values are instants, so a date-only bound means a day. */
const TIMESTAMP_SCALARS = new Set(['DateTime', 'DateTimeOffset']);

const DATE_ONLY = /^\d{4}-\d{2}-\d{2}$/;

/** `-780` (minutes behind UTC, as `getTimezoneOffset` reports it) → `"+13:00"`. */
function formatUtcOffset(offsetMinutes: number): string {
  const sign = offsetMinutes <= 0 ? '+' : '-';
  const abs = Math.abs(offsetMinutes);
  const hh = String(Math.floor(abs / 60)).padStart(2, '0');
  const mm = String(abs % 60).padStart(2, '0');
  return `${sign}${hh}:${mm}`;
}

/**
 * A date-only bound (`"2024-02-01"`) widened to the first or last instant of
 * that local day, in the ISO-8601 form the server's DateTime and
 * DateTimeOffset scalars take. A DateTimeOffset bound carries the UTC offset
 * in force at that edge (it differs across a DST change), or
 * `offsetMinutes` when given.
 */
export function dayBoundary(
  date: string,
  edge: 'start' | 'end',
  scalar: string,
  offsetMinutes?: number,
): string {
  const time = edge === 'start' ? '00:00:00.000' : '23:59:59.999';
  const stamp = `${date}T${time}`;
  if (baseScalar(scalar) !== 'DateTimeOffset') return stamp;
  const offset = offsetMinutes ?? new Date(stamp).getTimezoneOffset();
  return `${stamp}${formatUtcOffset(offset)}`;
}

/**
 * One column filter in the form to send, ported from edit-db's
 * `toWireFilter`. Everything passes through unchanged except a date-only
 * value on a timestamp column: no row is recorded at exactly midnight, so
 * `_eq` widens to that day's `_between` and `_neq` to `_nbetween`; `_gt` and
 * `_lte` take the day's last instant, `_gte` and `_lt` its first; a
 * `_between` widens each date-only end.
 */
export function toWireFilter(
  operator: string,
  value: unknown,
  scalar: string,
  offsetMinutes?: number,
): { operator: string; value: unknown } {
  if (!TIMESTAMP_SCALARS.has(baseScalar(scalar))) return { operator, value };

  const start = (v: unknown) =>
    dayBoundary(String(v), 'start', scalar, offsetMinutes);
  const end = (v: unknown) =>
    dayBoundary(String(v), 'end', scalar, offsetMinutes);
  const isDateOnly = (v: unknown) => typeof v === 'string' && DATE_ONLY.test(v);

  if (operator === '_between' || operator === '_nbetween') {
    if (!Array.isArray(value) || value.length !== 2) {
      return { operator, value };
    }
    const [low, high] = value as unknown[];
    return {
      operator,
      value: [
        isDateOnly(low) ? start(low) : low,
        isDateOnly(high) ? end(high) : high,
      ],
    };
  }

  if (!isDateOnly(value)) return { operator, value };

  switch (operator) {
    case '_eq':
      return { operator: '_between', value: [start(value), end(value)] };
    case '_neq':
      return { operator: '_nbetween', value: [start(value), end(value)] };
    case '_gt':
    case '_lte':
      return { operator, value: end(value) };
    case '_gte':
    case '_lt':
      return { operator, value: start(value) };
    default:
      return { operator, value };
  }
}

/** The wire keys an operator occupies once `buildFilterInput` translates it. */
function wireKeys(operator: string): string[] {
  if (operator === '_between') return ['_gte', '_lte'];
  if (operator === '_nnull') return ['_null'];
  return [operator];
}

function isCompound(filter: AdvancedFilter): filter is CompoundFilter {
  return '_and' in filter || '_or' in filter;
}

function isOperatorObject(value: unknown): value is Record<string, unknown> {
  if (value === null || typeof value !== 'object' || Array.isArray(value)) {
    return false;
  }
  return Object.keys(value).some((key) => key.startsWith('_'));
}

/**
 * `filter` with every date-only value on a timestamp column widened by
 * {@link toWireFilter}, still in the client filter form `buildGraphqlQuery`
 * sends as its `$filter` variable. `columnScalars` names each column's
 * GraphQL scalar; columns it does not name, and relationship sub-filters
 * (whose columns belong to another table), pass through unchanged.
 *
 * A bare value (`{ created: '2024-02-01' }`) is an `_eq`. When a widened
 * operator would land on a key another operator of the same column already
 * uses (`_eq` widened to `_gte`/`_lte` next to an explicit `_gte`), the
 * column's operators are split into an `_and` so neither is lost.
 */
export function widenDateOnlyFilter(
  filter: AdvancedFilter,
  columnScalars: Readonly<Record<string, string>>,
  offsetMinutes?: number,
): AdvancedFilter {
  if (isCompound(filter)) {
    const out: CompoundFilter = {};
    if (filter._and) {
      out._and = filter._and.map((f) =>
        widenDateOnlyFilter(f, columnScalars, offsetMinutes),
      );
    }
    if (filter._or) {
      out._or = filter._or.map((f) =>
        widenDateOnlyFilter(f, columnScalars, offsetMinutes),
      );
    }
    return out;
  }

  const kept: Record<string, unknown> = {};
  const split: AdvancedFilter[] = [];
  for (const [field, value] of Object.entries(filter)) {
    const scalar = Object.prototype.hasOwnProperty.call(columnScalars, field)
      ? columnScalars[field]
      : undefined;
    if (scalar === undefined || value === null) {
      kept[field] = value;
      continue;
    }
    let ops: [string, unknown][];
    if (typeof value !== 'object') ops = [['_eq', value]];
    else if (isOperatorObject(value)) ops = Object.entries(value);
    else {
      kept[field] = value;
      continue;
    }
    const wired = ops.map(([op, v]) => {
      const w = toWireFilter(op, v, scalar, offsetMinutes);
      return [w.operator, w.value] as [string, unknown];
    });
    const keys = wired.flatMap(([op]) => wireKeys(op));
    if (new Set(keys).size === keys.length) {
      kept[field] = Object.fromEntries(wired);
    } else {
      for (const [op, v] of wired) {
        split.push({ [field]: { [op]: v } } as AdvancedFilter);
      }
    }
  }
  const base = kept as AdvancedFilter;
  if (split.length === 0) return base;
  return Object.keys(kept).length > 0
    ? { _and: [base, ...split] }
    : { _and: split };
}
