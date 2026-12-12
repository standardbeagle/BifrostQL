import { test, expect } from '@playwright/test';
import { humanizeTableName, runQuickstart } from './helpers';
import { expectAxeCleanInBothThemes, openDbaTab, recordDbaAnswers } from './dba-datatools-helpers';

/**
 * Slice G1: Find column. Ctrl+Shift+F in the Performance pane opens a palette that searches
 * every table's columns by name (the term only ever a bridge parameter), groups hits by table,
 * filters by type family, and jumps to the table in the Data pane.
 */
test('Ctrl+Shift+F finds a column across tables, filters by type and opens the table', async ({ page }) => {
  const answers = recordDbaAnswers(page);
  await runQuickstart(page, 'E-commerce');
  const panel = await openDbaTab(page, 'Explorer');
  await panel.focus();
  await page.keyboard.press('Control+Shift+F');

  const palette = page.getByRole('dialog', { name: 'Find column' });
  await expect(palette).toBeVisible();
  const input = palette.getByLabel('Column name');
  await expect(input).toBeFocused();
  await input.fill('_id');

  await expect(palette.getByRole('status').filter({ hasNotText: /^Loading/ })).toContainText(/columns? in \d+ tables?/, { timeout: 20_000 });
  const orders = palette.getByRole('region', { name: 'main.orders' });
  await expect(orders.getByText('customer_id', { exact: true })).toBeVisible();
  await expect(orders.getByText('→ customers.customer_id')).toBeVisible();

  // Type family: a text-only search for "_id" finds nothing (every *_id is an INTEGER).
  await palette.getByLabel('text', { exact: true }).check();
  await expect(palette.getByRole('status').filter({ hasNotText: /^Loading/ })).toHaveText('No column matches.', { timeout: 20_000 });
  await palette.getByLabel('text', { exact: true }).uncheck();
  await palette.getByLabel('number', { exact: true }).check();
  await expect(orders.getByText('customer_id', { exact: true })).toBeVisible({ timeout: 20_000 });

  // Keyboard: ArrowDown leaves the input for the first hit.
  await input.focus();
  await page.keyboard.press('ArrowDown');
  await expect(palette.locator('[data-dt-hit]:focus')).toHaveCount(1);

  await expectAxeCleanInBothThemes(page, '.dba-dt-palette');

  await palette.getByRole('button', { name: 'Open table orders in the Data pane' }).first().click();
  await expect(palette).toBeHidden();
  await expect(page.getByRole('heading', { name: humanizeTableName('orders'), level: 2 })).toBeVisible({ timeout: 20_000 });

  expect(answers.filter((a) => a.kind === 'dba-column-search').length).toBeGreaterThan(0);
  expect(answers.filter((a) => a.status !== 200)).toEqual([]);
});

test('Escape closes the palette and returns focus to the Find column button', async ({ page }) => {
  await runQuickstart(page, 'E-commerce');
  await openDbaTab(page, 'Explorer');
  const opener = page.getByRole('button', { name: 'Find column' });
  await opener.click();
  const palette = page.getByRole('dialog', { name: 'Find column' });
  await expect(palette).toBeVisible();
  await page.keyboard.press('Escape');
  await expect(palette).toBeHidden();
  await expect(opener).toBeFocused();
});
