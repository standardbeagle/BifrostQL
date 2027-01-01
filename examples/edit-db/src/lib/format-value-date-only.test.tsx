import { afterAll, beforeAll, describe, expect, it, vi } from 'vitest';
import { render } from '@testing-library/react';
import type { Column } from '../types/schema';

// The formatters build their Intl objects at import, which fixes the time zone
// then: pin a UTC-negative zone first and import the module after.
const savedTz = process.env.TZ;
let formatColumnValue: typeof import('./format-value').formatColumnValue;

beforeAll(async () => {
    process.env.TZ = 'America/Los_Angeles';
    vi.resetModules();
    ({ formatColumnValue } = await import('./format-value'));
});

afterAll(() => {
    if (savedTz === undefined) delete process.env.TZ; else process.env.TZ = savedTz;
    vi.resetModules();
});

function dateColumn(): Column {
    return { name: 'd', paramType: 'DateTime', dbType: 'date', metadata: { 'display-format': 'date' } } as unknown as Column;
}

function shown(value: unknown): string {
    return render(<>{formatColumnValue(value, dateColumn())}</>).container.textContent ?? '';
}

describe('date-only values west of UTC', () => {
    it('shows the calendar day a date column sent, not the day before', () => {
        const expected = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeZone: 'UTC' }).format(Date.UTC(2026, 4, 11));
        expect(shown('2026-05-11')).toBe(expected);
    });

    // Typed filter text reaches the formatter: `new Date('2026-12')` is UTC midnight.
    it('shows a year or a year and month as written, not as a day', () => {
        expect(shown('2026-12')).toBe('2026-12');
        expect(shown('2026')).toBe('2026');
    });

    // H-29: a real 0001-01-01 or 1970-01-01 read "unset", hiding stored data.
    it('shows the epoch and year-0001 days as the dates they are', () => {
        const day = (y: number, m: number, d: number) => {
            const at = new Date(Date.UTC(2000, 0, 1));
            at.setUTCFullYear(y, m - 1, d);
            return new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeZone: 'UTC' }).format(at);
        };
        expect(shown('1970-01-01')).toBe(day(1970, 1, 1));
        expect(shown('0001-01-01')).toBe(day(1, 1, 1));
        expect(shown('1969-12-31')).toBe(day(1969, 12, 31));
    });
});
