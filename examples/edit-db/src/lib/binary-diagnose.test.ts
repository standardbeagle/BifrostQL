import { describe, expect, it } from 'vitest';
import { base64ToBytes, detectFormat, diagnoseBinary, formatOfClaim, isComplete } from './binary-diagnose';

const hex = (h: string) => Uint8Array.from(h.match(/../g)!.map((b) => parseInt(b, 16)));
const text = (s: string) => new TextEncoder().encode(s);

// Committed samples (the same bytes DataToolsSeed puts in the integration fixture's files table).
const PNG = hex('89504E470D0A1A0A0000000D49484452000000010000000108060000001F15C4890000000D4944415478DA63F8CFC0F01F0005000201A3E0D9C50000000049454E44AE426082');
const JPEG_TRUNCATED = hex('FFD8FFE000104A46494600010100000100010000FFDB004300080606070605080707070909080A0C140D0C0B0B0C1912130F');
const JPEG_COMPLETE = hex('FFD8FFE000104A464946000101FFD9');
const GIF_TRUNCATED = text('GIF89a\x01\x00\x01\x00');
const GIF_COMPLETE = text('GIF89a\x01\x00\x01\x00;');
const PDF = text('%PDF-1.4\n1 0 obj<<>>endobj\ntrailer<<>>\n%%EOF\n');
const PDF_TRUNCATED = text('%PDF-1.4\n1 0 obj<<>>endobj\n');

const diagnose = (bytes: Uint8Array, claims: { columnType?: string; claimedMime?: string } = {}) =>
    diagnoseBinary({ head: bytes.subarray(0, 64), tail: bytes, length: bytes.length, ...claims });

describe('detectFormat', () => {
    it('reads the magic bytes of each known format', () => {
        expect(detectFormat(PNG).format).toBe('png');
        expect(detectFormat(JPEG_TRUNCATED).format).toBe('jpeg');
        expect(detectFormat(GIF_COMPLETE).format).toBe('gif');
        expect(detectFormat(PDF).format).toBe('pdf');
        expect(detectFormat(text('RIFF\0\0\0\0WEBPVP8 ')).format).toBe('webp');
        expect(detectFormat(hex('504B0304')).format).toBe('zip');
        expect(detectFormat(text('hello')).format).toBe('unknown');
        expect(detectFormat(new Uint8Array(0)).format).toBe('unknown');
    });
});

describe('isComplete', () => {
    it('finds each format’s end marker and misses it when cut', () => {
        expect(isComplete('png', PNG)).toBe(true);
        expect(isComplete('png', PNG.subarray(0, PNG.length - 12))).toBe(false);
        expect(isComplete('jpeg', JPEG_COMPLETE)).toBe(true);
        expect(isComplete('jpeg', JPEG_TRUNCATED)).toBe(false);
        expect(isComplete('gif', GIF_COMPLETE)).toBe(true);
        expect(isComplete('gif', GIF_TRUNCATED)).toBe(false);
        expect(isComplete('pdf', PDF)).toBe(true);
        expect(isComplete('pdf', PDF_TRUNCATED)).toBe(false);
        expect(isComplete('zip', PDF)).toBeNull();
    });
});

describe('diagnoseBinary', () => {
    it('zero length', () => {
        const d = diagnoseBinary({ head: new Uint8Array(0), tail: new Uint8Array(0), length: 0 });
        expect(d.kind).toBe('empty');
        expect(d.sentence).toBe('The value is empty (0 bytes), so there is nothing to show.');
    });

    it('mislabelled by the mime column, and by the column type', () => {
        const byMime = diagnose(PNG, { claimedMime: 'image/jpeg' });
        expect(byMime.kind).toBe('mislabelled');
        expect(byMime.sentence).toBe('The bytes are a PNG image, but the mime type column says image/jpeg.');
        const byType = diagnose(PDF, { columnType: 'png_blob' });
        expect(byType.kind).toBe('mislabelled');
        expect(byType.sentence).toBe('The bytes are a PDF document, but the column type says png_blob.');
    });

    it('a matching label is not a mislabel', () => {
        expect(diagnose(PNG, { claimedMime: 'image/png', columnType: 'varbinary(max)' }).kind).toBe('undecodable');
    });

    it('truncated JPEG, GIF and PDF name the missing marker', () => {
        expect(diagnose(JPEG_TRUNCATED, { claimedMime: 'image/jpeg' })).toMatchObject({
            kind: 'truncated',
            sentence: `This JPEG image is cut short: its ${JPEG_TRUNCATED.length} bytes end without the FFD9 end-of-image marker.`,
        });
        expect(diagnose(GIF_TRUNCATED).sentence).toContain('without the 0x3B trailer');
        expect(diagnose(PDF_TRUNCATED).sentence).toContain('without the %%EOF trailer');
        expect(diagnose(PNG.subarray(0, 40)).sentence).toContain('without the IEND chunk');
    });

    it('a partial load (no tail) never claims truncation', () => {
        const d = diagnoseBinary({ head: JPEG_TRUNCATED, tail: null, length: 1_000_000 });
        expect(d.kind).toBe('undecodable');
    });

    it('unknown format, with and without a claim', () => {
        expect(diagnose(text('just some text')).sentence).toBe('The first bytes match no known file format (14 bytes).');
        expect(diagnose(text('just some text'), { claimedMime: 'image/png' }).sentence)
            .toBe('The first bytes match no known file format (14 bytes). It is labelled PNG image, but its first bytes do not match that format.');
    });
});

describe('formatOfClaim and base64ToBytes', () => {
    it('reads common claims', () => {
        expect(formatOfClaim('image/JPG')).toBe('jpeg');
        expect(formatOfClaim('application/x-gzip')).toBe('gzip');
        expect(formatOfClaim('varbinary(max)')).toBeNull();
        expect(formatOfClaim(null)).toBeNull();
    });

    it('decodes standard, URL-safe and unpadded base64, and refuses garbage', () => {
        expect(Array.from(base64ToBytes('/9j/'))).toEqual([0xff, 0xd8, 0xff]);
        expect(Array.from(base64ToBytes('_9j_'))).toEqual([0xff, 0xd8, 0xff]);
        expect(Array.from(base64ToBytes('AQ'))).toEqual([1]);
        expect(() => base64ToBytes('not base64!')).toThrow();
    });
});
