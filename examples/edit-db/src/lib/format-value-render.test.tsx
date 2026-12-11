import { describe, it, expect } from 'vitest';
import { render } from '@testing-library/react';
import { formatColumnValue } from './format-value';
import type { Column } from '../types/schema';

function col(partial: Partial<Column>): Column {
    return { name: 'c', paramType: '', dbType: '', metadata: {}, ...partial } as Column;
}

describe('formatColumnValue (render)', () => {
    const statusColumn = (partial: Partial<Column> = {}) => col({
        paramType: 'Int',
        dbType: 'int',
        enumValues: ['0', '1', '2', '3'],
        enumLabels: ['Active', 'Audit', 'Dropped', 'Pregnant'],
        ...partial,
    });

    it('shows the enum label for a numeric code, keeping the stored value in title', () => {
        const { container } = render(<>{formatColumnValue(2, statusColumn())}</>);
        const span = container.querySelector('span')!;
        expect(span.textContent).toBe('Dropped');
        expect(span.getAttribute('title')).toBe('2');
    });

    it('labels a code of 0, which is falsy but a real enum value', () => {
        const { container } = render(<>{formatColumnValue(0, statusColumn())}</>);
        expect(container.textContent).toBe('Active');
    });

    it('shows the raw value when labels do not line up with values', () => {
        const { container } = render(<>{formatColumnValue(1, statusColumn({ enumLabels: ['Active', 'Audit'] }))}</>);
        expect(container.textContent).toBe('1');
    });

    it('shows the raw value for a code outside the enum values', () => {
        const { container } = render(<>{formatColumnValue(9, statusColumn())}</>);
        expect(container.textContent).toBe('9');
    });

    it('renders a SQL Server datetime2 concisely with the exact value in title', () => {
        const { container } = render(
            <>{formatColumnValue('2026-05-11T22:17:47.7636626', col({ dbType: 'datetime2' }))}</>
        );
        const span = container.querySelector('span')!;
        // No raw ISO abomination in the visible text...
        expect(span.textContent).not.toContain('7636626');
        expect(span.textContent).not.toContain('T22');
        // ...but the exact value stays reachable on hover.
        expect(span.getAttribute('title')).toBeTruthy();
    });

    it('renders a plain string column unchanged (no formatting)', () => {
        const { container } = render(<>{formatColumnValue('hello', col({ dbType: 'nvarchar' }))}</>);
        expect(container.textContent).toBe('hello');
        expect(container.querySelector('span')).toBeNull();
    });

    it('renders a relative format with hover-to-exact title', () => {
        const { container } = render(
            <>{formatColumnValue('2026-05-11T22:17:47Z', col({ dbType: 'datetime2', metadata: { 'display-format': 'relative' } }))}</>
        );
        const span = container.querySelector('span')!;
        expect(span.getAttribute('title')).toBeTruthy();
        // Relative phrasing, not a raw timestamp.
        expect(span.textContent).toMatch(/ago|in |yesterday|last|next|month|week|day|hour/);
        expect(span.textContent).not.toContain('2026');
    });

    it('groups a number when display-format=number', () => {
        const { container } = render(
            <>{formatColumnValue(1234567, col({ paramType: 'Int', metadata: { 'display-format': 'number' } }))}</>
        );
        // grouping separator is locale-dependent; just assert it is no longer the bare digits
        expect(container.textContent).not.toBe('1234567');
        expect(container.textContent?.replace(/\D/g, '')).toBe('1234567');
    });

    it('groups a BigInt sent as a decimal string without rounding it', () => {
        const { container } = render(
            <>{formatColumnValue('9007199254740993', col({ paramType: 'BigInt', metadata: { 'display-format': 'number' } }))}</>
        );
        expect(container.textContent).not.toBe('9007199254740993');
        expect(container.textContent?.replace(/\D/g, '')).toBe('9007199254740993');
    });

    it('groups a Decimal sent as a decimal string without rounding it', () => {
        const { container } = render(
            <>{formatColumnValue('123456789012345678.25', col({ paramType: 'Decimal', metadata: { 'display-format': 'number' } }))}</>
        );
        expect(container.textContent).not.toBe('123456789012345678.25');
        expect(container.textContent?.replace(/\D/g, '')).toBe('12345678901234567825');
    });

    // Legacy money columns rendered the database's scale padding ("5000.0000").
    // Separators are locale-dependent, so the digits carry the assertion: the
    // padded fraction is gone, a non-zero sub-cent digit is kept, and a value
    // past Number's precision is not rounded. `display-format: raw` is the
    // control that the stored text is otherwise what reaches the cell.
    describe('exact numeric columns without a display-format', () => {
        const digits = (node: unknown) => render(<>{node as never}</>).container.textContent?.replace(/\D/g, '');
        const money = col({ paramType: 'Decimal!', dbType: 'money', precision: 19, scale: 4 });

        it('shows money to the cent, with the stored value as hover text', () => {
            const { container } = render(<>{formatColumnValue('5000.0000', money)}</>);
            expect(container.textContent).not.toBe('5000.0000');
            expect(container.textContent?.replace(/\D/g, '')).toBe('500000');
            expect(container.querySelector('span')!.getAttribute('title')).toBe('5000.0000');
        });

        it('keeps a non-zero digit past the cent rather than rounding it', () => {
            expect(digits(formatColumnValue('1.2345', money))).toBe('12345');
            expect(digits(formatColumnValue('1.2300', money))).toBe('123');
        });

        it('does not round a value past Number precision', () => {
            expect(digits(formatColumnValue('922337203685477.5807', money))).toBe('9223372036854775807');
        });

        it('trims a decimal column to its significant places, up to the cent', () => {
            const decimal4 = col({ paramType: 'Decimal', dbType: 'decimal', precision: 10, scale: 4 });
            const decimal0 = col({ paramType: 'Decimal', dbType: 'numeric(12,0)', precision: 12, scale: 0 });
            const decimal1 = col({ paramType: 'Decimal', dbType: 'decimal', precision: 5, scale: 1 });
            expect(digits(formatColumnValue('12.5000', decimal4))).toBe('1250');
            expect(digits(formatColumnValue('0.0625', decimal4))).toBe('00625');
            expect(digits(formatColumnValue('42', decimal0))).toBe('42');
            expect(digits(formatColumnValue('7.0', decimal1))).toBe('70');
        });

        it('shows the stored text when display-format is raw', () => {
            const raw = col({ paramType: 'Decimal!', dbType: 'money', scale: 4, metadata: { 'display-format': 'raw' } });
            expect(render(<>{formatColumnValue('5000.0000', raw)}</>).container.textContent).toBe('5000.0000');
        });
    });

    it('falls back to raw text for an unparseable date', () => {
        const { container } = render(<>{formatColumnValue('not-a-date', col({ dbType: 'datetime2' }))}</>);
        expect(container.textContent).toBe('not-a-date');
    });

    // H-29: the epoch and year 0001 are dates a row can hold. They read
    // "unset", so a real 0001-01-01 looked like no value at all.
    it.each([
        ['epoch, nullable DateTime', '1970-01-01T00:00:00Z', 'DateTime'],
        ['year 0001, NOT NULL DateTime', '0001-01-01T00:00:00', 'DateTime!'],
        ['year 0001, DateTimeOffset', '0001-01-01T00:00:00+00:00', 'DateTimeOffset'],
    ])('shows the stored %s as a date, not a placeholder', (_name, value, paramType) => {
        const { container } = render(<>{formatColumnValue(value, col({ paramType, dbType: 'datetime2' }))}</>);
        expect(container.textContent).not.toBe('unset');
        expect(container.textContent).toMatch(/\d/);
        expect(container.querySelector('span')!.getAttribute('title')).toMatch(/\d/);
    });

    it('formats real historical dates near the sentinels', () => {
        for (const value of ['1900-06-15T00:00:00Z', '1969-07-20T20:17:00Z', '1970-01-02T00:00:00Z']) {
            const { container } = render(<>{formatColumnValue(value, col({ paramType: 'DateTime' }))}</>);
            expect(container.textContent).not.toBe('unset');
            expect(container.textContent).not.toBe('');
        }
    });

    it('honors display-format on a nullable DateTime column the same as a NOT NULL one', () => {
        const now = new Date(Date.now() - 3 * 3600_000).toISOString();
        for (const paramType of ['DateTime', 'DateTime!']) {
            const { container } = render(<>{formatColumnValue(now, col({ paramType, metadata: { 'display-format': 'relative' } }))}</>);
            expect(container.textContent).toBe('3 hours ago');
        }
    });

    it.each([
        [true, 'true'],
        [false, 'false'],
    ])('renders boolean %s as a glyph with the value as hover and screen-reader text', (value, text) => {
        const { container } = render(<>{formatColumnValue(value, col({ paramType: 'Boolean!' }))}</>);
        const outer = container.firstElementChild!;
        expect(outer.getAttribute('title')).toBe(text);
        expect(outer.querySelector('svg')).not.toBeNull();
        expect(outer.querySelector('.sr-only')!.textContent).toBe(text);
    });

    it('renders a non-boolean value in a Boolean column raw, not as false', () => {
        const { container } = render(<>{formatColumnValue(2, col({ paramType: 'Boolean' }))}</>);
        expect(container.textContent).toBe('2');
        expect(container.querySelector('svg')).toBeNull();
    });
});

describe('formatColumnValue: binary values (T-06)', () => {
    // 43 bytes of a JPEG's head, base64 with "==" padding.
    const JPEG = '/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDA==';

    it.each(['varbinary', 'varbinary(max)', 'binary', 'image', 'bytea', 'blob', 'longblob', 'BLOB'])(
        'shows a %s value as its size, not its base64', (dbType) => {
            const { container } = render(<>{formatColumnValue(JPEG, col({ paramType: 'String', dbType }))}</>);
            expect(container.textContent).toBe('43 bytes');
            expect(container.querySelector('span')!.getAttribute('title')).toBe('Binary, 43 bytes');
        });

    it('control: a text column shows the same text as it is', () => {
        const { container } = render(<>{formatColumnValue(JPEG, col({ paramType: 'String', dbType: 'nvarchar' }))}</>);
        expect(container.textContent).toBe(JPEG);
    });

    it('a raw display-format still shows the stored text', () => {
        const { container } = render(<>{formatColumnValue(JPEG, col({ paramType: 'String', dbType: 'varbinary', metadata: { 'display-format': 'raw' } }))}</>);
        expect(container.textContent).toBe(JPEG);
    });

    // H-40: a rowversion read AAAAAAAAB9k= in the grid.
    it.each(['timestamp', 'rowversion'])('shows a SQL Server %s as 0x hex', (dbType) => {
        const { container } = render(<>{formatColumnValue('AAAAAAAAB9k=', col({ paramType: 'String!', dbType }))}</>);
        expect(container.textContent).toBe('0x00000000000007D9');
    });

    it('control: a MySQL timestamp is still a date-time', () => {
        const { container } = render(<>{formatColumnValue('2026-01-01T10:00:00', col({ paramType: 'DateTime', dbType: 'timestamp' }))}</>);
        expect(container.textContent).not.toMatch(/^0x/);
        expect(container.textContent).toContain('2026');
    });
});
