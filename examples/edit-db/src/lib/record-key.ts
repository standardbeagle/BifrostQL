import { integerRange } from '@bifrostql/react';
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
 * truncate to row 2) within its scalar's range, a numeric column a number, a
 * boolean column true/false.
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
        // The column's scalar range (a smallint Term is a Short: -32768 to 32767).
        // Past it the server refuses the query variable itself, before any row is
        // looked for, with a conversion error that names the GraphQL variable.
        const range = integerRange(column.paramType);
        if (range) {
            const value = BigInt(text.replace(/^\+/, ''));
            if (value < range.min || value > range.max) {
                return { ok: false, column, message: `${column.label} must be between ${range.min} and ${range.max}.` };
            }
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

/**
 * The dialog's sentence for a lookup that failed. The server's own text is
 * never shown: a refused query variable reads `Variable '$pk_term' is
 * invalid. Unable to convert '99999' to 'Short'`, which names GraphQL
 * internals. A refusal that names a key variable (`$pk_<column>`) is put on
 * that column; anything else says the lookup failed. parseRecordKey checks the
 * scalar ranges first, so this is the backstop, not the usual path.
 */
export function lookupFailure(error: unknown, columns: readonly Column[]): { column?: string; message: string } {
    const errors = (error as { errors?: unknown })?.errors;
    const texts = Array.isArray(errors)
        ? errors.map((entry) => String((entry as { message?: unknown })?.message ?? ''))
        : [];
    for (const text of texts) {
        const variable = /Variable '\$pk_([A-Za-z_][A-Za-z0-9_]*)'/.exec(text)?.[1];
        const column = variable === undefined ? undefined : columns.find((c) => c.name === variable);
        if (column) return { column: column.name, message: `${column.label} is not a value this key can hold.` };
    }
    return {
        message: texts.length > 0
            ? 'Could not look the row up: the server refused the request.'
            : 'Could not look the row up. Check the connection and try again.',
    };
}
