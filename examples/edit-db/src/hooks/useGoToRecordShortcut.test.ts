import { describe, it, expect, vi, afterEach } from 'vitest';
import { renderHook } from '@testing-library/react';
import { useGoToRecordShortcut } from './useGoToRecordShortcut';

const press = (init: KeyboardEventInit) => {
    const e = new KeyboardEvent('keydown', { cancelable: true, ...init });
    window.dispatchEvent(e);
    return e;
};

afterEach(() => { document.body.innerHTML = ''; });

describe('useGoToRecordShortcut', () => {
    it('opens on Ctrl+G and Cmd+G, taking the key from the browser', () => {
        const open = vi.fn();
        renderHook(() => useGoToRecordShortcut(true, open));
        expect(press({ key: 'g', ctrlKey: true }).defaultPrevented).toBe(true);
        press({ key: 'G', metaKey: true });
        expect(open).toHaveBeenCalledTimes(2);
    });

    it('ignores plain G, other modifiers, and a disabled grid', () => {
        const open = vi.fn();
        const { rerender } = renderHook(({ on }) => useGoToRecordShortcut(on, open), { initialProps: { on: true } });
        press({ key: 'g' });
        press({ key: 'g', ctrlKey: true, shiftKey: true });
        rerender({ on: false });
        press({ key: 'g', ctrlKey: true });
        expect(open).not.toHaveBeenCalled();
    });

    it('does not open over a dialog', () => {
        const open = vi.fn();
        renderHook(() => useGoToRecordShortcut(true, open));
        const dialog = document.createElement('div');
        dialog.setAttribute('role', 'dialog');
        document.body.appendChild(dialog);
        press({ key: 'g', ctrlKey: true });
        expect(open).not.toHaveBeenCalled();
    });
});
