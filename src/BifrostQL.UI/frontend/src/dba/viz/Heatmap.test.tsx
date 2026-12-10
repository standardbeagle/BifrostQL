// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { Heatmap } from './Heatmap';
import { cellText, heatColor, heatDomain, heatShare } from './heatmap-model';

afterEach(cleanup);

const rows = [{ key: 'orders', label: 'dbo.orders' }, { key: 'lines', label: 'dbo.order_lines' }];
const columns = [{ key: '0', label: 'Index 1' }, { key: '1', label: 'Index 2' }];
const cells = [
  { row: 'orders', column: '0', value: 0.9, label: 'ix_orders_customer: 90 reads, 5 writes' },
  { row: 'orders', column: '1', value: -1, label: 'ix_orders_email: 0 reads, 40 writes' },
  { row: 'lines', column: '0', value: 0 },
];

describe('heatmap model', () => {
  it('spans the values sequentially and symmetrically around zero when diverging', () => {
    expect(heatDomain([2, 8, null], 'sequential')).toEqual([2, 8]);
    expect(heatDomain([5], 'sequential')).toEqual([0, 5]);
    expect(heatDomain([-3, 1], 'diverging')).toEqual([-3, 3]);
    expect(heatDomain([], 'sequential')).toEqual([0, 1]);
  });

  it('places a value in its domain, clamped, and null stays null', () => {
    expect(heatShare(5, [0, 10], 'sequential')).toBe(0.5);
    expect(heatShare(20, [0, 10], 'sequential')).toBe(1);
    expect(heatShare(-2, [-4, 4], 'diverging')).toBe(-0.5);
    expect(heatShare(null, [0, 1], 'sequential')).toBeNull();
    expect(heatShare(Number.NaN, [0, 1], 'sequential')).toBeNull();
  });

  it('paints with theme tokens only, stronger for a larger share and a second hue below zero', () => {
    const weak = heatColor(0, 'sequential');
    const strong = heatColor(1, 'sequential');
    expect(strong).toContain('var(--accent-action) 100%');
    expect(weak).toContain('var(--accent-action) 12%');
    expect(heatColor(-1, 'diverging')).toContain('var(--accent-warning)');
    expect(heatColor(null, 'sequential')).toBe('transparent');
    for (const c of [weak, strong, heatColor(-0.5, 'diverging')]) expect(c).not.toMatch(/#[0-9a-f]{3}|rgba?\(|hsla?\(/i);
  });

  it('reads a cell as row, column and its label or value', () => {
    expect(cellText(cells[0], rows[0], columns[0], String)).toBe('dbo.orders, Index 1: ix_orders_customer: 90 reads, 5 writes');
    expect(cellText(undefined, rows[1], columns[1], String)).toBe('dbo.order_lines, Index 2: no data');
  });
});

describe('Heatmap', () => {
  it('is a grid with one Tab stop and a text equivalent on every cell', () => {
    render(<Heatmap title="Index usage" rows={rows} columns={columns} cells={cells} scale="diverging" />);
    const grid = screen.getByRole('grid', { name: /Index usage/ });
    const gridcells = within(grid).getAllByRole('gridcell');
    expect(gridcells).toHaveLength(4);
    expect(gridcells.filter((c) => c.tabIndex === 0)).toHaveLength(1);
    expect(gridcells.map((c) => c.getAttribute('aria-label'))).toEqual([
      'dbo.orders, Index 1: ix_orders_customer: 90 reads, 5 writes',
      'dbo.orders, Index 2: ix_orders_email: 0 reads, 40 writes',
      'dbo.order_lines, Index 1: 0',
      'dbo.order_lines, Index 2: no data',
    ]);
    expect(within(grid).getAllByRole('rowheader').map((h) => h.textContent)).toEqual(['dbo.orders', 'dbo.order_lines']);
  });

  it('moves focus with the arrow keys and activates a cell with Enter', () => {
    const activate = vi.fn();
    render(<Heatmap title="Index usage" rows={rows} columns={columns} cells={cells} onCellActivate={activate} />);
    const [first, second, third] = screen.getAllByRole('gridcell');
    first.focus();
    fireEvent.keyDown(first, { key: 'ArrowRight' });
    expect(document.activeElement).toBe(second);
    expect(second.tabIndex).toBe(0);
    expect(first.tabIndex).toBe(-1);
    fireEvent.keyDown(second, { key: 'ArrowDown' });
    expect(document.activeElement).toBe(screen.getAllByRole('gridcell')[3]);
    fireEvent.keyDown(document.activeElement!, { key: 'Home' });
    expect(document.activeElement).toBe(third);
    fireEvent.keyDown(third, { key: 'Enter' });
    expect(activate).toHaveBeenCalledWith(cells[2]);
    fireEvent.keyDown(screen.getAllByRole('gridcell')[3], { key: 'Enter' });
    expect(activate).toHaveBeenCalledTimes(1);
  });

  it('shows the same values as a plain table on request', () => {
    render(<Heatmap title="Index usage" rows={rows} columns={columns} cells={cells} />);
    fireEvent.click(screen.getByRole('button', { name: 'Show as table' }));
    expect(screen.queryByRole('grid')).toBeNull();
    const table = screen.getByRole('table', { name: /Index usage/ });
    expect(within(table).getAllByRole('row')).toHaveLength(4);
    expect(table.textContent).toContain('ix_orders_email: 0 reads, 40 writes');
    expect(screen.getByRole('button', { name: 'Show as heatmap' }).getAttribute('aria-pressed')).toBe('true');
  });

  it('says so when there is nothing to show', () => {
    render(<Heatmap title="Waits" rows={[]} columns={columns} cells={[]} />);
    expect(screen.getByText('Waits: nothing to show.')).toBeTruthy();
  });
});
