import { Column, Table } from "../types/schema";
import { pkFilterFor, type PkFilter } from "./row-id";
import { coerceForGql } from "./fk";
import { validateRowValues } from "./field-validation";
import { isBinaryDbType, isJsonColumn } from "./content-detect";
import { isDateColumn } from "./date-input";
import { baseParamType, isBooleanScalar, isDecimalLiteral, isExactScalar, isIntegerScalar, isNumericScalar } from "./scalar-types";

// BigInt/Decimal exceed what a JS number holds exactly: coercing through +val /
// Number() silently rounds a large key and drops decimal precision. The read path
// (fk.ts / row-id.ts coerceForGql) passes them as strings, so the write path must
// too — otherwise an edited key targets the wrong row. Every OTHER numeric scalar
// is declared as a type that rejects a string and must arrive as a number; Short
// and Byte (smallint/tinyint) used to miss this list entirely and were written as
// strings their `Short!`/`Byte!` input rejects.
const isPlainNumeric = (paramType: string) => isNumericScalar(paramType) && !isExactScalar(paramType);

export function coerceNumericValue(value: unknown, paramType: string, columnName: string): number {
    const baseType = baseParamType(paramType);
    const wholeNumber = isIntegerScalar(paramType);
    if (typeof value === 'number') {
        if (Number.isFinite(value) && (!wholeNumber || Number.isInteger(value))) return value;
        throw new Error(`Invalid ${baseType} value for column '${columnName}'.`);
    }

    const text = String(value).trim();
    const valid = wholeNumber
        ? /^[+-]?\d+$/.test(text)
        : isDecimalLiteral(text);
    if (!valid) throw new Error(`Invalid ${baseType} value for column '${columnName}'.`);
    const parsed = Number(text);
    if (!Number.isFinite(parsed)) throw new Error(`Invalid ${baseType} value for column '${columnName}'.`);
    return parsed;
}

export interface ColumnJoin {
    column: Column;
}

/**
 * A NOT NULL column the database fills when an insert omits it: a DEFAULT, an
 * identity, a computed or auto-populated value. The server says so by
 * publishing `required: false` on a NOT NULL column. An insert form leaves
 * such a column out until the user gives it a value, so the column's DEFAULT
 * wins over any value the form would have to guess (an unchecked box is not
 * the `DEFAULT TRUE` the table declares).
 */
export function dbSuppliesInsertValue(column: Column): boolean {
    return !column.isNullable && column.required === false;
}

/**
 * Whether a form must refuse to save this field blank. An insert may leave a
 * column the database fills ({@link dbSuppliesInsertValue}) blank; an update
 * may not blank any NOT NULL column. The `required` metadata key makes any
 * column required. Every form (record dialog, form runner, subform) asks here.
 */
export function isFieldRequired(column: Column, isInsert: boolean): boolean {
    if (column.required === true) return true;
    return !column.isNullable && !(isInsert && dbSuppliesInsertValue(column));
}

/**
 * Coerces a form/grid detail object into a wire-ready mutation payload: numeric
 * columns become numbers, BigInt/Decimal stay strings (precision beyond 2^53),
 * booleans and JSON columns get their scalar shapes, empty values follow the
 * insert-vs-update semantics (omit so DB defaults apply vs null to clear), and —
 * for updates — the primary-key columns are overwritten from the resolved
 * <paramref>pkFilter</paramref> so a payload can never retarget another row.
 * Shared by the single-row hook and the bulk delta paths.
 */
export function coerceDetail(
    detail: Record<string, unknown>,
    editColumns: ColumnJoin[],
    idColumns: Column[],
    pkFilter: PkFilter | null,
    isInsert: boolean
): Record<string, unknown> {
    const coerced = { ...detail };
    for (const { column: col } of editColumns) {
        // A sparse update (only the changed fields, see changedFields) leaves
        // an absent column out: coercing it would write a NULL or false the
        // user never asked for over the stored value.
        if (!isInsert && !(col.name in coerced)) continue;
        // Explicit NULL (e.g. an FK/enum cleared via "(none)") — send null on
        // update to clear it, omit on insert so the DB default applies.
        if (coerced[col.name] === null) {
            coerced[col.name] = isInsert ? undefined : null;
            continue;
        }
        // A blank field over a column the database fills: leave it out of the
        // insert so the column's DEFAULT applies rather than ''.
        if (isInsert && coerced[col.name] === '' && dbSuppliesInsertValue(col)) {
            coerced[col.name] = undefined;
            continue;
        }
        if (isPlainNumeric(col.paramType)) {
            const val = coerced[col.name];
            // An empty field means "no value": on update clear it with null
            // rather than coercing "" to 0 (a silent, wrong data write); on
            // insert omit the column entirely (undefined) so an explicit null
            // doesn't bypass the column's DB default. null/undefined stay
            // undefined so inserts omit the column entirely.
            coerced[col.name] = val == null ? undefined
                : val === "" ? (isInsert ? undefined : null)
                : coerceNumericValue(val, col.paramType, col.name);
        }
        if (isExactScalar(col.paramType)) {
            const val = coerced[col.name];
            // Same empty-value semantics as numeric, but the value itself is
            // passed as a string to preserve precision beyond 2^53.
            coerced[col.name] = val == null ? undefined
                : val === "" ? (isInsert ? undefined : null)
                : String(val);
        }
        if (isBooleanScalar(col.paramType)) {
            const v = coerced[col.name];
            // Nullable booleans keep NULL rather than coercing an unset value to
            // false. On insert an unset value is omitted so the DB default applies,
            // for a NOT NULL column with a DEFAULT too (writing false over
            // `DEFAULT TRUE` was UI-002). Only a NOT NULL column with no default
            // reads an untouched checkbox as the false it shows. Any other value
            // takes the shared Boolean reading, which refuses 'no' rather than
            // writing its truthiness (`!!'false'` is true).
            if (v === null || v === undefined) {
                coerced[col.name] = isInsert
                    ? (col.isNullable || dbSuppliesInsertValue(col) ? undefined : false)
                    : (col.isNullable ? null : false);
            } else {
                coerced[col.name] = coerceForGql(v, col.paramType);
            }
        }
    }
    if (!isInsert && pkFilter) {
        for (const col of idColumns) {
            const raw = pkFilter[col.name];
            if (isPlainNumeric(col.paramType)) {
                coerced[col.name] = raw == null ? null : coerceNumericValue(raw, col.paramType, col.name);
            } else {
                // Strings — including BigInt/Decimal PKs, which must stay strings so
                // a key above 2^53 targets the exact row it was read from.
                coerced[col.name] = raw;
            }
        }
    }
    return coerced;
}

/**
 * The version a row's update carries (`tokenInput`), by the key in the given snapshot. It comes
 * from the read the user edited, never from the snapshot, which was read for the save.
 */
type VersionOf = (row: Record<string, unknown>) => Record<string, unknown>;

/**
 * Builds the `updated:` payload list for a bulk edit: for each FRESH row
 * snapshot, the shared change set alone, validated and coerced, with the
 * primary key taken from the snapshot itself (composite-safe), so a payload can
 * never retarget another row. An update is sparse on the server (`Update_<t>`
 * requires only the key): echoing the snapshot's other columns wrote back
 * whatever the read could not carry exactly (a jsonb `'null'` read as NULL was
 * written as SQL NULL, H-34) and reverted a concurrent writer's change. Throws
 * (never silently skips) when a row's key cannot be resolved or the change set
 * fails validation: a bulk edit either stages every selected row or none.
 */
export function buildBulkUpdatePayloads(
    table: Pick<Table, 'primaryKeys'>,
    writeColumns: Column[],
    idColumns: Column[],
    freshRows: readonly Record<string, unknown>[],
    changes: Record<string, unknown>,
    versionOf: VersionOf = () => ({}),
): Record<string, unknown>[] {
    const changed = writeColumns.filter((column) => column.name in changes);
    const editColumns: ColumnJoin[] = changed.map((column) => ({ column }));
    return freshRows.map((row) => {
        const pkFilter = pkFilterFor(row, table);
        if (!pkFilter) throw new Error('Cannot bulk edit: a selected row has no resolvable primary key.');
        const detail: Record<string, unknown> = {};
        for (const column of changed) detail[column.name] = changes[column.name];
        const validationErrors = validateRowValues(changed, detail);
        if (validationErrors.length > 0) throw new Error(validationErrors.join(' '));
        return { ...coerceDetail(detail, editColumns, idColumns, pkFilter, false), ...versionOf(row) };
    });
}

/**
 * Builds the `updated:` payload list for STAGED inline cell edits: each row
 * carries its OWN change map, and its payload is that map alone (validated and
 * coerced) plus the primary key from the fresh snapshot. No other column is
 * echoed, for the reason {@link buildBulkUpdatePayloads} gives. Throws — never
 * skips — when a fetched row has no staged changes or its changes fail
 * validation: Save all either stages every edited row or none.
 */
export function buildStagedUpdatePayloads(
    table: Pick<Table, 'primaryKeys'>,
    editableColumns: Column[],
    idColumns: Column[],
    freshRows: readonly Record<string, unknown>[],
    changesForRow: (row: Record<string, unknown>) => Record<string, unknown> | undefined,
    versionOf: VersionOf = () => ({}),
): Record<string, unknown>[] {
    return freshRows.map((row) => {
        const changes = changesForRow(row);
        if (!changes || Object.keys(changes).length === 0)
            throw new Error('Cannot save: a fetched row carries no staged changes.');
        const pkFilter = pkFilterFor(row, table);
        if (!pkFilter) throw new Error('Cannot save: an edited row has no resolvable primary key.');
        const writeColumns = editableColumns.filter((c) => c.name in changes);
        const detail: Record<string, unknown> = {};
        for (const column of writeColumns) detail[column.name] = changes[column.name];
        const validationErrors = validateRowValues(writeColumns, detail);
        if (validationErrors.length > 0) throw new Error(validationErrors.join(' '));
        return { ...coerceDetail(detail, writeColumns.map((column) => ({ column })), idColumns, pkFilter, false), ...versionOf(row) };
    });
}

/**
 * Whether a column is nullable text where '' and NULL are both real values, so
 * the form and the inline cell editor offer an explicit "Set NULL" control and
 * hold NULL as null rather than as ''. Dates (never ''), JSON and binary
 * content, enums and FK pickers (their own "(none)") are excluded.
 */
export function offersExplicitNull(column: Column): boolean {
    return column.isNullable
        && baseParamType(column.paramType) === 'String'
        && !isDateColumn(column)
        && !isJsonColumn(column)
        && !isBinaryDbType(column.dbType)
        && !(column.enumValues && column.enumValues.length > 0);
}

/**
 * Whether a cleared field means NULL: a nullable column whose input cannot hold
 * the empty string as a value of its own (numbers, dates, enums, foreign keys;
 * not nullable text, where '' is real, see {@link offersExplicitNull}, and not
 * booleans, which have no text). The inline cell editor offers "Set NULL" for
 * these too and stages a cleared one as null rather than '' (UI-010).
 */
export function blankMeansNull(column: Column): boolean {
    return column.isNullable && !offersExplicitNull(column) && !isBooleanScalar(column.paramType);
}

/**
 * The edit form shows NULL as an empty field wherever its input cannot hold
 * null (dates, numbers, JSON text), seeding it with ''. Saving an unrelated
 * field then sent '' over every NULL it had shown. Map that '' back to null for
 * a nullable column when the stored value was NULL (or absent, as on an
 * insert), and for any nullable date column (an empty string is never a date).
 *
 * Columns with an explicit NULL control ({@link offersExplicitNull}) are left
 * alone: the form seeds their NULL as null and "Set NULL" writes null, so a ''
 * there is text the user cleared, a real value.
 */
export function restoreBlankNulls(
    formValues: Record<string, unknown>,
    originalRow: Record<string, unknown>,
    columns: Column[],
): Record<string, unknown> {
    const out = { ...formValues };
    for (const column of columns) {
        if (!column.isNullable || out[column.name] !== '' || offersExplicitNull(column)) continue;
        const original = originalRow[column.name];
        if (original === null || original === undefined || isDateColumn(column)) out[column.name] = null;
    }
    return out;
}

/**
 * Whether a field still holds the value its form was seeded with. An update
 * neither sends nor judges such a field: the row may hold a value the form's
 * rules refuse (an empty NOT NULL text, a zero date read as NULL), and that
 * must not stop a save of another field.
 */
export function isUntouched(value: unknown, seeded: unknown): boolean {
    return value === seeded
        || (typeof value === 'object' && typeof seeded === 'object' && value !== null && seeded !== null
            && JSON.stringify(value) === JSON.stringify(seeded));
}

/**
 * The part of an update a form actually changed: each field whose form value
 * differs from the value the form was seeded with, taken from `detail` (the
 * payload after NULL and date restoration). An update is sparse on the server
 * (`Update_<t>` requires only the key), so an untouched field stays out of the
 * write and keeps whatever the row holds, including a value the form could
 * not show exactly (a jsonb `'null'` read as NULL, a datetimeoffset trimmed to
 * the minute). The key columns are added by {@link coerceDetail} from the
 * route, never from here.
 */
export function changedFields(
    detail: Record<string, unknown>,
    formValues: Record<string, unknown>,
    seeded: Record<string, unknown>,
): Record<string, unknown> {
    const out: Record<string, unknown> = {};
    for (const name of Object.keys(formValues)) {
        if (!isUntouched(formValues[name], seeded[name])) out[name] = detail[name];
    }
    return out;
}
