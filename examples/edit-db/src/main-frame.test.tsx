import { describe, it, expect } from 'vitest';
import { initialSidebarOpen, isNarrowWindow, MAIN_CELL, SIDEBAR_DRAWER_CELL, SIDEBAR_GRID_COLUMNS, sidebarNavVisibility } from './main-frame';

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

// jsdom evaluates no media queries, so this pins the classes.
describe('sidebar grid placement', () => {
  it('keeps the table list a column at md and wider, where there is no toggle', () => {
    expect(SIDEBAR_GRID_COLUMNS.split(/\s+/)).toContain('md:grid-cols-[var(--sidebar-width)_1fr]');
  });

  // R1-14: open on a 375px phone the table list was a 240px column and left
  // the grid 135px; below md it is a drawer over the grid, which keeps the
  // whole width.
  it('lays the open table list over the grid below md instead of beside it', () => {
    expect(SIDEBAR_GRID_COLUMNS.split(/\s+/)).toContain('grid-cols-1');
    const drawer = SIDEBAR_DRAWER_CELL.split(/\s+/);
    const main = MAIN_CELL.split(/\s+/);
    for (const cell of ['max-md:col-start-1', 'max-md:row-start-2']) {
      expect(drawer).toContain(cell);
      expect(main).toContain(cell);
    }
    expect(drawer).toContain('max-md:z-40');
  });
});

describe('isNarrowWindow', () => {
  const win = (wide: boolean) => ({ matchMedia: (q: string) => ({ matches: q === '(min-width: 768px)' && wide }) });
  it('is true below md only, so a picked table closes the drawer there and nowhere else', () => {
    expect(isNarrowWindow(win(false))).toBe(true);
    expect(isNarrowWindow(win(true))).toBe(false);
    expect(isNarrowWindow(undefined)).toBe(false);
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
