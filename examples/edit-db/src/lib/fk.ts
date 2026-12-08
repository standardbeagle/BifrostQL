import type { Column, Join, Table } from '../types/schema';
import { baseParamType, isExactScalar, isIntegerScalar } from './scalar-types';

export interface FkEqFilterResult {
    filterText: string;
    variables: Record<string, unknown>;
    params: string[];
}

/**
 * Coerce a raw cell/route value to the JS type matching a GraphQL scalar so the
 * variable payload agrees with its declared type (e.g. a Boolean FK is sent as
 * `true`, not `"true"`). Unparseable numerics are passed through untouched so
 * the server reports the real error instead of receiving `NaN`. A Boolean value
 * outside true/false/0/1 throws (see coerceBooleanForGql).
 */
export function coerceForGql(value: unknown, gqlType: string): unknown {
    if (value === null || value === undefined) return null;
    // BigInt/Decimal keep their digits: routed through a JS number they would round
    // (see isExactScalar). Every other numeric scalar is declared as a type that
    // rejects a string, so it must arrive as a number.
    if (isExactScalar(gqlType)) return String(value);
    if (isIntegerScalar(gqlType)) {
        const n = typeof value === 'number' ? value : Number(value);
        return Number.isFinite(n) ? Math.trunc(n) : value;
    }
    switch (baseParamType(gqlType)) {
        case 'Float': {
            const n = typeof value === 'number' ? value : Number(value);
            return Number.isFinite(n) ? n : value;
        }
        case 'Boolean':
            return coerceBooleanForGql(value);
        default:
            return String(value);
    }
}

/**
 * The one reading of a Boolean key/filter/write value: a boolean, 0/1, or their
 * string forms (route segments and URL filter values are strings, so "0" must be
 * false). Anything else is refused. A truthiness cast read 'no' as true and ''
 * as false, which turned an unreadable value into a confident, wrong target.
 */
function coerceBooleanForGql(value: unknown): boolean {
    if (typeof value === 'boolean') return value;
    if (value === 'true' || value === 1 || value === '1') return true;
    if (value === 'false' || value === 0 || value === '0') return false;
    throw new Error(`${describeValue(value)} is not a Boolean (expected true, false, 0 or 1).`);
}

function describeValue(value: unknown): string {
    if (typeof value === 'string') return `'${value}'`;
    try { return JSON.stringify(value) ?? String(value); } catch { return String(value); }
}

/** The base GraphQL scalar of a column (`paramType` minus non-null marker), defaulting to String. */
export function gqlTypeOf(column: Column | undefined): string {
    return column?.paramType?.replace('!', '') ?? 'String';
}

export function isFkMember(join: Join, columnName: string): boolean {
    return (join.sourceColumnNames ?? []).includes(columnName);
}

export function isComposite(join: Join): boolean {
    return (join.sourceColumnNames?.length ?? 0) > 1;
}

/**
 * The destination column paired POSITIONALLY with `columnName` on the source side
 * of `join`, or null when the pairing does not exist.
 *
 * Null is the whole point. The previous inline form was
 * `destinationColumnNames[indexOf(name)] ?? destinationColumnNames[0]`: `indexOf`
 * returns -1 for a column that is not part of the join, the indexed read is
 * `undefined`, and `??` then substituted the FIRST destination column — so an
 * unresolvable pairing silently produced a confident, wrong FK target instead of
 * an absent one. Callers must handle null by declining the FK behaviour, never by
 * guessing a column (see .claude/rules/composite-pk-compliance.md).
 */
export function fkDestinationColumnFor(join: Join, columnName: string): string | null {
    const index = (join.sourceColumnNames ?? []).indexOf(columnName);
    if (index < 0) return null;
    return (join.destinationColumnNames ?? [])[index] ?? null;
}

/**
 * The to-one join `columnName` anchors: the join whose FIRST source column it
 * is. The anchor column is the one the grid draws the join on (the linked
 * row's label, its link), selects the join under, and sorts by its label; a
 * composite FK's other members render as plain values. One definition, so the
 * three cannot disagree about which column shows (and sorts by) a label.
 */
export function anchorJoinFor(joins: readonly Join[] | undefined, columnName: string): Join | undefined {
    return (joins ?? []).find((j) => j.sourceColumnNames?.[0] === columnName);
}

export function findJoinBySource(joins: Join[], columnName: string): Join | undefined {
    return joins.find((j) => isFkMember(j, columnName));
}

/**
 * Build a `{_eq}`-per-column composite filter against the destination side of a join,
 * using values pulled from a source-side row. Single-column joins emit a single
 * `{col: {_eq: $var}}` clause; composite joins are wrapped in `{and: [...]}`.
 */
export function buildFkEqFilter(
    sourceRow: Record<string, unknown> | null | undefined,
    join: Join,
    destinationTable: Pick<Table, 'columns'> | undefined,
    varPrefix = 'fk',
): FkEqFilterResult | null {
    if (!sourceRow) return null;
    const sourceCols = join.sourceColumnNames ?? [];
    const destCols = join.destinationColumnNames ?? [];
    if (sourceCols.length === 0 || sourceCols.length !== destCols.length) return null;

    const columnByName = new Map((destinationTable?.columns ?? []).map((c) => [c.name, c] as const));
    const clauses: string[] = [];
    const variables: Record<string, unknown> = {};
    const params: string[] = [];

    for (let i = 0; i < sourceCols.length; i++) {
        const srcCol = sourceCols[i];
        const dstCol = destCols[i];
        if (!(srcCol in sourceRow)) return null;
        const gqlType = gqlTypeOf(columnByName.get(dstCol));
        const varName = `${varPrefix}_${dstCol}`;
        variables[varName] = coerceForGql(sourceRow[srcCol], gqlType);
        params.push(`$${varName}: ${gqlType}`);
        clauses.push(`{${dstCol}: {_eq: $${varName}}}`);
    }

    const filterText = clauses.length === 1 ? clauses[0] : `{and: [${clauses.join(', ')}]}`;
    return { filterText, variables, params };
}

/**
 * Extract source-side column values from a row into a plain `{col: value}` object.
 * Returns null if any source column is missing from the row, so callers can short-circuit.
 */
export function fkSourceValues(
    sourceRow: Record<string, unknown> | null | undefined,
    join: Join,
): Record<string, unknown> | null {
    if (!sourceRow) return null;
    const sourceCols = join.sourceColumnNames ?? [];
    if (sourceCols.length === 0) return null;
    const out: Record<string, unknown> = {};
    for (const c of sourceCols) {
        if (!(c in sourceRow)) return null;
        out[c] = sourceRow[c];
    }
    return out;
}
