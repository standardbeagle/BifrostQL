import { describe, it, expect } from 'vitest';
import { initialSidebarOpen, sidebarGridColumns, sidebarNavVisibility } from './main-frame';

// jsdom has no layout, so this pins the mechanism: a closed sidebar must stay
// in the grid (visibility), never leave it (display: none), or <main> moves
// into the sidebar's 0px column and the grid disappears.
describe('sidebarNavVisibility', () => {
  it('keeps a closed sidebar in the grid flow', () => {
    const cls = sidebarNavVisibility(false).split(/\s+/);
    expect(cls).not.toContain('hidden');
    expect(cls).toContain('invisible');
  });

  it('shows an open sidebar', () => {
    expect(sidebarNavVisibility(true).split(/\s+/)).not.toContain('invisible');
  });
});

// jsdom evaluates no media queries, so this pins the classes: the toggle is
// md:hidden, so a closed sidebar must get its track back at md and wider.
describe('sidebarGridColumns', () => {
  it('restores a closed sidebar track at md and wider, where there is no toggle', () => {
    const cls = sidebarGridColumns(false).split(/\s+/);
    expect(cls).toContain('grid-cols-[0px_1fr]');
    expect(cls).toContain('md:grid-cols-[var(--sidebar-width)_1fr]');
  });

  it('sizes an open sidebar from the resize width', () => {
    expect(sidebarGridColumns(true).split(/\s+/)).toEqual(['grid-cols-[var(--sidebar-width)_1fr]']);
  });
});

// UI-059: the sidebar opened on a 375px phone and left the grid a sliver.
describe('initialSidebarOpen', () => {
  const win = (wide: boolean) => ({ matchMedia: (q: string) => ({ matches: q === '(min-width: 768px)' && wide }) });
  it('starts closed below md and open at md and wider', () => {
    expect(initialSidebarOpen(win(false))).toBe(false);
    expect(initialSidebarOpen(win(true))).toBe(true);
  });
});
