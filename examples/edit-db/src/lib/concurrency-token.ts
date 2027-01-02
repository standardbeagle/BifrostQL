import type { Column, Table } from '../types/schema';
import { coerceForGql } from './fk';

/** The table metadata pair naming the version column. */
const TOKEN_KEY = 'concurrency-token';

/** One row as a read returned it, by column name. */
export type ReadRow = Record<string, unknown>;

/**
 * The database name of a table's version column, or undefined. `_dbSchema` publishes the pair to
 * every caller who may read the column; an older server publishes it to admin callers only.
 */
export function tokenDbName(metadata: readonly { key: string; value: string }[]): string | undefined {
    return metadata.find((m) => m.key.toLowerCase() === TOKEN_KEY)?.value;
}

/** The table's version column: an update must send the value its row was read with. */
export function concurrencyTokenOf(table: Pick<Table, 'columns'>): Column | undefined {
    return table.columns.find((c) => c.isConcurrencyToken);
}

/** The version column as a selection to add to a row read that an update may follow; empty without one. */
export function tokenSelection(table: Pick<Table, 'columns'>): string[] {
    const token = concurrencyTokenOf(table);
    return token ? [token.name] : [];
}

/**
 * The version an update sends, from the row the user was shown and not from a read made for the
 * save, which would hide the change the check is there to find. A null version goes as null. A
 * row read without its version adds nothing, so the server refuses the update.
 */
export function tokenInput(table: Pick<Table, 'columns'>, read: ReadRow | undefined): Record<string, unknown> {
    const token = concurrencyTokenOf(table);
    if (!token || !read || read[token.name] === undefined) return {};
    return { [token.name]: coerceForGql(read[token.name], token.paramType) };
}

/** Whether two reads of one row hold the same version. */
export function sameVersion(table: Pick<Table, 'columns'>, a: ReadRow | undefined, b: ReadRow | undefined): boolean {
    const token = concurrencyTokenOf(table);
    if (!token) return true;
    const [x, y] = [a?.[token.name] ?? null, b?.[token.name] ?? null];
    return x === y || (x !== null && y !== null && String(x) === String(y));
}

/**
 * Whether a save was refused because the row changed since it was read. CONFLICT is also the code
 * of a duplicate key, whose own message names the field, and a host's fetcher may carry no more
 * than the message and the code, so the server's sentence tells the two apart.
 */
export function isStaleRowError(error: unknown): boolean {
    const errors = (error as { errors?: unknown } | null)?.errors;
    return Array.isArray(errors) && errors.some((e: { message?: unknown; extensions?: { code?: unknown } } | null) =>
        e?.extensions?.code === 'CONFLICT' && /concurrency token/i.test(String(e.message)));
}
