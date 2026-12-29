import { useCallback, useLayoutEffect, useRef } from 'react';
import type React from 'react';

/**
 * The APG toolbar pattern (https://www.w3.org/WAI/ARIA/apg/patterns/toolbar/):
 * a row of controls that is ONE Tab stop. Left/Right arrows move between the
 * controls, Home/End to the first/last; Tab leaves. The stop is the control
 * last focused (the first one before that), so Shift+Tab back into the
 * toolbar lands where the user left it. R2-22: the grid toolbar's seven
 * controls were seven Tab stops between the quick search and the grid.
 *
 * The hook owns the tabindex of the toolbar's controls and re-applies it
 * whenever the toolbar's content changes (a selection adds Edit and Delete,
 * staged edits add Save all). Up/Down are left to the controls: a select or a
 * menu button opens on ArrowDown.
 */
const CONTROLS = 'button,[role="combobox"],a[href],input,select,textarea,[tabindex]';

function controlsOf(toolbar: HTMLElement): HTMLElement[] {
    return [...toolbar.querySelectorAll<HTMLElement>(CONTROLS)].filter((el) =>
        !(el as HTMLButtonElement).disabled
        && el.getAttribute('aria-hidden') !== 'true'
        && el.dataset.rovingSkip === undefined
        && el.closest('[role="toolbar"]') === toolbar);
}

export interface RovingToolbar<T extends HTMLElement> {
    /** The ref object of the app's React types: `RefObject<T>` on 18, `RefObject<T | null>` on 19. */
    ref: Extract<React.Ref<T>, { current: unknown }>;
    /** Spread onto the toolbar element, which carries role="toolbar" and an aria-label itself. */
    toolbarProps: {
        onFocus: React.FocusEventHandler<T>;
        onKeyDown: React.KeyboardEventHandler<T>;
    };
}

export function useRovingToolbar<T extends HTMLElement>(): RovingToolbar<T> {
    const ref = useRef<T>(null);
    const active = useRef<HTMLElement | null>(null);

    const apply = useCallback(() => {
        const toolbar = ref.current;
        if (!toolbar) return;
        const controls = controlsOf(toolbar);
        const stop = active.current && controls.includes(active.current) ? active.current : controls[0];
        for (const el of controls) {
            const value = el === stop ? '0' : '-1';
            if (el.getAttribute('tabindex') !== value) el.setAttribute('tabindex', value);
        }
    }, []);

    useLayoutEffect(() => {
        apply();
    });
    useLayoutEffect(() => {
        const toolbar = ref.current;
        if (!toolbar) return;
        const observer = new MutationObserver(apply);
        observer.observe(toolbar, { childList: true, subtree: true, attributes: true, attributeFilter: ['disabled'] });
        return () => observer.disconnect();
    }, [apply]);

    const onFocus = useCallback<React.FocusEventHandler<T>>((e) => {
        const toolbar = ref.current;
        if (!toolbar || !(e.target instanceof HTMLElement) || !controlsOf(toolbar).includes(e.target)) return;
        active.current = e.target;
        apply();
    }, [apply]);

    const onKeyDown = useCallback<React.KeyboardEventHandler<T>>((e) => {
        const toolbar = ref.current;
        if (!toolbar || e.altKey || e.ctrlKey || e.metaKey) return;
        const controls = controlsOf(toolbar);
        const from = controls.indexOf(e.target as HTMLElement);
        // A text box keeps its arrows for the caret.
        if (from < 0 || e.target instanceof HTMLInputElement || e.target instanceof HTMLTextAreaElement) return;
        let to: number;
        switch (e.key) {
            case 'ArrowRight': to = (from + 1) % controls.length; break;
            case 'ArrowLeft': to = (from - 1 + controls.length) % controls.length; break;
            case 'Home': to = 0; break;
            case 'End': to = controls.length - 1; break;
            default: return;
        }
        e.preventDefault();
        controls[to].focus();
    }, []);

    return { ref, toolbarProps: { onFocus, onKeyDown } };
}
