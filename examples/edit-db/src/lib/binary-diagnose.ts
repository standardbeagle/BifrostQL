/**
 * Why a binary value does not show as what it claims to be (spec G3). Pure: it reads only the
 * bytes it is given (the head, and the tail when the whole value is loaded) and the type the
 * column or a `mime_type` column claims, and answers in one sentence. The viewer always offers
 * Hex view and Download beside the sentence, whatever it says.
 */

export type BinaryFormat = 'png' | 'jpeg' | 'gif' | 'webp' | 'bmp' | 'pdf' | 'zip' | 'gzip' | 'unknown';

export interface FormatInfo {
    format: BinaryFormat;
    mime: string;
    label: string;
}

const FORMATS: Record<BinaryFormat, FormatInfo> = {
    png: { format: 'png', mime: 'image/png', label: 'PNG image' },
    jpeg: { format: 'jpeg', mime: 'image/jpeg', label: 'JPEG image' },
    gif: { format: 'gif', mime: 'image/gif', label: 'GIF image' },
    webp: { format: 'webp', mime: 'image/webp', label: 'WebP image' },
    bmp: { format: 'bmp', mime: 'image/bmp', label: 'BMP image' },
    pdf: { format: 'pdf', mime: 'application/pdf', label: 'PDF document' },
    zip: { format: 'zip', mime: 'application/zip', label: 'ZIP archive' },
    gzip: { format: 'gzip', mime: 'application/gzip', label: 'gzip file' },
    unknown: { format: 'unknown', mime: 'application/octet-stream', label: 'unknown format' },
};

const startsWith = (bytes: Uint8Array, ...magic: number[]) =>
    bytes.length >= magic.length && magic.every((b, i) => bytes[i] === b);
const ascii = (bytes: Uint8Array, from: number, to: number) =>
    String.fromCharCode(...bytes.subarray(from, Math.min(to, bytes.length)));

/** The format the first bytes say, from magic numbers only. */
export function detectFormat(head: Uint8Array): FormatInfo {
    if (startsWith(head, 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a)) return FORMATS.png;
    if (startsWith(head, 0xff, 0xd8, 0xff)) return FORMATS.jpeg;
    if (ascii(head, 0, 6) === 'GIF87a' || ascii(head, 0, 6) === 'GIF89a') return FORMATS.gif;
    if (ascii(head, 0, 4) === 'RIFF' && ascii(head, 8, 12) === 'WEBP') return FORMATS.webp;
    if (ascii(head, 0, 2) === 'BM' && head.length >= 14) return FORMATS.bmp;
    if (ascii(head, 0, 5) === '%PDF-') return FORMATS.pdf;
    if (startsWith(head, 0x50, 0x4b, 0x03, 0x04)) return FORMATS.zip;
    if (startsWith(head, 0x1f, 0x8b)) return FORMATS.gzip;
    return FORMATS.unknown;
}

/** The format a claimed type names ("image/jpeg", "JPG", "pdf"), or null when it names none we know. */
export function formatOfClaim(claim: string | null | undefined): BinaryFormat | null {
    if (!claim) return null;
    const c = claim.trim().toLowerCase();
    if (c.includes('png')) return 'png';
    if (c.includes('jpeg') || c.includes('jpg')) return 'jpeg';
    if (c.includes('gif')) return 'gif';
    if (c.includes('webp')) return 'webp';
    if (c.includes('bmp')) return 'bmp';
    if (c.includes('pdf')) return 'pdf';
    if (c.includes('zip') && !c.includes('gzip')) return 'zip';
    if (c.includes('gzip')) return 'gzip';
    return null;
}

/** Whether a whole value of this format ends where the format says it must; null when unknown. */
export function isComplete(format: BinaryFormat, tail: Uint8Array): boolean | null {
    const n = tail.length;
    switch (format) {
        case 'jpeg':
            // EOI marker FFD9; encoders may pad a few bytes after it.
            for (let i = n - 2; i >= Math.max(0, n - 16); i--) if (tail[i] === 0xff && tail[i + 1] === 0xd9) return true;
            return false;
        case 'png': {
            // The IEND chunk type, followed by its 4-byte CRC.
            const at = n - 8;
            return at >= 0 && ascii(tail, at, at + 4) === 'IEND';
        }
        case 'gif':
            for (let i = n - 1; i >= Math.max(0, n - 4); i--) if (tail[i] === 0x3b) return true;
            return false;
        case 'pdf':
            return ascii(tail, Math.max(0, n - 1024), n).includes('%%EOF');
        default:
            return null;
    }
}

export type DiagnosisKind = 'empty' | 'mislabelled' | 'truncated' | 'unknown' | 'undecodable';

export interface BinaryDiagnosis {
    kind: DiagnosisKind;
    /** The one-sentence explanation shown to the user. */
    sentence: string;
    detected: FormatInfo;
}

export interface DiagnoseInput {
    /** The first bytes (64 are plenty). */
    head: Uint8Array;
    /** The last bytes of the whole value, or null when only a part is loaded. */
    tail: Uint8Array | null;
    /** The value's total length in bytes. */
    length: number;
    /** The column's database type ("varbinary(max)", "bytea"). */
    columnType?: string | null;
    /** What a sibling mime/content-type column says ("image/jpeg"), if there is one. */
    claimedMime?: string | null;
}

const bytesText = (n: number) => (n === 1 ? '1 byte' : `${n.toLocaleString('en-US')} bytes`);

/**
 * Explains a value an image (or PDF) viewer could not show: zero length; magic bytes that
 * contradict the claimed type; a known format cut short (JPEG without FFD9, PNG without IEND,
 * GIF without its 0x3B trailer, PDF without %%EOF); or a format nobody recognises. Checked in
 * that order, so the first true reason wins.
 */
export function diagnoseBinary(input: DiagnoseInput): BinaryDiagnosis {
    const detected = detectFormat(input.head);
    if (input.length === 0)
        return { kind: 'empty', detected, sentence: 'The value is empty (0 bytes), so there is nothing to show.' };

    const claimed = formatOfClaim(input.claimedMime) ?? formatOfClaim(input.columnType);
    if (claimed && detected.format !== 'unknown' && claimed !== detected.format) {
        const source = formatOfClaim(input.claimedMime) ? `the mime type column says ${input.claimedMime}` : `the column type says ${input.columnType}`;
        return {
            kind: 'mislabelled',
            detected,
            sentence: `The bytes are a ${detected.label}, but ${source}.`,
        };
    }

    if (detected.format !== 'unknown' && input.tail) {
        const complete = isComplete(detected.format, input.tail);
        if (complete === false) {
            const missing: Partial<Record<BinaryFormat, string>> = {
                jpeg: 'the FFD9 end-of-image marker',
                png: 'the IEND chunk',
                gif: 'the 0x3B trailer',
                pdf: 'the %%EOF trailer',
            };
            return {
                kind: 'truncated',
                detected,
                sentence: `This ${detected.label} is cut short: its ${bytesText(input.length)} end without ${missing[detected.format]}.`,
            };
        }
    }

    if (detected.format === 'unknown') {
        const claimText = claimed ? ` It is labelled ${FORMATS[claimed].label}, but its first bytes do not match that format.` : '';
        return {
            kind: 'unknown',
            detected,
            sentence: `The first bytes match no known file format (${bytesText(input.length)}).${claimText}`.trim(),
        };
    }

    return {
        kind: 'undecodable',
        detected,
        sentence: `The bytes start like a ${detected.label} and look complete, but the viewer could not decode it; the data inside may be damaged.`,
    };
}

/** Decodes base64 (standard or URL-safe, padded or not) to bytes; throws on anything else. */
export function base64ToBytes(base64: string): Uint8Array {
    const normal = base64.replace(/\s+/g, '').replace(/-/g, '+').replace(/_/g, '/');
    const padded = normal + '='.repeat((4 - (normal.length % 4)) % 4);
    const binary = atob(padded);
    const out = new Uint8Array(binary.length);
    for (let i = 0; i < binary.length; i++) out[i] = binary.charCodeAt(i);
    return out;
}
