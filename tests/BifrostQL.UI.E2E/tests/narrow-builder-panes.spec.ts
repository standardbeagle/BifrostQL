import { test, expect, Page, Locator } from '@playwright/test';
import { runQuickstart } from './helpers';

/**
 * A-04 / A-05: at 375 px the query builder's Add button and the form builder's
 * order arrows lay past .bifrost-pane's clip, beside a fixed-width table list or
 * field editor. app.css's .bifrost-split stacks those columns below 640 px.
 * "Reachable" is what a pointer gets: after scrolling the control into view
 * through boxes a user can scroll, it lies inside the window and is the
 * element hit at its centre.
 */
async function reachable(control: Locator): Promise<{ inside: boolean; hit: boolean; box: string }> {
  // Scrolled the way a user brings it whole into view (Playwright's
  // scrollIntoViewIfNeeded leaves a partly visible control where it is). A
  // script can scroll an overflow:hidden box, a user cannot: that is how the
  // controls hid past .bifrost-pane's clip, so any such scroll is undone.
  return control.evaluate((el) => {
    el.scrollIntoView({ block: 'center', inline: 'center' });
    for (let box = el.parentElement; box; box = box.parentElement) {
      const style = getComputedStyle(box);
      if (/hidden|clip/.test(style.overflowX)) box.scrollLeft = 0;
      if (/hidden|clip/.test(style.overflowY)) box.scrollTop = 0;
    }
    const b = el.getBoundingClientRect();
    const x = (b.left + b.right) / 2;
    const y = (b.top + b.bottom) / 2;
    const top = document.elementFromPoint(x, y);
    return {
      inside: b.width > 0 && b.left >= 0 && b.right <= window.innerWidth && b.top >= 0 && b.bottom <= window.innerHeight,
      hit: !!top && (top === el || el.contains(top)),
      box: `[${Math.round(b.left)}..${Math.round(b.right)} x ${Math.round(b.top)}..${Math.round(b.bottom)}] in ${window.innerWidth}x${window.innerHeight}`,
    };
  });
}

async function openNarrow(page: Page, pane: string) {
  await runQuickstart(page, 'IoT Sensors');
  await page.setViewportSize({ width: 375, height: 667 });
  await page.getByRole('combobox', { name: 'Editor pane' }).selectOption({ label: pane });
}

test.describe('Builder panes at 375 px', () => {
  test('the query builder palette Add button is reachable', async ({ page }) => {
    await openNarrow(page, 'Query builder');
    await page.getByRole('searchbox', { name: 'Search tables' }).fill('Sensors');
    const add = page.getByRole('button', { name: 'Add Sensors' });
    await expect(add).toBeAttached({ timeout: 20_000 });
    const r = await reachable(add);
    expect(r.inside, r.box).toBe(true);
    expect(r.hit, r.box).toBe(true);
    await add.click();
    await expect(page.locator('.qbe-canvas')).toContainText('Sensors');
  });

  test('the form builder field label and order arrows are reachable', async ({ page }) => {
    await openNarrow(page, 'Form builder');
    const table = page.locator('main.bifrost-pane select:visible').first();
    await expect(table).toBeVisible({ timeout: 20_000 });
    await table.selectOption({ label: 'Sensor Readings' });
    for (const control of [page.getByRole('textbox', { name: 'Label for reading_id' }), page.getByRole('button', { name: 'Move reading_id up' })]) {
      await expect(control).toBeAttached({ timeout: 20_000 });
      const r = await reachable(control);
      expect(r.inside, r.box).toBe(true);
      expect(r.hit, r.box).toBe(true);
    }
  });

  // The saved-query list (200 px) sat beside the builder in a plain flex row,
  // leaving the builder 175 px of a 375 px window. The row is a .bifrost-split:
  // the list goes above the builder, both at the pane width.
  test('the saved-query list goes above the builder', async ({ page }) => {
    await openNarrow(page, 'Query builder');
    const list = page.getByRole('navigation', { name: 'Saved queries' });
    const builder = page.locator('.qbe').first();
    await expect(builder.getByRole('searchbox', { name: 'Search tables' })).toBeVisible({ timeout: 20_000 });
    const l = (await list.boundingBox())!;
    const b = (await builder.boundingBox())!;
    expect(b.y, `list ${JSON.stringify(l)} builder ${JSON.stringify(b)}`).toBeGreaterThanOrEqual(l.y + l.height - 1);
    expect(b.width).toBeGreaterThan(375 * 0.9);
    expect(b.x + b.width).toBeLessThanOrEqual(375.5);
    await expect(page.getByRole('separator', { name: 'Resize saved query list' })).toBeHidden();
  });
});
