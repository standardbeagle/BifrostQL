// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { blobUrlSource, bytesSource, totalFromContentRange } from './binary-source';
import { HEX_PAGE, HexView, findAll, hexRows, parseNeedle } from './HexView';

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
    });
});
