import { useCallback, useEffect, useRef, useState, type RefObject } from 'react';
import { TABLE_HEADER_HEIGHT, TABLE_ROW_HEIGHT } from '@/components/ui/table';

/** Sentinel page-size value meaning "fit as many rows as the viewport allows". */
export const FIT_SENTINEL = -1;

/**
 * Rows that fit a container of `containerHeight` px: header subtracted, floor
 * to whole rows, never below 5. The single source of the fit formula — the
 * hook and its tests both use this.
 */
export function computeFitRowCount(containerHeight: number): number {
    return Math.max(5, Math.floor((containerHeight - TABLE_HEADER_HEIGHT) / TABLE_ROW_HEIGHT));
}

export interface UseFitModeResult {
    fitMode: boolean;
    setFitMode: React.Dispatch<React.SetStateAction<boolean>>;
    /** Rows that fit the current scroll container height. */
    computeFitSize: () => number;
}

/**
 * "Fit" page-sizing: derive the page size from the scroll container's height so
 * the grid shows exactly as many rows as fit, re-fitting when the container
 * resizes. The resize path is debounced so dragging a splitter/window doesn't
 * fire a burst of queries (each distinct page size is a new query key) — only
 * the settled size runs.
 */
export function useFitMode(
    scrollRef: RefObject<HTMLDivElement | null>,
    onPageSizeChange: (pageSize: number) => void,
    bodyShown = true,
): UseFitModeResult {
    const [fitMode, setFitMode] = useState(true);
    const lastFitSize = useRef(0);

    const computeFitSize = useCallback(() => {
        const el = scrollRef.current;
        if (!el) return 10;
        return computeFitRowCount(el.clientHeight);
    }, [scrollRef]);

    useEffect(() => {
        // `bodyShown` is false while the grouped summary stands in for the grid: there is no
        // container to measure, and the one that comes back is a new element.
        if (!fitMode || !bodyShown) return;
        const el = scrollRef.current;
        if (!el) return;
        const apply = () => {
            const size = computeFitSize();
            if (size === lastFitSize.current) return;
            lastFitSize.current = size;
            onPageSizeChange(size);
        };
        let frame = requestAnimationFrame(apply);
        let debounce: ReturnType<typeof setTimeout> | null = null;
        const ro = new ResizeObserver(() => {
            if (debounce) clearTimeout(debounce);
            // The frame a debounced resize asks for is cancelled at cleanup too: it ran after unmount.
            debounce = setTimeout(() => { frame = requestAnimationFrame(apply); }, 200);
        });
        ro.observe(el);
        return () => {
            cancelAnimationFrame(frame);
            if (debounce) clearTimeout(debounce);
            ro.disconnect();
        };
    }, [fitMode, bodyShown, computeFitSize, onPageSizeChange, scrollRef]);

    return { fitMode, setFitMode, computeFitSize };
}
