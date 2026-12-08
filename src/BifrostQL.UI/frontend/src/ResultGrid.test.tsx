// @vitest-environment jsdom
/**
 * The SQL console result block exposes CSV/JSON export wired to the SAME shared
 * util the edit-db grid uses (`@standardbeagle/edit-db`), not a second console-
 * local implementation. These tests pin that the buttons serialize the console's
 * in-memory columnar rows through that util and hand the result to its
 * downloader with the right filename + MIME.
 */
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';

const exportUtil = vi.hoisted(() => ({
    buildCsv: vi.fn(() => 'CSV_BYTES'),
    buildJson: vi.fn(() => 'JSON_BYTES'),
    downloadTextFile: vi.fn(),
    filenameFor: vi.fn((base: string, format: string) => `${base}-export.${format}`),
    mimeFor: vi.fn((format: string) =>
        format === 'csv' ? 'text/csv;charset=utf-8;' : 'application/json;charset=utf-8;',
    ),
}));

// The real cell formatter (the grid's), the export util stubbed.
vi.mock('@standardbeagle/edit-db', async (importOriginal) => ({
    ...(await importOriginal<Record<string, unknown>>()),
    ...exportUtil,
}));

import { ResultGrid } from './ResultGrid';

const columns = [
    { name: 'id', type: 'int' },
    { name: 'name', type: 'text' },
];
const rows = [
    [1, 'Ada'],
    [2, 'Grace'],
];

afterEach(() => {
    cleanup();
    vi.clearAllMocks();
});

describe('ResultGrid export', () => {
    it('serializes rows to CSV through the shared util and downloads them', () => {
        render(<ResultGrid columns={columns} rows={rows} />);
        fireEvent.click(screen.getByRole('button', { name: /export csv/i }));

        expect(exportUtil.buildCsv).toHaveBeenCalledWith(
            ['id', 'name'],
            rows,
            expect.objectContaining({ bom: true }),
        );
        expect(exportUtil.downloadTextFile).toHaveBeenCalledWith(
            'CSV_BYTES',
            'query-result-export.csv',
            expect.stringContaining('text/csv'),
        );
    });

    it('serializes rows to JSON through the shared util', () => {
        render(<ResultGrid columns={columns} rows={rows} />);
        fireEvent.click(screen.getByRole('button', { name: /export json/i }));

        expect(exportUtil.buildJson).toHaveBeenCalledWith(['id', 'name'], rows);
        expect(exportUtil.downloadTextFile).toHaveBeenCalledWith(
            'JSON_BYTES',
            'query-result-export.json',
            expect.stringContaining('application/json'),
        );
    });

    it('names unnamed columns positionally in the export header', () => {
        render(
            <ResultGrid
                columns={[{ name: '', type: 'int' }, { name: 'name', type: 'text' }]}
                rows={rows}
            />,
        );
        fireEvent.click(screen.getByRole('button', { name: /export csv/i }));
        expect(exportUtil.buildCsv).toHaveBeenCalledWith(
            ['col1', 'name'],
            rows,
            expect.objectContaining({ bom: true }),
        );
    });

    it('disables export when there are no rows', () => {
        render(<ResultGrid columns={columns} rows={[]} />);
        const btn = screen.getByRole('button', { name: /export csv/i }) as HTMLButtonElement;
        expect(btn.disabled).toBe(true);
    });
});

describe('ResultGrid cells', () => {
    // The desktop film's query builder listed totals as 575 and 1341 beside an
    // editor grid that reads 575.00 and 1,341.00.
    it('shows money columns as the editor grid does, and other columns as they are', () => {
        render(
            <ResultGrid
                columns={[{ name: 'OrderId', type: 'int' }, { name: 'Total', type: 'money' }, { name: 'Name', type: 'nvarchar' }]}
                rows={[[1, 575, 'Ashgrove School'], [8, 1341, '1341']]}
            />,
        );
        const cells = screen.getAllByRole('cell').map((c) => c.textContent);
        expect(cells).toEqual(['1', '575.00', 'Ashgrove School', '8', '1,341.00', '1341']);
    });
});

// R2-15: NULL printed as plain "NULL", the same as the string 'NULL'; dates
// read "2025-01-01T07:00:00" and booleans "true"/"false", unlike the grid.
describe('ResultGrid formats cells as the grid does', () => {
    it('marks NULL apart from the text NULL, and formats datetimes and booleans', () => {
        render(
            <ResultGrid
                columns={[{ name: 'note', type: 'nvarchar' }, { name: 'created_at', type: 'datetime2' }, { name: 'is_active', type: 'bit' }]}
                rows={[[null, '2025-01-01T07:00:00', true], ['NULL', '2025-03-04T15:30:00', false]]}
            />,
        );
        const [nullNote, created, active, textNull, , inactive] = screen.getAllByRole('cell');
        // Both read NULL; only the database NULL is the grid's muted placeholder.
        expect(nullNote.textContent).toBe('NULL');
        expect(textNull.textContent).toBe('NULL');
        expect(nullNote.querySelector('span.italic')).not.toBeNull();
        expect(textNull.querySelector('span.italic')).toBeNull();
        // The grid's date-time text, never the ISO instant.
        const expected = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' }).format(new Date('2025-01-01T07:00:00'));
        expect(created.textContent).toBe(expected);
        expect(created.textContent).not.toMatch(/T07:00/);
        // A check and a cross (with the value as screen-reader text), not bare words.
        expect(active.querySelector('svg')).not.toBeNull();
        expect(inactive.querySelector('svg')).not.toBeNull();
        expect(active.querySelector('.sr-only')?.textContent).toBe('true');
    });

    it('shows a JSON value as its JSON text', () => {
        render(<ResultGrid columns={[{ name: 'doc', type: 'jsonb' }]} rows={[[{ a: 1 }]]} />);
        expect(screen.getByRole('cell').textContent).toBe('{"a":1}');
    });
});

// UI-036/037: the scroller was unreachable from the keyboard, and a long text
// cell ran its row past every other column.
describe('ResultGrid reading', () => {
    it('is a named, focusable region so the keyboard can scroll it', () => {
        render(<ResultGrid columns={columns} rows={rows} />);
        const region = screen.getByRole('region', { name: 'Query results, 2 rows' });
        expect(region.tabIndex).toBe(0);
    });

    it('clips a long cell and keeps its full text in the tooltip', () => {
        const long = 'x'.repeat(300);
        render(<ResultGrid columns={columns} rows={[[1, long]]} />);
        const cell = screen.getByText(long);
        expect(cell.getAttribute('title')).toBe(long);
        expect(cell.style.textOverflow).toBe('ellipsis');
        expect(screen.getByText('1').getAttribute('title')).toBeNull();
    });
});
