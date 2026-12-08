import { useCallback, useSyncExternalStore } from 'react';

/** Below Tailwind's `sm` breakpoint (640 px): a phone, or a laptop window at 200% zoom. */
export const NARROW_QUERY = '(max-width: 639.98px)';

/** Whether a media query matches, following changes live. False where `matchMedia` is missing. */
export function useMediaQuery(query: string): boolean {
    const subscribe = useCallback((onChange: () => void) => {
        const list = typeof window !== 'undefined' ? window.matchMedia?.(query) : undefined;
        list?.addEventListener?.('change', onChange);
        return () => list?.removeEventListener?.('change', onChange);
    }, [query]);
    const read = () => (typeof window !== 'undefined' && !!window.matchMedia?.(query).matches);
    return useSyncExternalStore(subscribe, read, () => false);
}
