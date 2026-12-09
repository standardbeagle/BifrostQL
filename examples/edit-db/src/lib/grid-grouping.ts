import type { ColumnFiltersState } from '@tanstack/react-table';
import type { Column, Table } from '../types/schema';
import { getGraphQlType, gridFilterInput, tableFilterTypeName } from './query-builder';
import { coerceForGql } from './fk';
import { compareDecimalText, isExactScalar, isNumericScalar } from './scalar-types';

/** URL parameter that owns the selected grouping field. */
export const GRID_GROUP_BY_PARAM = 'gb';
/** Optional, URL-owned numeric measure shown beside every server aggregate. */
export const GRID_GROUP_SUM_PARAM = 'gs';

const GRAPHQL_NAME = /^[_A-Za-z][_0-9A-Za-z]*$/;

/**
 * Resolves the URL value against the current schema.  Keeping this lookup at
 * the boundary means a stale browser-history value can never become GraphQL
 * source text for a different table.
 */
export function groupingColumnFromUrl(value: string | null, table: Table | null): Column | null {
    if (!value || !table) return null;
    return table.columns.find((column) => column.name === value || column.graphQlName === value) ?? null;
}

/** The aggregate result is deliberately server-owned; it is never calculated from page rows. */
export interface GroupingRow {
    value: unknown;
    count: number;
    sum: unknown;
    /**
     * The linked row's label when the grouped column is a foreign key the grid
     * shows by label (foreign-labels.ts): the bucket reads "Ada Lovelace" as
     * the cells do, not `7`. Absent for any other column or an unlabelled key.
     */
    label?: string;
}

/**
 * Grouped results have their own aggregate-row ordering.  It is intentionally
 * separate from the flat-grid sort: the latter orders individual records,
 * while this controls aggregate buckets.  Count ties always use the group key
 * ascending so pagination remains deterministic.
 */
export type GroupingSort = { field: 'key' | 'count'; desc: boolean };

export const DEFAULT_GROUPING_SORT: GroupingSort = { field: 'key', desc: false };

/**
 * Most buckets one grouping request shows. The aggregate is asked for one more
 * (the cap+1 sentinel) so a cut is reported instead of passing as the whole set;
 * without an explicit limit the server's default row window (100) cut silently.
 */
export const GROUPING_BUCKET_CAP = 1000;

/** The smallest `max-query-rows` the server accepts (RowProbeWindow.MinimumCeiling). */
const MIN_MAX_QUERY_ROWS = 2;

/**
 * Most buckets shown under the server's row ceiling (`_maxQueryRows`, read with
 * the schema). The server clamps every requested window to the ceiling, so the
 * page stays one below it and the cap+1 sentinel still fits: under a ceiling of
 * 500 the page is 499 and the request asks for 500.
 */
export function groupingPage(maxQueryRows: number | undefined): number {
    if (maxQueryRows === undefined || !Number.isInteger(maxQueryRows) || maxQueryRows < MIN_MAX_QUERY_ROWS) {
        throw new Error(`The server row ceiling (_maxQueryRows) must be an integer of at least ${MIN_MAX_QUERY_ROWS}.`);
    }
    return Math.min(GROUPING_BUCKET_CAP, maxQueryRows - 1);
}

/** Aggregate buckets plus whether the server had more than it returned. */
export interface GroupingResult {
    rows: GroupingRow[];
    truncated: boolean;
}

export interface GridGroupingRequest {
    query: string;
    variables: Record<string, unknown>;
    groupBy: Column;
    sumBy: Column | null;
    sort: GroupingSort;
    /** Most buckets shown; the request asks for one more as the truncation sentinel. */
    page: number;
}

export interface GridGroupMemberRequest {
    query: string;
    variables: Record<string, unknown>;
    /** Response field selected from the current schema, never parsed from query text. */
    responseKey: string;
}

/**
 * Columns the grouped grid can sum: every numeric scalar, BigInt and Decimal
 * included (the usual types for amounts and counters).
 */
export function isSummableColumn(column: Column): boolean {
    return isNumericScalar(column.paramType);
}

/**
 * The columns a table's grouped grid offers to sum: numeric columns that are
 * amounts, not identifiers. A key, an identity or a foreign-key column is a
 * number whose sum means nothing ("Sum Id", "Sum Customer Id", UI-017).
 */
export function summableColumns(table: Pick<Table, 'columns' | 'singleJoins'>): Column[] {
    const linkColumns = new Set((table.singleJoins ?? []).flatMap((j) => j.sourceColumnNames ?? []));
    return table.columns.filter((c) =>
        isSummableColumn(c) && !c.isPrimaryKey && !c.isIdentity && !linkColumns.has(c.name));
}

export function groupingSumColumnFromUrl(value: string | null, table: Table | null): Column | null {
    if (!value || !table) return null;
    const column = groupingColumnFromUrl(value, table);
    return column && summableColumns(table).includes(column) ? column : null;
}

/**
 * Update one of the grouping-owned URL fields without disturbing filters, the
 * selected profile, or other application-owned state.  The caller receives a
 * fresh instance so it is safe to use during render/effects as well as event
 * handlers.
 */
export function withGroupingUrlParam(
    search: URLSearchParams,
    param: typeof GRID_GROUP_BY_PARAM | typeof GRID_GROUP_SUM_PARAM,
    value: string | null,
): URLSearchParams {
    const next = new URLSearchParams(search);
    if (value) next.set(param, value);
    else next.delete(param);
    return next;
}

/** Remove grouping state when navigation changes the source table. */
export function withoutGroupingUrlParams(search: URLSearchParams): URLSearchParams {
    const next = new URLSearchParams(search);
    next.delete(GRID_GROUP_BY_PARAM);
    next.delete(GRID_GROUP_SUM_PARAM);
    return next;
}

/**
 * The predicate the grid's list query applies, built by the grid's OWN builder
 * (gridFilterInput): grouping counts the rows the grid shows, including the
 * date-filter day widening and scalar coercion it does. A filter the grid
 * cannot apply throws rather than counting over a wider row set; the grid
 * refuses to run in that case too, and useDataTable does not request grouping
 * while it does.
 */
function activeFilter(table: Table, columnFilters: ColumnFiltersState, headerFilter: string): Record<string, unknown> | undefined {
    const { filter, errors } = gridFilterInput(table, headerFilter, columnFilters);
    if (errors.length > 0) throw new Error(`The grouping filter can't be applied: ${errors.join(' ')}`);
    return filter;
}

/** Builds the schema-derived aggregate document used by the grouped grid. */
export function buildGridGroupingRequest(
    table: Table,
    groupBy: Column,
    columnFilters: ColumnFiltersState,
    headerFilter: string,
    maxQueryRows: number | undefined,
    sumBy: Column | null = null,
    sort: GroupingSort = DEFAULT_GROUPING_SORT,
): GridGroupingRequest {
    for (const name of [table.name, table.graphQlName, groupBy.graphQlName, ...(sumBy ? [sumBy.graphQlName] : [])]) {
        if (!GRAPHQL_NAME.test(name)) throw new Error('Invalid schema-derived grouping name.');
    }
    const page = groupingPage(maxQueryRows);
    const filter = activeFilter(table, columnFilters, headerFilter);
    const args = [filter ? 'filter: $filter' : '', `groupBy: [${groupBy.graphQlName}]`, `limit: ${page + 1}`].filter(Boolean).join(', ');
    const declarations = filter ? `($filter: ${tableFilterTypeName(table)})` : '';
    return {
        query: `query GridGrouping${declarations} { ${table.name}Aggregate(${args}) { ${groupBy.graphQlName} _count${sumBy ? ` _sum { ${sumBy.graphQlName} }` : ''} } }`,
        variables: filter ? { filter } : {},
        groupBy,
        sumBy,
        sort,
        page,
    };
}

/**
 * Defined aggregate ordering for the server-grouped replacement surface.
 * `exactKeys` is set for a BigInt or Decimal key column: those keys arrive as
 * decimal strings and must compare by value, or "10" sorts before "9" (and
 * Number() would merge distinct keys past 15–17 significant digits). A text
 * column of digit strings keeps text order.
 */
export function compareGroupingRowsByKey(left: GroupingRow, right: GroupingRow, exactKeys = false): number {
    if (left.value === right.value) return 0;
    // Labelled buckets order by the label they show, then by key.
    if (left.label !== undefined && right.label !== undefined && left.label !== right.label) return left.label.localeCompare(right.label);
    if (left.value === null || left.value === undefined) return -1;
    if (right.value === null || right.value === undefined) return 1;
    if (typeof left.value === 'number' && typeof right.value === 'number') return left.value - right.value;
    if (exactKeys && typeof left.value === 'string' && typeof right.value === 'string') {
        const byValue = compareDecimalText(left.value, right.value);
        if (byValue !== null) return byValue;
    }
    return String(left.value).localeCompare(String(right.value));
}

/** Sort aggregate buckets by the selected key/count direction with a stable key tie-breaker. */
export function compareGroupingRows(left: GroupingRow, right: GroupingRow, sort: GroupingSort = DEFAULT_GROUPING_SORT, exactKeys = false): number {
    if (sort.field === 'count') {
        const byCount = left.count - right.count;
        if (byCount !== 0) return sort.desc ? -byCount : byCount;
        return compareGroupingRowsByKey(left, right, exactKeys);
    }
    const byKey = compareGroupingRowsByKey(left, right, exactKeys);
    return sort.desc ? -byKey : byKey;
}

/**
 * Reads the aggregate buckets (with the configured measure, never derived from
 * page rows), dropping the cap+1 sentinel and reporting a cut — by the cap or
 * by the server's row ceiling, both folded into `request.page` — as
 * `truncated`. The server windows buckets in key order, so a truncated count
 * sort ranks only the buckets shown; the summary says so.
 */
export function readGroupingResult(data: Record<string, unknown> | undefined, table: Table, request: Pick<GridGroupingRequest, 'groupBy' | 'sumBy' | 'sort' | 'page'>, labels?: ReadonlyMap<string, string>): GroupingResult {
    const { groupBy, sumBy, sort, page } = request;
    const raw = data?.[`${table.name}Aggregate`];
    if (!Array.isArray(raw)) return { rows: [], truncated: false };
    const truncated = raw.length > page;
    const exactKeys = isExactScalar(groupBy.paramType);
    // Couple each server row to its configured sum before ordering; never
    // calculate a measure from the current flat page.
    const rows = raw.slice(0, page).map((source) => {
        const record = source as Record<string, unknown>;
        const value = record[groupBy.graphQlName];
        const label = value === null || value === undefined ? undefined : labels?.get(String(value));
        return {
            value,
            count: Number(record._count ?? 0),
            sum: sumBy ? (record._sum as Record<string, unknown> | undefined)?.[sumBy.graphQlName] : undefined,
            ...(label === undefined ? {} : { label }),
        };
    }).sort((left, right) => compareGroupingRows(left, right, sort, exactKeys));
    return { rows, truncated };
}

/** Schema-derived member query for a single aggregate key. It merges, never replaces, active filters. */
export function buildGridGroupMemberRequest(table: Table, groupBy: Column, value: unknown, columnFilters: ColumnFiltersState, headerFilter: string, sort: readonly string[] = []): GridGroupMemberRequest {
    for (const name of [table.name, table.graphQlName, groupBy.graphQlName, ...table.columns.map((column) => column.graphQlName)]) {
        if (!GRAPHQL_NAME.test(name)) throw new Error('Invalid schema-derived grouping name.');
    }
    const active = activeFilter(table, columnFilters, headerFilter);
    // A null bucket is a predicate, not equality to null; empty strings remain _eq "".
    // The key is coerced like a grid filter value, and travels inside `$filter`
    // beside the active filters (never interpolated).
    const isNullBucket = value === null || value === undefined;
    const member = isNullBucket
        ? { [groupBy.graphQlName]: { _null: true } }
        : { [groupBy.graphQlName]: { _eq: coerceForGql(value, getGraphQlType(groupBy.paramType)) } };
    const filter = active ? { and: [active, member] } : member;
    const fields = table.columns.map((column) => column.graphQlName).join(' ');
    return {
        query: `query GridGroupMembers($filter: ${tableFilterTypeName(table)}, $sort: [${table.graphQlName}SortEnum!], $limit: Int, $offset: Int) { ${table.name}(filter: $filter sort: $sort limit: $limit offset: $offset) { total offset limit data { ${fields} } } }`,
        // Member ordering deliberately remains the active flat-grid order.
        // It is bound as a GraphQL variable, never interpolated from UI state.
        variables: { filter, sort: [...sort], limit: 50, offset: 0 },
        responseKey: table.name,
    };
}
