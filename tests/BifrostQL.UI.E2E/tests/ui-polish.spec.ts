import { test, expect, Page, Locator } from '@playwright/test';
import { runQuickstart, openTable, openEditRow, dataGrid, dataRows, gridSettled } from './helpers';

/**
 * Grid polish from UI review round 2:
 *  - R2-17: a filtered column that was a later sort key read "Coun…" /
 *    "Credit Li…" (the filter mark, arrow and rank sat beside the label), and
 *    timestamps were cut to "Jan 1, 2025," at the 150 px default width;
 *  - R2-18: the save toast covered the pager's buttons and its
 *    "Page 1 of 4 · 50 rows" text.
 */

type Box = { left: number; right: number; top: number; bottom: number };
const box = async (locator: Locator): Promise<Box> => {
  const b = (await locator.boundingBox())!;
  return { left: b.x, right: b.x + b.width, top: b.y, bottom: b.y + b.height };
};
const overlaps = (a: Box, b: Box) => a.left < b.right - 0.5 && b.left < a.right - 0.5 && a.top < b.bottom - 0.5 && b.top < a.bottom - 0.5;

const head = (page: Page, label: string) => dataGrid(page).locator('thead th')
  .filter({ has: page.getByRole('button', { name: `${label} column actions` }) });

async function closeMenus(page: Page): Promise<void> {
  await expect(async () => {
    if (await page.getByRole('menu').count() > 0) await page.keyboard.press('Escape');
    await expect(page.getByRole('menu')).toHaveCount(0, { timeout: 500 });
  }).toPass({ timeout: 5_000 });
}

test.describe('SQL console layout (E-commerce)', () => {
  // R2-15: the editor's border wrapped only line 1, and an empty band of about
  // 200 px sat between it and Run.
  test('the bordered editor fills its box, with Run right under it', async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 900 });
    await runQuickstart(page, 'E-commerce');
    const button = page.getByRole('button', { name: 'SQL', exact: true });
    await expect(button).toBeVisible({ timeout: 20_000 });
    await button.click();
    await expect(page.locator('.sql-console .cm-content')).toBeVisible({ timeout: 10_000 });
    const slot = await box(page.locator('.sql-console__editor'));
    const editor = await box(page.locator('.sql-console .cm-editor'));
    const run = await box(page.getByRole('button', { name: /^Run/ }));
    // Control: the editor's box is several lines tall.
    expect(slot.bottom - slot.top).toBeGreaterThan(120);
    expect(editor.bottom - editor.top, 'bordered editor height').toBeGreaterThanOrEqual(slot.bottom - slot.top - 1);
    expect(run.top - editor.bottom, 'gap above Run').toBeLessThan(40);
  });

  // Several results shared the pane by shrinking: the "Stopped at the error"
  // line lay over the error box, and a three-row result showed one row.
  test('several results keep their height and never overlap; a long one scrolls inside itself', async ({ page }) => {
    await page.setViewportSize({ width: 1280, height: 640 });
    await runQuickstart(page, 'E-commerce');
    await page.getByRole('button', { name: 'SQL', exact: true }).click();
    const editor = page.locator('.sql-console .cm-content');
    await expect(editor).toBeVisible({ timeout: 10_000 });
    const run = async (sql: string) => {
      await editor.fill(sql);
      await page.getByRole('button', { name: /^Run/ }).click();
    };

    await run('SELECT 1 AS n UNION ALL SELECT 2 UNION ALL SELECT 3;\nSELECT * FROM missing_table;\nSELECT 4 AS n;');
    const skipped = page.locator('.sql-console__statement--skipped');
    await expect(skipped).toContainText('1 later statement was not run', { timeout: 20_000 });
    const grid = page.getByRole('region', { name: /^Statement 1 results/ });
    expect(await grid.evaluate((el) => el.scrollHeight - el.clientHeight), 'rows hidden in a three-row result').toBeLessThanOrEqual(1);
    const error = page.locator('.sql-console__statement--error .sql-console__error');
    expect(overlaps(await box(skipped), await box(error)), 'the stop line over the error').toBe(false);
    // Control: the results are taller than the pane, so they had to share or scroll.
    expect(await page.locator('.sql-console__results').evaluate((el) => el.scrollHeight - el.clientHeight)).toBeGreaterThan(0);

    await run('SELECT a.product_id FROM products a CROSS JOIN products b;');
    await expect(page.locator('.sql-console__statement')).toHaveCount(1, { timeout: 20_000 });
    const long = page.getByRole('region', { name: /^Statement 1 results/ });
    await expect(long.locator('tbody tr').nth(3)).toBeVisible();
    expect(await long.evaluate((el) => el.scrollHeight - el.clientHeight), 'a long result scrolls in its own grid').toBeGreaterThan(100);
    const pane = await box(page.locator('.sql-console__results'));
    expect((await box(long)).bottom).toBeLessThanOrEqual(pane.bottom + 1);
  });
});

test.describe('Grid polish (E-commerce customers)', () => {
  test.beforeEach(async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 900 });
    await runQuickstart(page, 'E-commerce');
    await openTable(page, 'customers');
  });

  test('a filtered, second-key column keeps its whole label, and timestamps fit their column', async ({ page }) => {
    await head(page, 'Last Name').getByRole('button', { name: 'Last Name', exact: true }).click();
    await head(page, 'First Name').getByRole('button', { name: 'First Name', exact: true }).click({ modifiers: ['Shift'] });
    await expect(head(page, 'First Name').getByTestId('sort-rank')).toHaveText('2');
    await page.getByRole('button', { name: 'First Name column actions' }).click();
    await page.getByRole('menuitem', { name: 'Filter' }).press('ArrowRight');
    await page.getByRole('menu').last().getByPlaceholder('Filter value...').fill('a');
    await closeMenus(page);
    await gridSettled(page);
    // Control: the filter is on (its chip is up), so the header carries every marker.
    await expect(page.getByRole('list', { name: 'Active filters' }).getByRole('listitem')).toHaveCount(1);

    const label = head(page, 'First Name').getByRole('button', { name: 'First Name', exact: true }).locator('span').first();
    await expect(label).toHaveText('First Name');
    expect(await label.evaluate((el) => el.scrollWidth - el.clientWidth), 'First Name label truncated').toBeLessThanOrEqual(0);

    // Every Created At value is whole inside its cell.
    const created = dataRows(page).locator('td[data-col-id="created_at"]');
    expect(await created.count()).toBeGreaterThan(0);
    const clipped = await created.evaluateAll((cells) => cells.flatMap((td) => {
      const inner = (td.querySelector('*') ?? td) as HTMLElement;
      const text = (td.textContent ?? '').trim();
      return text && (inner.scrollWidth > inner.clientWidth + 0.5 || td.scrollWidth > td.clientWidth + 0.5) ? [text] : [];
    }));
    expect(clipped, 'timestamps cut off in their cells').toEqual([]);
  });

  // A click on one header's label and then straight on the next left both
  // info cards open, stacked over the first rows, after the pointer had gone.
  // A click also keeps the clicked header's own card shut until the pointer
  // leaves and comes back (T-04: it popped over the rows just sorted).
  test('one header info card at a time, after clicking one label and then the next', async ({ page }) => {
    await head(page, 'Last Name').getByRole('button', { name: 'Last Name', exact: true }).click();
    const firstName = head(page, 'First Name').getByRole('button', { name: 'First Name', exact: true });
    await firstName.click({ modifiers: ['Shift'] });
    const cards = page.locator('[data-slot="hover-card-content"][data-state="open"]');
    await page.waitForTimeout(800);
    await expect(cards).toHaveCount(0);
    // Control: the pointer back on the header after leaving opens its card, alone.
    await page.mouse.move(5, 500);
    await firstName.hover();
    await expect(cards.filter({ hasText: 'First Name' })).toHaveCount(1);
    await page.waitForTimeout(800);
    await expect(cards).toHaveCount(1);
    await page.mouse.move(5, 500);
    await page.evaluate(() => (document.activeElement as HTMLElement | null)?.blur());
    await expect(cards).toHaveCount(0);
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
