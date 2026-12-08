import { test, expect } from '@playwright/test';
import { runQuickstart, openTable, dataGrid, dataRows, gridSettled } from './helpers';

/**
 * Nested master-detail drill: selecting a row in a table that has child tables
 * opens those children in a detail panel beneath it, and selecting a child row
 * opens ITS children one level deeper. Regression guard for the bug where the
 * detail panel was one level only — selecting a post under an author showed
 * nothing beneath (fixed by making edit-db's DetailPanel recurse).
 */
test.describe('Nested master-detail drill (Blog)', () => {
  test.beforeEach(async ({ page }) => {
    await runQuickstart(page, 'Blog');
  });

  test('author → posts → comments each open beneath the previous', async ({ page }) => {
    await openTable(page, 'authors');
    const grids = page.locator('table:has(td[data-col-id])');

    // Select an author row (click its primary-key cell, not a link/button).
    await dataRows(page).first().locator('td[data-col-id]').nth(1).click();

    // Posts (a child of authors) open in a detail panel beneath the grid.
    await expect(grids).toHaveCount(2, { timeout: 10_000 });
    await expect(page.getByText('Detail:')).toHaveCount(1);

    // Select a post in that detail panel — its children (comments) must open
    // in a further detail panel beneath, i.e. the next level down.
    await grids.nth(1).locator('tbody tr').first().locator('td[data-col-id]').nth(1).click();

    await expect(grids).toHaveCount(3, { timeout: 10_000 });
    await expect(page.getByText('Detail:')).toHaveCount(2);
  });
});

/**
 * Filmed at 1920x1080 with 150% zoom (1280x720 CSS px): with a detail panel
 * open, selecting a row one level down left a grid about 20px tall, one row
 * between its toolbar and pager. A nested level was given 11rem as a whole
 * box, so a wrapped toolbar ate its rows; the main grid above the
 * fixed-height detail panel was squeezed the same way. Every grid on screen
 * keeps its header and three rows, and the pane scrolls instead.
 */
test.describe('Nested detail levels keep a band of rows', () => {
  for (const viewport of [{ width: 1280, height: 720 }, { width: 1024, height: 560 }, { width: 820, height: 600 }]) {
    test(`every grid keeps its header and three rows at ${viewport.width}x${viewport.height}`, async ({ page }) => {
      await page.setViewportSize(viewport);
      await runQuickstart(page, 'Blog');
      await openTable(page, 'authors');
      const grids = page.locator('table:has(td[data-col-id])');
      await dataRows(page).first().locator('td[data-col-id]').nth(1).click();
      await expect(grids).toHaveCount(2, { timeout: 10_000 });
      await gridSettled(page);
      await grids.nth(1).locator('tbody tr').first().locator('td[data-col-id]').nth(1).click();
      await expect(grids).toHaveCount(3, { timeout: 10_000 });
      await gridSettled(page);

      const bodies = await grids.evaluateAll((tables) => tables.map((t) => {
        const body = t.closest('[aria-busy]') as HTMLElement;
        const row = t.querySelector('tbody tr:not([data-grid-spacer])')!.getBoundingClientRect().height;
        const header = t.querySelector('thead')!.getBoundingClientRect().height;
        return { body: body.clientHeight, need: Math.floor(header + 3 * row) };
      }));
      expect(bodies).toHaveLength(3);
      // Every level at once, so a failure names each grid that is short.
      const short = bodies.flatMap(({ body, need }, level) => (body < need ? [`grid ${level}: ${body}px of ${need}px`] : []));
      expect(short).toEqual([]);
      // The rest is reached by scrolling, not cut off: the deepest grid's pager scrolls into view.
      const lastPager = grids.nth(2).locator('xpath=ancestor::div[@aria-busy]/following-sibling::div[1]');
      await lastPager.scrollIntoViewIfNeeded();
      await expect(lastPager).toBeInViewport();
    });
  }
});
