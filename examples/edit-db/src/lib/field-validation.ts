import { textLength, validateField, type ColumnRules } from '@bifrostql/react';
import type { Column } from '../types/schema';

/**
 * Client-side field validation: `@bifrostql/react`'s `validateField`, which
 * mirrors the server's write-path validator (the same rules, and the same
 * sentence the server answers with, so a field shows before submit what the
 * server would say after it). The editor's schema `Column` is mapped to react's
 * `ColumnRules` here; this module keeps only the editor's policy on top:
 *
 *  - `required` is passed by the caller (forms use `!isNullable`), not read
 *    from the column, and a missing required value is refused;
 *  - a field returns its first refusal only;
 *  - the write gate (`validateRowValues`) skips absent and blank values.
 *
 * The parity table in field-validation.test.ts lists every case whose outcome
 * changed when this moved from edit-db's own checks onto react's.
 */

/** A bound or step as the server publishes it: decimal or ISO date text. */
function ruleText(value: number | string | undefined | null): string | null {
    return value === undefined || value === null ? null : String(value);
}

/** The editor's schema column as react's validation rules. */
export function columnRules(column: Column, required: boolean): ColumnRules {
    return {
        graphQlName: column.name,
        paramType: column.paramType,
        dbType: column.dbType,
        required,
        minLength: column.minLength ?? null,
        maxLength: column.maxLength ?? null,
        lengthUnit: column.lengthUnit ?? null,
        min: ruleText(column.min),
        max: ruleText(column.max),
        step: ruleText(column.step),
        pattern: column.pattern ?? null,
        patternMessage: column.patternMessage ?? null,
        precision: column.precision ?? null,
        scale: column.scale ?? null,
        enumValues: column.enumValues ?? null,
        inputType: column.inputType ?? null,
    };
}

/**
 * The text's length as the column's database counts it (`lengthUnit`): what a
 * character counter shows, so the counter and the length refusal agree. On a
 * MySQL VARCHAR(10), `TooLong🌻🌻🌻` is 10, not its 13 UTF-16 units.
 */
export function columnTextLength(column: Pick<Column, 'lengthUnit'>, text: string): number {
    return textLength(text, column.lengthUnit);
}

/**
 * The `minLength`/`maxLength` attributes an input can carry for the column.
 * The browser counts UTF-16 code units, so each bound is kept only where that
 * count can never refuse a value the column's own unit accepts: code points
 * never exceed UTF-16 units, which never exceed UTF-8 bytes. A code-point
 * column (MySQL, PostgreSQL, SQLite) drops `maxLength` (the browser would stop
 * the tenth emoji of a VARCHAR(10)); a UTF-8 byte column drops `minLength`.
 * Validation still enforces both, in the column's unit.
 */
export function browserLengthBounds(column: Pick<Column, 'lengthUnit' | 'minLength' | 'maxLength'>): { minLength?: number; maxLength?: number } {
    const unit = column.lengthUnit;
    return {
        minLength: unit === 'utf8Bytes' ? undefined : column.minLength ?? undefined,
        maxLength: unit === 'codePoints' ? undefined : column.maxLength ?? undefined,
    };
}

/**
 * The value as the editor will send it, where that differs from the text the
 * form holds: a Float field's text is sent as a JS number (coerceDetail), so
 * exponent notation (`1.25e2`) is judged as the 125 the server receives.
 */
function sentValue(column: Column, value: unknown): unknown {
    if (typeof value !== 'string' || column.paramType.replace('!', '') !== 'Float') return value;
    const text = value.trim();
    const number = Number(text);
    return text !== '' && Number.isFinite(number) ? number : value;
}

/**
 * Validates a single value against a column's schema constraints. Returns the
 * first refusal's message (the server's sentence), or undefined when valid.
 * `isRequired` is passed explicitly so callers keep their own required policy
 * (forms use !isNullable): a required field refuses a missing or blank value.
 */
export function validateFieldValue(
    column: Column,
    value: unknown,
    isRequired: boolean,
): string | undefined {
    // 'insert': a required field must be present, as a form's submit sends it.
    return validateField(columnRules(column, isRequired), sentValue(column, value), 'insert')[0]?.message;
}

/**
 * A field refusal as a form shows it: the server's sentence names the field by
 * its GraphQL name (`name is required.`), but the form shows the field's label
 * just above, so a leading name becomes the label (`Name is required.`). A
 * message that does not start with the name (a pattern's own message, a
 * duplicate-key sentence) is shown as it is.
 */
export function labelFieldMessage(name: string, label: string, message: string): string {
    if (!label || label === name || !message.startsWith(`${name} `)) return message;
    return `${label}${message.slice(name.length)}`;
}

/**
 * The messages a field shows, once each, labelled. TanStack Form keeps one
 * error per validation event (blur, submit, server), and the same rule
 * failing on blur and again on submit would otherwise print twice.
 */
export function fieldDisplayMessages(name: string, label: string, errors: readonly unknown[]): string[] {
    const seen = new Set<string>();
    for (const error of errors) {
        if (error === undefined || error === null || error === '') continue;
        seen.add(labelFieldMessage(name, label, String(error)));
    }
    return [...seen];
}

/**
 * Validates every value PRESENT in a mutation payload against its column's
 * schema rules — the pre-send gate the mutation hooks run so EVERY write path
 * (forms, programmatic callers, future surfaces) is checked, not only fields a
 * form happened to attach validators to. Absent/cleared values are skipped:
 * required-ness is form policy (a NOT NULL column with a DB default is legal to
 * omit on insert), and this gate must never refuse what the server accepts.
 * Returns each failing column's first refusal, or an empty array when the
 * payload is clean.
 */
export function validateRowValues(
    columns: readonly Column[],
    detail: Record<string, unknown>,
): string[] {
    const errors: string[] = [];
    for (const column of columns) {
        const value = detail[column.name];
        if (value === undefined || value === null || value === '') continue;
        const error = validateFieldValue(column, value, false);
        if (error) errors.push(error);
    }
    return errors;
}
