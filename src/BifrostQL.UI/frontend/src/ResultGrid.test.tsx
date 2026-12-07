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

vi.mock('@standardbeagle/edit-db', () => exportUtil);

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
