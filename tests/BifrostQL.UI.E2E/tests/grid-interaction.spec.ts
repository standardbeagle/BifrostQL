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

  // T-04: with the pointer resting on a header after a sort click, the column
  // info card's open delay ran out and the card popped over the sorted rows.
  test('a sort click keeps the header card shut until the pointer leaves and comes back', async ({ page }) => {
    await openTable(page, 'products');
    await page.clock.install();
    const label = header(page, /^price$/i);
    await label.hover();
    await page.clock.runFor(100);
    await label.click();
    await page.clock.runFor(1500);
    const card = page.locator('[data-slot="hover-card-content"]');
    await expect(card).toHaveCount(0);
    // Control: the pointer back on the header after leaving opens the card.
    await page.mouse.move(5, 880);
    await page.clock.runFor(500);
    await label.hover();
    await page.clock.runFor(1500);
    await expect(card).toHaveCount(1);
  });

  // The card opened below the header, over the first rows, and stays open while
  // the pointer is on it: a pointer that crossed a header on its way down to
  // the first row landed on the card, and a click there did nothing.
  test('an open header card leaves the first row free for the pointer', async ({ page }) => {
    await openTable(page, 'products');
    const label = header(page, /^price$/i);
    await label.hover();
    const card = page.locator('[data-slot="hover-card-content"][data-state="open"]');
    await expect(card).toHaveCount(1);
    const from = (await label.boundingBox())!;
    const cell = (await dataRows(page).first().locator('td[data-col-id="price"]').boundingBox())!;
    const [x, y] = [from.x + from.width / 2, cell.y + cell.height / 2];
    await page.mouse.move(x, y, { steps: 5 });
    expect(await page.evaluate(([px, py]) => document.elementFromPoint(px, py)?.closest('td')?.dataset.colId, [x, y])).toBe('price');
    await expect(card).toHaveCount(0);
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

test.describe('Delete confirm (Classroom)', () => {
  // R2-05: courses.instructor_id REFERENCES instructors with no ON DELETE rule
  // (NO ACTION). The confirm said the database would refuse the delete and
  // kept "Delete row" live; clicking it sent the doomed delete and stacked a
  // second error.
  test('does not offer a delete the database will refuse', async ({ page }) => {
    await runQuickstart(page, 'Classroom');
    const [{ instructor_id: instructorId, n }] = await sqlRows(page,
      'SELECT instructor_id, COUNT(*) AS n FROM courses GROUP BY instructor_id ORDER BY instructor_id LIMIT 1');
    await openTable(page, 'instructors');
    const row = dataRows(page).filter({ has: page.locator('td[data-col-id="instructor_id"]', { hasText: new RegExp(`^${instructorId}$`) }) }).first();
    // The hovered row shows its actions in its own actions cell.
    await row.hover();
    await page.locator('button[aria-label="Delete row"]').first().click();
    const confirm = page.locator('[role=dialog]').filter({ hasText: /Delete \d+ row/ });
    await expect(confirm.getByTestId('delete-dependents')).toContainText(new RegExp(`${n} Courses still link to it`, 'i'));
    const deleteButton = confirm.getByRole('button', { name: 'Delete row' });
    await expect(deleteButton).toHaveAttribute('aria-disabled', 'true');
    await expect(deleteButton).toHaveAccessibleDescription('Delete or reassign them first.');
    // A click issues its request in the same task, so every request it could
    // send is recorded before the later round trip below returns.
    const deletes: string[] = [];
    page.on('request', (request) => {
      const body = request.postData() ?? '';
      if (/delete\s*:/i.test(body) && !body.includes('DeleteRules')) deletes.push(body);
    });
    // force: aria-disabled fails Playwright's enabled check, but a reader can
    // still press it; the press must send nothing.
    await deleteButton.click({ force: true });
    await confirm.getByRole('button', { name: 'Close' }).click();
    await expect(confirm).toHaveCount(0);
    const [{ c }] = await sqlRows(page, `SELECT COUNT(*) AS c FROM instructors WHERE instructor_id = ${Number(instructorId)}`);
    expect(Number(c)).toBe(1);
    expect(deletes).toEqual([]);
  });
});
