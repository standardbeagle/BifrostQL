import { test, expect } from '@playwright/test';
import { humanizeTableName, runQuickstart } from './helpers';
import { openDbaTab, recordDbaAnswers } from './dba-datatools-helpers';

/**
 * Find column: Ctrl+Shift+F in the Performance pane (or its Find column button) opens the
 * database search with `kind:column` filled in. The search's own facts are in
 * global-search.spec.ts; these pin the pane's way in, the type narrowing column search had,
 * and the way back out.
 */
test('Ctrl+Shift+F searches columns, narrows by type and opens the table', async ({ page }) => {
  const answers = recordDbaAnswers(page);
  await runQuickstart(page, 'E-commerce');
  const panel = await openDbaTab(page, 'Explorer');
  await panel.focus();
  await page.keyboard.press('Control+Shift+F');

  const dialog = page.getByRole('dialog', { name: 'Search the database' });
  await expect(dialog).toBeVisible();
  const input = dialog.getByRole('searchbox', { name: 'Search' });
  await expect(input).toBeFocused();
  await expect(input).toHaveValue('kind:column ');
  await input.press('End');
  await input.pressSequentially('customer_id');

  const columns = dialog.getByRole('region', { name: /^Columns \(\d+\)$/ });
  await expect(columns.locator('[data-kind="column"]').filter({ hasText: 'orders' }).first()).toBeVisible({ timeout: 20_000 });
  await expect(dialog.getByRole('region', { name: /^Tables/ })).toHaveCount(0);
  await expect(columns.getByText('→ customers.customer_id').first()).toBeVisible();

  // Type family: every customer_id is an INTEGER, so text finds none and number finds them.
  await input.pressSequentially(' type:text');
  await expect(dialog.getByRole('status')).toHaveText('No schema object matches.', { timeout: 20_000 });
  await input.fill('kind:column customer_id type:number');
  await expect(columns.locator('[data-kind="column"]').first()).toBeVisible({ timeout: 20_000 });

  await columns.getByRole('button', { name: 'Open table orders in the Data pane' }).first().click();
  await expect(dialog).toBeHidden();
  await expect(page.getByRole('heading', { name: humanizeTableName('orders'), level: 2 })).toBeVisible({ timeout: 20_000 });

  expect(answers.filter((a) => a.kind === 'dba-search').length).toBeGreaterThan(0);
  expect(answers.filter((a) => a.status !== 200)).toEqual([]);
});

test('Escape closes the search and returns focus to the Find column button', async ({ page }) => {
  await runQuickstart(page, 'E-commerce');
  await openDbaTab(page, 'Explorer');
  const opener = page.getByRole('button', { name: 'Find column' });
  await opener.click();
  const dialog = page.getByRole('dialog', { name: 'Search the database' });
  await expect(dialog).toBeVisible();
  await page.keyboard.press('Escape');
  await expect(dialog).toBeHidden();
  await expect(opener).toBeFocused();
});
