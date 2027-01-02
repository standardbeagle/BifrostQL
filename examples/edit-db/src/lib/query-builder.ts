/**
 * Pure functions for building GraphQL queries and filters.
 * Extracted from useDataTable for testability.
 */

import type { Table, Column, Join, SchemaContextValue, TableIndex } from '../types/schema';
import type { ColumnFiltersState } from '@tanstack/react-table';
import { buildFilterInput, integerRange, tableFilterTypeName as reactTableFilterTypeName, type AdvancedFilter } from '@bifrostql/react';
import { rowIdOf, buildPkEqFilter, pkEqDeclaration, parsePkRoute, decodePkPart, type PkEqFilterResult, type PkFilter } from './row-id';
import { coerceForGql, gqlTypeOf } from './fk';
import { resolveChildJoin, childFieldName } from './polymorphic';
import { anchorJoinFor, isComposite } from './fk';
import { isBinaryDbType, isDeferredGridColumn } from './content-detect';
import { columnDateKind } from './format-value';
import { labelColumnOf } from './row-label';

/**
 * The header filter's predicate, or why it could not be built.
 *
 * `clause` is a `@bifrostql/react` filter (`{column: {operator: value}}`); it
 * reaches the wire inside the one `$filter` variable ({@link gridFilterInput}),
 * never as GraphQL text.
 */
export interface FilterResult {
    clause: AdvancedFilter | null;
    /**
     * Non-null when the filter could not be built. The predicate is NOT part of
     * the query, so the caller MUST refuse to run it rather than showing rows the
     * filter was supposed to exclude. `null` with a `null` clause means
     * "no filter requested", which is a different thing entirely.
     */
    error: string | null;
}

export interface ColumnFilterValue {
    operator: string;
    value: unknown;
}

/**
 * Operator of a composite-FK tuple filter: "rows whose FK columns equal this
 * parent row's key". It sits on the FK's anchor column, and its value is a
 * {@link FkTupleValue} naming EVERY source column of the FK, so the predicate is
 * an AND of `{col: {_eq: $v}}` per column, never one column's guess.
 */
export const FK_TUPLE_OPERATOR = "_fk_tuple";

/**
 * Ordered `[childColumn, value]` pairs of a tuple filter, in the FK's source
 * column order. Pairs, not an object: the order is the FK's, and no column name
 * can collide with an object key like `__proto__`. Values stay as the server
 * sent them (BigInt/Decimal keys as decimal strings) and are coerced per child
 * column when the predicate is built.
 */
export type FkTupleValue = [string, string | number | boolean][];

/** Whether `value` is a well-formed {@link FkTupleValue}: ≥1 pair, valid distinct column names, scalar values. */
export function isFkTupleValue(value: unknown): value is FkTupleValue {
    if (!Array.isArray(value) || value.length === 0) return false;
    const seen = new Set<string>();
    for (const pair of value) {
        if (!Array.isArray(pair) || pair.length !== 2) return false;
        const [column, part] = pair;
        if (!isGraphQlName(column) || seen.has(column)) return false;
        if (typeof part !== "string" && typeof part !== "boolean" && !(typeof part === "number" && Number.isFinite(part))) return false;
        seen.add(column);
    }
    return true;
}

interface ColumnWithJoin extends Column {
    joinTable?: Join;
    joinLabelColumn?: string;
}

export interface ColumnFilterResult {
    /** One `@bifrostql/react` filter per applied column filter, values coerced to the column's scalar. */
    clauses: AdvancedFilter[];
    /**
     * One message per column filter that could not be turned into a predicate.
     * Non-empty means the built predicate is NARROWER than what the UI is showing
     * as active, so the caller must refuse the query instead of returning rows.
     */
    errors: string[];
}

export interface PkTypeInfo {
    name: string;
    gqlType: string;
}

interface RowData {
    id?: number | string | null;
    [key: string]: unknown;
}

const NUMERIC_OPERATORS = ["_eq", "_neq", "_gt", "_gte", "_lt", "_lte", "_between", "_null"];

// Every scalar a type mapper can produce needs an entry. A column type that is
// MISSING here falls through to the String set below, which offers _contains and
// coerces the value as a `String` — and a string where the column's
// `FilterType<T>Input` expects another scalar is a hard GraphQL error, so the
// whole grid query fails and the column reads as "filter does nothing". Short/Byte
// (smallint/tinyint) and DateTimeOffset used to be exactly that gap; the header
// menu also has to recognize them (see data-table-column-header.tsx) or the
// Filter submenu never renders at all.
//
// The numeric types intentionally omit _in, whose array-valued path is not wired
// through buildColumnFilters or the number-filter UI.
const columnFilterOperators: Record<string, string[]> = {
    String:         ["_eq", "_neq", "_contains", "_starts_with", "_ends_with", "_null"],
    Int:            NUMERIC_OPERATORS,
    Float:          NUMERIC_OPERATORS,
    Short:          NUMERIC_OPERATORS,
    Byte:           NUMERIC_OPERATORS,
    BigInt:         NUMERIC_OPERATORS,
    Decimal:        NUMERIC_OPERATORS,
    Boolean:        ["_eq", "_null"],
    DateTime:       NUMERIC_OPERATORS,
    DateTimeOffset: NUMERIC_OPERATORS,
};

/** Column types whose filter bounds are timestamps, so a date-only bound must be widened to a day. */
const timestampTypes = new Set(["DateTime", "DateTimeOffset"]);

const graphQlNamePattern = /^[_A-Za-z][_0-9A-Za-z]*$/;
const graphQlTypePattern = /^[_A-Za-z][_0-9A-Za-z]*!?$/;
const columnFilterOperatorSet = new Set(Object.values(columnFilterOperators).flat());

export function isGraphQlName(value: unknown): value is string {
    return typeof value === "string" && graphQlNamePattern.test(value);
}

export function assertGraphQlName(value: unknown, kind: string): asserts value is string {
    if (!isGraphQlName(value)) {
        throw new Error(`Invalid GraphQL ${kind}: ${String(value)}`);
    }
}

/**
 * The single producer of a table's generated filter input type name.
 *
 * The server names it `TableFilter<graphQlName>Input`
 * (DbTable.TableFilterTypeName, src/BifrostQL.Core/Model/DbTable.cs). Spelling
 * it inline invites the `<graphQlName>Filter` guess, which parses fine and then
 * fails server-side with "Unknown type '<graphQlName>Filter'." on every
 * FILTERED request while the unfiltered path keeps working. Every builder that
 * declares a `$filter` variable calls this (react's producer underneath), so
 * the two sides cannot drift.
 */
export function tableFilterTypeName(table: Pick<Table, 'graphQlName'>): string {
    assertGraphQlName(table.graphQlName, "table name");
    return reactTableFilterTypeName(table.graphQlName);
}

function isGraphQlType(value: unknown): value is string {
    return typeof value === "string" && graphQlTypePattern.test(value);
}

function isFilterOperator(value: unknown, paramType: string): value is string {
    return typeof value === "string" && getFilterOperators(paramType).includes(value);
}

export function getFilterOperators(paramType: string): string[] {
    const baseType = paramType.replace("!", "");
    return columnFilterOperators[baseType] ?? columnFilterOperators.String;
}

/**
 * The operators a column's filter offers. A date column compares whatever scalar
 * it travels as: `date` on every engine, and PostgreSQL's timestamps, are String.
 */
export function getColumnFilterOperators(column: Pick<Column, "paramType" | "dbType">): string[] {
    return columnDateKind(column) ? NUMERIC_OPERATORS : getFilterOperators(column.paramType);
}

/**
 * The timestamp scalar whose day bounds a date-time column takes, when the
 * column travels as String: with the local offset if the column keeps a zone.
 */
function dayBoundType(column: Column, gqlType: string): string {
    if (columnDateKind(column) !== "datetime") return gqlType;
    const zoned = /^(timestamptz$|timestamp with )/i.test(column.dbType ?? "");
    return zoned || gqlType === "DateTimeOffset" ? "DateTimeOffset" : "DateTime";
}

function noFilter(): FilterResult {
    return { clause: null, error: null };
}

function filterFailed(error: string): FilterResult {
    return { clause: null, error };
}

/**
 * Parses the header filter (a JSON `[column, operator, value, type]` tuple carried
 * in the `filter` URL param) into a predicate clause. `type` still picks the
 * operator set; the value travels inside `$filter`, typed by the server's
 * filter input.
 *
 * A rejected filter reports an error rather than degrading to "no filter". Silently
 * dropping it left the grid showing the UNFILTERED table while the filter UI still
 * advertised the predicate as active — and select-all + Delete then operated over a
 * result set that was not the one the user believed they had narrowed to.
 */
export function parseTableFilterString(filterString: string): FilterResult {
    if (!filterString) return noFilter();
    let parsed: unknown;
    try {
        parsed = JSON.parse(filterString);
    } catch {
        return filterFailed("The filter in the URL is not valid JSON.");
    }
    if (!Array.isArray(parsed) || parsed.length < 4) {
        return filterFailed("The filter in the URL is malformed.");
    }
    const [column, action, value, type] = parsed as unknown[];
    if (!isGraphQlName(column)) {
        return filterFailed(`Filter column '${String(column)}' is not a valid column name.`);
    }
    if (!isGraphQlType(type)) {
        return filterFailed(`Filter type '${String(type)}' is not a valid type name.`);
    }
    if (!isFilterOperator(action, type)) {
        return filterFailed(`Filter operator '${String(action)}' is not supported for ${String(type)} column '${String(column)}'.`);
    }
    return { clause: { [column]: { [action]: value } } as AdvancedFilter, error: null };
}

export function getRowPkValue(row: RowData, table: Table, rowIndex = 0): string {
    // Delegate to the shared rowIdOf so the placeholder for a PK-less table is the
    // same `row-${rowIndex}` both sides use (finding: getRowPkValue previously emitted
    // an empty/`row.id` segment while rowIdOf emitted `row-${rowIndex}`, so links built
    // by the two never round-tripped). rowIdOf also route-encodes single/composite
    // keys, matching the segment decoding in parsePkRoute.
    return rowIdOf(row as Record<string, unknown>, table, rowIndex);
}

/**
 * The scalar a column's filter values are coerced to (inside `$filter`) and a
 * key/lookup VARIABLE is declared as. It has to be the column's own scalar: a
 * variable in a `FilterType<T>Input` field position whose declared type is not
 * that exact scalar ("Variable '$id' of type 'String' used in position expecting
 * type 'DateTime'") fails the WHOLE document, and a value the scalar refuses
 * inside `$filter` fails it too, so one mistyped column empties the grid.
 *
 * BigInt/Decimal values travel as decimal STRINGS (coerceForGql's default branch
 * stringifies): a JSON number is a double, which rounds a bigint key past 2^53 and
 * drops exact-decimal precision. The server's BigInt/Decimal scalars accept the
 * string form for exactly this reason — see ExactNumericScalars.cs.
 */
export function getGraphQlType(paramType: string): string {
    const baseType = paramType.replace("!", "");
    switch (baseType) {
        case "Int":
        case "Float":
        case "Short":
        case "Byte":
        case "Boolean":
        case "BigInt":
        case "Decimal":
        case "DateTime":
        case "DateTimeOffset":
            return baseType;
        default: return "String";
    }
}

const DATE_ONLY = /^\d{4}-\d{2}-\d{2}$/;


/** `-780` (minutes behind UTC, as getTimezoneOffset reports it) → `"+13:00"`. */
function formatUtcOffset(offsetMinutes: number): string {
    const sign = offsetMinutes <= 0 ? "+" : "-";
    const abs = Math.abs(offsetMinutes);
    const hh = String(Math.floor(abs / 60)).padStart(2, "0");
    const mm = String(abs % 60).padStart(2, "0");
    return `${sign}${hh}:${mm}`;
}

/**
 * Widens a date-only bound ("2024-02-01") to the instant at the requested edge of
 * that LOCAL day, in the ISO-8601 form the server's DateTime/DateTimeOffset scalars
 * require.
 *
 * The date filter's control is `<input type="date">`, so its value carries no time
 * — but the column it filters is a timestamp. Sent verbatim the value is not
 * ISO-8601-complete and the scalar rejects it outright; sent as midnight it silently
 * means "the first instant of the day", so "on or before 1 Feb" excludes everything
 * recorded ON 1 Feb. Each operator therefore takes the edge that makes it true for
 * the whole day.
 */
export function dayBoundary(
    date: string,
    edge: "start" | "end",
    gqlType: string,
    offsetMinutes?: number,
): string {
    const time = edge === "start" ? "00:00:00.000" : "23:59:59.999";
    const stamp = `${date}T${time}`;
    if (gqlType !== "DateTimeOffset") return stamp;
    // The offset in force at THIS edge: on a DST-change day the end of the day
    // has a different offset than midnight.
    const offset = offsetMinutes ?? new Date(stamp).getTimezoneOffset();
    return `${stamp}${formatUtcOffset(offset)}`;
}

/**
 * The wire form of one column filter: the operator actually emitted and its
 * value(s). Everything passes through unchanged except a date-only bound on a
 * timestamp column, where the operator may widen to a day RANGE (`_eq` on a
 * timestamp column matches nothing otherwise — no row is recorded at exactly
 * midnight).
 */
export function toWireFilter(
    operator: string,
    value: unknown,
    gqlType: string,
    offsetMinutes?: number,
): { operator: string; value: unknown } {
    if (!timestampTypes.has(gqlType)) return { operator, value };

    const start = (v: unknown) => dayBoundary(String(v), "start", gqlType, offsetMinutes);
    const end = (v: unknown) => dayBoundary(String(v), "end", gqlType, offsetMinutes);
    const isDateOnly = (v: unknown) => typeof v === "string" && DATE_ONLY.test(v);

    if (operator === "_between") {
        const range = Array.isArray(value) ? value : null;
        if (!range || range.length !== 2) return { operator, value };
        return {
            operator,
            value: [
                isDateOnly(range[0]) ? start(range[0]) : range[0],
                isDateOnly(range[1]) ? end(range[1]) : range[1],
            ],
        };
    }

    if (!isDateOnly(value)) return { operator, value };

    switch (operator) {
        // "on that day" / "not on that day" are day-wide ranges, not instants.
        case "_eq": return { operator: "_between", value: [start(value), end(value)] };
        case "_neq": return { operator: "_nbetween", value: [start(value), end(value)] };
        // After/on-or-before include the whole day; on-or-after/before start at it.
        case "_gt":
        case "_lte": return { operator, value: end(value) };
        default: return { operator, value: start(value) };
    }
}

const INVALID_FILTER_VALUE = Symbol('invalid filter value');

/**
 * A filter value as its column's scalar, or INVALID_FILTER_VALUE with the reason
 * pushed onto `errors` when the scalar cannot hold it (a Boolean filter of 'no'
 * from a hand-edited cf param). The filter is then refused, never widened.
 */
function coerceFilterValue(value: unknown, gqlType: string, column: string, errors: string[]): unknown {
    try {
        const coerced = coerceForGql(value, gqlType);
        // A whole number past the scalar's range (99999 on a smallint `Short`) is
        // refused by the server as the `$filter` variable, failing the whole grid
        // query with a conversion error that names GraphQL internals.
        const range = integerRange(gqlType);
        const text = typeof coerced === 'number' || typeof coerced === 'string' ? String(coerced) : '';
        if (range && /^[+-]?\d+$/.test(text)) {
            const whole = BigInt(text.replace(/^\+/, ''));
            if (whole < range.min || whole > range.max) {
                throw new Error(`${text} is outside the column's range (${range.min} to ${range.max}).`);
            }
        }
        return coerced;
    } catch (e) {
        errors.push(`The filter on column '${column}' can't be applied: ${(e as Error).message}`);
        return INVALID_FILTER_VALUE;
    }
}

/**
 * The predicate of a composite-FK tuple filter: an AND of `{col: {_eq: v}}`
 * over every pair, each value coerced to its own column's scalar. Null (with
 * the reason pushed onto `errors`) when the value is malformed or names a
 * column that is not on this table: the whole tuple is refused, never applied
 * in part.
 */
function buildFkTupleClause(
    value: unknown,
    table: Table,
    anchor: string,
    errors: string[],
): AdvancedFilter | null {
    if (!isFkTupleValue(value)) {
        errors.push(`The foreign-key filter on column '${anchor}' is malformed.`);
        return null;
    }
    const clauses: AdvancedFilter[] = [];
    for (const [name, part] of value) {
        const column = table.columns.find((c) => c.name === name);
        if (!column) {
            errors.push(`The foreign-key filter on column '${anchor}' names column '${name}', which is not on this table.`);
            return null;
        }
        const coerced = coerceFilterValue(part, getGraphQlType(column.paramType), name, errors);
        if (coerced === INVALID_FILTER_VALUE) return null;
        clauses.push({ [name]: { _eq: coerced } } as AdvancedFilter);
    }
    return andClauses(clauses);
}

/** One clause from several: undefined for none, the lone clause, or an `_and` of them all. */
function andClauses(clauses: readonly AdvancedFilter[]): AdvancedFilter | null {
    if (clauses.length === 0) return null;
    return clauses.length === 1 ? clauses[0] : { _and: [...clauses] };
}

/**
 * The same tuple predicate as the server's filter input object (for surfaces
 * that pass the filter as a variable, like the chart), keyed by each column's
 * GraphQL name. Null when the tuple would be refused by {@link buildColumnFilters}.
 */
export function fkTupleFilterObject(value: unknown, table: Table): Record<string, unknown> | null {
    const clause = buildFkTupleClause(value, table, '', []);
    return clause ? buildFilterInput(clause) : null;
}

/** `_eq`/`_neq` "" on a text column: a filter on the empty string, never an unset bound. */
function isEmptyTextEquality(operator: string, paramType: string | undefined): boolean {
    return (operator === "_eq" || operator === "_neq") && paramType?.replace("!", "") === "String";
}

export function buildColumnFilters(columnFilters: ColumnFiltersState, table: Table): ColumnFilterResult {
    const clauses: AdvancedFilter[] = [];
    const errors: string[] = [];

    for (const cf of columnFilters) {
        const filterValue = cf.value as ColumnFilterValue;
        // An empty value is "the user hasn't typed a bound yet", not a failure —
        // the filter row exists but asserts nothing, so skipping it is honest.
        // Except equality on a text column: `_eq ""` is the empty string, a value
        // a row can hold, and what a chart or pivot drill on the "(empty)" group
        // sends. Skipping it opened every row (A-10).
        if (filterValue.value === undefined || filterValue.value === null) continue;
        if (filterValue.value === "" && !isEmptyTextEquality(filterValue.operator, table.columns.find((c) => c.name === cf.id)?.paramType)) continue;

        const col = table.columns.find((c) => c.name === cf.id);
        if (!col) {
            errors.push(`Column '${String(cf.id)}' is not on this table.`);
            continue;
        }
        if (!isGraphQlName(cf.id)) {
            errors.push(`Column '${String(cf.id)}' is not a valid column name.`);
            continue;
        }
        if (filterValue.operator === FK_TUPLE_OPERATOR) {
            const tuple = buildFkTupleClause(filterValue.value, table, cf.id, errors);
            if (tuple) clauses.push(tuple);
            continue;
        }
        // A String date column also keeps the text operators: a saved link may hold one.
        if (!isFilterOperator(filterValue.operator, col.paramType)
            && !getColumnFilterOperators(col).includes(filterValue.operator)) {
            errors.push(`Operator '${String(filterValue.operator)}' is not supported for column '${cf.id}'.`);
            continue;
        }

        const gqlType = getGraphQlType(col.paramType);

        if (filterValue.operator === "_null") {
            clauses.push({ [cf.id]: { _null: !!filterValue.value } } as AdvancedFilter);
            continue;
        }

        // Validated as the UI operator above; emitted as the WIRE operator here,
        // which for a date-only bound on a timestamp column may widen to a range.
        const wire = toWireFilter(filterValue.operator, filterValue.value, dayBoundType(col, gqlType));

        if (wire.operator === "_between" || wire.operator === "_nbetween") {
            const range = wire.value as [unknown, unknown];
            if (!Array.isArray(range) || range.length !== 2) {
                errors.push(`The range filter on column '${cf.id}' needs exactly two bounds.`);
                continue;
            }
            const lo = coerceFilterValue(range[0], gqlType, cf.id, errors);
            const hi = coerceFilterValue(range[1], gqlType, cf.id, errors);
            if (lo === INVALID_FILTER_VALUE || hi === INVALID_FILTER_VALUE) continue;
            clauses.push({ [cf.id]: { [wire.operator]: [lo, hi] } } as AdvancedFilter);
            continue;
        }

        // The value may arrive as a wire string (drill-down emits
        // String(row[dimension])); coerce it to the column's scalar so an
        // Int/Boolean filter does not ship "5", and a BigInt/Decimal bound stays
        // decimal text (never a JS number, which rounds past 2^53).
        const coerced = coerceFilterValue(wire.value, gqlType, cf.id, errors);
        if (coerced === INVALID_FILTER_VALUE) continue;
        clauses.push({ [cf.id]: { [wire.operator]: coerced } } as AdvancedFilter);
    }

    return { clauses, errors };
}

/**
 * The grid's filters as ONE server filter input value: the header filter and
 * every column filter, `and`-ed, through `@bifrostql/react`'s
 * `buildFilterInput`. It travels as the `$filter` variable (declared as
 * {@link tableFilterTypeName}), so a filter value never becomes GraphQL text and
 * every value reuses one parsed document. `filter` is undefined when no filter
 * applies; a non-empty `errors` means the caller must refuse the query.
 */
export function gridFilterInput(
    table: Table,
    filterString: string,
    columnFilters: ColumnFiltersState,
): { filter: Record<string, unknown> | undefined; errors: string[] } {
    const header = parseTableFilterString(filterString);
    const columns = buildColumnFilters(columnFilters, table);
    const errors = header.error ? [header.error, ...columns.errors] : columns.errors;
    return { filter: filterInputOf([...(header.clause ? [header.clause] : []), ...columns.clauses]), errors };
}

/** Clauses as the server's filter input value, or undefined for none. */
function filterInputOf(clauses: readonly AdvancedFilter[]): Record<string, unknown> | undefined {
    const clause = andClauses(clauses);
    return clause ? buildFilterInput(clause) : undefined;
}

/**
 * Every reason the requested filters could not be fully applied, header filter
 * first. Empty means the built predicate matches exactly what the filter UI is
 * advertising, which is the only condition under which the grid query may run.
 */
export function collectFilterErrors(
    table: Table,
    filterString: string,
    columnFilters: ColumnFiltersState,
): string[] {
    return gridFilterInput(table, filterString, columnFilters).errors;
}

/**
 * The `cf` URL param codec — its one producer and one consumer.
 *
 * Format: a JSON array of `[columnId, operator, value]` triples.
 * - Single-column filters: `value` is the scalar (or `[lo, hi]` for
 *   `_between`), as it always was, so every cf link written before tuple
 *   filters existed decodes unchanged.
 * - Composite-FK tuple filters: `operator` is {@link FK_TUPLE_OPERATOR} and
 *   `value` is the {@link FkTupleValue} pair list, e.g.
 *   `["tenant_id","_fk_tuple",[["tenant_id","7"],["order_id","9007199254740993"]]]`.
 *
 * Key values travel as JSON strings when the server sent strings (BigInt,
 * Decimal), so no value passes through a JS number. A triple that fails
 * validation is dropped on decode, never guessed into a different filter.
 */
export function serializeColumnFilters(columnFilters: ColumnFiltersState): string {
    if (columnFilters.length === 0) return "";
    return JSON.stringify(columnFilters.map((cf) => [cf.id, (cf.value as ColumnFilterValue).operator, (cf.value as ColumnFilterValue).value]));
}

/** Decodes a `cf` param written by {@link serializeColumnFilters}; see the format there. */
export function deserializeColumnFilters(raw: string): ColumnFiltersState {
    try {
        if (!raw) return [];
        const parsed = JSON.parse(raw);
        if (!Array.isArray(parsed)) return [];
        return parsed
            .filter(isSerializedColumnFilter)
            .map(([id, operator, value]) => ({ id, value: { operator, value } as ColumnFilterValue }));
    } catch {
        return [];
    }
}

function isSerializedColumnFilter(value: unknown): value is [string, string, unknown] {
    if (!Array.isArray(value) || value.length !== 3) return false;
    const [id, operator, filterValue] = value;
    if (!isGraphQlName(id) || typeof operator !== "string") return false;
    if (operator === FK_TUPLE_OPERATOR) return isFkTupleValue(filterValue);
    return columnFilterOperatorSet.has(operator);
}

/**
 * Returns the GraphQL type of the first PK column. For composite PKs use {@link getPkTypes}.
 */
export function getPkType(table: Table): string {
    return getPkTypes(table)[0]?.gqlType ?? "Int";
}

/**
 * Returns one {name, gqlType} per primary-key column in declaration order.
 * Empty array if the table has no primary keys.
 */
export function getPkTypes(table: Table): PkTypeInfo[] {
    const keys = table.primaryKeys ?? [];
    if (keys.length === 0) return [];
    const byName = new Map(table.columns.map((c) => [c.name, c] as const));
    return keys.map((pk) => ({
        name: pk,
        gqlType: byName.get(pk)?.paramType?.replace("!", "") ?? "String",
    }));
}

/**
 * Picks the best index-served sort column for a table with no usable primary
 * key: the leading key column of the clustered index if any (it IS the row
 * order — sorting by it is free), else of a unique index, else of any index.
 * Only sortable columns qualify — an index leading on a LOB/JSON column can't
 * drive the grid's ORDER BY. Returns null when no index leads on a sortable,
 * visible column; the caller falls back to its positional heuristic. Sorting a
 * large table by an unindexed column re-sorts every row on every page turn, so
 * this choice is a correctness-of-experience matter, not a micro-optimization.
 */
export function pickIndexedSortColumn(
    table: Table,
    isSortable: (col: Column) => boolean = () => true,
): string | null {
    const indexes = table.indexes ?? [];
    if (indexes.length === 0) return null;
    const byName = new Map(table.columns.map((c) => [c.name, c] as const));
    const leadOf = (ix: { columns: string[] }): string | null => {
        const lead = ix.columns[0];
        const col = lead ? byName.get(lead) : undefined;
        return col && isSortable(col) ? col.name : null;
    };
    for (const pick of [
        (ix: TableIndex) => ix.isClustered,
        (ix: TableIndex) => ix.isUnique,
        () => true,
    ]) {
        for (const ix of indexes) {
            if (!pick(ix)) continue;
            const lead = leadOf(ix);
            if (lead) return lead;
        }
    }
    return null;
}

/**
 * Builds the variables dict that accompanies a buildQuery result for a single-record lookup.
 * - Single PK: returns `{ id: <coerced value> }` matching the `$id` variable in the query.
 * - Composite PK: returns `{ pk_${col1}: ..., pk_${col2}: ... }` matching the composite form.
 *
 * `idRoute` is the same string passed to buildQuery's `id` parameter — for composite PKs
 * it is a route-encoded string produced by {@link encodePkRoute}.
 */
export function buildPkEqVariables(idRoute: string, table: Table): Record<string, unknown> {
    const pkTypes = getPkTypes(table);
    if (pkTypes.length <= 1) {
        // The router captures `:id` still percent-encoded (lib/router useParams does
        // not decode segments), so a single-PK route value containing a space,
        // "%", or "/" arrives escaped. Decode it here — exactly as parsePkRoute
        // does for the composite path — before coercing, otherwise a String PK
        // filter is built from the escaped text and never matches the row.
        return { id: coerceForGql(decodePkPart(idRoute), getPkType(table)) };
    }
    const parsed = parsePkRoute(idRoute, table);
    if (!parsed) return {};
    const result = buildPkEqFilter(parsed, table);
    return result?.variables ?? {};
}

/**
 * Builds a single-row lookup query keyed by a primary-key equality filter
 * (produced by {@link buildPkEqFilter}). The row comes back under the `value`
 * alias: `{ value: { data: [row] } }`. Used by the content panel to re-read a
 * row fresh before echoing it back in an update.
 */
export function buildSingleRowQuery(
    table: Pick<Table, 'name'>,
    pkEq: Pick<PkEqFilterResult, 'filterText' | 'params'>,
    fields: readonly string[],
): string {
    assertGraphQlName(table.name, 'single-row table name');
    for (const field of fields) {
        assertGraphQlName(field, 'single-row selection field');
    }
    // GraphQL forbids an empty `()` variable-definition list — omit it entirely
    // when the filter carries no params.
    const paramDecls = pkEq.params.length > 0 ? `(${pkEq.params.join(', ')})` : '';
    return `query GetSingleRow_${table.name}${paramDecls} { value: ${table.name}(filter: ${pkEq.filterText}) { data { ${fields.join(' ')} } } }`;
}

/**
 * Builds ONE query fetching fresh snapshots of several rows by primary key —
 * `{or: [pkEq, pkEq, ...]}` — so a bulk edit can echo current server state for
 * every selected row in a single round trip (the multi-row analogue of
 * {@link buildSingleRowQuery}'s fresh re-read). Rows come back under the `value`
 * alias. Every key column of every row participates (composite-safe), values
 * coerce through the same GraphQL-type rules as single-row PK filters (BigInt
 * keys stay strings), and identifiers are asserted before any text is built.
 */
export function buildRowsByPkQuery(
    table: Pick<Table, 'name' | 'primaryKeys' | 'columns'>,
    pks: readonly PkFilter[],
    fields: readonly string[],
): { query: string; variables: Record<string, unknown> } | null {
    for (const field of fields) assertGraphQlName(field, 'rows-by-pk selection field');
    if (fields.length === 0) return null;
    return rowsByPkRequest(table, pks, fields.join(' '));
}

/**
 * The rows a delete would remove, each with the number of rows in every table
 * that links to it (`<link>(limit: 1) { total }`), so a delete confirmation can
 * say what else the delete reaches (UI-007). One `<link>` alias per multi-join.
 * Null when the table has no key or no incoming links.
 */
export function buildDependentCountsQuery(
    table: Pick<Table, 'name' | 'primaryKeys' | 'columns' | 'multiJoins'>,
    pks: readonly PkFilter[],
): { query: string; variables: Record<string, unknown>; links: Join[] } | null {
    const links = table.multiJoins ?? [];
    if (links.length === 0) return null;
    const selections = links.map((j, i) => {
        const field = j.fieldName ?? j.destinationTable;
        assertGraphQlName(field, 'dependent link field');
        return `link${i}: ${field}(limit: 1) { total }`;
    });
    const request = rowsByPkRequest(table, pks, selections.join(' '));
    return request ? { ...request, links } : null;
}

/**
 * Which cells of a page hold SQL NULL, for the columns the page read could not
 * tell: a large binary the grid does not select (H-37, every such cell said
 * "content"), and a JSON column, whose JSON `null` and SQL NULL both arrive as
 * null (H-34). One alias per column, `n<i>`, each the page's rows AND
 * `{<column>: {_null: true}}`, selecting the key columns. Null for a keyless
 * table, an empty page or no columns.
 */
export function buildNullProbeQuery(
    table: Pick<Table, 'name' | 'primaryKeys' | 'columns'>,
    pks: readonly PkFilter[],
    columns: readonly string[],
): { query: string; variables: Record<string, unknown>; columns: readonly string[] } | null {
    if (columns.length === 0) return null;
    const rows = rowsByPkFilter(table, pks);
    if (!rows) return null;
    const keys = table.primaryKeys ?? [];
    const selections = columns.map((column, i) => {
        assertGraphQlName(column, 'null probe column');
        return `n${i}: ${table.name}(filter: {and: [${rows.filterText}, {${column}: {_null: true}}]} limit: ${pks.length}) { data { ${keys.join(' ')} } }`;
    });
    return {
        query: `query NullProbe_${table.name}(${rows.params.join(', ')}) { ${selections.join(' ')} }`,
        variables: rows.variables,
        columns,
    };
}

function rowsByPkRequest(
    table: Pick<Table, 'name' | 'primaryKeys' | 'columns'>,
    pks: readonly PkFilter[],
    selection: string,
): { query: string; variables: Record<string, unknown> } | null {
    const rows = rowsByPkFilter(table, pks);
    if (!rows) return null;
    const query = `query GetRowsByPk_${table.name}(${rows.params.join(', ')}) { value: ${table.name}(filter: ${rows.filterText} limit: ${pks.length}) { data { ${selection} } } }`;
    return { query, variables: rows.variables };
}

/** `{or: [pkEq, ...]}` over `pks`, with its variable declarations and values. Null for a keyless table or no rows. */
function rowsByPkFilter(
    table: Pick<Table, 'name' | 'primaryKeys' | 'columns'>,
    pks: readonly PkFilter[],
): { params: string[]; variables: Record<string, unknown>; filterText: string } | null {
    assertGraphQlName(table.name, 'rows-by-pk table name');
    const keys = table.primaryKeys ?? [];
    if (keys.length === 0 || pks.length === 0) return null;
    for (const key of keys) assertGraphQlName(key, 'rows-by-pk key column');

    const columnByName = new Map((table.columns ?? []).map((c) => [c.name, c] as const));
    const params: string[] = [];
    const variables: Record<string, unknown> = {};
    const rowClauses: string[] = [];
    pks.forEach((pk, i) => {
        const clauses: string[] = [];
        for (const key of keys) {
            const gqlType = gqlTypeOf(columnByName.get(key));
            const varName = `pk${i}_${key}`;
            variables[varName] = coerceForGql(pk[key], gqlType);
            params.push(`$${varName}: ${gqlType}`);
            clauses.push(`{${key}: {_eq: $${varName}}}`);
        }
        rowClauses.push(clauses.length === 1 ? clauses[0] : `{and: [${clauses.join(', ')}]}`);
    });
    const filterText = rowClauses.length === 1 ? rowClauses[0] : `{or: [${rowClauses.join(', ')}]}`;
    return { params, variables, filterText };
}

/**
 * The columns a joined row is identified by: the destination's primary key, or
 * for a PK-less destination (a view) the relationship's own destination columns,
 * which exist on it by construction. Never a guessed `id`: selecting a column the
 * destination doesn't have fails the whole grid query ("Cannot query field 'id'
 * on type 'sensor_reading_stats'").
 */
export function joinKeyColumns(schema: Pick<SchemaContextValue, 'findTable'>, join: Join): string[] {
    const pks = schema.findTable(join.destinationTable)?.primaryKeys ?? [];
    return pks.length > 0 ? [...pks] : [...(join.destinationColumnNames ?? [])];
}

/**
 * The column a joined row is labelled by: the destination's server-picked
 * `labelColumn`, else its first key column ({@link joinKeyColumns}). Undefined
 * only when neither is known, and then callers select no label at all.
 */
export function joinLabelColumn(schema: Pick<SchemaContextValue, 'findTable'>, join: Join): string | undefined {
    const destination = schema.findTable(join.destinationTable);
    return (destination && labelColumnOf(destination)) || joinKeyColumns(schema, join).at(0);
}

/**
 * Grid multi-join cells only show a count badge and a preview list of up to 10
 * labels. Capping the nested fetch at 11 rows (10 preview + 1 to prove "more")
 * and reading the real count from the paged `total` avoids pulling every child
 * row for every parent row on the page — the dominant payload cost on parent
 * tables.
 */
const MULTIJOIN_PREVIEW_LIMIT = 11;

function buildMultiJoinFields(schema: SchemaContextValue, multiJoins: Join[]): string {
    return multiJoins
        .map((j) => {
            const labelCol = joinLabelColumn(schema, j);
            const fields = joinKeyColumns(schema, j);
            if (labelCol && !fields.includes(labelCol)) fields.push(labelCol);
            // Multi-joins return a paged type (`<table>_paged`), so the row
            // selection must live under `data {}` — selecting fields directly
            // fails server validation (FIELDS_ON_CORRECT_TYPE). `total` carries
            // the true count so the badge stays correct despite the row cap.
            const rows = fields.length > 0 ? ` data { ${fields.join(' ')} }` : '';
            return `${j.fieldName ?? j.destinationTable}(limit: ${MULTIJOIN_PREVIEW_LIMIT}) { total${rows} }`;
        })
        .join(' ');
}

/**
 * The standard paged grid query: `<table>(sort limit offset <filterClause>) {
 * total offset limit data { <fields> } }`. `param` is the extra variable
 * declarations (leading with `, ` when non-empty); `filterClause` is either an
 * empty string, a `filter: {...}` clause, or a flat FK `filter: {...}` — the
 * caller decides. Shared by the list, by-id, and flat-FK drill query builders.
 */
function queryEnvelope(
    table: Pick<Table, 'name' | 'graphQlName'>,
    param: string,
    filterClause: string,
    fields: string,
): string {
    return `query Get${table.name}($sort: [${table.graphQlName}SortEnum!], $limit: Int, $offset: Int ${param}) { ${table.name}(sort: $sort limit: $limit offset: $offset ${filterClause}) { total offset limit data {${fields}}}}`;
}

/**
 * Build the SELECT field list (scalar columns + single-join FK blocks) for a
 * table's grid, excluding heavy blob/long-text payloads. FK columns emit a
 * nested block anchored on the FIRST source column of a composite FK.
 */
function buildDataColumns(table: Table, schema: SchemaContextValue, tableSchema: Table): string {
    // For composite FKs, anchor the nested sub-query on the FIRST source column so
    // we only emit one FK block. The other member columns render as plain scalars
    // (their values still come back on the parent row — useful for rebuilding a
    // composite-eq filter on the destination later).
    const emittedJoinSources = new Set<string>();
    return table.columns
        .filter((x: Column) => (x as ColumnWithJoin)?.joinTable === undefined)
        // Exclude large binary columns from the grid SELECT: the grid only shows a
        // size badge for them, and the viewer fetches the real value on demand
        // (isDeferredGridColumn). Large text is selected, so a cell can show it and a
        // NULL reads as NULL. PK columns are always kept: they carry row identity and
        // drive links, and the row's version, which an edit of the row sends back.
        .filter((x: Column) => x.isPrimaryKey || x.isConcurrencyToken || !isDeferredGridColumn(x))
        .map((x: Column): ColumnWithJoin => {
            const joinTable = anchorJoinFor(tableSchema.singleJoins, x.name);
            if (!joinTable) return x;
            return {...x, joinTable, joinLabelColumn: joinLabelColumn(schema, joinTable)};
        })
        .map((x: ColumnWithJoin) => {
            if (x?.joinTable) {
                emittedJoinSources.add(x.name);
                const selection = singleJoinSelection(x.joinTable, schema.findTable(x.joinTable.destinationTable));
                // Nothing real to select on the destination: the scalar FK value alone.
                return selection ? `${x.name} ${selection}` : x.name;
            }
            return x.name;
        })
        .join(' ');
}

/**
 * The nested block that brings a foreign key's linked row into a row read, as
 * the grid selects it and as row-label.ts's joinedRowLabel reads it: the linked
 * key (`id: <col>` for a single-column key, every key column verbatim for a
 * composite one) and its label column as `label` when that is not a key column.
 * Every surface that shows a foreign key by its label (the grid, the form
 * runner's subforms) selects through here.
 */
export function singleJoinSelection(join: Join, joinSchema: Table | undefined): string | null {
    const schema = { findTable: (name: string) => (name === join.destinationTable ? joinSchema : undefined) };
    const destPks = joinKeyColumns(schema, join);
    // Nothing real to select on the destination: the caller selects the FK value alone.
    if (destPks.length === 0) return null;
    const labelCol = joinLabelColumn(schema, join);
    const labelField = labelCol && !destPks.includes(labelCol)
        ? ` label: ${labelCol}`
        : '';
    // Select by the RELATIONSHIP field, falling back to the destination
    // table name when the server sent no alias. A table with two foreign
    // keys to the same target has one field per key (billing_address,
    // shipping_address) and none named for the table, so asking by table
    // name fails the whole grid query with "Cannot query field
    // 'addresses' on type 'orders'". Same fallback the multi-join
    // selection already uses.
    const joinField = join.fieldName ?? join.destinationTable;
    if (destPks.length === 1) {
        // Single-PK destination — keep the legacy `id: <destCol>` alias
        // so cell renderers can read `joined.id` without composite awareness.
        return `${joinField} { id: ${destPks[0]}${labelField} }`;
    }
    // Composite-PK destination — emit every PK column verbatim so callers
    // can recompose a composite route via rowIdOf.
    return `${joinField} { ${destPks.join(' ')}${labelField} }`;
}

/**
 * MODEL B parent→child drill-down. Traverses the PARENT and selects the child
 * collection (paged) field; the server scopes child rows to this parent
 * (including any polymorphic discriminator), so the client only matches on the
 * parent PK. Simple single-column FKs instead query the child directly with a
 * flat FK filter. Returns null when no parent multi-join targets this child —
 * refusing to emit an unscoped query that would leak the whole table.
 */
function buildDrillQuery(
    table: Table,
    schema: SchemaContextValue,
    tableSchema: Table,
    dataColumns: string,
    allFields: string,
    own: Record<string, unknown> | undefined,
    id: string,
    filterTable?: string,
    filterColumn?: string,
    forExport = false,
): GridQueryRequest | null {
    const drill = resolveDrillDown(table, schema, filterTable, filterColumn);
    // The drill grid's OWN column filters (local state, never the main grid's
    // URL filters) narrow the child rows inside the parent scope, as `$filter`.
    const ownParam = own ? `, $filter: ${tableFilterTypeName(table)}` : '';
    const ownVariables = own ? { filter: own } : {};
    if (drill && canFlatFilterDrill(drill)) {
        // Simple single-column FK: query the child table directly with a flat
        // FK filter — a "parent grid with a filter applied" rather than MODEL
        // B's nested parent traversal. The grid's own table is the query root,
        // so paging/sort drive it natively and the response keeps the standard
        // `{ <table>: { data } }` shape (no unwrap). Only the FK predicate and
        // the drill grid's own column filters apply.
        const fkCol = drill.childJoin.destinationColumnNames[0];
        const parentPkType = getPkTypes(drill.parentTable)[0]?.gqlType ?? "Int";
        const param = `, $id: ${parentPkType}${ownParam}`;
        const flatFilter = `filter: ${withOwnFilter(`{ ${fkCol}: { _eq: $id } }`, own)}`;
        const flatMultiJoinFields = forExport ? '' : buildMultiJoinFields(
            schema,
            tableSchema.multiJoins.filter((join) => !sameJoin(join, drill.childJoin)),
        );
        const flatFields = flatMultiJoinFields ? `${dataColumns} ${flatMultiJoinFields}` : dataColumns;
        return {
            query: queryEnvelope(table, param, flatFilter, flatFields),
            variables: { ...buildPkEqVariables(id, drill.parentTable), ...ownVariables },
        };
    }
    if (drill) {
        // The child collection field takes the drill grid's own column filters;
        // the main grid's URL filters never reach a drill (see useDataTable).
        const childFilter = own ? ' filter: $filter' : '';
        const childField = `${drill.childField}(limit: $limit offset: $offset sort: $sort${childFilter}) { total offset limit data {${allFields}} }`;

        const parentPkTypes = getPkTypes(drill.parentTable);
        // A parent with NO declared key cannot be addressed by id. Guessing a
        // column called "id" built a filter against a column that may not exist,
        // and on a table that happens to have one it scopes the child grid by the
        // wrong column. Refuse, like the unresolvable-drill branch above.
        if (parentPkTypes.length === 0) return null;
        let param: string;
        let parentFilter: string;
        if (parentPkTypes.length === 1) {
            const parentPk = parentPkTypes[0].name;
            const parentPkType = parentPkTypes[0].gqlType;
            param = `, $id: ${parentPkType}`;
            parentFilter = `{ ${parentPk}: { _eq: $id}}`;
        } else {
            // Composite parent PK — one $pk_${name} variable per parent PK column,
            // bound by buildPkEqVariables through buildPkEqFilter.
            const declaration = pkEqDeclaration(drill.parentTable);
            param = `, ${declaration.params.join(', ')}`;
            parentFilter = declaration.filterText;
        }
        param += ownParam;
        return {
            query: `query Get${table.name}($sort: [${table.graphQlName}SortEnum!], $limit: Int, $offset: Int ${param}) { ${drill.parentTable.name}(filter: ${parentFilter}) { data { ${childField} } } }`,
            variables: { ...buildPkEqVariables(id, drill.parentTable), ...ownVariables },
        };
    }
    // A drill was explicitly requested (id + filterTable/filterColumn) but the
    // parent→child relationship could not be resolved — e.g. no parent multi-join
    // targets this child, or a polymorphic/ambiguous join declined to guess.
    // Falling through here previously emitted the UNFILTERED full-table query, so a
    // "children of parent X" panel showed every row and a select-all + delete hit
    // unrelated rows. Refuse to emit an unscoped query: return null so the caller
    // shows an empty "relationship unavailable" grid instead of leaking the table.
    return null;
}

/**
 * The row-identity clause (typed `$id`/`$pk_*` variables) narrowed by the
 * grid's own filters: `{and: [<key>, $filter]}`, or the key alone when no
 * filter applies.
 */
function withOwnFilter(keyClause: string, own: Record<string, unknown> | undefined): string {
    return own ? `{and: [${keyClause}, $filter]}` : keyClause;
}

/**
 * Single-record lookup keyed by the table's own primary key (composite-aware).
 */
function buildByIdQuery(table: Table, tableSchema: Table, allFields: string, own: Record<string, unknown> | undefined, id: string): GridQueryRequest | null {
    const pkTypes = getPkTypes(tableSchema);
    // Same refusal as the drill path: a keyless table has no by-id lookup, and
    // guessing a column named "id" produces a filter on a column that need not
    // exist. rowIdOf already emits `row-<index>` placeholders for such tables, so
    // no caller can supply a meaningful id here anyway.
    if (pkTypes.length === 0) return null;
    let param: string;
    let filterText: string;
    if (pkTypes.length === 1) {
        const pkType = getPkType(tableSchema);
        const primaryKey = pkTypes[0].name;
        param = `, $id: ${pkType}`;
        filterText = `{ ${primaryKey}: { _eq: $id}}`;
    } else {
        // Composite PK — one $pk_${name} variable per column, wrapped in and.
        const declaration = pkEqDeclaration(tableSchema);
        param = `, ${declaration.params.join(', ')}`;
        filterText = declaration.filterText;
    }
    // The grid's own column filters still apply on top of the key.
    if (own) param += `, $filter: ${tableFilterTypeName(table)}`;
    return {
        query: queryEnvelope(table, param, `filter: ${withOwnFilter(filterText, own)}`, allFields),
        variables: { ...buildPkEqVariables(id, table), ...(own ? { filter: own } : {}) },
    };
}

/**
 * Standard paged list query: the header filter and the per-column filters as
 * one `$filter` value ({@link gridFilterInput}).
 */
function buildListQuery(
    table: Table,
    filter: Record<string, unknown> | undefined,
    allFields: string,
): GridQueryRequest {
    if (!filter) return { query: queryEnvelope(table, '', '', allFields), variables: {} };
    return {
        query: queryEnvelope(table, `, $filter: ${tableFilterTypeName(table)}`, 'filter: $filter', allFields),
        variables: { filter },
    };
}

/**
 * Columns included in a full-data export: every column EXCEPT binary payloads
 * (non-PK), which have no useful CSV/JSON representation. Long-text columns ARE
 * included — export means the full data, not the grid's preview projection.
 * Single source of truth for export headers, fields, and the export query's
 * SELECT list so the three cannot drift.
 */
export function exportableColumns(table: Table): Column[] {
    return table.columns.filter((c) => c.isPrimaryKey || !isBinaryDbType(c.dbType));
}

/**
 * The header row of an export. CSV is read by people, so it carries the column
 * labels; JSON is read by programs, so its keys are the column names a query
 * returns (labels made "Customer Id" keys, and two columns with one label
 * collapsed into one key, UI-020).
 */
export function exportHeaders(columns: readonly Column[], format: 'csv' | 'json'): string[] {
    return columns.map((c) => (format === 'json' ? c.name : c.label ?? c.name));
}

export interface BuildQueryOptions {
    /**
     * `grid` (default): the on-screen projection — large values excluded, FK label
     * blocks and multi-join count/preview blocks included.
     * `export`: the full-data projection — every exportable scalar column (long
     * text included, binary excluded), and NO join/multi-join blocks: exports
     * project scalar fields only, so fetching label/preview blocks for every row
     * would be pure transfer waste.
     */
    fields?: 'grid' | 'export';
}

/**
 * A grid document and the variables it declares besides paging and sort
 * (`$sort`, `$limit`, `$offset`, which the caller owns): the row key
 * (`$id` / `$pk_*`) and the grid's filters as `$filter`.
 */
export interface GridQueryRequest {
    query: string;
    variables: Record<string, unknown>;
}

/**
 * The grid's request. Null when no document may be sent: no schema yet, a
 * filter that cannot be applied (the predicate would be narrower than the UI
 * shows), or a drill whose relationship cannot be resolved.
 */
export function buildQueryRequest(
    table: Table,
    schema: SchemaContextValue,
    filterString: string,
    columnFilters: ColumnFiltersState,
    id?: string,
    filterTable?: string,
    filterColumn?: string,
    options?: BuildQueryOptions,
): GridQueryRequest | null {
    if (!table || !schema?.data) return null;
    const tableSchema = schema.findTable(table.graphQlName);
    if (!tableSchema) return null;

    const forExport = options?.fields === 'export';
    const dataColumns = forExport
        ? exportableColumns(table).map((c) => c.name).join(' ')
        : buildDataColumns(table, schema, tableSchema);
    const multiJoinFields = forExport ? '' : buildMultiJoinFields(schema, tableSchema.multiJoins);
    const allFields = multiJoinFields ? `${dataColumns} ${multiJoinFields}` : dataColumns;

    // Refuse to emit a query whose predicate is narrower than the filters the UI
    // claims are active — that query returns rows the user believes are filtered
    // out, and select-all + Delete over it destroys the wrong rows. Same refusal
    // shape as the unresolvable-drill branch: null, and the caller reports it.
    // On a by-id or drill grid the filters narrow the rows inside its scope;
    // which grid reads the URL's quick search is the caller's to say.
    if (collectFilterErrors(table, filterString, columnFilters).length > 0) return null;
    const { filter } = gridFilterInput(table, filterString, columnFilters);

    if (id && (filterColumn || filterTable)) {
        return buildDrillQuery(table, schema, tableSchema, dataColumns, allFields, filter, id, filterTable, filterColumn, forExport);
    }

    if (id && !filterTable && !filterColumn) {
        return buildByIdQuery(table, tableSchema, allFields, filter, id);
    }

    return buildListQuery(table, filter, allFields);
}

/**
 * The scope of a grid opened by key, as a `TableFilter<T>Input` value, for a
 * reader that takes only a filter (Visualize). Undefined for an unscoped grid;
 * null when a root filter cannot express the scope (a composite or polymorphic
 * drill, which traverses the parent).
 */
export function scopeFilterInput(
    table: Table,
    schema: SchemaContextValue,
    id?: string,
    filterTable?: string,
    filterColumn?: string,
): Record<string, unknown> | null | undefined {
    if (!id) return undefined;
    if (filterTable || filterColumn) {
        const drill = resolveDrillDown(table, schema, filterTable, filterColumn);
        if (!drill || !canFlatFilterDrill(drill)) return null;
        return { [drill.childJoin.destinationColumnNames[0]]: { _eq: buildPkEqVariables(id, drill.parentTable).id } };
    }
    const keys = getPkTypes(table);
    if (keys.length === 0) return null;
    const variables = buildPkEqVariables(id, table);
    if (keys.length === 1) return { [keys[0].name]: { _eq: variables.id } };
    if (keys.some((key) => !(`pk_${key.name}` in variables))) return null;
    return { and: keys.map((key) => ({ [key.name]: { _eq: variables[`pk_${key.name}`] } })) };
}

/** The grid document alone; see {@link buildQueryRequest} for its variables. */
export function buildQuery(
    table: Table,
    schema: SchemaContextValue,
    filterString: string,
    columnFilters: ColumnFiltersState,
    id?: string,
    filterTable?: string,
    filterColumn?: string,
    options?: BuildQueryOptions,
): string | null {
    return buildQueryRequest(table, schema, filterString, columnFilters, id, filterTable, filterColumn, options)?.query ?? null;
}

export interface DrillDownTarget {
    /** The parent table whose row owns the child collection. */
    parentTable: Table;
    /** The child collection field name on the parent type. */
    childField: string;
    /** The parent multi-join that owns the child collection. Lets callers
     *  decide whether the drill can use a flat FK filter (simple single-column
     *  FK) or must keep the MODEL B parent traversal (composite/polymorphic). */
    childJoin: Join;
}

/**
 * A drill can render as a flat root-filtered child grid — `childTable(filter:
 * { fk: { _eq: $id } })`, i.e. a "parent grid with a filter applied" — only for
 * a simple single-column, non-polymorphic FK. Composite FKs have no single
 * filter column and polymorphic links need the server-injected discriminator;
 * both must keep MODEL B's parent traversal.
 */
export function canFlatFilterDrill({ parentTable, childJoin }: Pick<DrillDownTarget, 'parentTable' | 'childJoin'>): boolean {
    const source = childJoin.sourceColumnNames ?? [];
    return !isComposite(childJoin)
        && childJoin.isPolymorphic !== true
        && (childJoin.destinationColumnNames?.length ?? 0) === 1
        // The flat filter binds `$id` from the PARENT's key (buildPkEqVariables),
        // so the join must reference exactly that key: a composite parent key
        // yields pk_* variables and no `$id`, and a join to a non-key unique
        // column would compare the FK against the wrong value.
        && parentTable.primaryKeys.length === 1
        && source.length === 1
        && parentTable.primaryKeys.includes(source.at(0) ?? '');
}

function sameJoin(left: Join, right: Join): boolean {
    return (left.fieldName ?? left.destinationTable) === (right.fieldName ?? right.destinationTable)
        && left.destinationTable === right.destinationTable
        && (left.destinationColumnNames ?? []).join('\0') === (right.destinationColumnNames ?? []).join('\0')
        && (left.sourceColumnNames ?? []).join('\0') === (right.sourceColumnNames ?? []).join('\0');
}

/**
 * Resolve the parent table + child collection field for a parent→child
 * related-records drill-down. The child is `table`; the parent is `filterTable`
 * (or the destination of `table`'s single-join named `filterTable` when the
 * relationship is described from the child side). `filterColumn` (the child
 * destination column) disambiguates when the parent has several multi-joins to
 * the same child. Returns `null` when no parent multi-join targets the child —
 * the caller then falls back to the standard (non-traversal) query.
 */
export interface PagedResult {
    data: unknown[];
    total: number;
    offset: number;
    limit: number;
}

const EMPTY_PAGE: PagedResult = { data: [], total: 0, offset: 0, limit: 0 };

/**
 * Unwrap the nested paged child collection from a MODEL B drill-down response.
 *
 * The query shape is `{ <parentField>: { data: [ { <childField>: <paged> } ] } }`.
 * Returns the child's `{total,offset,limit,data}` page, or an empty page when the
 * parent row was not found (no children / unknown id).
 */
export function unwrapDrillDownPage(
    response: Record<string, unknown> | null | undefined,
    parentField: string,
    childField: string,
): PagedResult {
    const parent = response?.[parentField] as { data?: unknown[] } | undefined;
    const parentRow = parent?.data?.[0] as Record<string, unknown> | undefined;
    const page = parentRow?.[childField] as PagedResult | undefined;
    if (!page || !Array.isArray(page.data)) return EMPTY_PAGE;
    return page;
}

export function resolveDrillDown(
    table: Table,
    schema: SchemaContextValue,
    filterTable?: string,
    filterColumn?: string,
): DrillDownTarget | null {
    const parentName = filterTable
        ?? schema.findTable(table.graphQlName)?.singleJoins.find((j: Join) => j.destinationTable === filterColumn)?.destinationTable;
    if (!parentName) return null;
    const parentTable = schema.findTable(parentName);
    if (!parentTable) return null;
    const childJoin = resolveChildJoin(parentTable.multiJoins, table.graphQlName, filterColumn);
    if (!childJoin) return null;
    return { parentTable, childField: childFieldName(childJoin), childJoin };
}
