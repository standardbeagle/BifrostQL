import type { Column, Table } from '../types/schema';
import { pkColumnsOf, type PkFilter } from './row-id';
import { isBooleanScalar, isDecimalLiteral, isIntegerScalar, isNumericScalar } from './scalar-types';

/** Typed key text checked per column, or the first refusal. */
export type RecordKeyResult =
    | { ok: true; pk: PkFilter }
    | { ok: false; column: Column; message: string };

/**
 * The key a person typed for "Go to record" (N-04), one text per primary-key
 * column, checked before any query: blank is refused (a key column has a
 * value), an integer column takes whole numbers only (`2.5` would otherwise
 * truncate to row 2), a numeric column a number, a boolean column true/false.
 * Values stay strings: a BigInt key keeps every digit, and the by-key filter
 * types each value from its column (`buildPkEqFilter`). Every column of a
 * composite key is required; none is guessed.
 */
export function parseRecordKey(table: Pick<Table, 'primaryKeys' | 'columns'>, texts: Record<string, string>): RecordKeyResult {
    const columns = pkColumnsOf(table);
    const pk: PkFilter = {};
    for (const column of columns) {
        const text = (texts[column.name] ?? '').trim();
        if (text === '') return { ok: false, column, message: `Enter ${column.label}.` };
        if (isIntegerScalar(column.paramType) && !/^[+-]?\d+$/.test(text)) {
            return { ok: false, column, message: `${column.label} is a whole number.` };
        }
        if (isNumericScalar(column.paramType) && !isDecimalLiteral(text)) {
            return { ok: false, column, message: `${column.label} is a number.` };
        }
        if (isBooleanScalar(column.paramType) && !/^(true|false|0|1)$/i.test(text)) {
            return { ok: false, column, message: `${column.label} is true or false.` };
        }
        pk[column.name] = text;
    }
    return { ok: true, pk };
}

/** "Post Id 42" or "Order Id 7, Line No 2": the key as a person reads it. */
export function describeRecordKey(table: Pick<Table, 'primaryKeys' | 'columns'>, pk: PkFilter): string {
    return pkColumnsOf(table).map((c) => `${c.label} ${String(pk[c.name])}`).join(', ');
}
