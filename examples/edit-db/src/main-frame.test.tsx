import { describe, it, expect, afterEach, vi } from 'vitest';
import { act, renderHook } from '@testing-library/react';
import { initialSidebarOpen, isNarrowWindow, MAIN_CELL, SIDEBAR_DRAWER_CELL, SIDEBAR_GRID_COLUMNS, sidebarNavVisibility, useDrawerFocusHandoff, useSidebarDrawer } from './main-frame';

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

describe('useSidebarDrawer', () => {
  // A window whose width can cross md, firing the media list's change event as a browser does.
  function resizableWindow(wide: boolean) {
    const listeners = new Set<() => void>();
    const list = (q: string) => ({
      get matches() { return q === '(min-width: 768px)' && wide; },
      addEventListener: (_: string, fn: () => void) => listeners.add(fn),
      removeEventListener: (_: string, fn: () => void) => listeners.delete(fn),
    });
    vi.stubGlobal('matchMedia', list);
    return { resize(next: boolean) { wide = next; act(() => listeners.forEach((fn) => fn())); } };
  }
  afterEach(() => vi.unstubAllGlobals());

  it('closes the drawer when the window narrows past md, and leaves it closed on widening', () => {
    const win = resizableWindow(true);
    const { result } = renderHook(() => useSidebarDrawer('/orders'));
    expect(result.current[0]).toBe(true);
    win.resize(false);
    expect(result.current[0]).toBe(false);
    win.resize(true);
    expect(result.current[0]).toBe(false);
  });

  it('keeps a drawer opened on a narrow window open until a table is picked', () => {
    resizableWindow(false);
    const { result, rerender } = renderHook(({ path }) => useSidebarDrawer(path), { initialProps: { path: '/orders' } });
    expect(result.current[0]).toBe(false);
    act(() => result.current[1](true));
    rerender({ path: '/orders' });
    expect(result.current[0]).toBe(true);
    rerender({ path: '/customers' });
    expect(result.current[0]).toBe(false);
  });
});

describe('useDrawerFocusHandoff', () => {
  function page(focusInNav: boolean) {
    document.body.innerHTML = '<nav><input aria-label="Search tables"><a href="/customers">Customers</a></nav><main id="edit-db-main" tabindex="-1"></main><button>Elsewhere</button>';
    const nav = document.querySelector('nav')!;
    (focusInNav ? nav.querySelector('a')! : document.querySelector('button')!).focus();
    return { current: nav };
  }
  const narrow = (isNarrow: boolean) => vi.stubGlobal('matchMedia', () => ({ matches: !isNarrow }));
  afterEach(() => { vi.unstubAllGlobals(); document.body.innerHTML = ''; });

  it('moves focus from the closing drawer to the grid region on a narrow window', () => {
    narrow(true);
    const navRef = page(true);
    const { rerender } = renderHook(({ open }) => useDrawerFocusHandoff(open, navRef), { initialProps: { open: true } });
    expect(document.activeElement?.textContent).toBe('Customers');
    rerender({ open: false });
    expect(document.activeElement?.id).toBe('edit-db-main');
  });

  it('leaves focus outside the drawer, and a wide window\'s column, alone', () => {
    narrow(true);
    const outside = page(false);
    const a = renderHook(({ open }) => useDrawerFocusHandoff(open, outside), { initialProps: { open: true } });
    a.rerender({ open: false });
    expect(document.activeElement?.textContent).toBe('Elsewhere');
    a.unmount();

    narrow(false);
    const wide = page(true);
    const b = renderHook(({ open }) => useDrawerFocusHandoff(open, wide), { initialProps: { open: true } });
    b.rerender({ open: false });
    expect(document.activeElement?.textContent).toBe('Customers');
  });
});
