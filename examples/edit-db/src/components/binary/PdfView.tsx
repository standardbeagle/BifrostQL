import { useEffect, useRef, useState, type ReactNode } from 'react';
import { Button } from '@/components/ui/button';
import type { BinarySource } from './binary-source';

/** The /_blob cap: a larger value is never read whole into the page. */
export const PDF_MAX_BYTES = 32 * 1024 * 1024;
const CHUNK = 4 * 1024 * 1024;
const MAX_THUMBNAILS = 50;

type PdfJs = typeof import('pdfjs-dist');
type PdfDocument = Awaited<ReturnType<PdfJs['getDocument']>['promise']>;

let workerSrc: string | null = null;

/**
 * Sets where pdf.js loads its worker from. The host bundles the worker and passes its local
 * URL (`import url from 'pdfjs-dist/build/pdf.worker.min.mjs?url'`), so rendering a PDF makes
 * no network request. Without it, PdfView shows the fallback card.
 */
export function setPdfWorkerSrc(src: string) {
    workerSrc = src;
}

async function loadPdfJs(): Promise<PdfJs> {
    const pdfjs = await import('pdfjs-dist');
    if (!pdfjs.GlobalWorkerOptions.workerSrc) {
        if (!workerSrc) throw new Error('The PDF viewer is not set up in this app.');
        pdfjs.GlobalWorkerOptions.workerSrc = workerSrc;
    }
    return pdfjs;
}

/** Reads a whole value through its source, a chunk at a time, refusing past the cap. */
export async function readAll(source: BinarySource, signal?: AbortSignal, cap = PDF_MAX_BYTES): Promise<Uint8Array> {
    const parts: Uint8Array[] = [];
    let offset = 0;
    for (;;) {
        const chunk = await source.read(offset, CHUNK, signal);
        if (chunk.total !== null && chunk.total > cap) throw new Error('The PDF is larger than the 32 MiB the viewer reads.');
        parts.push(chunk.bytes);
        offset += chunk.bytes.length;
        if (chunk.bytes.length === 0 || (chunk.total !== null ? offset >= chunk.total : chunk.bytes.length < CHUNK)) break;
        if (offset > cap) throw new Error('The PDF is larger than the 32 MiB the viewer reads.');
    }
    const out = new Uint8Array(offset);
    let at = 0;
    for (const p of parts) { out.set(p, at); at += p.length; }
    return out;
}

async function renderPage(doc: PdfDocument, n: number, canvas: HTMLCanvasElement, width: number) {
    const page = await doc.getPage(n);
    const base = page.getViewport({ scale: 1 });
    const viewport = page.getViewport({ scale: width / base.width });
    canvas.width = Math.floor(viewport.width);
    canvas.height = Math.floor(viewport.height);
    const context = canvas.getContext('2d');
    if (!context) return;
    await page.render({ canvas, canvasContext: context, viewport }).promise;
}

/**
 * A page thumbnail, drawn once it scrolls into the page list's view (eagerly where there is no
 * IntersectionObserver): a 50-page PDF opens with the pages in view drawn, not all 50.
 */
function Thumbnail({ doc, n, selected, onSelect }: { doc: PdfDocument; n: number; selected: boolean; onSelect: () => void }) {
    const canvas = useRef<HTMLCanvasElement>(null);
    const [seen, setSeen] = useState(() => typeof IntersectionObserver === 'undefined');
    useEffect(() => {
        const el = canvas.current?.parentElement;
        if (seen || !el) return;
        const observer = new IntersectionObserver((entries) => {
            if (entries.some((e) => e.isIntersecting)) setSeen(true);
        }, { rootMargin: '200px' });
        observer.observe(el);
        return () => observer.disconnect();
    }, [seen]);
    useEffect(() => {
        if (seen && canvas.current) void renderPage(doc, n, canvas.current, 96).catch(() => undefined);
    }, [doc, n, seen]);
    return (
        <button type="button" onClick={onSelect} aria-pressed={selected} aria-label={`Page ${n}`}
            className={`rounded border p-0.5 ${selected ? 'border-primary' : 'border-input'} focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring`}>
            <canvas ref={canvas} width={96} height={124} aria-hidden="true" className="block" />
        </button>
    );
}

export interface PdfViewProps {
    source: BinarySource;
    label: string;
    /** What the existing Download card offers; shown when pdf.js cannot render the file. */
    fallback: ReactNode;
}

/** A PDF rendered in the app with pdf.js: page thumbnails and the chosen page. */
export function PdfView({ source, label, fallback }: PdfViewProps) {
    const [doc, setDoc] = useState<PdfDocument | null>(null);
    const [failed, setFailed] = useState<string | null>(null);
    const [page, setPage] = useState(1);
    const main = useRef<HTMLCanvasElement>(null);
    // A new value starts over: reset during render, so the old document never paints for it.
    const [shownSource, setShownSource] = useState(source);
    if (shownSource !== source) {
        setShownSource(source);
        setDoc(null);
        setFailed(null);
        setPage(1);
    }

    useEffect(() => {
        const controller = new AbortController();
        // The loading task owns the document and its worker: destroying it releases both.
        let task: ReturnType<PdfJs['getDocument']> | null = null;
        (async () => {
            const [pdfjs, data] = await Promise.all([loadPdfJs(), readAll(source, controller.signal)]);
            if (controller.signal.aborted) return;
            task = pdfjs.getDocument({ data });
            const opened = await task.promise;
            if (!controller.signal.aborted) setDoc(opened);
        })().catch((e: unknown) => {
            if (!controller.signal.aborted) setFailed(e instanceof Error ? e.message : String(e));
        });
        return () => {
            controller.abort();
            void task?.destroy();
        };
    }, [source]);

    useEffect(() => {
        if (doc && main.current) void renderPage(doc, page, main.current, Math.max(320, main.current.parentElement?.clientWidth ?? 600))
            .catch((e: unknown) => setFailed(e instanceof Error ? e.message : String(e)));
    }, [doc, page]);

    if (failed) {
        return (
            <div className="flex flex-col gap-2" data-testid="pdf-fallback">
                <p role="note" className="text-sm text-muted-foreground">The PDF could not be shown here: {failed}</p>
                {fallback}
            </div>
        );
    }
    if (!doc) return <p role="status" className="text-sm text-muted-foreground">Opening the PDF…</p>;

    const pages = Array.from({ length: Math.min(doc.numPages, MAX_THUMBNAILS) }, (_, i) => i + 1);
    return (
        <div className="flex gap-3" data-testid="pdf-view">
            <nav aria-label={`Pages of ${label}`} className="flex max-h-[60vh] flex-col gap-2 overflow-auto">
                {pages.map((n) => <Thumbnail key={n} doc={doc} n={n} selected={n === page} onSelect={() => setPage(n)} />)}
            </nav>
            <div className="flex min-w-0 flex-1 flex-col gap-2">
                <div className="flex items-center gap-2 text-sm">
                    <Button type="button" variant="outline" size="sm" disabled={page <= 1} onClick={() => setPage(page - 1)}>Previous page</Button>
                    <span aria-live="polite">Page {page} of {doc.numPages}</span>
                    <Button type="button" variant="outline" size="sm" disabled={page >= doc.numPages} onClick={() => setPage(page + 1)}>Next page</Button>
                </div>
                <div className="overflow-auto rounded-md border border-input">
                    <canvas ref={main} role="img" aria-label={`${label}, page ${page} of ${doc.numPages}`} className="block max-w-full" />
                </div>
            </div>
        </div>
    );
}
