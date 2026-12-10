import { useEffect, useState } from 'react';
import { Button } from '@/components/ui/button';
import { diagnoseBinary, type BinaryDiagnosis } from '../../lib/binary-diagnose';
import type { BinarySource } from './binary-source';

/** The tail a completeness check needs: the end markers all sit in the last 1 KiB. */
const TAIL = 1024;

/** Reads the head and, when the length is known, the tail, and diagnoses them. */
export async function diagnoseSource(
    source: BinarySource,
    claims: { columnType?: string | null; claimedMime?: string | null },
    signal?: AbortSignal,
): Promise<BinaryDiagnosis> {
    const head = await source.read(0, 64, signal);
    const length = head.total ?? head.bytes.length;
    let tail: Uint8Array | null = null;
    if (head.total !== null) {
        tail = length <= 64 ? head.bytes : (await source.read(Math.max(0, length - TAIL), Math.min(TAIL, length), signal)).bytes;
    }
    return diagnoseBinary({ head: head.bytes, tail, length, ...claims });
}

export interface BrokenImageProps {
    source: BinarySource;
    columnType?: string | null;
    claimedMime?: string | null;
    onHexView: () => void;
    onDownload: () => void;
}

/**
 * Shown where an image (or PDF) failed to render: one sentence on why, from the bytes
 * themselves, and always Hex view and Download.
 */
export function BrokenImage({ source, columnType, claimedMime, onHexView, onDownload }: BrokenImageProps) {
    const [diagnosis, setDiagnosis] = useState<BinaryDiagnosis | null>(null);
    const [error, setError] = useState<string | null>(null);
    useEffect(() => {
        const controller = new AbortController();
        diagnoseSource(source, { columnType, claimedMime }, controller.signal).then(
            (d) => { if (!controller.signal.aborted) setDiagnosis(d); },
            (e: unknown) => { if (!controller.signal.aborted) setError(e instanceof Error ? e.message : String(e)); },
        );
        return () => controller.abort();
    }, [source, columnType, claimedMime]);

    return (
        <div role="note" className="rounded-md border border-input bg-muted/30 p-4 text-sm" data-testid="broken-image"
            data-diagnosis={diagnosis?.kind}>
            <p className="font-medium">This value cannot be shown as an image.</p>
            <p className="mt-1 text-muted-foreground">{error ?? diagnosis?.sentence ?? 'Checking the bytes…'}</p>
            <div className="mt-3 flex gap-2">
                <Button type="button" variant="outline" size="sm" onClick={onHexView}>Hex view</Button>
                <Button type="button" variant="outline" size="sm" onClick={onDownload}>Download</Button>
            </div>
        </div>
    );
}
