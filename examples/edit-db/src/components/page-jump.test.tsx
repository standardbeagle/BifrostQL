import { describe, it, expect, vi } from 'vitest';
import { render, screen, fireEvent } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { PageJump } from './page-jump';

function setup(pageIndex = 0, pageCount = 12) {
    const onPageIndexChange = vi.fn();
    const announce = vi.fn();
    render(<PageJump pageIndex={pageIndex} pageCount={pageCount} onPageIndexChange={onPageIndexChange} announce={announce} />);
    const input = screen.getByRole('textbox', { name: 'Go to page' });
    return { input, onPageIndexChange, announce };
}

describe('PageJump', () => {
    it('goes to the typed page on Enter and announces it', () => {
        const { input, onPageIndexChange, announce } = setup();
        fireEvent.change(input, { target: { value: '7' } });
        fireEvent.submit(input.closest('form')!);
        expect(onPageIndexChange).toHaveBeenCalledWith(6);
        expect(announce).toHaveBeenCalledWith('Page 7 of 12');
        expect(input).toHaveValue('');
    });

    it('goes from the Go button', () => {
        const { input, onPageIndexChange } = setup();
        fireEvent.change(input, { target: { value: '12' } });
        fireEvent.click(screen.getByRole('button', { name: 'Go' }));
        expect(onPageIndexChange).toHaveBeenCalledWith(11);
    });

    it.each(['0', '13', '2.5', 'x', '-1'])('refuses %s with the valid range, and stays put', (value) => {
        const { input, onPageIndexChange } = setup();
        fireEvent.change(input, { target: { value } });
        fireEvent.submit(input.closest('form')!);
        expect(onPageIndexChange).not.toHaveBeenCalled();
        expect(screen.getByRole('alert')).toHaveTextContent('Enter a page from 1 to 12.');
        expect(input).toHaveAttribute('aria-invalid', 'true');
        expect(input).toHaveAccessibleDescription('Enter a page from 1 to 12.');
    });
});
