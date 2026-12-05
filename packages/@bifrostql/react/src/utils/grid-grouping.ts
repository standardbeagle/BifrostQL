import type { AdvancedFilter } from '@bifrostql/types';
import { assertGraphqlName } from './graphql-identifiers';
import {
  buildFilterInput,
  buildGraphqlQuery,
  operationHead,
  tableFilterTypeName,
  type GraphqlRequest,
  type TableQueryOptions,
} from './query-builder';

/**
 * Most buckets one grouping request shows. The aggregate is asked for one
 * more (the cap+1 sentinel) so a cut is reported instead of passing as the
 * whole set.
 */
export const GROUPING_BUCKET_CAP = 1000;

/** The smallest `max-query-rows` the server accepts. */
const MIN_MAX_QUERY_ROWS = 2;

/** One server aggregate bucket: the group's key, its row count and its sum. */
export interface GroupingRow {
  value: unknown;
  count: number;
  /** The sum of the configured measure column, or `undefined` without one. */
  sum: unknown;
}

/**
 * How buckets are ordered: by key or by count. Count ties fall back to the
 * key ascending so the order is deterministic.
 */
export interface GroupingSort {
  field: 'key' | 'count';
  desc: boolean;
}

export const DEFAULT_GROUPING_SORT: GroupingSort = Object.freeze({
  field: 'key',
  desc: false,
}) as GroupingSort;

/**
 * Most buckets shown under the server's row ceiling (`_maxQueryRows`). The
 * server clamps every window to the ceiling, so the page stays one below it
 * and the cap+1 sentinel still fits: under a ceiling of 500 the page is 499
 * and the request asks for 500.
 */
export function groupingPage(maxQueryRows: number | undefined): number {
  if (
    maxQueryRows === undefined ||
    !Number.isInteger(maxQueryRows) ||
    maxQueryRows < MIN_MAX_QUERY_ROWS
  ) {
    throw new Error(
      `The server row ceiling (_maxQueryRows) must be an integer of at least ${MIN_MAX_QUERY_ROWS}.`,
    );
  }
  return Math.min(GROUPING_BUCKET_CAP, maxQueryRows - 1);
}

function baseScalar(paramType: string | undefined): string {
  return (paramType ?? '').replace('!', '');
}

const NUMERIC_SCALARS = new Set([
  'Int',
  'Short',
  'Byte',
  'BigInt',
  'Float',
  'Decimal',
]);
const EXACT_SCALARS = new Set(['BigInt', 'Decimal']);

/** Columns a grouped grid can sum: every numeric scalar, BigInt and Decimal included. */
export function isSummableScalar(paramType: string | undefined): boolean {
  return NUMERIC_SCALARS.has(baseScalar(paramType));
}

/** BigInt and Decimal: values arrive as decimal strings and compare by value. */
export function isExactScalar(paramType: string | undefined): boolean {
  return EXACT_SCALARS.has(baseScalar(paramType));
}

const DECIMAL_TEXT = /^([+-]?)(\d+)(?:\.(\d+))?$/;

/**
 * Orders two plain decimal strings exactly ("9" < "10" <
 * "9007199254740993"), or returns `null` when either is not plain decimal
 * text. `Number()` would round past 15–17 significant digits.
 */
export function compareDecimalText(left: string, right: string): number | null {
  const l = DECIMAL_TEXT.exec(left);
  const r = DECIMAL_TEXT.exec(right);
  if (!l || !r) return null;
  const scale = Math.max(l[3]?.length ?? 0, r[3]?.length ?? 0);
  const scaled = (m: RegExpExecArray): bigint => {
    const magnitude = BigInt(m[2] + (m[3] ?? '').padEnd(scale, '0'));
    return m[1] === '-' ? -magnitude : magnitude;
  };
  const a = scaled(l);
  const b = scaled(r);
  return a < b ? -1 : a > b ? 1 : 0;
}

/** Bucket key order; `exactKeys` compares BigInt/Decimal strings by value. */
export function compareGroupingRowsByKey(
  left: GroupingRow,
  right: GroupingRow,
  exactKeys = false,
): number {
  if (left.value === right.value) return 0;
  if (left.value === null || left.value === undefined) return -1;
  if (right.value === null || right.value === undefined) return 1;
  if (typeof left.value === 'number' && typeof right.value === 'number') {
    return left.value - right.value;
  }
  if (
    exactKeys &&
    typeof left.value === 'string' &&
    typeof right.value === 'string'
  ) {
    const byValue = compareDecimalText(left.value, right.value);
    if (byValue !== null) return byValue;
  }
  return String(left.value).localeCompare(String(right.value));
}

/** Bucket order by the selected key/count direction, with a key tie-breaker. */
export function compareGroupingRows(
  left: GroupingRow,
  right: GroupingRow,
  sort: GroupingSort = DEFAULT_GROUPING_SORT,
  exactKeys = false,
): number {
  if (sort.field === 'count') {
    const byCount = left.count - right.count;
    if (byCount !== 0) return sort.desc ? -byCount : byCount;
    return compareGroupingRowsByKey(left, right, exactKeys);
  }
  const byKey = compareGroupingRowsByKey(left, right, exactKeys);
  return sort.desc ? -byKey : byKey;
}

/** A grouping request, plus what reading its answer needs. */
export interface GroupingRequest extends GraphqlRequest {
  table: string;
  groupBy: string;
  sumBy: string | null;
  /** Most buckets shown; the request asks for one more as the sentinel. */
  page: number;
}

/**
 * The server aggregate behind a grouped grid, as edit-db's grid sends it:
 * `<table>Aggregate(filter: $filter, groupBy: [col], limit: page + 1) {
 * col _count _sum { measure } }`. The grid's own filter goes in `$filter`,
 * so the buckets count exactly the rows the grid shows. `groupBy` and
 * `sumBy` must be columns the caller checked against the schema; they are
 * validated as GraphQL names here too.
 */
export function buildGroupingRequest(
  table: string,
  groupBy: string,
  options: {
    sumBy?: string | null;
    filter?: AdvancedFilter;
    maxQueryRows: number | undefined;
  },
): GroupingRequest {
  assertGraphqlName(table, 'table');
  assertGraphqlName(groupBy, 'group-by column');
  const sumBy = options.sumBy ?? null;
  if (sumBy !== null) assertGraphqlName(sumBy, 'sum column');
  const page = groupingPage(options.maxQueryRows);
  const input = options.filter ? buildFilterInput(options.filter) : undefined;
  const hasFilter = input !== undefined && Object.keys(input).length > 0;
  const args = [
    ...(hasFilter ? ['filter: $filter'] : []),
    `groupBy: [${groupBy}]`,
    `limit: ${page + 1}`,
  ].join(', ');
  const head = operationHead(
    hasFilter ? [`$filter: ${tableFilterTypeName(table)}`] : [],
  );
  return {
    query: `${head}{ ${table}Aggregate(${args}) { ${groupBy} _count${sumBy ? ` _sum { ${sumBy} }` : ''} } }`,
    variables: hasFilter ? { filter: input } : {},
    table,
    groupBy,
    sumBy,
    page,
  };
}

/** Buckets plus whether the server had more than were shown. */
export interface GroupingResult {
  rows: GroupingRow[];
  truncated: boolean;
}

/**
 * The buckets out of a grouping answer, ordered by `sort`, with the cap+1
 * sentinel dropped and reported as `truncated`. The measure is the
 * server's `_sum`, never computed from the grid's page.
 */
export function readGroupingResult(
  data: unknown,
  request: Pick<GroupingRequest, 'table' | 'groupBy' | 'sumBy' | 'page'>,
  sort: GroupingSort = DEFAULT_GROUPING_SORT,
  exactKeys = false,
): GroupingResult {
  const raw = (data as Record<string, unknown> | undefined)?.[
    `${request.table}Aggregate`
  ];
  if (!Array.isArray(raw)) return { rows: [], truncated: false };
  const truncated = raw.length > request.page;
  const rows = raw
    .slice(0, request.page)
    .map((source) => {
      const record = source as Record<string, unknown>;
      return {
        value: record[request.groupBy],
        count: Number(record._count ?? 0),
        sum: request.sumBy
          ? (record._sum as Record<string, unknown> | undefined)?.[
              request.sumBy
            ]
          : undefined,
      };
    })
    .sort((left, right) => compareGroupingRows(left, right, sort, exactKeys));
  return { rows, truncated };
}

/**
 * The rows of one bucket, inside the grid's active filter: the filter ANDed
 * with `{ col: { _eq: value } }`, or `{ col: { _null: true } }` for the null
 * bucket (an empty string stays `_eq ""`). The value travels in `$filter`,
 * so a BigInt key string stays exact.
 */
export function buildGroupMemberRequest(
  table: string,
  groupBy: string,
  value: unknown,
  options: TableQueryOptions = {},
): GraphqlRequest {
  assertGraphqlName(groupBy, 'group-by column');
  const member: AdvancedFilter =
    value === null || value === undefined
      ? { [groupBy]: { _null: true } }
      : { [groupBy]: { _eq: value } };
  return buildGraphqlQuery(table, {
    ...options,
    filter: options.filter ? { _and: [options.filter, member] } : member,
  });
}
