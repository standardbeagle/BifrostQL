import { useCallback, useEffect, useLayoutEffect, useRef, useState, type RefObject } from 'react';
import { flushSync } from 'react-dom';
import { TABLE_ROW_HEIGHT } from '@/components/ui/table';

/**
 * Pages longer than this render a window of rows instead of every row (R2-20:
 * 1000 rows took a second to render and scrolled at p95 167 ms a frame). The
 * page sizes up to 100 render whole, as before.
 */
export const VIRTUALIZE_ABOVE = 100;
/** Rows rendered past each edge of the visible part of the grid. */
export const OVERSCAN_ROWS = 10;
/**
 * The window's edges move in steps of this many rows, so a scroll re-renders
 * the body every 10 rows rather than every row. Even, so the window always
 * starts on an even row and the body's zebra stripes (nth-child) stay put.
 */
export const WINDOW_STEP = 10;
/** Rows assumed visible before the grid has been measured (and in jsdom). */
const UNMEASURED_VISIBLE_ROWS = 30;

export interface RowWindow { start: number; end: number }

/**
 * The rows to render: all of them for a page of {@link VIRTUALIZE_ABOVE} rows
 * or fewer, else the visible rows plus {@link OVERSCAN_ROWS} each side, edges
 * on {@link WINDOW_STEP} boundaries.
 *
 * @param offset how far the visible part of the grid starts below the first body row, px
 * @param viewport the visible height of the grid body, px (0 when unknown)
 */
export function rowWindow(rowCount: number, offset: number, viewport: number, rowHeight = TABLE_ROW_HEIGHT): RowWindow {
    if (rowCount <= VIRTUALIZE_ABOVE) return { start: 0, end: rowCount };
    const visible = viewport > 0 ? Math.ceil(viewport / rowHeight) : UNMEASURED_VISIBLE_ROWS;
    const first = Math.min(rowCount - 1, Math.floor(Math.max(0, offset) / rowHeight));
    const start = Math.max(0, Math.floor((first - OVERSCAN_ROWS) / WINDOW_STEP) * WINDOW_STEP);
    const end = Math.min(rowCount, Math.ceil((first + visible + OVERSCAN_ROWS) / WINDOW_STEP) * WINDOW_STEP);
    return { start, end };
}

/** The part of `el` the user can see, in client coordinates (clipped by scrolling ancestors and the window). */
function visibleBand(el: HTMLElement): { top: number; bottom: number } {
    let top = 0;
    let bottom = window.innerHeight;
    for (let node: HTMLElement | null = el.parentElement; node; node = node.parentElement) {
        const overflow = getComputedStyle(node).overflowY;
        if (overflow === 'visible') continue;
        const rect = node.getBoundingClientRect();
        top = Math.max(top, rect.top);
        bottom = Math.min(bottom, rect.bottom);
    }
    return { top, bottom };
}

/** Scroll the nearest vertically scrolling ancestor of `el` by `delta` px. */
function scrollNearestBy(el: HTMLElement, delta: number): void {
    for (let node: HTMLElement | null = el.parentElement; node; node = node.parentElement) {
        if (node.scrollHeight > node.clientHeight + 1 && /auto|scroll/.test(getComputedStyle(node).overflowY)) {
            node.scrollTop += delta;
            return;
        }
    }
}

export interface UseRowWindowResult {
    /** The rows to render now (`{0, rowCount}` when the page is not windowed). */
    window: RowWindow;
    /** True when rows outside {@link window} are left out (and spacers stand in for them). */
    windowed: boolean;
    /** Render the body row at `index` (0-based in the page) and scroll it into view. */
    revealRow: (index: number) => void;
}

/**
 * Windowing for the data grid's body (R2-20). `bodyRef` is the first element
 * of the windowed body (the top spacer when there is one, else the body), so
 * its top is where row 0 would be.
 *
 * Printing renders every row: `beforeprint` (Ctrl+P, window.print) commits the
 * whole page synchronously before the browser lays out the paper, and a print
 * media query covers print emulation; `afterprint` returns to the window.
 *
 * `rowHeight` is every body row's height in px: the data grid's by default; the
 * hex view's rows are shorter.
 */
export function useRowWindow(bodyRef: RefObject<HTMLElement | null>, rowCount: number, rowHeight = TABLE_ROW_HEIGHT): UseRowWindowResult {
    const [printing, setPrinting] = useState(() => typeof window !== 'undefined' && !!window.matchMedia?.('print').matches);
    // The window, with the grid's measured visible height and first visible px.
    const [win, setWin] = useState(() => ({ ...rowWindow(rowCount, 0, 0, rowHeight), offset: 0, viewport: 0 }));
    const viewport = useRef(0);
    const count = useRef(rowCount);
    useLayoutEffect(() => { count.current = rowCount; });
    const windowed = rowCount > VIRTUALIZE_ABOVE && !printing;

    const measure = useCallback(() => {
        const body = bodyRef.current;
        if (!body) return;
        const band = visibleBand(body);
        const top = body.getBoundingClientRect().top;
        viewport.current = Math.max(0, band.bottom - band.top);
        const offset = band.top - top;
        const next = rowWindow(count.current, offset, viewport.current, rowHeight);
        setWin((prev) => (prev.start === next.start && prev.end === next.end ? prev : { ...next, offset, viewport: viewport.current }));
    }, [bodyRef, rowHeight]);

    // Re-measure when the page changes size, and on any scroll or resize (one
    // capture listener sees the grid's own scroll box and the page's).
    useLayoutEffect(() => {
        if (!windowed) return;
        measure();
    }, [windowed, rowCount, measure]);
    useEffect(() => {
        if (!windowed) return;
        let frame = 0;
        const schedule = () => {
            if (frame) return;
            frame = requestAnimationFrame(() => { frame = 0; measure(); });
        };
        window.addEventListener('scroll', schedule, { capture: true, passive: true });
        window.addEventListener('resize', schedule);
        return () => {
            if (frame) cancelAnimationFrame(frame);
            window.removeEventListener('scroll', schedule, { capture: true });
            window.removeEventListener('resize', schedule);
        };
    }, [windowed, measure]);

    useEffect(() => {
        const before = () => flushSync(() => setPrinting(true));
        const after = () => setPrinting(false);
        window.addEventListener('beforeprint', before);
        window.addEventListener('afterprint', after);
        const media = window.matchMedia?.('print');
        const onMedia = (e: MediaQueryListEvent) => setPrinting(e.matches);
        media?.addEventListener?.('change', onMedia);
        return () => {
            window.removeEventListener('beforeprint', before);
            window.removeEventListener('afterprint', after);
            media?.removeEventListener?.('change', onMedia);
        };
    }, []);

    const revealRow = useCallback((index: number) => {
        const body = bodyRef.current;
        const rowTop = index * rowHeight;
        if (body) {
            // Scroll the row into the middle of the visible band, then window
            // around where that leaves the scroll (focus will scroll the last px).
            const band = visibleBand(body);
            const offset = band.top - body.getBoundingClientRect().top;
            const height = band.bottom - band.top;
            const delta = rowTop - offset - Math.max(0, (height - rowHeight) / 2);
            scrollNearestBy(body, delta);
        }
        const offset = rowTop - viewport.current / 2;
        const next = rowWindow(count.current, offset, viewport.current, rowHeight);
        setWin((prev) => (prev.start <= index && index < prev.end ? prev : { ...next, offset, viewport: viewport.current }));
    }, [bodyRef, rowHeight]);

    // A window measured for another page size is recomputed for this one (a
    // page turn to a short last page) until the next measure.
    const current = win.end <= rowCount ? win : rowWindow(rowCount, win.offset, win.viewport, rowHeight);
    return {
        window: windowed ? { start: current.start, end: current.end } : { start: 0, end: rowCount },
        windowed,
        revealRow,
    };
}
