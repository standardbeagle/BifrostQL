import { useEffect, useRef } from 'react';

/**
 * Ctrl+G (Cmd+G) opens "Go to record" (N-04) anywhere on the page while the
 * grid that owns it is shown, in place of the browser's find-next. Ignored
 * while a dialog is open, so it never stacks a second dialog over a form.
 */
export function useGoToRecordShortcut(enabled: boolean, open: () => void): void {
    const openRef = useRef(open);
    useEffect(() => { openRef.current = open; });
    useEffect(() => {
        if (!enabled) return;
        const onKeyDown = (e: KeyboardEvent) => {
            if ((e.key !== 'g' && e.key !== 'G') || !(e.ctrlKey || e.metaKey) || e.altKey || e.shiftKey) return;
            if (e.defaultPrevented || document.querySelector('[role="dialog"], [role="alertdialog"]')) return;
            e.preventDefault();
            openRef.current();
        };
        window.addEventListener('keydown', onKeyDown);
        return () => window.removeEventListener('keydown', onKeyDown);
    }, [enabled]);
}
