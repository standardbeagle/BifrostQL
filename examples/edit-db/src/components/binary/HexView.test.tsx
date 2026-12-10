// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { blobUrlSource, bytesSource, totalFromContentRange } from './binary-source';
import { HEX_PAGE, HEX_ROW_PX, HexView, findAll, hexRows, parseNeedle } from './HexView';

afterEach(cleanup);

describe('hexRows', () => {
    it('lays out offset | 16 hex bytes | ASCII, with a short last row', () => {
        const bytes = new TextEncoder().encode('%PDF-1.4\n0123456789ABCDEFG');
        const rows = hexRows(bytes, 0x10);
        expect(rows).toHaveLength(2);
        expect(rows[0]).toEqual({
            offset: 0x10,
            offsetText: '00000010',
            hex: ['25', '50', '44', '46', '2d', '31', '2e', '34', '0a', '30', '31', '32', '33', '34', '35', '36'],
            ascii: '%PDF-1.4.0123456',
        });
        expect(rows[1].offsetText).toBe('00000020');
        expect(rows[1].hex).toHaveLength(10);
        expect(rows[1].ascii).toBe('789ABCDEFG');
    });

    it('renders control and high bytes as dots', () => {
        expect(hexRows(Uint8Array.from([0x00, 0x1f, 0x20, 0x7e, 0x7f, 0xff]))[0].ascii).toBe('.. ~..');
    });
});

describe('find', () => {
    it('parses hex in any common spelling, or text', () => {
        expect(Array.from(parseNeedle('ff d8', 'hex')!)).toEqual([0xff, 0xd8]);
        expect(Array.from(parseNeedle('0xFF,0xD8', 'hex')!)).toEqual([0xff, 0xd8]);
        expect(parseNeedle('fff', 'hex')).toBeNull();
        expect(parseNeedle('zz', 'hex')).toBeNull();
        expect(Array.from(parseNeedle('IE', 'text')!)).toEqual([0x49, 0x45]);
        expect(parseNeedle('', 'text')).toBeNull();
    });

    it('finds every occurrence, overlapping included', () => {
        expect(findAll(Uint8Array.from([1, 1, 1, 2]), Uint8Array.from([1, 1]))).toEqual([0, 1]);
    });
});

describe('sources', () => {
    it('reads the total from Content-Range', () => {
        expect(totalFromContentRange('bytes 0-65535/123456')).toBe(123456);
        expect(totalFromContentRange('bytes */0')).toBe(0);
        expect(totalFromContentRange(null)).toBeNull();
    });

    it('asks /_blob for exactly one 64 KiB range per page', async () => {
        const fetchImpl = vi.fn(async (_url: RequestInfo | URL, init?: RequestInit) => {
            expect((init!.headers as Record<string, string>).Range).toBe(`bytes=${HEX_PAGE}-${2 * HEX_PAGE - 1}`);
            return new Response(new Uint8Array(10), { status: 206, headers: { 'Content-Range': `bytes ${HEX_PAGE}-${HEX_PAGE + 9}/${HEX_PAGE + 10}` } });
        });
        const chunk = await blobUrlSource('/_blob/files/data?k.id=1', fetchImpl as typeof fetch).read(HEX_PAGE, HEX_PAGE);
        expect(chunk.total).toBe(HEX_PAGE + 10);
        expect(chunk.bytes).toHaveLength(10);
    });
});

describe('HexView', () => {
    it('loads 64 KiB, then the next page on request, and finds within the loaded bytes', async () => {
        const bytes = new Uint8Array(HEX_PAGE + 32);
        bytes.set([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a], 0);
        bytes.set([0xca, 0xfe], HEX_PAGE + 4);
        const source = bytesSource(bytes);
        const read = vi.spyOn(source, 'read');
        render(<HexView source={source} label="data of row 1" />);

        expect(await screen.findByText(/PNG image · 64\.0 KB/)).toBeTruthy();
        expect(read).toHaveBeenCalledWith(0, HEX_PAGE, expect.anything());

        fireEvent.change(screen.getByLabelText('Find in loaded bytes'), { target: { value: 'cafe' } });
        expect(screen.getByText('No match in the loaded bytes.')).toBeTruthy();

        fireEvent.click(screen.getByRole('button', { name: 'Load next 64 KiB' }));
        await waitFor(() => expect(read).toHaveBeenCalledWith(HEX_PAGE, HEX_PAGE, expect.anything()));
        expect(await screen.findByText(`Match 1 of 1 at offset 0x${(HEX_PAGE + 4).toString(16)}`)).toBeTruthy();
        expect(screen.queryByRole('button', { name: 'Load next 64 KiB' })).toBeNull();
        // The match's row, 4096 rows down, was scrolled into the rendered window: its bytes are lit.
        const lit = Array.from(screen.getByRole('region').querySelectorAll('span.bg-accent'), (s) => s.textContent!.trim());
        expect(lit).toEqual(['ca', 'fe']);
    });

    // A dump renders the rows in view, not one per 16 loaded bytes: at 1 MiB (65536 rows) the
    // old view put every row in the DOM, which froze the page and took seconds in a test.
    it('keeps a bounded window of rows in the DOM at 1 MiB, and scrolling to the end shows the last offset', async () => {
        const size = 1024 * 1024;
        const rowCount = size / 16;
        const source = bytesSource(new Uint8Array(size).map((_, i) => i & 0xff));
        render(<HexView source={source} label="data of row 1" />);
        const region = screen.getByRole('region', { name: 'Hex dump of data of row 1' });
        const status = region.closest('[data-testid="hex-view"]')!.querySelector('[role="status"]');
        const dataRows = () => Array.from(region.querySelectorAll('tbody:not([data-grid-spacer]) tr'));
        const bound = 100;
        expect(await screen.findByText(/64\.0 KB loaded/)).toBeTruthy();
        expect(dataRows().length).toBeLessThan(bound);

        for (let loaded = HEX_PAGE; loaded < size; loaded += HEX_PAGE) {
            fireEvent.click(screen.getByRole('button', { name: 'Load next 64 KiB' }));
            const next = loaded + HEX_PAGE;
            await waitFor(() => expect(status).toHaveTextContent(next < size ? `${(next / 1024).toFixed(1)} KB loaded` : /^unknown format · 1\.0 MB$/));
        }

        expect(within(region).getByRole('table')).toHaveAttribute('aria-rowcount', String(rowCount + 1));
        expect(dataRows().length).toBeGreaterThan(0);
        expect(dataRows().length).toBeLessThan(bound);
        expect(dataRows()[0]).toHaveTextContent('00000000');
        expect(dataRows()[0]).toHaveAttribute('aria-rowindex', '2');
        // The spacers keep the scroll height of every row.
        const spacerPx = Array.from(region.querySelectorAll<HTMLElement>('tr[data-grid-spacer]'), (tr) => parseInt(tr.style.height || '0', 10));
        expect(spacerPx.reduce((a, b) => a + b, 0) + dataRows().length * HEX_ROW_PX).toBe(rowCount * HEX_ROW_PX);

        // Scrolled to the bottom: the top of the rows sits a whole dump above the viewport.
        const top = region.querySelector<HTMLElement>('tbody[data-grid-spacer]')!;
        vi.spyOn(top, 'getBoundingClientRect').mockReturnValue(DOMRect.fromRect({ x: 0, y: -rowCount * HEX_ROW_PX, width: 600, height: 0 }));
        fireEvent.scroll(region);
        await waitFor(() => expect(dataRows().at(-1)).toHaveTextContent('000ffff0'));
        expect(dataRows().at(-1)).toHaveAttribute('aria-rowindex', String(rowCount + 1));
        expect(within(region).queryByText('00000000')).toBeNull();
        expect(dataRows().length).toBeLessThan(bound);
    });
});
