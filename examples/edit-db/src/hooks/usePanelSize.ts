import { useCallback, useEffect, useRef, useState } from 'react';

/**
 * Persistent, drag-resizable panel dimension.
 *
 * Returns the current size plus a pointerdown handler to put on a separator
 * element. Dragging follows the pointer along the given axis; the size is
 * clamped to [min, max] and persisted per `key` so a layout survives reload.
 * `invert` flips the drag direction for separators that sit BEFORE the panel
 * they size (e.g. a bottom panel resized by the handle above it: dragging the
 * handle UP must grow the panel).
 *
 * The separator also supports keyboard resizing (arrow keys, 16px steps) via
 * the returned onKeyDown — a drag-only separator is unreachable to keyboard
 * users. Callers spread the returned separatorProps (role, orientation,
 * aria-value*, tabIndex, handlers) onto the handle and add an aria-label.
 */
export interface PanelSizeOptions {
    key: string;
    initial: number;
    min: number;
    max: number;
    axis: 'x' | 'y';
    invert?: boolean;
}

const STORAGE_PREFIX = 'edit-db:panel:';
const KEYBOARD_STEP = 16;

function clamp(value: number, min: number, max: number): number {
    return Math.min(max, Math.max(min, value));
}

function loadSize(key: string, initial: number, min: number, max: number): number {
    try {
        const raw = localStorage.getItem(STORAGE_PREFIX + key);
        const parsed = raw === null ? NaN : Number(raw);
        return Number.isFinite(parsed) ? clamp(parsed, min, max) : initial;
    } catch {
        return initial;
    }
}

function saveSize(key: string, value: number): void {
    try {
        localStorage.setItem(STORAGE_PREFIX + key, String(Math.round(value)));
    } catch {
        // Persistence is a nice-to-have; a blocked storage must not break resizing.
    }
}

export function usePanelSize({ key, initial, min, max, axis, invert = false }: PanelSizeOptions) {
    const [size, setSize] = useState(() => loadSize(key, initial, min, max));
    const dragState = useRef<{ start: number; startSize: number } | null>(null);
    // Removes the drag's listeners from the separator: run when the drag ends, when a new one starts
    // and when the panel unmounts, so a drag never outlives the panel.
    const endDrag = useRef<(() => void) | null>(null);
    useEffect(() => () => endDrag.current?.(), []);

    const apply = useCallback((next: number) => {
        const clamped = clamp(next, min, max);
        setSize(clamped);
        saveSize(key, clamped);
        return clamped;
    }, [key, min, max]);

    const onPointerDown = useCallback((e: React.PointerEvent<HTMLElement>) => {
        // Primary button / touch only; leave right-click menus alone.
        if (e.button !== 0) return;
        e.preventDefault();
        const target = e.currentTarget;
        target.setPointerCapture(e.pointerId);

        const onMove = (ev: PointerEvent) => {
            if (!dragState.current) return;
            const pos = axis === 'x' ? ev.clientX : ev.clientY;
            const delta = (pos - dragState.current.start) * (invert ? -1 : 1);
            apply(dragState.current.startSize + delta);
        };
        const detach = () => {
            dragState.current = null;
            target.removeEventListener('pointermove', onMove);
            target.removeEventListener('pointerup', onUp);
            target.removeEventListener('pointercancel', onUp);
            if (endDrag.current === detach) endDrag.current = null;
        };
        const onUp = (ev: PointerEvent) => {
            try { target.releasePointerCapture(ev.pointerId); } catch { /* already released */ }
            detach();
        };
        endDrag.current?.();
        dragState.current = { start: axis === 'x' ? e.clientX : e.clientY, startSize: size };
        endDrag.current = detach;
        target.addEventListener('pointermove', onMove);
        target.addEventListener('pointerup', onUp);
        target.addEventListener('pointercancel', onUp);
    }, [apply, axis, invert, size]);

    const onKeyDown = useCallback((e: React.KeyboardEvent<HTMLElement>) => {
        const grow = axis === 'x' ? 'ArrowRight' : 'ArrowDown';
        const shrink = axis === 'x' ? 'ArrowLeft' : 'ArrowUp';
        if (e.key === 'Home' || e.key === 'End') {
            e.preventDefault();
            apply(e.key === 'Home' ? min : max);
            return;
        }
        if (e.key !== grow && e.key !== shrink) return;
        e.preventDefault();
        const direction = (e.key === grow ? 1 : -1) * (invert ? -1 : 1);
        apply(size + direction * KEYBOARD_STEP);
    }, [apply, axis, invert, size, min, max]);

    // Everything a focusable separator needs, so a caller spreads one object and
    // adds only its aria-label. A separator that is focusable must expose its
    // value (WAI-ARIA: aria-valuenow is required), which hand-written handles
    // kept forgetting.
    const separatorProps = {
        role: 'separator' as const,
        'aria-orientation': axis === 'x' ? 'vertical' as const : 'horizontal' as const,
        'aria-valuenow': Math.round(size),
        'aria-valuemin': min,
        'aria-valuemax': max,
        tabIndex: 0,
        onPointerDown,
        onKeyDown,
    };

    return { size, onPointerDown, onKeyDown, separatorProps };
}
