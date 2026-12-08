import { describe, expect, it, beforeAll } from 'vitest';
import { act, render } from '@testing-library/react';
import { useState } from 'react';
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from './select';

// jsdom lacks the pointer/scroll APIs Radix Select touches when it opens.
beforeAll(() => {
    Element.prototype.hasPointerCapture ??= () => false;
    Element.prototype.setPointerCapture ??= () => undefined;
    Element.prototype.releasePointerCapture ??= () => undefined;
    Element.prototype.scrollIntoView ??= () => undefined;
});

describe('SelectContent', () => {
    it('opens as a popper anchored to the trigger by default', () => {
        // Radix "item-aligned" mode slides the list so the selected item covers
        // the trigger; inside a scrolling dialog that put a long FK list well
        // away from its label. Popper mode is the one that renders beneath the
        // trigger — and only popper mounts the popper content wrapper.
        render(
            <Select open value="a">
                <SelectTrigger><SelectValue /></SelectTrigger>
                <SelectContent>
                    <SelectItem value="a">A</SelectItem>
                    <SelectItem value="b">B</SelectItem>
                </SelectContent>
            </Select>,
        );
        expect(document.querySelector('[data-radix-popper-content-wrapper]')).not.toBeNull();
        expect(document.querySelector('[data-slot="select-content"]')).not.toBeNull();
    });

    it('still honours an explicit item-aligned position', () => {
        render(
            <Select open value="a">
                <SelectTrigger><SelectValue /></SelectTrigger>
                <SelectContent position="item-aligned">
                    <SelectItem value="a">A</SelectItem>
                </SelectContent>
            </Select>,
        );
        expect(document.querySelector('[data-radix-popper-content-wrapper]')).toBeNull();
        expect(document.querySelector('[data-slot="select-content"]')).not.toBeNull();
    });

    // R1-16: Radix Select hides the page with aria-hidden while the list is
    // open, but the page's buttons stayed focusable (axe aria-hidden-focus,
    // serious, with the grid's Group by open). The page is inert instead, and
    // comes back when the list closes.
    it('makes the page inert while open, and restores it on close', () => {
        let setOpen: (open: boolean) => void = () => undefined;
        function Harness() {
            const [open, set] = useState(true);
            setOpen = set;
            return (
                <div>
                    <button type="button">Elsewhere</button>
                    <Select open={open} onOpenChange={set} value="a">
                        <SelectTrigger><SelectValue /></SelectTrigger>
                        <SelectContent>
                            <SelectItem value="a">A</SelectItem>
                        </SelectContent>
                    </Select>
                </div>
            );
        }
        const { container } = render(<Harness />);
        expect(container.closest('[inert]')).not.toBeNull();
        expect(document.querySelector('[data-slot="select-content"]')!.closest('[inert]')).toBeNull();
        act(() => setOpen(false));
        expect(document.querySelector('[data-slot="select-content"]')).toBeNull();
        expect(document.querySelector('[inert]')?.outerHTML.slice(0, 200) ?? null).toBeNull();
    });

    it('leaves an element that was already inert inert after closing', () => {
        const outside = document.createElement('div');
        outside.setAttribute('inert', '');
        document.body.appendChild(outside);
        const { unmount } = render(
            <Select open value="a">
                <SelectTrigger><SelectValue /></SelectTrigger>
                <SelectContent><SelectItem value="a">A</SelectItem></SelectContent>
            </Select>,
        );
        unmount();
        expect(outside.hasAttribute('inert')).toBe(true);
        outside.remove();
    });
});
