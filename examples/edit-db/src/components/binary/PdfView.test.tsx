// @vitest-environment jsdom
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import { act } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { bytesSource } from './binary-source';
import { PdfView, setPdfWorkerSrc } from './PdfView';

// A 50-page document: getPage counts which pages pdf.js was asked to draw.
const getPage = vi.fn(async (_n: number) => ({
    getViewport: ({ scale }: { scale: number }) => ({ width: 600 * scale, height: 800 * scale }),
    render: () => ({ promise: Promise.resolve() }),
}));
vi.mock('pdfjs-dist', () => ({
    GlobalWorkerOptions: { workerSrc: '' },
    getDocument: () => ({ promise: Promise.resolve({ numPages: 50, getPage }), destroy: async () => undefined }),
}));

/** An IntersectionObserver the test drives: `show(n)` reports thumbnail n in view. */
class FakeObserver {
    static all: FakeObserver[] = [];
    readonly targets: Element[] = [];
    constructor(private readonly callback: IntersectionObserverCallback) { FakeObserver.all.push(this); }
    observe(el: Element) { this.targets.push(el); }
    disconnect() { this.targets.length = 0; }
    unobserve() {}
    takeRecords() { return []; }
    static show(label: string) {
        for (const o of FakeObserver.all) {
            const target = o.targets.find((t) => t.getAttribute('aria-label') === label);
            if (target) o.callback([{ isIntersecting: true, target } as unknown as IntersectionObserverEntry], o as unknown as IntersectionObserver);
        }
    }
}

beforeEach(() => {
    getPage.mockClear();
    FakeObserver.all = [];
    vi.stubGlobal('IntersectionObserver', FakeObserver);
    vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockReturnValue({} as CanvasRenderingContext2D);
    setPdfWorkerSrc('/pdf.worker.js');
});
afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
});

describe('PdfView', () => {
    // Each thumbnail used to draw its page on mount: a 50-page PDF drew all 50 at once.
    it('draws a page thumbnail only once it scrolls into view', async () => {
        render(<PdfView source={bytesSource(new TextEncoder().encode('%PDF-1.4'))} label="doc" fallback={null} />);
        expect(await screen.findByText('Page 1 of 50')).toBeTruthy();
        expect(screen.getAllByRole('button', { name: /^Page \d+$/ })).toHaveLength(50);
        // The main view draws page 1; no thumbnail is in view yet.
        await waitFor(() => expect(getPage).toHaveBeenCalledWith(1));
        expect(getPage.mock.calls.map(([n]) => n)).toEqual([1]);

        act(() => FakeObserver.show('Page 40'));
        await waitFor(() => expect(getPage.mock.calls.map(([n]) => n).sort((a, b) => a - b)).toEqual([1, 40]));
    });
});
