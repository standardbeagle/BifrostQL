import { describe, it, expect } from 'vitest';
import { render } from '@testing-library/react';
import { resultCellFormatter } from './format-value';

/**
 * R2-15: the SQL console printed NULL as plain "NULL" (the same as the string
 * 'NULL'), dates as "2025-01-01T07:00:00" and booleans as true/false, unlike
 * the grid. A raw result column is formatted by the grid's own formatter for
 * its driver type name.
 */
const show = (dbType: string, value: unknown) => render(<>{resultCellFormatter(dbType)(value)}</>).container;

describe('resultCellFormatter', () => {
    it('marks a NULL apart from the text NULL', () => {
        expect(show('nvarchar', null).querySelector('span.italic')?.textContent).toBe('NULL');
        const text = show('nvarchar', 'NULL');
        expect(text.textContent).toBe('NULL');
        expect(text.querySelector('span.italic')).toBeNull();
    });

    it('reads a datetime as the grid does, on each engine\'s type name', () => {
        const expected = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' }).format(new Date('2025-01-01T07:00:00'));
        for (const type of ['datetime2', 'DATETIME', 'timestamp without time zone']) {
            expect(show(type, '2025-01-01T07:00:00').textContent, type).toBe(expected);
        }
        // SQLite stores DATETIME text with a space.
        expect(show('DATETIME', '2025-01-01 07:00:00').textContent).toBe(expected);
    });

    it('draws a boolean as the grid\'s check or cross, SQLite\'s 0/1 included', () => {
        for (const [type, value, sr] of [['bit', true, 'true'], ['boolean', false, 'false'], ['BOOLEAN', 1, 'true'], ['BOOLEAN', 0, 'false']] as const) {
            const cell = show(type, value);
            expect(cell.querySelector('svg'), `${type} ${value}`).not.toBeNull();
            expect(cell.querySelector('.sr-only')?.textContent).toBe(sr);
        }
        // An integer column's 1 stays a number.
        expect(show('INTEGER', 1).textContent).toBe('1');
    });

    it('keeps money padding off, text as it is, and JSON as its text', () => {
        expect(show('money', '1341.0000').textContent).toBe('1,341.00');
        expect(show('text', 'Ashgrove').textContent).toBe('Ashgrove');
        expect(show('jsonb', { a: [1, 2] }).textContent).toBe('{"a":[1,2]}');
    });
});
