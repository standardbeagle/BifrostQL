// @vitest-environment jsdom
/**
 * An open menu must not hide the page from assistive tech while the page's
 * controls stay focusable (axe aria-hidden-focus): a modal Radix menu set
 * aria-hidden="true" on the app root on every screen with an open menu.
 */
import { describe, it, expect } from 'vitest';
import { render, screen } from '@testing-library/react';
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuTrigger } from './dropdown-menu';

describe('DropdownMenu', () => {
    it('leaves the rest of the page exposed while open', async () => {
        const { container } = render(
            <div>
                <button type="button">Elsewhere</button>
                <DropdownMenu defaultOpen>
                    <DropdownMenuTrigger>Open</DropdownMenuTrigger>
                    <DropdownMenuContent>
                        <DropdownMenuItem>Asc</DropdownMenuItem>
                    </DropdownMenuContent>
                </DropdownMenu>
            </div>,
        );
        expect(await screen.findByRole('menuitem', { name: 'Asc' })).toBeTruthy();
        expect(container.closest('[aria-hidden="true"]')).toBeNull();
        expect(container.hasAttribute('data-aria-hidden')).toBe(false);
    });
});
