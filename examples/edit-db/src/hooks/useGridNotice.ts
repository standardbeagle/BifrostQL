import { useCallback, useEffect, useRef, useState } from 'react';

/** How long a grid notice ("Copied") stays on screen. */
export const GRID_NOTICE_MS = 3000;

/**
 * A short status line for the grid ("Copied", "Page 7 of 12"), shown and
 * announced through one polite live region the grid keeps mounted. A repeated
 * message is announced again: each one is a fresh text node.
 */
export function useGridNotice(): { notice: { id: number; text: string } | null; announce: (text: string) => void } {
    const [notice, setNotice] = useState<{ id: number; text: string } | null>(null);
    const timer = useRef<ReturnType<typeof setTimeout> | null>(null);
    const nextId = useRef(0);
    const announce = useCallback((text: string) => {
        if (timer.current) clearTimeout(timer.current);
        setNotice({ id: nextId.current++, text });
        timer.current = setTimeout(() => setNotice(null), GRID_NOTICE_MS);
    }, []);
    useEffect(() => () => { if (timer.current) clearTimeout(timer.current); }, []);
    return { notice, announce };
}
