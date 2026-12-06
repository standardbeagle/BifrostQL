import { describe, it, expect } from 'vitest';
import { sidebarNavVisibility } from './main-frame';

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
