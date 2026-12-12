import { describe, it, expect, vi } from 'vitest';
import {
    formatCsvCell,
    buildCsv,
    buildJson,
    uniqueJsonKeys,
    exportAllRows,
    UTF8_BOM,
    type ExportPage,
} from './export';

describe('formatCsvCell', () => {
    it('leaves a plain value unquoted', () => {
        expect(formatCsvCell('abc')).toBe('abc');
        expect(formatCsvCell(42)).toBe('42');
        expect(formatCsvCell(true)).toBe('true');
    });

    it('emits NULL as an empty field but empty string as a quoted empty pair', () => {
        // NULL vs empty string must be distinguishable in the bytes: NULL -> nothing,
        // empty string -> "" (PostgreSQL CSV convention).
        expect(formatCsvCell(null)).toBe('');
        expect(formatCsvCell(undefined)).toBe('');
        expect(formatCsvCell('')).toBe('""');
    });

    it('quotes and escapes RFC4180 special characters', () => {
        expect(formatCsvCell('x,y')).toBe('"x,y"');
        expect(formatCsvCell('he said "hi"')).toBe('"he said ""hi"""');
        expect(formatCsvCell('line1\nline2')).toBe('"line1\nline2"');
        expect(formatCsvCell('a\r\nb')).toBe('"a\r\nb"');
    });

    it('neutralizes spreadsheet formula triggers (CWE-1236)', () => {
        // The grid export targets Excel (bom: true in useDataTable), and Excel
        // executes a cell whose text starts with =, +, -, @, tab, or CR as a
        // formula. Such cells get a leading apostrophe so they open as text.
        for (const hostile of ['=1+1', '+SUM(A1)', '-2+3', '@cmd', '\tcmd', '\rcmd']) {
            const cell = formatCsvCell(hostile);
            expect(cell.startsWith(hostile[0])).toBe(false);
            const unquoted =
                cell.startsWith('"') && cell.endsWith('"') ? cell.slice(1, -1) : cell;
            expect(unquoted).toBe(`'${hostile}`);
        }
        // Plain leading-dash text in numbers rendered from the number type is
        // real numeric data, not a string attack: left alone.
        expect(formatCsvCell(-5)).toBe('-5');
    });

    it('leaves a numeric literal sent as text alone', () => {
        // The server writes BigInt as a decimal string (a JSON number rounds past
        // 2^53) and exact decimals may arrive the same way, so a negative value
        // reaches the export as '-5', not -5. A bare numeric literal opens as that
        // number in Excel and runs nothing, so it must not be prefixed.
        expect(formatCsvCell('-5')).toBe('-5');
        expect(formatCsvCell('-9007199254740993')).toBe('-9007199254740993');
        expect(formatCsvCell('+12.50')).toBe('+12.50');
        expect(formatCsvCell('-1.5e3')).toBe('-1.5e3');
        // Anything past the literal is still a formula.
        for (const hostile of ['-5+cmd|\' /C calc\'!A0', '-1-1', '+1)', '-5 ']) {
            expect(formatCsvCell(hostile).replace(/^"/, '')).toMatch(/^'/);
        }
    });

    // A-13: a float NaN or infinity reaches the export as the server's text;
    // "-Infinity" got an apostrophe, so the file no longer held the value.
    it('leaves the non-finite float spellings alone', () => {
        expect(formatCsvCell('NaN')).toBe('NaN');
        expect(formatCsvCell('Infinity')).toBe('Infinity');
        expect(formatCsvCell('-Infinity')).toBe('-Infinity');
        // Only the exact spellings: anything after them is still a formula.
        expect(formatCsvCell('-Infinity+cmd')).toBe("'-Infinity+cmd");
        expect(formatCsvCell('+Infinity')).toBe("'+Infinity");
    });

    it('renders a bigint as its exact decimal string', () => {
        expect(formatCsvCell(9007199254740993n)).toBe('9007199254740993');
    });

    it('renders a Date as a stable ISO-8601 string', () => {
        expect(formatCsvCell(new Date('2026-07-14T12:34:56.000Z'))).toBe(
            '2026-07-14T12:34:56.000Z',
        );
    });
});

describe('buildCsv', () => {
    it('produces RFC4180-correct bytes for a comma/quote/newline/NULL/empty row', () => {
        const headers = ['a', 'b', 'c', 'd', 'e'];
        const rows = [['x,y', 'he said "hi"', 'line1\nline2', null, '']];
        const csv = buildCsv(headers, rows);
        // Header row then one data row, CRLF-separated per RFC4180.
        expect(csv).toBe(
            'a,b,c,d,e\r\n' +
                '"x,y","he said ""hi""","line1\nline2",,""',
        );
        // NULL (4th field) is a bare empty; empty string (5th) is "" — distinguishable.
        const dataLine = csv.split('\r\n')[1];
        expect(dataLine.endsWith(',,""')).toBe(true);
    });

    it('prepends the UTF-8 BOM (EF BB BF) as the first bytes when requested', () => {
        const csv = buildCsv(['a'], [['1']], { bom: true });
        expect(csv.startsWith(UTF8_BOM)).toBe(true);
        const bytes = new TextEncoder().encode(csv);
        expect([bytes[0], bytes[1], bytes[2]]).toEqual([0xef, 0xbb, 0xbf]);
    });

    it('omits the BOM by default', () => {
        const csv = buildCsv(['a'], [['1']]);
        const bytes = new TextEncoder().encode(csv);
        expect(bytes[0]).not.toBe(0xef);
    });
});

describe('buildJson', () => {
    it('round-trips a bigint PK without precision loss (exact, not Number-coerced)', () => {
        const json = buildJson(['id', 'name'], [[9007199254740993n, 'row']]);
        const parsed = JSON.parse(json) as { id: unknown; name: string }[];
        // bigint -> exact decimal string, never coerced through Number (which would
        // round 9007199254740993 -> ...992, losing the trailing 3).
        expect(parsed[0].id).toBe('9007199254740993');
        expect(typeof parsed[0].id).toBe('string');
        // Number-coercing would have dropped the final digit to 2.
        expect(String(parsed[0].id).endsWith('3')).toBe(true);
        expect(parsed[0].name).toBe('row');
    });

    it('preserves a numeric-string PK verbatim', () => {
        const json = buildJson(['id'], [['9007199254740993']]);
        expect(JSON.parse(json)[0].id).toBe('9007199254740993');
    });

    it('serializes dates in a stable ISO-8601 format', () => {
        const json = buildJson(['t'], [[new Date('2026-07-14T00:00:00.000Z')]]);
        expect(JSON.parse(json)[0].t).toBe('2026-07-14T00:00:00.000Z');
    });

    it('preserves NULL as JSON null (distinct from empty string)', () => {
        const json = buildJson(['a', 'b'], [[null, '']]);
        const parsed = JSON.parse(json)[0];
        expect(parsed.a).toBeNull();
        expect(parsed.b).toBe('');
    });

    // A-02: `select 1 as n, 2 as n` exported [{"n": 2}]: the second n
    // overwrote the first under the same key.
    it('keeps every value of a repeated column name under its own key', () => {
        const json = buildJson(['exact_id', 'n', 'n'], [['9007199254740993', 1, 2]]);
        expect(JSON.parse(json)).toEqual([{ exact_id: '9007199254740993', n: 1, n_2: 2 }]);
        const lines = buildJson(['id', 'id'], [[1, 2]], { mode: 'lines' });
        expect(JSON.parse(lines)).toEqual({ id: 1, id_2: 2 });
    });

    it('gives a repeated name a suffix no other column already uses', () => {
        // An explicit n_2 keeps its own name; the second n moves on to n_3.
        expect(uniqueJsonKeys(['n', 'n_2', 'n', 'n'])).toEqual(['n', 'n_2', 'n_3', 'n_4']);
        // An unnamed column named positionally (col2) beside an explicit col2.
        expect(uniqueJsonKeys(['col2', 'col2'])).toEqual(['col2', 'col2_2']);
        // Control: distinct names are unchanged.
        expect(uniqueJsonKeys(['a', 'b'])).toEqual(['a', 'b']);
    });

    it('emits one object per line in lines mode', () => {
        const json = buildJson(['a'], [[1], [2]], { mode: 'lines' });
        const lines = json.split('\n');
        expect(lines).toHaveLength(2);
        expect(JSON.parse(lines[0]).a).toBe(1);
        expect(JSON.parse(lines[1]).a).toBe(2);
    });
});

describe('exportAllRows', () => {
    // A fixture of `count` rows the fake fetcher pages through — stands in for the
    // server's filtered+sorted result set. Asserting rowCount === total proves the
    // export drained every matching row across pages, not just the visible page.
    function makeFetcher(count: number, pageSize: number) {
        const all = Array.from({ length: count }, (_, i) => [i, `name${i}`]);
        const fetchPage = vi.fn(
            async (offset: number, limit: number): Promise<ExportPage> => ({
                rows: all.slice(offset, offset + limit),
                total: count,
            }),
        );
        return { fetchPage, pageSize };
    }

    it('pages through every matching row across multiple pages (count === total)', async () => {
        const { fetchPage } = makeFetcher(250, 100);
        const result = await exportAllRows({
            headers: ['id', 'name'],
            format: 'csv',
            fetchPage,
            pageSize: 100,
        });
        expect(result.total).toBe(250);
        expect(result.rowCount).toBe(250);
        expect(result.truncated).toBe(false);
        // Proves it exceeded one page: 250/100 -> 3 fetches.
        expect(fetchPage.mock.calls.length).toBeGreaterThan(1);
        // The CSV carries all 250 data rows + 1 header row.
        expect(result.content.split('\r\n')).toHaveLength(251);
    });

    it('reports progress as pages arrive', async () => {
        const { fetchPage } = makeFetcher(250, 100);
        const progress: number[] = [];
        await exportAllRows({
            headers: ['id', 'name'],
            format: 'csv',
            fetchPage,
            pageSize: 100,
            onProgress: (fetched) => progress.push(fetched),
        });
        expect(progress[progress.length - 1]).toBe(250);
    });

    it('caps at rowCap and marks the result truncated', async () => {
        const { fetchPage } = makeFetcher(250, 100);
        const result = await exportAllRows({
            headers: ['id', 'name'],
            format: 'json',
            fetchPage,
            pageSize: 100,
            rowCap: 100,
        });
        expect(result.rowCount).toBe(100);
        expect(result.truncated).toBe(true);
    });

    it('rejects when the signal is already aborted, producing no content', async () => {
        const { fetchPage } = makeFetcher(250, 100);
        const controller = new AbortController();
        controller.abort();
        await expect(
            exportAllRows({
                headers: ['id', 'name'],
                format: 'csv',
                fetchPage,
                pageSize: 100,
                signal: controller.signal,
            }),
        ).rejects.toThrow();
        // Cancel before any page: the fetcher was never even called, so no partial
        // result could have been assembled or written.
        expect(fetchPage).not.toHaveBeenCalled();
    });

    it('carries the abort signal into fetchPage so the in-flight request can be cancelled', async () => {
        // Abort WHILE the first page request is in flight, then assert the
        // signal fetchPage RECEIVED is the aborted one. The loop-level
        // throwIfAborted cannot satisfy this: it only refuses the NEXT page —
        // without a third parameter on the seam the in-flight call holds no
        // signal at all (`received[0]` is `undefined`).
        const controller = new AbortController();
        const received: (AbortSignal | undefined)[] = [];
        const all = Array.from({ length: 300 }, (_, i) => [i]);
        const fetchPage = vi.fn(
            async (offset: number, limit: number, signal?: AbortSignal): Promise<ExportPage> => {
                received.push(signal);
                if (offset === 0) controller.abort();
                return { rows: all.slice(offset, offset + limit), total: 300 };
            },
        );
        await expect(
            exportAllRows({
                headers: ['id'],
                format: 'csv',
                fetchPage,
                pageSize: 100,
                signal: controller.signal,
            }),
        ).rejects.toThrow();
        expect(received.length).toBeGreaterThan(0);
        expect(received[0]).toBeDefined();
        expect(received[0]?.aborted).toBe(true);
    });

    it('stops paging when cancelled mid-export (no partial file is produced)', async () => {
        const controller = new AbortController();
        const all = Array.from({ length: 300 }, (_, i) => [i]);
        const fetchPage = vi.fn(
            async (offset: number, limit: number): Promise<ExportPage> => {
                // Abort after the first page is served; the loop must not assemble
                // and return a partial content string — it must throw so the caller
                // downloads nothing.
                if (offset >= 100) controller.abort();
                return { rows: all.slice(offset, offset + limit), total: 300 };
            },
        );
        await expect(
            exportAllRows({
                headers: ['id'],
                format: 'csv',
                fetchPage,
                pageSize: 100,
                signal: controller.signal,
            }),
        ).rejects.toThrow();
    });
});
