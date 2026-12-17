// Lifetime defects found by models/hook-lifetime.kdl (edit-db/models): each test drives the interleaving
// the model's shortest path named.
import { StrictMode, createRef, type ReactNode } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, renderHook } from '@testing-library/react';
import { useGridKeyboard } from './useGridKeyboard';
import { useFitMode } from './useFitMode';
import { useRowHoverActions } from './useRowHoverActions';
import { usePanelSize } from './usePanelSize';

afterEach(() => {
    vi.useRealTimers();
    document.body.innerHTML = '';
});

const strict = ({ children }: { children: ReactNode }) => <StrictMode>{children}</StrictMode>;

describe('useGridKeyboard under StrictMode', () => {
    it('keeps watching its grid after the effects remount', () => {
        const container = document.createElement('div');
        container.innerHTML = '<table role="grid"><tbody><tr><td tabindex="0">a</td></tr></tbody></table>';
        document.body.appendChild(container);
        const ref = createRef<HTMLElement>() as { current: HTMLElement };
        ref.current = container;
        const observing = new Set<MutationObserver>();
        const Real = globalThis.MutationObserver;
        vi.stubGlobal('MutationObserver', class extends Real {
            observe(target: Node, options?: MutationObserverInit) { observing.add(this); super.observe(target, options); }
            disconnect() { observing.delete(this); super.disconnect(); }
        });
        try {
            renderHook(() => useGridKeyboard(ref), { wrapper: strict });
            // StrictMode ran the unmount cleanup, which disconnected the observer, then remounted.
            expect(observing.size).toBe(1);
        } finally {
            vi.unstubAllGlobals();
        }
    });
});

describe('useFitMode', () => {
    it('cancels the frame a resize scheduled when it unmounts', () => {
        vi.useFakeTimers();
        let observerCallback: (() => void) | null = null;
        vi.stubGlobal('ResizeObserver', class { constructor(cb: () => void) { observerCallback = cb; } observe() {} disconnect() {} });
        const frames = new Map<number, FrameRequestCallback>();
        let nextFrame = 1;
        vi.stubGlobal('requestAnimationFrame', (cb: FrameRequestCallback) => { frames.set(nextFrame, cb); return nextFrame++; });
        vi.stubGlobal('cancelAnimationFrame', (id: number) => { frames.delete(id); });
        try {
            const el = document.createElement('div');
            Object.defineProperty(el, 'clientHeight', { configurable: true, value: 900 });
            const onPageSizeChange = vi.fn();
            const { unmount } = renderHook(() => useFitMode({ current: el }, onPageSizeChange));
            for (const [id, cb] of [...frames]) { frames.delete(id); cb(0); }
            onPageSizeChange.mockClear();
            Object.defineProperty(el, 'clientHeight', { configurable: true, value: 500 });
            observerCallback!();
            act(() => { vi.advanceTimersByTime(200); }); // the debounce fires and asks for a frame
            unmount();
            for (const cb of frames.values()) cb(0);
            expect(onPageSizeChange).not.toHaveBeenCalled();
        } finally {
            vi.unstubAllGlobals();
        }
    });
});

describe('useRowHoverActions', () => {
    it('clears its dismiss and long-press timers when it unmounts', () => {
        vi.useFakeTimers();
        const row = document.createElement('div');
        const { result, unmount } = renderHook(() => useRowHoverActions());
        act(() => {
            result.current.hoverRow('r1', row);
            result.current.scheduleDismiss();
            result.current.startPress('r2', row, { pointerType: 'touch' } as never);
        });
        unmount();
        expect(vi.getTimerCount()).toBe(0);
    });
});

describe('usePanelSize', () => {
    it('lets go of a drag in progress when it unmounts', () => {
        localStorage.clear();
        const handle = document.createElement('div');
        Object.assign(handle, { setPointerCapture() {}, releasePointerCapture() {} });
        const removed: string[] = [];
        const remove = handle.removeEventListener.bind(handle);
        handle.removeEventListener = ((type: string, fn: EventListener) => { removed.push(type); remove(type, fn); }) as typeof handle.removeEventListener;
        const { result, unmount } = renderHook(() => usePanelSize({ key: 'regression-panel', initial: 200, min: 100, max: 400, axis: 'x' }));
        act(() => {
            result.current.separatorProps.onPointerDown({ button: 0, pointerId: 1, clientX: 0, clientY: 0, currentTarget: handle, preventDefault() {} } as never);
        });
        unmount();
        expect(removed.sort()).toEqual(['pointercancel', 'pointermove', 'pointerup']);
        handle.dispatchEvent(Object.assign(new Event('pointermove'), { clientX: 80 }));
        expect(Object.keys(localStorage).some((k) => k.endsWith('regression-panel'))).toBe(false);
    });
});
