import { test, expect, Locator } from '@playwright/test';
import { runQuickstart, openTable, openEditRow } from './helpers';

/**
 * Grid polish from UI review round 2:
 *  - R2-18: the save toast covered the pager's buttons and its
 *    "Page 1 of 4 · 50 rows" text.
 */

type Box = { left: number; right: number; top: number; bottom: number };
const box = async (locator: Locator): Promise<Box> => {
  const b = (await locator.boundingBox())!;
  return { left: b.x, right: b.x + b.width, top: b.y, bottom: b.y + b.height };
};
const overlaps = (a: Box, b: Box) => a.left < b.right - 0.5 && b.left < a.right - 0.5 && a.top < b.bottom - 0.5 && b.top < a.bottom - 0.5;

test.describe('Grid polish (E-commerce customers)', () => {
  test.beforeEach(async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 900 });
    await runQuickstart(page, 'E-commerce');
    await openTable(page, 'customers');
  });

  test('the save toast stacks above the pager instead of covering it', async ({ page }) => {
    const dialog = await openEditRow(page);
    const phone = dialog.locator('#phone');
    await phone.fill(`555-${Date.now() % 10000}`);
    await dialog.getByRole('button', { name: 'Save', exact: true }).click();
    await expect(dialog).toBeHidden({ timeout: 10_000 });
    const toast = page.getByRole('region', { name: 'Notifications' }).getByRole('status').first();
    await expect(toast).toBeVisible();

    const pager = page.getByText(/^Page \d+ of \d+/).locator('xpath=ancestor::div[contains(@class,"border-t")][1]');
    const pagerBox = await box(pager);
    const toastBox = await box(toast);
    // Control: the toast is on the pager's side of the window, so a covering is possible.
    expect(toastBox.right).toBeGreaterThan(pagerBox.right - 300);
    expect(overlaps(toastBox, pagerBox), 'toast over the pager').toBe(false);
    expect(toastBox.bottom).toBeLessThanOrEqual(pagerBox.top);
  });
});
