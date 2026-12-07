// @vitest-environment jsdom
/**
 * UI-061: the character counter was a live region, so a screen reader read
 * "12/50", "13/50", ... over every keystroke. Only the last 10 characters and
 * the limit are announced now; the visible count is not live.
 */
import { describe, it, expect } from 'vitest';
import { render, screen } from '@testing-library/react';
import { CharacterCounter } from './data-edit';

describe('CharacterCounter', () => {
    it('announces nothing while there is room', () => {
        const { container } = render(<CharacterCounter current={12} max={50} />);
        expect(screen.getByTestId('char-counter-status').textContent).toBe('');
        // The visible count is outside every live region.
        const count = screen.getByText('12/50');
        expect(count.closest('[aria-live]')).toBeNull();
        expect(container.querySelectorAll('[aria-live]')).toHaveLength(1);
    });

    it('announces the last ten characters and the limit', () => {
        const { rerender } = render(<CharacterCounter current={45} max={50} />);
        expect(screen.getByTestId('char-counter-status').textContent).toBe('5 characters left');
        rerender(<CharacterCounter current={50} max={50} />);
        expect(screen.getByTestId('char-counter-status').textContent).toBe('Character limit reached');
    });
});
