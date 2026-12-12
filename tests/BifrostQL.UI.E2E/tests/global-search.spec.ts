import { test, expect } from '@playwright/test';
import { cell, dataRows, gridSettled, runQuickstart } from './helpers';
import { expectAxeCleanInBothThemes, recordDbaAnswers } from './dba-datatools-helpers';

/**
 * The whole-database search (Ctrl+K or the header's Search button) on the E-commerce quick start
 * (SQLite, far under the content-size limit): schema objects by operator, facets that narrow
 * by adding an operator, the advanced form in step with the box, a row hit that opens its row,
 * keyboard use, axe in both themes, and the 375 px layout.
 */
test('Ctrl+K finds tables, columns and rows, and a row hit opens that row', async ({ page }) => {
  const answers = recordDbaAnswers(page);
  await runQuickstart(page, 'E-commerce');
  const opener = page.getByRole('button', { name: 'Search', exact: true });
  await expect(opener).toBeVisible({ timeout: 20_000 });
  await page.keyboard.press('Control+k');

  const dialog = page.getByRole('dialog', { name: 'Search the database' });
  await expect(dialog).toBeVisible();
  const input = dialog.getByRole('searchbox', { name: 'Search' });
  await expect(input).toBeFocused();

  // A word: the customers table, its columns, and rows that hold it.
  await input.fill('morgan');
  const rows = dialog.getByRole('region', { name: /^Rows \(\d+\)$/ });
  await expect(rows).toBeVisible({ timeout: 20_000 });
  await expect(rows.locator('mark', { hasText: /morgan/i }).first()).toBeVisible();

  // An operator and its chip; an unknown operator stays text and says so.
  await input.fill('table:order* foo:bar');
  const chips = dialog.getByRole('list', { name: 'Search terms' });
  await expect(chips.getByText('table: order*')).toBeVisible();
  await expect(dialog.getByRole('note').filter({ hasText: '"foo:" is not an operator' })).toBeVisible();
  await input.fill('table:order*');
  await expect(dialog.getByRole('status')).toHaveText(/^2 schema objects/, { timeout: 20_000 });
  const tables = dialog.getByRole('region', { name: /^Tables/ });
  await expect(tables).toHaveAccessibleName('Tables (2)');
  await expect(tables.locator('[data-kind="table"]')).toHaveText([/orders/, /order_items/]);

  // A facet narrows by adding its operator to the box.
  await input.fill('customer_id');
  await dialog.getByRole('button', { name: /^Narrow to kind Columns \d+$/ }).click();
  await expect(input).toHaveValue('customer_id kind:column');
  await expect(dialog.getByRole('region', { name: /^Columns/ })).toBeVisible({ timeout: 20_000 });
  await expect(dialog.getByRole('region', { name: /^Tables/ })).toHaveCount(0);

  // The advanced form and the box rewrite each other.
  await dialog.getByRole('button', { name: 'Advanced' }).click();
  const form = dialog.getByRole('form', { name: 'Advanced search' });
  await form.getByLabel('Search row data').uncheck();
  await expect(input).toHaveValue('customer_id kind:column -content');
  await input.fill('customer_id schema:main');
  await expect(form.getByLabel('Schema', { exact: true })).toHaveValue('main');
  await dialog.getByRole('button', { name: 'Advanced' }).click();

  await expectAxeCleanInBothThemes(page, '.bifrost-search');

  // A row hit opens the Data pane filtered to that row by its key.
  await input.fill('"alice.morgan@example.com"');
  await expect(rows).toBeVisible({ timeout: 20_000 });
  await rows.getByRole('button', { name: /^Open row \d+ of customers in the Data pane$/ }).click();
  await expect(dialog).toBeHidden();
  await gridSettled(page);
  await expect(dataRows(page)).toHaveCount(1, { timeout: 20_000 });
  await expect(cell(dataRows(page).first(), 'email')).toContainText('alice.morgan@example.com');

  expect(answers.filter((a) => a.kind === 'dba-search').length).toBeGreaterThan(0);
  expect(answers.filter((a) => a.status !== 200)).toEqual([]);
});

test('arrow keys move through the results, Enter opens one, Escape returns focus to Search', async ({ page }) => {
  await runQuickstart(page, 'E-commerce');
  const opener = page.getByRole('button', { name: 'Search', exact: true });
  await opener.click();
  const dialog = page.getByRole('dialog', { name: 'Search the database' });
  const input = dialog.getByRole('searchbox', { name: 'Search' });
  await input.fill('table:products');
  await expect(dialog.getByRole('region', { name: 'Tables (1)' })).toBeVisible({ timeout: 20_000 });
  await input.press('ArrowDown');
  await expect(dialog.locator('[data-search-hit]:focus')).toHaveAttribute('data-kind', 'table');
  await page.keyboard.press('ArrowUp');
  await expect(input).toBeFocused();
  await page.keyboard.press('Escape');
  await expect(dialog).toBeHidden();
  await expect(opener).toBeFocused();

  await opener.click();
  await input.fill('table:products');
  await expect(dialog.getByRole('region', { name: 'Tables (1)' })).toBeVisible({ timeout: 20_000 });
  await input.press('ArrowDown');
  await page.keyboard.press('Enter');
  await expect(dialog).toBeHidden();
  await gridSettled(page);
  await expect(dataRows(page).first()).toBeVisible({ timeout: 20_000 });
});

test('in a 375 px window the facets sit above the results and nothing is cut off', async ({ page }) => {
  await runQuickstart(page, 'E-commerce');
  await page.setViewportSize({ width: 375, height: 667 });
  await page.keyboard.press('Control+k');
  const dialog = page.getByRole('dialog', { name: 'Search the database' });
  await dialog.getByRole('searchbox', { name: 'Search' }).fill('customer');
  const facets = dialog.getByRole('navigation', { name: 'Narrow the search' });
  const results = dialog.locator('.bifrost-search__results');
  await expect(dialog.getByRole('status')).toContainText('schema object', { timeout: 20_000 });
  const f = (await facets.boundingBox())!;
  const r = (await results.boundingBox())!;
  expect(r.width, `results ${JSON.stringify(r)}`).toBeGreaterThan(250);
  expect(r.y, `facets ${JSON.stringify(f)} results ${JSON.stringify(r)}`).toBeGreaterThanOrEqual(f.y + f.height - 1);
  expect(r.x + r.width).toBeLessThanOrEqual(375.5);
  const overflow = await dialog.evaluate((el) => el.scrollWidth - el.clientWidth);
  expect(overflow).toBeLessThanOrEqual(0);
});
