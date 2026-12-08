import { describe, it, expect } from 'vitest';
import { act, render, screen } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { useEffect } from 'react';
import { ToastProvider, useToast } from './useToast';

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
