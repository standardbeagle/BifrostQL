import { describe, it, expect } from 'vitest';
import { validateRow } from '@bifrostql/react';
import { validateFieldValue, validateRowValues, columnRules, labelFieldMessage, fieldDisplayMessages, columnTextLength, browserLengthBounds } from './field-validation';
import type { Column } from '../types/schema';

function col(overrides: Partial<Column>): Column {
    return {
        name: 'f',
        label: 'Field',
        paramType: 'String',
        isNullable: true,
        ...overrides,
    } as Column;
}

/**
 * Parity table: edit-db's own checks (before, up to the move onto
 * `@bifrostql/react`'s validateField) against what the editor answers now.
 * Each row is one case from edit-db's or react's suite. `before` documents the
 * old answer; the test asserts `now`. A row with `before !== now` is a
 * deliberate change: the server's sentence (field name, trailing period)
 * replaces edit-db's label-based text, react refuses what the server refuses
 * (step, enum list, a pattern anchored as the server anchors it) and leaves to
 * the server what it cannot judge (a pattern JavaScript cannot compile).
 */
const PARITY: Array<{ case: string; column: Partial<Column>; value: unknown; required?: boolean; before: string | undefined; now: string | undefined }> = [
    { case: 'required, blank', column: {}, value: '', required: true, before: 'Field is required', now: 'f is required.' },
    { case: 'required, missing', column: {}, value: undefined, required: true, before: 'Field is required', now: 'f is required.' },
    { case: 'optional, blank skips the rules', column: { minLength: 5 }, value: '', before: undefined, now: undefined },
    { case: 'min length', column: { minLength: 3 }, value: 'ab', before: 'Field must be at least 3 characters', now: 'f must be at least 3 characters.' },
    { case: 'max length', column: { maxLength: 2 }, value: 'abc', before: 'Field must be at most 2 characters', now: 'f must be at most 2 characters.' },
    { case: 'pattern is anchored (substring match refused)', column: { pattern: '[0-9]{3}' }, value: 'abc123def', before: 'Field format is invalid', now: 'f is invalid.' },
    { case: 'pattern match', column: { pattern: '[0-9]{3}' }, value: '123', before: undefined, now: undefined },
    { case: 'patternMessage', column: { pattern: '[0-9]+', patternMessage: 'digits only' }, value: 'x', before: 'digits only', now: 'digits only' },
    { case: 'pattern starting with ^ is still wrapped, as the server wraps it', column: { pattern: '^[a-z]+' }, value: 'abc1', before: undefined, now: 'f is invalid.' },
    { case: 'pattern JavaScript cannot compile is left to the server', column: { pattern: '(' }, value: 'x', before: 'Field has an invalid validation pattern', now: undefined },
    { case: 'email', column: { inputType: 'email' }, value: 'not-an-email', before: 'Invalid email address', now: 'f must be a valid email address.' },
    { case: 'email without a dotted domain', column: { inputType: 'email' }, value: 'a@b', before: 'Invalid email address', now: 'f must be a valid email address.' },
    { case: 'email with a space', column: { inputType: 'email' }, value: 'a b@c.com', before: 'Invalid email address', now: 'f must be a valid email address.' },
    { case: 'email ok', column: { inputType: 'email' }, value: 'a@b.com', before: undefined, now: undefined },
    { case: 'url not http(s)', column: { inputType: 'url' }, value: 'ftp://example.com', before: 'Invalid URL', now: 'f must be a valid URL.' },
    { case: 'url ok', column: { inputType: 'url' }, value: 'https://example.com', before: undefined, now: undefined },
    { case: 'Int min', column: { paramType: 'Int', min: 1, max: 10 }, value: '0', before: 'Field must be at least 1', now: 'f must be at least 1.' },
    { case: 'Int max', column: { paramType: 'Int', min: 1, max: 10 }, value: '11', before: 'Field must be at most 10', now: 'f must be at most 10.' },
    { case: 'Int in range', column: { paramType: 'Int', min: 1, max: 10 }, value: '5', before: undefined, now: undefined },
    { case: 'Int fractional text', column: { paramType: 'Int' }, value: '1.5', before: 'Field must be a whole number', now: 'f must be a whole number.' },
    { case: 'Int fractional number', column: { paramType: 'Int' }, value: 1.5, before: 'Field must be a whole number', now: 'f must be a whole number.' },
    { case: 'Int 2.0', column: { paramType: 'Int' }, value: '2.0', before: undefined, now: undefined },
    { case: 'Int non-numeric text', column: { paramType: 'Int' }, value: 'abc', before: 'Field must be a number', now: 'f must be a whole number.' },
    { case: 'Float non-numeric text', column: { paramType: 'Float' }, value: 'abc', before: 'Field must be a number', now: 'f must be a number.' },
    { case: 'Float fractional', column: { paramType: 'Float' }, value: '1.5', before: undefined, now: undefined },
    { case: 'Float exponent text (sent as the number it parses to)', column: { paramType: 'Float' }, value: '1.25e2', before: undefined, now: undefined },
    { case: 'Int scalar range', column: { paramType: 'Int', dbType: 'int' }, value: 3000000000, before: 'Field must be between -2147483648 and 2147483647', now: 'f must be between -2147483648 and 2147483647.' },
    { case: 'Short scalar range', column: { paramType: 'Short', dbType: 'smallint' }, value: 40000, before: 'Field must be between -32768 and 32767', now: 'f must be between -32768 and 32767.' },
    { case: 'Byte scalar range', column: { paramType: 'Byte', dbType: 'tinyint' }, value: -1, before: 'Field must be between 0 and 255', now: 'f must be between 0 and 255.' },
    { case: 'BigInt past 64 bits, as text', column: { paramType: 'BigInt', dbType: 'bigint' }, value: '9223372036854775808', before: 'Field is out of range for a 64-bit integer', now: 'f must be between -9223372036854775808 and 9223372036854775807.' },
    { case: 'BigInt max, exact', column: { paramType: 'BigInt', dbType: 'bigint' }, value: '9223372036854775807', before: undefined, now: undefined },
    { case: 'BigInt fractional', column: { paramType: 'BigInt', dbType: 'bigint' }, value: '12.5', before: 'Field must be a whole number', now: 'f must be a whole number.' },
    { case: 'decimal integer-part overflow', column: { paramType: 'Decimal', dbType: 'decimal', precision: 5, scale: 2 }, value: '1234.5', before: 'Field must have at most 3 digits before the decimal point', now: 'f must have at most 3 digits before the decimal point.' },
    { case: 'decimal extra fraction rounds', column: { paramType: 'Decimal', dbType: 'decimal', precision: 5, scale: 2 }, value: '1.239', before: undefined, now: undefined },
    { case: 'unparseable datetime', column: { dbType: 'datetime' }, value: 'not-a-date', before: 'Field must be a valid date/time', now: 'f must be a valid date/time (ISO 8601).' },
    { case: 'datetime ok', column: { dbType: 'datetime' }, value: '2024-06-01T12:30:00', before: undefined, now: undefined },
    { case: 'unparseable date', column: { dbType: 'date' }, value: 'yesterday-ish', before: 'Field must be a valid date', now: 'f must be a valid date (ISO 8601).' },
    { case: 'unparseable time', column: { dbType: 'time' }, value: '25:99:99x', before: 'Field must be a valid time', now: 'f must be a valid time (ISO 8601).' },
    { case: 'time ok', column: { dbType: 'time' }, value: '12:30:00', before: undefined, now: undefined },
    { case: 'time with a day part (TimeSpan)', column: { dbType: 'time' }, value: '1.12:30', before: 'Field must be a valid time', now: undefined },
    { case: 'datetime before the engine floor', column: { dbType: 'datetime', min: '1753-01-01', max: '9999-12-31' }, value: '1700-01-01', before: 'Field must be on or after 1753-01-01', now: 'f must be on or after 1753-01-01.' },
    { case: 'timestamp past the engine ceiling', column: { dbType: 'timestamp', min: '1970-01-02', max: '2038-01-18' }, value: '2040-01-01', before: 'Field must be on or before 2038-01-18', now: 'f must be on or before 2038-01-18.' },
    { case: 'datetime with no window', column: { dbType: 'datetime2' }, value: '1700-01-01', before: undefined, now: undefined },
    { case: 'step (react only)', column: { paramType: 'Int', min: 0, step: 5 }, value: '7', before: undefined, now: 'f must be in increments of 5.' },
    { case: 'enum list (react only)', column: { enumValues: ['a', 'b'] }, value: 'c', before: undefined, now: 'f must be one of: a, b.' },
    { case: 'enum list, listed value', column: { enumValues: ['a', 'b'] }, value: 'b', before: undefined, now: undefined },
];

describe('validateFieldValue parity with the server sentence (react validateField)', () => {
    it.each(PARITY)('$case', ({ column, value, required, now }) => {
        expect(validateFieldValue(col(column), value, required ?? false)).toBe(now);
    });

    it('the table records every changed outcome on purpose', () => {
        const changed = PARITY.filter((row) => row.before !== row.now).map((row) => row.case);
        // Text-only changes (label -> field name, trailing period) plus these outcome changes.
        const outcomeChanges = PARITY.filter((row) => (row.before === undefined) !== (row.now === undefined)).map((row) => row.case);
        expect(outcomeChanges).toEqual([
            'pattern starting with ^ is still wrapped, as the server wraps it',
            'pattern JavaScript cannot compile is left to the server',
            'time with a day part (TimeSpan)',
            'step (react only)',
            'enum list (react only)',
        ]);
        expect(changed.length).toBeGreaterThan(outcomeChanges.length);
    });

    it('answers what react validateRow answers for the same column, so form and write gate agree', () => {
        for (const row of PARITY) {
            const column = col(row.column);
            const rules = { columns: [columnRules(column, row.required ?? false)] };
            // The editor sends Float text as a number; react judges what is sent.
            const sent = row.column.paramType === 'Float' && typeof row.value === 'string' && Number.isFinite(Number(row.value)) ? Number(row.value) : row.value;
            const fromReact = validateRow(rules, sent === undefined ? {} : { f: sent }, 'insert')[0]?.message;
            expect(validateFieldValue(column, row.value, row.required ?? false), row.case).toBe(fromReact);
        }
    });
});

describe('validateRowValues', () => {
    it('collects every failing present value and skips absent ones', () => {
        const columns = [
            col({ name: 'qty', label: 'Qty', paramType: 'Int', dbType: 'int' }),
            col({ name: 'when', label: 'When', paramType: 'String', dbType: 'datetime' }),
            col({ name: 'note', label: 'Note', maxLength: 5 }),
        ];
        const errors = validateRowValues(columns, {
            qty: 3000000000,
            when: 'not-a-date',
            // note absent — must not produce a required error (form policy, not ours)
        });
        expect(errors).toEqual([
            'qty must be between -2147483648 and 2147483647.',
            'when must be a valid date/time (ISO 8601).',
        ]);
    });

    it('skips blank values even on a required, enumerated column', () => {
        const columns = [col({ name: 'kind', isNullable: false, enumValues: ['a'] })];
        expect(validateRowValues(columns, { kind: '' })).toEqual([]);
    });

    it('returns empty for a clean payload', () => {
        const columns = [col({ name: 'qty', label: 'Qty', paramType: 'Int', dbType: 'int' })];
        expect(validateRowValues(columns, { qty: 7 })).toEqual([]);
    });
});

describe('labelFieldMessage / fieldDisplayMessages (R2-01)', () => {
    it('names the field by its label, only at the start of the sentence', () => {
        expect(labelFieldMessage('unit_price', 'Unit price', 'unit_price must be at least 0.')).toBe('Unit price must be at least 0.');
        expect(labelFieldMessage('name', 'Name', 'A record with this name already exists.')).toBe('A record with this name already exists.');
        expect(labelFieldMessage('name', 'Name', 'names is invalid.')).toBe('names is invalid.');
    });

    it('shows each message once', () => {
        expect(fieldDisplayMessages('name', 'Name', ['name is required.', 'name is required.', undefined]))
            .toEqual(['Name is required.']);
    });
});

// A-14: MySQL's VARCHAR(10) Course Code refused 'TooLong🌻🌻🌻' (ten characters)
// with a 13/10 counter and "must be at most 10 characters".
describe('length in the column unit', () => {
    const value = 'TooLong🌻🌻🌻';
    const code = (lengthUnit: Column['lengthUnit']) => col({ name: 'course_code', maxLength: 10, lengthUnit });

    it('accepts ten characters on a code-point column, as MySQL stores them', () => {
        expect(validateFieldValue(code('codePoints'), value, true)).toBeUndefined();
        expect(validateRowValues([code('codePoints')], { course_code: value })).toEqual([]);
        expect(validateFieldValue(code('codePoints'), `${value}!`, true)).toBe('course_code must be at most 10 characters.');
    });

    it('still refuses them on a SQL Server nvarchar(10), which counts UTF-16 units', () => {
        expect(validateFieldValue(code('utf16CodeUnits'), value, true)).toBe('course_code must be at most 10 characters.');
    });

    it('counts the counter in the same unit as the refusal', () => {
        expect(columnTextLength(code('codePoints'), value)).toBe(10);
        expect(columnTextLength(code('utf16CodeUnits'), value)).toBe(13);
        expect(columnTextLength(code('utf8Bytes'), value)).toBe(19);
        expect(columnTextLength(code(undefined), value)).toBe(13);
    });

    it("keeps only the input bounds the browser's UTF-16 count cannot get wrong", () => {
        const bounds = (lengthUnit: Column['lengthUnit']) => browserLengthBounds({ minLength: 2, maxLength: 10, lengthUnit });
        expect(bounds('codePoints')).toEqual({ minLength: 2, maxLength: undefined });
        expect(bounds('utf16CodeUnits')).toEqual({ minLength: 2, maxLength: 10 });
        expect(bounds('utf8Bytes')).toEqual({ minLength: undefined, maxLength: 10 });
        expect(bounds(undefined)).toEqual({ minLength: 2, maxLength: 10 });
    });
});
