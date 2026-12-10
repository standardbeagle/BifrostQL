import { base64ToBytes } from '../../lib/binary-diagnose';

/** One part of a binary value and the value's total length (null when the server does not say). */
export interface BinaryChunk {
    bytes: Uint8Array;
    total: number | null;
}

/**
 * Where a binary viewer reads its bytes: a range at a time, so a 32 MiB blob is never fetched
 * whole to show its first 64 KiB.
 */
export interface BinarySource {
    read(offset: number, length: number, signal?: AbortSignal): Promise<BinaryChunk>;
}

/** A value already in memory (a SQL console cell, a base64 grid value). */
export function bytesSource(bytes: Uint8Array): BinarySource {
    return {
        read: (offset, length) => Promise.resolve({ bytes: bytes.subarray(offset, Math.min(bytes.length, offset + length)), total: bytes.length }),
    };
}

/** A base64 value; decoded once, on first read. */
export function base64Source(base64: string): BinarySource {
    let decoded: Uint8Array | null = null;
    return {
        read: (offset, length) => {
            decoded ??= base64ToBytes(base64);
            return bytesSource(decoded).read(offset, length);
        },
    };
}

/** "bytes 0-65535/123456" → 123456; "bytes *\/0" → 0; anything else → null. */
export function totalFromContentRange(header: string | null): number | null {
    const m = header ? /\/(\d+)\s*$/.exec(header) : null;
    return m ? Number(m[1]) : null;
}

/**
 * A `/_blob/{table}/{column}?k.<pk>=…` link (BifrostBlobMiddleware): each read is one
 * `Range: bytes=a-b` request. A server that ignores Range (200) is sliced client-side; 416
 * means the value is empty.
 */
export function blobUrlSource(url: string, fetchImpl: typeof fetch = (...a) => fetch(...a)): BinarySource {
    return {
        async read(offset, length, signal) {
            const response = await fetchImpl(url, {
                headers: { Range: `bytes=${offset}-${offset + length - 1}` },
                signal,
                credentials: 'same-origin',
            });
            if (response.status === 416) return { bytes: new Uint8Array(0), total: totalFromContentRange(response.headers.get('Content-Range')) ?? 0 };
            if (!response.ok) throw new Error(`The file could not be read (HTTP ${response.status}).`);
            const body = new Uint8Array(await response.arrayBuffer());
            if (response.status === 206)
                return { bytes: body, total: totalFromContentRange(response.headers.get('Content-Range')) };
            return { bytes: body.subarray(offset, offset + length), total: body.length };
        },
    };
}
