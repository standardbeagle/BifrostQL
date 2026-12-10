import { test, expect, type Page, type Locator } from '@playwright/test';
import { runQuickstart, openTable, dataRows, gridSettled } from './helpers';

/**
 * T-01: a hovered row's Copy/Edit/Delete toolbar floated over the row's right
 * edge, on top of the last cell. On a table with child rows that cell ends in
 * an "Open in side column" button, and the toolbar's Delete sat right on it:
 * a click aimed at the button opened "Delete 1 row?" instead. The toolbar now
 * lives in a column of its own and covers no cell's control.
 *
 * Every control of the hovered row is hit-tested at its centre: the topmost
 * element there must be the control itself, not the toolbar. Run at the size
 * the tour was filmed at (1920x1080 at 150%, 1280x720 CSS px), at 1920x1080,
 * and under a CSS zoom of 1.5 on <html> (an embedding host's UI zoom).
 */
const sizes = [
  { name: '1280x720', viewport: { width: 1280, height: 720 }, zoom: null },
  { name: '1920x1080', viewport: { width: 1920, height: 1080 }, zoom: null },
  { name: '1920x1080 with CSS zoom 1.5', viewport: { width: 1920, height: 1080 }, zoom: '1.5' },
] as const;

async function applyZoom(page: Page, zoom: string | null) {
  if (!zoom) return;
  await page.addInitScript((z) => {
    const apply = () => { document.documentElement.style.zoom = z; };
    if (document.documentElement) apply();
    else document.addEventListener('readystatechange', apply, { once: true });
  }, zoom);
}

/** The row's controls (outside the toolbar) whose centre is on screen but not on the control. */
async function coveredControls(row: Locator) {
  return row.evaluate((tr) => {
    const scroller = tr.closest('[data-grid-body]')!.getBoundingClientRect();
    // Located page-wide: the old toolbar floated outside the <tr>.
    const toolbar = document.querySelector('button[aria-label="Delete row"]')?.parentElement ?? null;
    const controls = [...tr.querySelectorAll<HTMLElement>('a[href],button,input,[role="checkbox"]')]
      .filter((el) => !toolbar?.contains(el));
    const checked: string[] = [];
    const covered: string[] = [];
    for (const el of controls) {
      const b = el.getBoundingClientRect();
      const x = (b.left + b.right) / 2;
      const y = (b.top + b.bottom) / 2;
      if (x < scroller.left || x > scroller.right || y < scroller.top || y > scroller.bottom) continue;
      // Scrolled under the pinned actions column: out of view, not a target.
      const pinned = tr.querySelector('td[data-col-id="_actions"]')?.getBoundingClientRect();
      if (pinned && x >= pinned.left && x <= pinned.right && !el.closest('td[data-col-id="_actions"]')) continue;
      const name = `${el.closest('td')?.dataset.colId}: ${el.getAttribute('aria-label') ?? el.textContent?.trim()}`;
      checked.push(name);
      const hit = document.elementFromPoint(x, y);
      if (!hit || !el.contains(hit)) {
        covered.push(`${name} under ${hit?.closest('button')?.getAttribute('aria-label') ?? hit?.tagName}`);
      }
    }
    return { checked, covered, toolbar: !!toolbar };
  });
}

test.describe('Row actions cover no control of the row (Blog)', () => {
  for (const { name, viewport, zoom } of sizes) {
    test(`at ${name}`, async ({ page }) => {
      await page.setViewportSize(viewport);
      await applyZoom(page, zoom);
      await runQuickstart(page, 'Blog');

      for (const table of ['authors', 'posts']) {
        await openTable(page, table);
        const row = dataRows(page).first();
        // Scrolled fully left, then fully right (a wide grid's last column in view).
        for (const edge of ['left', 'right'] as const) {
          const point = await row.evaluate((tr, e) => {
            const box = tr.closest('[data-slot="table-container"]') as HTMLElement;
            box.scrollLeft = e === 'left' ? 0 : box.scrollWidth;
            const view = box.getBoundingClientRect();
            const r = tr.getBoundingClientRect();
            return { x: view.left + view.width / 3, y: r.top + r.height / 2 };
          }, edge);
          // The pointer rests in the row, which brings up its toolbar.
          await page.mouse.move(1, 1);
          await page.mouse.move(point.x, point.y);
          await expect(page.getByRole('button', { name: 'Delete row' })).toBeVisible();
          const m = await coveredControls(row);
          const at = `${table}, scrolled ${edge}`;
          // Control: the toolbar is up, and the row has on-screen controls to test.
          expect(m.toolbar, `${at}: toolbar up`).toBe(true);
          expect(m.checked.length, `${at}: controls checked`).toBeGreaterThan(0);
          expect(m.covered, `${at}: controls under the toolbar`).toEqual([]);
        }
      }
    });
  }

  test('a click on the last cell\'s "Open in side column" opens the side column, not the delete confirm', async ({ page }) => {
    await page.setViewportSize({ width: 1280, height: 720 });
    await runQuickstart(page, 'Blog');
    await openTable(page, 'authors');
    const row = dataRows(page).first();
    const button = row.locator('td[data-col-id]').filter({ has: page.getByRole('button', { name: 'Open in side column' }) })
      .last().getByRole('button', { name: 'Open in side column' });
    // At 1280 px the authors grid scrolls sideways and Posts, its last column,
    // starts out of view: scroll it in, as a reader would. It must stop short
    // of the pinned actions column, not under it.
    await button.scrollIntoViewIfNeeded();
    const box = (await button.boundingBox())!;
    const x = box.x + box.width / 2;
    const y = box.y + box.height / 2;
    // The pointer comes to rest on the button, which brings up the row's toolbar.
    await page.mouse.move(x, y);
    await expect(page.getByRole('button', { name: 'Delete row' })).toBeVisible();
    // A real pointer click at the button's centre: whatever is topmost there takes it.
    await page.mouse.click(x, y);
    // The drill opens Posts scoped to this author (with a drill breadcrumb), and no confirm.
    await expect(page.getByRole('navigation', { name: 'Drill-down breadcrumb' })).toBeVisible({ timeout: 10_000 });
    await gridSettled(page);
    await expect(page.locator('[role=dialog]').filter({ hasText: /Delete \d+ row/ })).toHaveCount(0);
  });
});
