import { describe, it, expect, vi } from 'vitest';
import { act, render, screen } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { useEffect, useRef } from 'react';
import { ToastProvider, useToast, useToastClearance } from './useToast';

let show: (message: string) => void = () => undefined;
function Trigger() {
    const { toast } = useToast();
    useEffect(() => { show = (message) => toast(message, 'error'); }, [toast]);
    return null;
}

describe('toast dismiss button', () => {
    // WCAG 2.2 target size (axe target-size, serious): the bare 14 px icon was
    // the whole target. The filter chips' remove buttons hit the same rule.
    it('is at least a 24 px target', () => {
        render(<ToastProvider><Trigger /></ToastProvider>);
        act(() => show('Save failed'));
        const dismiss = screen.getByRole('button', { name: 'Dismiss notification' });
        expect(dismiss).toHaveClass('size-6');
    });
});

describe('toast placement', () => {
    // R2-18: toasts sat at a fixed bottom-4 right-4 and covered the grid's
    // pager (its buttons and "Page 1 of 4 · 50 rows") right after a save.
    function Pager({ top }: { top: number }) {
        const ref = useRef<HTMLDivElement>(null);
        useToastClearance(ref);
        return <div ref={ref} data-top={top} />;
    }

    it('sits above a mounted pager and returns to the corner when it goes', () => {
        const rect = vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockImplementation(function (this: HTMLElement) {
            const top = Number(this.dataset.top ?? 0);
            return { top, bottom: top + 40, left: 0, right: 100, width: 100, height: 40, x: 0, y: top, toJSON: () => ({}) } as DOMRect;
        });
        try {
            const height = window.innerHeight;
            const { rerender } = render(<ToastProvider><Trigger /><Pager top={height - 40} /></ToastProvider>);
            act(() => show('Saved'));
            // 40 px of pager plus an 8 px gap above it.
            expect(screen.getByTestId('toast-region').style.bottom).toBe('48px');
            rerender(<ToastProvider><Trigger /></ToastProvider>);
            expect(screen.getByTestId('toast-region').style.bottom).toBe('16px');
        } finally {
            rect.mockRestore();
        }
    });
});
