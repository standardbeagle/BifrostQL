import { test, expect, type Page } from '@playwright/test';
import { runQuickstart, openTable, dataRows, sqlRows } from './helpers';

/**
 * Pointer interaction with the grid: header menus and the delete confirm.
 */
test.describe('Grid interaction (E-commerce)', () => {
  test.beforeEach(async ({ page }) => {
    await runQuickstart(page, 'E-commerce');
  });

  const header = (page: Page, label: RegExp) =>
    page.locator('thead').getByRole('button', { name: label }).first();

  // UI-011: clicking a header opened its menu, and the column-info hover card
  // opened over it once its hover delay ran out, and stayed after the pointer
  // left, so a mouse click on Asc landed on the card and the sort never applied.
  // The page clock runs the card's open and close delays without sleeping.
  test('a mouse click on a header menu item is not covered by the hover card', async ({ page }) => {
    await openTable(page, 'products');
    await page.clock.install();
    // The header's menu has its own button; a click on the label sorts (G-20).
    const price = header(page, /^price column actions$/i);
    await price.click();
    const asc = page.getByRole('menuitem', { name: /^asc$/i });
    await expect(asc).toBeVisible();
    await page.clock.runFor(1000);
    await page.mouse.move(5, 880);
    await page.clock.runFor(1000);
    await expect(page.locator('[data-slot="hover-card-content"]')).toHaveCount(0);
    await asc.click();
    // The header cell announces the sort.
    const priceCell = page.locator('thead th').filter({ has: page.getByRole('button', { name: /^price/i }) });
    await expect(priceCell).toHaveAttribute('aria-sort', 'ascending');
  });

  // UI-007: deleting an order cascades its order items away; the confirm said
  // only "Delete 1 row?".
  test('the delete confirm counts the rows that link to the row', async ({ page }) => {
    const [{ order_id: orderId, n }] = await sqlRows(page,
      'SELECT order_id, COUNT(*) AS n FROM order_items GROUP BY order_id ORDER BY order_id LIMIT 1');
    await openTable(page, 'orders');
    const row = dataRows(page).filter({ has: page.locator(`td[data-col-id="order_id"]`, { hasText: new RegExp(`^${orderId}$`) }) }).first();
    await row.hover();
    await page.locator('button[aria-label="Delete row"]').first().click();
    const confirm = page.locator('[role=dialog]').filter({ hasText: /Delete \d+ row/ });
    await expect(confirm.getByTestId('delete-dependents')).toContainText(new RegExp(`${n} Order Items`, 'i'));
    await confirm.getByRole('button', { name: /cancel/i }).click();
  });
});
