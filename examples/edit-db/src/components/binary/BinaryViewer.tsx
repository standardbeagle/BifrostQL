import { useEffect, useMemo, useState } from 'react';
import { Button } from '@/components/ui/button';
import { detectFormat, type FormatInfo } from '../../lib/binary-diagnose';
import type { BinarySource } from './binary-source';
import { BrokenImage } from './BrokenImage';
import { HexView, formatBytes } from './HexView';
import { PdfView } from './PdfView';

export type BinaryViewMode = 'preview' | 'hex';

export interface BinaryViewerProps {
    source: BinarySource;
    /** Names the value for screen readers ("data of files row 3"). */
    label: string;
    /** An `<img>`-loadable URL for the same bytes (a /_blob link or an object URL); null for none. */
    imageUrl?: string | null;
    columnType?: string | null;
    claimedMime?: string | null;
    onDownload: () => void;
    /** False when the host already shows its own Download (the grid's content panel header). */
    showDownload?: boolean;
}

/**
 * The one binary viewer the grid's content panel and the SQL console share: by magic bytes, an
 * image inline (falling back to the broken-image diagnosis when it does not decode), a PDF
 * through pdf.js, anything else as a size card; and a Hex view toggle on every value.
 */
export function BinaryViewer({ source, label, imageUrl, columnType, claimedMime, onDownload, showDownload = true }: BinaryViewerProps) {
    const [mode, setMode] = useState<BinaryViewMode>('preview');
    const [head, setHead] = useState<{ format: FormatInfo; total: number | null } | null>(null);
    const [imageFailed, setImageFailed] = useState(false);
    // A new value starts over: reset during render, so the old value's state never paints for it.
    const [shownSource, setShownSource] = useState(source);
    if (shownSource !== source) {
        setShownSource(source);
        setHead(null);
        setImageFailed(false);
        setMode('preview');
    }

    useEffect(() => {
        const controller = new AbortController();
        source.read(0, 64, controller.signal).then(
            (chunk) => { if (!controller.signal.aborted) setHead({ format: detectFormat(chunk.bytes), total: chunk.total ?? chunk.bytes.length }); },
            () => { if (!controller.signal.aborted) setHead({ format: detectFormat(new Uint8Array(0)), total: null }); },
        );
        return () => controller.abort();
    }, [source]);

    const isImage = head !== null && head.format.mime.startsWith('image/');
    const card = useMemo(() => (
        <div className="rounded-md border border-input bg-muted/30 p-4 text-sm text-muted-foreground">
            <p>{head?.format.format === 'unknown' ? 'Binary content' : head?.format.label}{head?.total != null && ` · ${formatBytes(head.total)}`}</p>
            <p className="mt-1 text-xs">Use Download to save and open the file.</p>
        </div>
    ), [head]);

    return (
        <div className="flex flex-col gap-2" data-testid="binary-viewer">
            <div role="group" aria-label="View as" className="flex gap-1">
                <Button type="button" size="sm" variant={mode === 'preview' ? 'secondary' : 'ghost'} aria-pressed={mode === 'preview'} onClick={() => setMode('preview')}>Preview</Button>
                <Button type="button" size="sm" variant={mode === 'hex' ? 'secondary' : 'ghost'} aria-pressed={mode === 'hex'} onClick={() => setMode('hex')}>Hex view</Button>
                {showDownload && <Button type="button" size="sm" variant="ghost" onClick={onDownload}>Download</Button>}
            </div>
            {mode === 'hex' ? (
                <HexView source={source} label={label} />
            ) : head === null ? (
                <p role="status" className="text-sm text-muted-foreground">Reading…</p>
            ) : head.total === 0 || (isImage && (imageFailed || !imageUrl)) ? (
                <BrokenImage source={source} columnType={columnType} claimedMime={claimedMime}
                    onHexView={() => setMode('hex')} onDownload={onDownload} />
            ) : isImage ? (
                <img src={imageUrl!} alt={label} className="max-w-full rounded-md border border-input"
                    onError={() => setImageFailed(true)} />
            ) : head.format.format === 'pdf' ? (
                <PdfView source={source} label={label} fallback={card} />
            ) : (
                card
            )}
        </div>
    );
}
